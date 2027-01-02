import assert from "node:assert/strict";
import dgram, { type Socket } from "node:dgram";
import test from "node:test";
import {
  CultNetRudpSession,
  decodeRudpPacket,
  encodeRudpPacket,
  invokeCultNetOperation,
  startCultNetOperationServer,
  type CultNetOperationRequestMessage,
  type CultNetOperationResponseMessage,
} from "../src";

async function bindUdpSocket(): Promise<Socket> {
  const socket = dgram.createSocket("udp4");
  await new Promise<void>((resolve) => socket.bind(0, "127.0.0.1", resolve));
  return socket;
}

function udpPort(socket: Socket): number {
  const address = socket.address();
  assert.notEqual(typeof address, "string");
  return address.port;
}

function makeRequest(messageId: string): CultNetOperationRequestMessage {
  return {
    schemaVersion: "cultnet.operation_request.v0",
    messageId,
    serviceId: "sai.vn",
    operation: "describe",
    payloadSchema: "gamecult.eve.plugin_abi.request.v1",
    payloadEncoding: "messagepack-base64",
    payload: "gaZzY2hlbWE=",
  };
}

function makeResponse(request: CultNetOperationRequestMessage): CultNetOperationResponseMessage {
  return {
    schemaVersion: "cultnet.operation_response.v0",
    messageId: request.messageId,
    serviceId: request.serviceId,
    operation: request.operation,
    status: "ok",
    payloadSchema: "gamecult.eve.plugin_abi.response.v1",
    payloadEncoding: "messagepack-base64",
    payload: request.payload,
    diagnostics: [],
    sourceRuntimeId: "hardening-sidecar",
  };
}

test("operation service survives malformed datagrams, bad msgpack frames, and abrupt peer closes", async () => {
  const server = await startCultNetOperationServer({
    runtimeId: "hardening-sidecar",
    sessionIdleTimeoutMs: 250,
    handler: (request) => makeResponse(request),
  });
  const port = Number(new URL(server.endpoint).port);
  const raw = await bindUdpSocket();
  const abrupt = await bindUdpSocket();
  try {
    // 1. Raw garbage datagram (not RUDP).
    raw.send(Buffer.from("not-an-rudp-packet", "utf8"), port, "127.0.0.1");

    // 2. Connect, complete handshake, then send malformed MessagePack payload on "schema" channel.
    const peer = new CultNetRudpSession({ connectionId: 0x43554c54 });
    const acceptPromise = new Promise<void>((resolve) => {
      raw.on("message", (wire) => {
        const packet = decodeRudpPacket(wire);
        if (packet.packetType === "accept") {
          peer.receive(packet, Date.now());
          resolve();
        }
      });
    });
    raw.send(encodeRudpPacket(peer.createConnect(Date.now())), port, "127.0.0.1");
    await acceptPromise;

    const badMsgpack = peer.send("schema", Buffer.from([0xc1, 0xff, 0x00, 0x99]), {
      reliable: true,
      ordered: true,
      nowMs: Date.now(),
    });
    raw.send(encodeRudpPacket(badMsgpack), port, "127.0.0.1");

    // 3. Send a Connect from an abrupt client socket and close it immediately (can trigger ICMP/ECONNRESET on Windows).
    const abruptPeer = new CultNetRudpSession({ connectionId: 0x43554c54 });
    abrupt.send(encodeRudpPacket(abruptPeer.createConnect(Date.now())), port, "127.0.0.1");
    await new Promise<void>((resolve) => abrupt.close(() => resolve()));

    await new Promise((resolve) => setTimeout(resolve, 100));
    assert.ok(server.packetsDropped >= 2, `expected dropped packets >= 2, got ${server.packetsDropped}`);

    // Server must still be alive and handle valid requests cleanly.
    const response = await invokeCultNetOperation(server.endpoint, makeRequest("after-malformed"), {
      runtimeId: "hardening-client",
      timeoutMs: 2_000,
    });
    assert.equal(response.messageId, "after-malformed");
    assert.equal(response.status, "ok");
  } finally {
    raw.close();
    await server.close();
  }
});

test("operation service evicts disconnected and timed-out sessions cleanly", async () => {
  const server = await startCultNetOperationServer({
    runtimeId: "hardening-sidecar",
    sessionIdleTimeoutMs: 200,
    handler: (request) => makeResponse(request),
  });
  const port = Number(new URL(server.endpoint).port);
  const sockets: Socket[] = [];
  try {
    // Fill all 64 slots: 32 disconnect cleanly, 32 sit idle and time out.
    for (let i = 0; i < 64; i += 1) {
      const sock = await bindUdpSocket();
      sockets.push(sock);
      const session = new CultNetRudpSession({ connectionId: 0x43554c54 });
      const accepted = new Promise<void>((resolve) => {
        sock.on("message", (wire) => {
          const pkt = decodeRudpPacket(wire);
          if (pkt.packetType === "accept") {
            session.receive(pkt, Date.now());
            resolve();
          }
        });
      });
      sock.send(encodeRudpPacket(session.createConnect(Date.now())), port, "127.0.0.1");
      await accepted;
      if (i < 32) {
        sock.send(encodeRudpPacket(session.createDisconnect(Buffer.from("bye", "utf8"))), port, "127.0.0.1");
      }
    }

    // Disconnected slots are already freed, so a new client succeeds immediately without waiting for timeout.
    const afterDisconnect = await invokeCultNetOperation(server.endpoint, makeRequest("after-disconnect"), {
      runtimeId: "hardening-client",
      timeoutMs: 2_000,
    });
    assert.equal(afterDisconnect.messageId, "after-disconnect");

    // Wait past sessionIdleTimeoutMs so the remaining 32 idle sessions are evicted too.
    await new Promise((resolve) => setTimeout(resolve, 350));
    const afterTimeout = await invokeCultNetOperation(server.endpoint, makeRequest("after-timeout"), {
      runtimeId: "hardening-client",
      timeoutMs: 2_000,
    });
    assert.equal(afterTimeout.messageId, "after-timeout");
  } finally {
    for (const sock of sockets) {
      try {
        sock.close();
      } catch {
        // ignore
      }
    }
    await server.close();
  }
});

test("operation service close() fences in-flight handlers and permanent send error stops resend loop", async () => {
  let handlerStarted!: () => void;
  let releaseHandler!: () => void;
  const startedPromise = new Promise<void>((resolve) => { handlerStarted = resolve; });
  const gatePromise = new Promise<void>((resolve) => { releaseHandler = resolve; });

  const server = await startCultNetOperationServer({
    runtimeId: "inflight-close-sidecar",
    handler: async (request) => {
      handlerStarted();
      await gatePromise;
      return makeResponse(request);
    },
  });

  const clientPromise = invokeCultNetOperation(server.endpoint, makeRequest("in-flight"), {
    runtimeId: "inflight-close-client",
    timeoutMs: 300,
  }).catch(() => null);

  await startedPromise;
  await server.close();
  releaseHandler();
  await clientPromise;
  await new Promise((resolve) => setTimeout(resolve, 40));

  // Verify permanent send error (EMSGSIZE via >65,507-byte datagram) marks peer unsendable,
  // stops resends, evicts the session, and keeps the server healthy for subsequent clients.
  let largeOnce = true;
  const emsgServer = await startCultNetOperationServer({
    runtimeId: "unsendable-sidecar",
    maxFragmentBytes: 70_000,
    sessionIdleTimeoutMs: 60_000,
    handler: (request) => ({
      ...makeResponse(request),
      payload: largeOnce ? Buffer.alloc(66_000, 0x61).toString("base64") : request.payload,
    }),
  });
  try {
    await assert.rejects(
      invokeCultNetOperation(emsgServer.endpoint, makeRequest("too-big-response"), {
        runtimeId: "emsg-client",
        timeoutMs: 300,
      }),
    );
    largeOnce = false;
    const ok = await invokeCultNetOperation(emsgServer.endpoint, makeRequest("after-unsendable"), {
      runtimeId: "healthy-client",
      timeoutMs: 2_000,
    });
    assert.equal(ok.messageId, "after-unsendable");
  } finally {
    await emsgServer.close();
  }
});
