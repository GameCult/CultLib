import assert from "node:assert/strict";
import dgram, { type Socket } from "node:dgram";
import test from "node:test";
import {
  CultNetPeer,
  CultNetRudpSession,
  CultNetRudpSocketTransportConnection,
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

test("operation service binds IPv6 ::1 and [::1] and serves round-trip RPC via invokeCultNetOperation", async () => {
  for (const host of ["::1", "[::1]"]) {
    const server = await startCultNetOperationServer({
      runtimeId: "ipv6-sidecar",
      host,
      handler: (request) => makeResponse(request),
    });
    try {
      assert.match(server.endpoint, /^rudp:\/\/\[::1\]:\d+$/);
      const response = await invokeCultNetOperation(server.endpoint, makeRequest(`ipv6-rpc-${host}`), {
        runtimeId: "ipv6-client",
        timeoutMs: 2_000,
      });
      assert.equal(response.messageId, `ipv6-rpc-${host}`);
      assert.equal(response.status, "ok");
    } finally {
      await server.close();
    }
  }
});

test("operation service acknowledges slow RPC request immediately before awaiting handler, avoiding client retransmits", async () => {
  let handlerCalls = 0;
  const server = await startCultNetOperationServer({
    runtimeId: "slow-handler-sidecar",
    handler: async (request) => {
      handlerCalls += 1;
      await new Promise((resolve) => setTimeout(resolve, 400));
      return makeResponse(request);
    },
  });
  const port = Number(new URL(server.endpoint).port);
  const socket = await bindUdpSocket();
  const rawSend = socket.send.bind(socket);
  let clientDataPacketsSent = 0;
  let ackPacketsReceived = 0;
  let requestSentAtMs: number | undefined;
  let requestSequence: number | undefined;
  let ackReceivedAtMs: number | undefined;

  socket.send = ((wire: Uint8Array, ...args: unknown[]) => {
    const pkt = decodeRudpPacket(wire);
    if (pkt.packetType === "data") {
      clientDataPacketsSent += 1;
      if (requestSentAtMs === undefined) {
        requestSentAtMs = Date.now();
        requestSequence = pkt.sequence;
      }
    }
    return (rawSend as (...params: unknown[]) => boolean)(wire, ...args);
  }) as typeof socket.send;

  socket.on("message", (wire) => {
    const pkt = decodeRudpPacket(wire);
    if (pkt.packetType === "ack") {
      ackPacketsReceived += 1;
    }
    if (
      requestSequence !== undefined
      && ackReceivedAtMs === undefined
      && (pkt.packetType === "ack" || pkt.packetType === "data")
      && pkt.ack === requestSequence
    ) {
      ackReceivedAtMs = Date.now();
    }
  });

  const transport = new CultNetRudpSocketTransportConnection({
    mode: "client",
    runtimeId: "slow-handler-client",
    transportId: "slow-handler-client.operations",
    socket,
    remoteHost: "127.0.0.1",
    remotePort: port,
    connectionId: 0x43554c54,
  });
  const peer = new CultNetPeer(transport, { wireContract: "cultnet.schema.v0" });
  transport.on("error", () => {});

  try {
    transport.connect();
    const deadline = Date.now() + 2_000;
    while (!transport.connected) {
      if (Date.now() >= deadline) throw new Error("Timed out waiting for RUDP connect.");
      await new Promise((resolve) => setTimeout(resolve, 5));
    }

    const response = await new Promise<CultNetOperationResponseMessage>((resolve, reject) => {
      const timer = setTimeout(() => reject(new Error("Timed out waiting for slow RPC response.")), 3_000);
      peer.on("message", (msg) => {
        const candidate = msg as CultNetOperationResponseMessage;
        if (candidate.schemaVersion === "cultnet.operation_response.v0" && candidate.messageId === "slow-rpc") {
          clearTimeout(timer);
          resolve(candidate);
        }
      });
      peer.send(makeRequest("slow-rpc"));
    });

    assert.equal(response.messageId, "slow-rpc");
    assert.equal(response.status, "ok");
    assert.equal(handlerCalls, 1);
    assert.ok(requestSentAtMs !== undefined && ackReceivedAtMs !== undefined, "expected immediate ACK from server");
    assert.ok(
      ackReceivedAtMs - requestSentAtMs < 200,
      `expected server ACK before 400ms handler finished, got ${ackReceivedAtMs - requestSentAtMs}ms`,
    );
    assert.equal(
      ackPacketsReceived,
      1,
      `expected exactly 1 standalone ACK packet from server, got ${ackPacketsReceived}`,
    );
    assert.equal(
      clientDataPacketsSent,
      1,
      `expected zero client RUDP retransmits during 400ms handler, got ${clientDataPacketsSent} data packets`,
    );
  } finally {
    transport.close();
    await server.close();
  }
});
