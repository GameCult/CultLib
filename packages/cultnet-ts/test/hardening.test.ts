import assert from "node:assert/strict";
import dgram from "node:dgram";
import { EventEmitter } from "node:events";
import { PassThrough } from "node:stream";
import test from "node:test";

import { encode } from "@msgpack/msgpack";

import {
  CultNetPeer,
  CultNetRudpSession,
  CultNetRudpSocketTransportServer,
  CultNetSecret,
  CultNetServerSecurityOptions,
  LengthPrefixedMessageFramer,
  decodeRudpPacket,
  encodeFrame,
  encodeRudpPacket,
  type CultNetTransportConnection,
} from "../src";

test("LengthPrefixedMessageFramer enforces maxPayloadBytes before buffering and avoids slab pinning", () => {
  const framer = new LengthPrefixedMessageFramer({ maxPayloadBytes: 64 });
  const oversizeHeader = Buffer.allocUnsafe(4);
  oversizeHeader.writeUInt32BE(65, 0);
  assert.throws(
    () => framer.push(oversizeHeader),
    /exceeds maximum 64 bytes/,
  );

  // Split header across chunks and verify returned payload is an independent copy.
  const frame = encodeFrame(Uint8Array.from([1, 2, 3, 4]));
  assert.deepEqual(framer.push(frame.subarray(0, 2)), []);
  assert.deepEqual(framer.push(frame.subarray(2, 5)), []);
  const out = framer.push(frame.subarray(5));
  assert.equal(out.length, 1);
  assert.deepEqual([...out[0]!], [1, 2, 3, 4]);
  assert.equal(out[0]!.buffer.byteLength, 4);
});

test("CultNetPeer rejects MsgPack payloads exceeding bounded decode limits", () => {
  const stream = new PassThrough();
  const peer = new CultNetPeer(stream, {
    wireContract: "cultnet.schema.v0",
    maxPayloadBytes: 128,
  });
  const errors: Error[] = [];
  peer.on("error", (err) => errors.push(err));
  const invalid: Error[] = [];
  peer.on("invalidMessage", (err) => invalid.push(err));

  // Oversize frame rejected at framer before decoding.
  const header = Buffer.allocUnsafe(4);
  header.writeUInt32BE(256, 0);
  stream.write(header);
  assert.equal(errors.length, 1);
  assert.match(errors[0]!.message, /exceeds maximum 128 bytes/);
});

test("CultNetPeer rejects MsgPack string exceeding maxStrLength", () => {
  class StubTransport extends EventEmitter implements CultNetTransportConnection {
    readonly profile = {
      schemaVersion: "cultnet.transport_profile.v0" as const,
      runtimeId: "stub",
      transports: [],
    };
    readonly stats = {
      bytesReceived: 0,
      bytesSent: 0,
      framesReceived: 0,
      framesSent: 0,
      packetsDropped: 0,
      sendFailures: 0,
    };
    send(): void {}
    close(): void {}
  }

  const transport = new StubTransport();
  const peer = new CultNetPeer(transport, {
    wireContract: "cultnet.schema.v0",
    maxPayloadBytes: 64,
  });
  const invalid: Error[] = [];
  peer.on("invalidMessage", (err) => invalid.push(err));
  const payload = encode({ schemaVersion: "cultnet.hello.v0", runtimeId: "x".repeat(80), runtimeKind: "ts" });
  transport.emit("frame", { channelId: "schema", payload });
  peer.close();
  assert.equal(invalid.length, 1);
  assert.match(invalid[0]!.message, /maxStrLength|length|exceed/i);
});

test("LengthPrefixedMessageFramer handles >200 single-byte trickled chunks cleanly", () => {
  const framer = new LengthPrefixedMessageFramer({ maxPayloadBytes: 1024 });
  const body = Buffer.from("trickle-cursor-payload-".repeat(4));
  const wire = encodeFrame(body);
  const out: Uint8Array[] = [];
  for (let i = 0; i < wire.length; i += 1) {
    out.push(...framer.push(wire.subarray(i, i + 1)));
  }
  assert.equal(out.length, 1);
  assert.deepEqual(Buffer.from(out[0]!), body);
});

test("CultNetRudpSession enforces receive-ahead window, ordered hold bounds, and 32-bit wraparound", () => {
  const client = new CultNetRudpSession({ connectionId: 77, initialSequence: 0xffff_fffe });
  const server = new CultNetRudpSession({
    connectionId: 77,
    initialSequence: 0xffff_fffe,
    maxOrderedBufferedFrames: 4,
    maxOrderedBufferedBytes: 64,
  });

  const connect = client.createConnect(0);
  const accept = server.acceptConnect(connect, 0);
  client.receive(accept, 0);

  // Far-ahead reliable packet (> 1024 ahead) is refused without poisoning highestReceivedSequence.
  const farAhead = {
    packetType: "data" as const,
    connectionId: 77,
    sequence: (accept.sequence + 5000) >>> 0,
    ack: 0,
    ackMask: 0,
    channelId: "schema",
    reliable: true,
    ordered: true,
    payload: Uint8Array.from([9]),
  };
  const farRes = server.receive(farAhead, 1);
  assert.equal(farRes.delivered.length, 0);

  // Send 4 packets wrapping across 0xFFFFFFFF -> 0 -> 1 -> 2.
  const p1 = client.send("schema", Uint8Array.from([1]), { reliable: true, ordered: true, nowMs: 2 }); // 0xFFFFFFFF
  const p2 = client.send("schema", Uint8Array.from([2]), { reliable: true, ordered: true, nowMs: 2 }); // 0
  const p3 = client.send("schema", Uint8Array.from([3]), { reliable: true, ordered: true, nowMs: 2 }); // 1
  const p4 = client.send("schema", Uint8Array.from([4]), { reliable: true, ordered: true, nowMs: 2 }); // 2
  assert.equal(p1.sequence, 0xffff_ffff);
  assert.equal(p2.sequence, 0);
  assert.equal(p3.sequence, 1);
  assert.equal(p4.sequence, 2);

  // Deliver p2, p3, p4 out of order first -> held in ordered buffer.
  assert.equal(server.receive(p2, 3).delivered.length, 0);
  assert.equal(server.receive(p3, 3).delivered.length, 0);
  assert.equal(server.receive(p4, 3).delivered.length, 0);

  // Now deliver p1 (0xFFFFFFFF) -> watermark advances across wrap and releases all 4 in order!
  const delivered = server.receive(p1, 4).delivered;
  assert.deepEqual(
    delivered.map((f) => f.payload[0]),
    [1, 2, 3, 4],
  );

  // Exceeding maxOrderedBufferedFrames throws instead of growing unboundedly.
  const p5 = client.send("schema", Uint8Array.from([5]), { reliable: true, ordered: true, nowMs: 5 }); // gap (3)
  void p5;
  for (let i = 0; i < 5; i += 1) {
    const held = client.send("schema", Uint8Array.from([10 + i]), { reliable: true, ordered: true, nowMs: 5 });
    if (i < 4) {
      server.receive(held, 6);
    } else {
      assert.throws(() => server.receive(held, 6), /ordered hold buffer is full/);
    }
  }
});

test("CultNetRudpSession caps Accept retransmissions at 8 retries", () => {
  const client = new CultNetRudpSession({ connectionId: 88, initialSequence: 10 });
  const server = new CultNetRudpSession({ connectionId: 88, initialSequence: 20, resendDelayMs: 10 });
  const accept = server.acceptConnect(client.createConnect(0), 0);
  assert.equal(accept.packetType, "accept");

  let totalResends = 0;
  for (let t = 10; t <= 200; t += 10) {
    totalResends += server.dueResends(t).length;
  }
  assert.equal(totalResends, 8);
});

test("CultNetRudpSession enforces RFC 1982 antipode, duplicate Connect cap, fragment byte/count bounds, and default 256 cap", () => {
  // Default maxPendingReliablePackets is 256.
  const defaultCapSender = new CultNetRudpSession({ connectionId: 90, initialSequence: 1 });
  const defaultCapReceiver = new CultNetRudpSession({ connectionId: 90, initialSequence: 10 });
  const capConnect = defaultCapSender.createConnect(0);
  const capAccept = defaultCapReceiver.acceptConnect(capConnect, 0);
  defaultCapSender.receive(capAccept, 0);
  defaultCapSender.sendMany("schema", new Uint8Array(256), { reliable: true, ordered: true, nowMs: 1, maxFragmentBytes: 1 });
  assert.equal(defaultCapSender.outstandingReliablePacketCount, 256);
  assert.throws(
    () => defaultCapSender.sendMany("schema", Uint8Array.from([1]), { reliable: true, ordered: true, nowMs: 1 }),
    /reliable send queue is full/,
  );

  // RFC 1982 antipode (highest = 1, incoming = 0x8000_0001).
  const antiClient = new CultNetRudpSession({ connectionId: 91, initialSequence: 1 });
  const antiServer = new CultNetRudpSession({ connectionId: 91, initialSequence: 10 });
  antiClient.receive(antiServer.acceptConnect(antiClient.createConnect(0), 0), 0);
  for (const ordered of [false, true]) {
    const res = antiServer.receive({
      packetType: "data",
      connectionId: 91,
      sequence: 0x8000_0001,
      ack: 0,
      ackMask: 0,
      channelId: "schema",
      reliable: true,
      ordered,
      payload: Uint8Array.from([0x42]),
    }, 1);
    assert.equal(res.delivered.length, 0);
  }
  assert.notEqual(antiServer.createAck().ack, 0x8000_0001);

  // Duplicate Connect -> Accept capped at 8 resends, 9th returns ack.
  const dupClient = new CultNetRudpSession({ connectionId: 92, initialSequence: 10 });
  const dupServer = new CultNetRudpSession({ connectionId: 92, initialSequence: 20 });
  const dupConnect = dupClient.createConnect(0);
  assert.equal(dupServer.acceptConnect(dupConnect, 0).packetType, "accept");
  for (let i = 0; i < 8; i += 1) {
    assert.equal(dupServer.acceptConnect(dupConnect, i + 1).packetType, "accept");
  }
  assert.equal(dupServer.acceptConnect(dupConnect, 10).packetType, "ack");

  // Fragment set maxFragmentsPerSet and maxPendingFragmentBytes bounds + LRU eviction.
  assert.throws(() => antiServer.receive({
    packetType: "data",
    connectionId: 91,
    sequence: 2,
    ack: 0,
    ackMask: 0,
    channelId: "realtime",
    reliable: false,
    fragmentId: 1,
    fragmentIndex: 0,
    fragmentCount: 4097,
    payload: Uint8Array.from([1]),
  }, 2), /maximum fragments per set/);

  const byteServer = new CultNetRudpSession({
    connectionId: 93,
    initialSequence: 1,
    maxPendingFragmentBytes: 10,
  });
  byteServer.acceptConnect(new CultNetRudpSession({ connectionId: 93, initialSequence: 1 }).createConnect(0), 0);
  byteServer.receive({
    packetType: "data",
    connectionId: 93,
    sequence: 2,
    ack: 0,
    ackMask: 0,
    channelId: "realtime",
    fragmentId: 1,
    fragmentIndex: 0,
    fragmentCount: 2,
    payload: new Uint8Array(6),
  }, 1);
  byteServer.receive({
    packetType: "data",
    connectionId: 93,
    sequence: 3,
    ack: 0,
    ackMask: 0,
    channelId: "realtime",
    fragmentId: 2,
    fragmentIndex: 0,
    fragmentCount: 2,
    payload: new Uint8Array(4),
  }, 1);
  // Touch fragmentId=1 so fragmentId=2 is LRU and gets evicted when fragmentId=3 arrives.
  byteServer.receive({
    packetType: "data",
    connectionId: 93,
    sequence: 4,
    ack: 0,
    ackMask: 0,
    channelId: "realtime",
    fragmentId: 1,
    fragmentIndex: 0,
    fragmentCount: 2,
    payload: new Uint8Array(6),
  }, 2);
  byteServer.receive({
    packetType: "data",
    connectionId: 93,
    sequence: 5,
    ack: 0,
    ackMask: 0,
    channelId: "realtime",
    fragmentId: 3,
    fragmentIndex: 0,
    fragmentCount: 2,
    payload: new Uint8Array(4),
  }, 3);
  assert.equal(byteServer.pendingFragmentBytes, 10);
  assert.equal(byteServer.fragmentSetsEvicted, 1);
  assert.throws(() => byteServer.receive({
    packetType: "data",
    connectionId: 93,
    sequence: 6,
    ack: 0,
    ackMask: 0,
    channelId: "realtime",
    fragmentId: 4,
    fragmentIndex: 0,
    fragmentCount: 2,
    payload: new Uint8Array(11),
  }, 4), /maximum pending fragment bytes/);
});

test("CultNetRudpSocketTransportServer validates finite positive peerTimeoutMs", () => {
  const sock = dgram.createSocket("udp4");
  try {
    assert.throws(
      () => new CultNetRudpSocketTransportServer({ runtimeId: "bad-timeout", socket: sock, connectionId: 1, peerTimeoutMs: Infinity }),
      RangeError,
    );
    assert.throws(
      () => new CultNetRudpSocketTransportServer({ runtimeId: "zero-timeout", socket: sock, connectionId: 1, peerTimeoutMs: 0 }),
      RangeError,
    );
  } finally {
    sock.close();
  }
});

test("CultNetRudpSocketTransportServer does not ACK unreliable data packets", async () => {
  const serverSocket = dgram.createSocket("udp4");
  await new Promise<void>((resolve) => serverSocket.bind(0, "127.0.0.1", () => resolve()));
  const serverPort = (serverSocket.address() as { port: number }).port;
  const server = new CultNetRudpSocketTransportServer({
    runtimeId: "ts-ack-gate-server",
    socket: serverSocket,
    connectionId: 99,
  });

  const clientSocket = dgram.createSocket("udp4");
  await new Promise<void>((resolve) => clientSocket.bind(0, "127.0.0.1", () => resolve()));
  const session = new CultNetRudpSession({ connectionId: 99, initialSequence: 10 });
  const receivedTypes: string[] = [];
  clientSocket.on("message", (wire) => {
    const decoded = decodeRudpPacket(wire);
    receivedTypes.push(decoded.packetType);
    session.receive(decoded, Date.now());
  });

  try {
    clientSocket.send(encodeRudpPacket(session.createConnect(Date.now())), serverPort, "127.0.0.1");
    await new Promise<void>((resolve) => {
      const iv = setInterval(() => {
        if (session.connected) {
          clearInterval(iv);
          resolve();
        }
      }, 5);
    });
    receivedTypes.length = 0;
    const unreliable = session.send("realtime", Uint8Array.from([1, 2, 3]), { reliable: false });
    clientSocket.send(encodeRudpPacket(unreliable), serverPort, "127.0.0.1");
    await new Promise((resolve) => setTimeout(resolve, 60));
    assert.deepEqual(receivedTypes, []);
  } finally {
    clientSocket.close();
    await server.close();
  }
});

test("CultNetSecret.deriveFieldNonce matches cross-runtime golden vectors and rejects invalid inputs", () => {
  const master = Uint8Array.from(Buffer.from("000102030405060708090a0b", "hex"));
  assert.equal(
    Buffer.from(CultNetSecret.deriveFieldNonce(master, "login.auth")).toString("hex"),
    "0d086261903400f4af7b0cb7",
  );
  assert.equal(
    Buffer.from(CultNetSecret.deriveFieldNonce(master, "login.password")).toString("hex"),
    "a2a0fd5967143c308988dc07",
  );
  assert.equal(
    Buffer.from(CultNetSecret.deriveFieldNonce(master, "register.email")).toString("hex"),
    "8c103e760e077ae818ad1120",
  );
  assert.throws(() => CultNetSecret.deriveFieldNonce(master.subarray(0, 11), "login.auth"));
  assert.throws(() => CultNetSecret.deriveFieldNonce(master, ""));
});

test("CultNetSecret.tryValidateSessionToken rejects non-digit expiry, NaN Date overflow, empty userId, and non-base64url", () => {
  const { createHmac } = require("node:crypto") as typeof import("node:crypto");
  const sec = CultNetServerSecurityOptions.development();
  const signRaw = (payload: string): string => {
    const payloadBuf = Buffer.from(payload, "utf8");
    const sig = createHmac("sha256", sec.getSessionSigningKey()).update(payloadBuf).digest();
    const b64u = (b: Buffer) => b.toString("base64").replace(/\+/g, "-").replace(/\//g, "_").replace(/=+$/u, "");
    return `${b64u(payloadBuf)}.${b64u(sig)}`;
  };
  const future = Math.floor(Date.now() / 1000) + 600;
  for (const badPayload of [
    `112233445566778899aabbccddeeff00|${future}abc|1`,
    `112233445566778899aabbccddeeff00|999999999999999|1`, // > max JS Date (8.64e12 s) -> NaN Date!
    `112233445566778899aabbccddeeff00|${future}|+1`,
    `112233445566778899aabbccddeeff00|${future}|1abc`,
    `|${future}|1`,
  ]) {
    assert.equal(CultNetSecret.tryValidateSessionToken(signRaw(badPayload), sec), null, badPayload);
  }
  assert.throws(() => CultNetSecret.fromBase64Url("ab+c"));
  assert.throws(() => CultNetSecret.fromBase64Url("ab=="));
  for (const badVersion of [-1, -0.5, 1.9, Number.NaN, Number.POSITIVE_INFINITY]) {
    assert.throws(() =>
      CultNetSecret.createSessionToken("112233445566778899aabbccddeeff00", new Date(Date.now() + 60_000), sec, badVersion),
    );
  }
  for (const badUserId of ["", "   ", "alice|9999999999", "112233445566778899aabbccddeeff00|1"]) {
    assert.throws(
      () => CultNetSecret.createSessionToken(badUserId, new Date(Date.now() + 60_000), sec),
      /User id must be non-empty and cannot contain '\|'/,
    );
    assert.throws(
      () => CultNetSecret.createSessionToken(badUserId, new Date(Date.now() + 60_000), sec, 1),
    );
  }
});

test("CultNetRudpSession rejects empty fragment payload when fragmentCount > 1 and allows fragmentCount === 1", () => {
  const sender = new CultNetRudpSession({ connectionId: 606, initialSequence: 1 });
  const receiver = new CultNetRudpSession({ connectionId: 606, initialSequence: 10 });
  sender.receive(receiver.acceptConnect(sender.createConnect(0), 0), 0);

  // fragmentCount > 1 with empty payload must fail closed.
  assert.throws(() => receiver.receive({
    packetType: "data",
    connectionId: 606,
    sequence: 2,
    ack: 0,
    ackMask: 0,
    channelId: "schema",
    reliable: true,
    fragmentId: 7,
    fragmentIndex: 0,
    fragmentCount: 2,
    payload: new Uint8Array(0),
  }, 1), /empty payload/);

  // Legitimate single-packet empty frame with fragmentCount === 1 still succeeds.
  const single = receiver.receive({
    packetType: "data",
    connectionId: 606,
    sequence: 3,
    ack: 0,
    ackMask: 0,
    channelId: "schema",
    reliable: true,
    fragmentId: 8,
    fragmentIndex: 0,
    fragmentCount: 1,
    payload: new Uint8Array(0),
  }, 2);
  assert.equal(single.delivered.length, 1);
  assert.equal(single.delivered[0]!.payload.byteLength, 0);
});

test("CultNetRudpSession accepts 4 MiB ordered hold behind gap and rejects fragment reliable/sequenced mismatch", () => {
  const sender = new CultNetRudpSession({ connectionId: 505, initialSequence: 1 });
  const receiver = new CultNetRudpSession({ connectionId: 505, initialSequence: 10 });
  sender.receive(receiver.acceptConnect(sender.createConnect(0), 0), 0);

  const gap = sender.send("schema", Uint8Array.from([1]), { reliable: true, ordered: true, nowMs: 1 });
  const chunk = new Uint8Array(512 * 1024);
  for (let i = 0; i < 7; i += 1) {
    for (const pkt of sender.sendMany("schema", chunk, { reliable: true, ordered: true, nowMs: 1, maxFragmentBytes: 256 * 1024 })) {
      assert.equal(receiver.receive(pkt, 2).delivered.length, 0);
    }
  }
  assert.equal(receiver.receive(gap, 3).delivered.length, 8);

  receiver.receive({
    packetType: "data",
    connectionId: 505,
    sequence: 100,
    ack: 0,
    ackMask: 0,
    channelId: "schema",
    reliable: true,
    ordered: true,
    sequenced: false,
    fragmentId: 88,
    fragmentIndex: 0,
    fragmentCount: 2,
    payload: Uint8Array.from([1]),
  }, 4);
  assert.throws(() => receiver.receive({
    packetType: "data",
    connectionId: 505,
    sequence: 0,
    ack: 0,
    ackMask: 0,
    channelId: "schema",
    reliable: false,
    ordered: true,
    sequenced: false,
    fragmentId: 88,
    fragmentIndex: 1,
    fragmentCount: 2,
    payload: Uint8Array.from([2]),
  }, 5), /fragment metadata changed/);
});
