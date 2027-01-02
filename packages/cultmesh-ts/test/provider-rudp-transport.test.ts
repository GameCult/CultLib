import test from "node:test";
import assert from "node:assert/strict";
import { createSocket } from "node:dgram";
import { documentPayloadBytes, defineDocumentType } from "@gamecult/cultcache-ts";
import { decodeWireValue } from "@gamecult/cultnet-ts/wire";
import { z } from "zod";
import {
  CultNetDocumentRegistry,
  CultNetRudpSession,
  decodeRudpPacket,
  defineCultNetDocumentBinding,
  encodeRudpPacket,
  type CultNetOperationRequestMessage,
  type CultNetRudpPacket,
} from "@gamecult/cultnet-ts";

import {
  CultMesh,
  CultMeshGrantAllWrites,
  CultMeshProviderRudpTransport,
  CultMeshProviderSessionBroker,
  CultMeshRudpWriteUnconfirmedError,
  CULTMESH_PROVIDER_SESSION_SERVICE_ID,
  cultMeshProviderSessionOperations,
  cultMeshProviderSessionSchemas,
  decodeProviderConnectEvidence,
  encodeProviderConnectEvidence,
  encodeProviderSessionPayload,
  type CultMeshProviderCommand,
  type CultMeshProviderIdentity,
  type CultMeshProviderPublication,
} from "../src";

const identity: CultMeshProviderIdentity = {
  providerId: "voidbot.swarm",
  serviceInstanceId: "voidbot-worker-7",
  endpointId: "voidbot-worker-7.rudp",
  verseId: "voidbot.local",
};

test("RUDP provider transport requires broker acceptance for the full lifecycle", async () => {
  const accepted = new Map<string, unknown>();
  const acceptedProvenance = new Map<string, { runtime?: string; agent?: string }>();
  const deleted: string[] = [];
  const receipts: string[] = [];
  let leaseSequence = 0;
  const broker = new CultMeshProviderSessionBroker({
    runtimeId: "odin-test",
    createLeaseId: () => `lease-${++leaseSequence}`,
    authorizeRegistration: (_identity, session) =>
      session.connectPayload !== undefined
      && decodeProviderConnectEvidence(session.connectPayload).sessionToken === "signed-provider-token",
    acceptPublication: (_identity, publicationId, document) => {
      accepted.set(publicationId, decodeWireValue(documentPayloadBytes(document.payload)));
      acceptedProvenance.set(publicationId, {
        runtime: document.sourceRuntimeId,
        agent: document.sourceAgentId,
      });
    },
    deletePublications: (_identity, publications) => {
      for (const { publicationId } of publications) {
        deleted.push(publicationId);
        accepted.delete(publicationId);
      }
    },
    acceptReceipt: (_identity, receipt) => {
      receipts.push(receipt.receiptId);
    },
  });
  const server = CultMesh.createRudpDocumentServer("odin-test", 0x43554c54, {
    writeAuthority: new CultMeshGrantAllWrites(),
    bindPort: 0,
    documents: new CultNetDocumentRegistry(),
    onOperationRequest: (request, session) => broker.handle(request, session),
    onSessionClosed: session => broker.sessionClosed(session),
  });
  await server.start();

  const unauthorizedConnection = await new CultMeshProviderRudpTransport({
    endpoint: `rudp://127.0.0.1:${server.bind.port}`,
    runtimeId: "unauthorized-provider",
    connectionId: 0x43554c54,
    sessionToken: "not-authority",
  }).connect(identity, new AbortController().signal);
  try {
    await assert.rejects(
      unauthorizedConnection.register(
        { identity, requestedLeaseDurationMs: 10_000 },
        new AbortController().signal,
      ),
      /denied|not authorized/i,
    );
    assert.equal(
      broker.activeLeaseCount,
      0,
      "a successful RUDP handshake does not grant provider authority",
    );
  } finally {
    unauthorizedConnection.close();
  }

  const providerSocket = createSocket("udp4");
  const rawSend = providerSocket.send.bind(providerSocket);
  let originalConnectWire: Buffer | undefined;
  providerSocket.send = ((message: Uint8Array, ...args: unknown[]) => {
    if (decodeRudpPacket(message).packetType === "connect" && !originalConnectWire) {
      originalConnectWire = Buffer.from(message);
    }
    return (rawSend as (...parameters: unknown[]) => boolean)(message, ...args);
  }) as typeof providerSocket.send;
  const transport = new CultMeshProviderRudpTransport({
    endpoint: `rudp://127.0.0.1:${server.bind.port}`,
    runtimeId: identity.serviceInstanceId,
    connectionId: 0x43554c54,
    sessionToken: "signed-provider-token",
    socketFactory: () => providerSocket,
  });
  const connection = await transport.connect(identity, new AbortController().signal);
  const secondIdentity: CultMeshProviderIdentity = {
    providerId: "aetheria",
    serviceInstanceId: "aetheria-daemon-2",
    endpointId: "aetheria-daemon-2.rudp",
    verseId: "aetheria.local",
  };
  const secondConnection = await new CultMeshProviderRudpTransport({
    endpoint: `rudp://127.0.0.1:${server.bind.port}`,
    runtimeId: secondIdentity.serviceInstanceId,
    connectionId: 0x43554c54,
    sessionToken: "signed-provider-token",
  }).connect(secondIdentity, new AbortController().signal);
  try {
    broker.enqueueCommand({
      commandId: "refresh-1",
      commandKind: "voidbot.refresh",
      providerId: identity.providerId,
      serviceInstanceId: identity.serviceInstanceId,
      payload: { force: true },
    });
    const lease = await connection.register({ identity, requestedLeaseDurationMs: 10_000 }, new AbortController().signal);
    assert.equal(lease.leaseId, "lease-1");
    assert.ok(originalConnectWire);
    await new Promise<void>((resolve, reject) => {
      rawSend(originalConnectWire!, server.bind.port, "127.0.0.1", error => error ? reject(error) : resolve());
    });
    await new Promise(resolve => setTimeout(resolve, 25));
    assert.equal(broker.activeLeaseCount, 1, "a duplicate Connect cannot revoke the live provider lease");
    const secondLease = await secondConnection.register({
      identity: secondIdentity,
      requestedLeaseDurationMs: 10_000,
    }, new AbortController().signal);
    assert.equal(secondLease.leaseId, "lease-2");
    assert.equal(broker.activeLeaseCount, 2, "the broker demultiplexes simultaneous physical provider sessions");

    const publication: CultMeshProviderPublication = {
      publicationId: "voidbot.surface",
      documentType: "gamecult.eve.surface_state",
      schemaId: "gamecult.eve.surface_state.v1",
      recordKey: "voidbot.swarm",
      value: { generation: 3 },
    };
    await connection.publish(publication, lease);
    assert.deepEqual(accepted.get(publication.publicationId), publication.value);
    assert.deepEqual(acceptedProvenance.get(publication.publicationId), {
      runtime: identity.serviceInstanceId,
      agent: identity.providerId,
    }, "the broker derives provenance from the fenced identity");
    const secondPublication: CultMeshProviderPublication = {
      publicationId: "aetheria.surface",
      documentType: "gamecult.eve.surface_state",
      schemaId: "gamecult.eve.surface_state.v1",
      recordKey: "aetheria.pilot",
      value: { generation: 8 },
    };
    await secondConnection.publish(secondPublication, secondLease);
    await assert.rejects(secondConnection.publish({
      ...secondPublication,
      publicationId: "aetheria.stolen-tuple",
      recordKey: publication.recordKey,
    }, secondLease), /already owned/);
    await assert.rejects(
      secondConnection.publish({ ...secondPublication, value: { generation: 9 } }, lease),
      /belongs to another physical session/,
    );

    const commandArrived = deferred<CultMeshProviderCommand>();
    connection.watchCommands(command => commandArrived.resolve(command));
    const command = await commandArrived.promise;
    assert.equal(command.commandId, "refresh-1");
    await connection.publishReceipt({
      receiptId: "receipt-refresh-1",
      commandId: command.commandId,
      commandKind: command.commandKind,
      providerId: identity.providerId,
      serviceInstanceId: identity.serviceInstanceId,
      state: "applied",
      completedAt: new Date(),
      result: { refreshed: true },
    }, lease);
    assert.deepEqual(receipts, ["receipt-refresh-1"]);

    const renewed = await connection.renew(lease);
    assert.equal(renewed.leaseId, "lease-3");
    await assert.rejects(connection.withdrawPublication(publication.publicationId, lease), /expired|fenced/);
    await connection.withdraw({ identity, leaseId: renewed.leaseId, publicationIds: [publication.publicationId] });
    await secondConnection.withdraw({
      identity: secondIdentity,
      leaseId: secondLease.leaseId,
      publicationIds: [secondPublication.publicationId],
    });
    assert.deepEqual(deleted, [publication.publicationId, secondPublication.publicationId]);
    assert.equal(accepted.size, 0);
    assert.equal(broker.activeLeaseCount, 0);
  } finally {
    connection.close();
    secondConnection.close();
    server.close();
    broker.close();
  }
});

test("closed physical sessions cannot finish delayed registration", async () => {
  const authorization = deferred<boolean>();
  const broker = new CultMeshProviderSessionBroker({
    runtimeId: "odin-test",
    authorizeRegistration: () => authorization.promise,
    acceptPublication: () => undefined,
    deletePublications: () => undefined,
    acceptReceipt: () => undefined,
  });
  const session = {
    sessionId: "closed-generation",
    remote: { address: "127.0.0.1", family: "IPv4", port: 40000 },
    connectPayload: new Uint8Array(),
    send: () => undefined,
  };
  const request: CultNetOperationRequestMessage = {
    schemaVersion: "cultnet.operation_request.v0",
    messageId: "late-register",
    serviceId: CULTMESH_PROVIDER_SESSION_SERVICE_ID,
    operation: cultMeshProviderSessionOperations.register,
    payloadSchema: cultMeshProviderSessionSchemas.registration,
    payloadEncoding: "messagepack-base64",
    payload: encodeProviderSessionPayload({ ...identity, requestedLeaseDurationMs: 10_000 }),
  };
  try {
    const pending = broker.handle(request, session);
    await new Promise(resolve => setTimeout(resolve, 0));
    broker.sessionClosed(session);
    authorization.resolve(true);
    const response = await pending;
    assert.equal(response.status, "denied");
    assert.equal(broker.activeLeaseCount, 0);
  } finally {
    broker.close();
  }
});

test("a replaced RUDP generation drops operations queued behind an active handler", async () => {
  const connectionId = 0x43554c54;
  const handlerGate = deferred<void>();
  let handlerCalls = 0;
  let closedSessions = 0;
  const server = CultMesh.createRudpDocumentServer("odin-queue-test", connectionId, {
    writeAuthority: new CultMeshGrantAllWrites(),
    bindPort: 0,
    documents: new CultNetDocumentRegistry(),
    onOperationRequest: async request => {
      handlerCalls += 1;
      if (handlerCalls === 1) await handlerGate.promise;
      return {
        schemaVersion: "cultnet.operation_response.v0",
        messageId: request.messageId,
        serviceId: request.serviceId,
        operation: request.operation,
        status: "denied",
        payloadSchema: cultMeshProviderSessionSchemas.mutationAcceptance,
        payloadEncoding: "messagepack-base64",
        payload: encodeProviderSessionPayload({}),
      };
    },
    onSessionClosed: () => { closedSessions += 1; },
    onError: () => undefined,
  });
  await server.start();

  const socket = createSocket("udp4");
  const rawSend = socket.send.bind(socket);
  const connection = await new CultMeshProviderRudpTransport({
    endpoint: `rudp://127.0.0.1:${server.bind.port}`,
    runtimeId: identity.serviceInstanceId,
    connectionId,
    sessionToken: "signed-provider-token",
    operationTimeoutMs: 1, // expires long before the test ends: the settle-by-timeout path is always exercised
    socketFactory: () => socket,
  }).connect(identity, new AbortController().signal);
  try {
    // The handler is held open and the closed generation never answers, so these two settle only by the
    // client's operation timeout or by connection.close(). Observe them from the start: whichever fires
    // first is a legitimate end of the call, and this test asserts on server-side handler calls, not on it.
    const first = connection.register(
      { identity, requestedLeaseDurationMs: 10_000 },
      new AbortController().signal,
    ).then(() => undefined, () => undefined);
    const second = connection.register(
      { identity, requestedLeaseDurationMs: 10_000 },
      new AbortController().signal,
    ).then(() => undefined, () => undefined);
    await waitFor(() => handlerCalls === 1, "first queued provider operation");

    const replacement = new CultNetRudpSession({ connectionId });
    const replacementWire = encodeRudpPacket(replacement.createConnect(
      Date.now(),
      Buffer.from(encodeProviderConnectEvidence({
        clientSessionId: "replacement-generation",
        sessionToken: "signed-provider-token",
      })),
    ));
    await new Promise<void>((resolve, reject) => {
      rawSend(replacementWire, server.bind.port, "127.0.0.1", error => error ? reject(error) : resolve());
    });
    await waitFor(() => closedSessions === 1, "old RUDP generation closure");
    handlerGate.resolve();
    await new Promise(resolve => setTimeout(resolve, 20));
    assert.equal(handlerCalls, 1, "transport-queued work from the closed generation must be dropped");

    connection.close();
    await Promise.all([first, second]);
  } finally {
    connection.close();
    server.close();
  }
});

test("a client restarted on the same address with the same Connect payload replaces its RUDP session, and a retransmitted Connect does not", async () => {
  const connectionId = 0x43554c54;
  let closedSessions = 0;
  const server = CultMesh.createRudpDocumentServer("odin-restart-test", connectionId, {
    writeAuthority: new CultMeshGrantAllWrites(),
    bindPort: 0,
    documents: new CultNetDocumentRegistry(),
    onSessionClosed: () => { closedSessions += 1; },
    onError: () => undefined,
  });
  await server.start();
  const socket = createSocket("udp4");
  const received: CultNetRudpPacket[] = [];
  socket.on("message", wire => received.push(decodeRudpPacket(wire)));
  const toServer = (packet: CultNetRudpPacket) =>
    socket.send(encodeRudpPacket(packet), server.bind.port, "127.0.0.1");
  const evidence = Buffer.from("same connect payload");
  try {
    const first = new CultNetRudpSession({ connectionId, initialSequence: 50_000 });
    const connect = first.createConnect(Date.now(), evidence);
    toServer(connect);
    await waitFor(() => received.some(packet => packet.packetType === "accept"), "the first Accept");

    // A retransmitted Connect repeats: the session stays.
    toServer(connect);
    await new Promise(resolve => setTimeout(resolve, 100));
    assert.equal(closedSessions, 0, "a retransmitted Connect closed the session");

    // The same client restarted: another sequence, the same payload.
    received.length = 0;
    const second = new CultNetRudpSession({ connectionId, initialSequence: 7 });
    toServer(second.createConnect(Date.now(), evidence));
    await waitFor(() => closedSessions === 1, "the old RUDP session to close");
    await waitFor(() => received.some(packet => packet.packetType === "accept"), "the restarted client's Accept");
  } finally {
    socket.close();
    server.close();
  }
});

test("the RUDP document server does not acknowledge by name a reliable packet its session did not receive", async () => {
  const connectionId = 0x43554c55;
  const server = CultMesh.createRudpDocumentServer("odin-ack-test", connectionId, {
    writeAuthority: new CultMeshGrantAllWrites(),
    bindPort: 0,
    documents: new CultNetDocumentRegistry(),
    onError: () => undefined,
  });
  await server.start();
  const socket = createSocket("udp4");
  const received: CultNetRudpPacket[] = [];
  socket.on("message", wire => received.push(decodeRudpPacket(wire)));
  const toServer = (packet: CultNetRudpPacket) =>
    socket.send(encodeRudpPacket(packet), server.bind.port, "127.0.0.1");
  try {
    const client = new CultNetRudpSession({ connectionId, initialSequence: 50_000 });
    const connect = client.createConnect(Date.now());
    toServer(connect);
    await waitFor(() => received.some(packet => packet.packetType === "accept"), "the Accept");
    received.length = 0;

    // A reliable packet the session ignores (a client does not send an Accept).
    // The session never received it, so the Ack must not name it.
    const ignored: CultNetRudpPacket = { ...client.createAck(), packetType: "accept", reliable: true, sequence: connect.sequence + 5 };
    toServer(ignored);
    await waitFor(() => received.some(packet => packet.packetType === "ack"), "the acknowledgement");
    const ack = received.find(packet => packet.packetType === "ack")!;
    const names = ack.ack === ignored.sequence
      || Array.from({ length: 32 }, (_, bit) => bit).some(bit => (ack.ackMask & (1 << bit)) !== 0 && ack.ack - bit - 1 === ignored.sequence);
    assert.equal(names, false, "the server acknowledged by name a packet its session refused");
  } finally {
    socket.close();
    server.close();
  }
});

test("the RUDP document server enforces maxSessions and ignores stray connectionIds", async () => {
  const connectionId = 0x43554c56;
  const server = CultMesh.createRudpDocumentServer("odin-cap-test", connectionId, {
    writeAuthority: new CultMeshGrantAllWrites(),
    bindPort: 0,
    documents: new CultNetDocumentRegistry(),
    maxSessions: 1,
    onError: () => undefined,
  });
  await server.start();
  const sock1 = createSocket("udp4");
  const sock2 = createSocket("udp4");
  const recv1: CultNetRudpPacket[] = [];
  const recv2: CultNetRudpPacket[] = [];
  sock1.on("message", wire => recv1.push(decodeRudpPacket(wire)));
  sock2.on("message", wire => recv2.push(decodeRudpPacket(wire)));
  try {
    const c1 = new CultNetRudpSession({ connectionId, initialSequence: 100 });
    sock1.send(encodeRudpPacket(c1.createConnect(Date.now())), server.bind.port, "127.0.0.1");
    await waitFor(() => recv1.some(p => p.packetType === "accept"), "first peer Accept");

    // Stray connectionId on sock1 must be ignored without replacing c1's session.
    const stray = new CultNetRudpSession({ connectionId: connectionId + 1, initialSequence: 200 });
    sock1.send(encodeRudpPacket(stray.createConnect(Date.now())), server.bind.port, "127.0.0.1");

    // Second peer on sock2 must be dropped once maxSessions=1 is full.
    const c2 = new CultNetRudpSession({ connectionId, initialSequence: 300 });
    sock2.send(encodeRudpPacket(c2.createConnect(Date.now())), server.bind.port, "127.0.0.1");
    await new Promise(resolve => setTimeout(resolve, 60));
    assert.equal(recv2.length, 0, "second peer must not be accepted past maxSessions=1");
  } finally {
    sock1.close();
    sock2.close();
    server.close();
  }
});

test("createRudpPeer closes the socket and resend timer when handshake times out against an unreachable peer", async () => {
  const socket = createSocket("udp4");
  let closed = false;
  socket.on("close", () => {
    closed = true;
  });
  await new Promise<void>(resolve => socket.bind(0, "127.0.0.1", resolve));
  const deadPort = (socket.address() as { port: number }).port;
  // Use a separate closed port so ICMP/timeouts don't reuse our bound socket.
  const probe = createSocket("udp4");
  await new Promise<void>(resolve => probe.bind(0, "127.0.0.1", resolve));
  const unreachablePort = (probe.address() as { port: number }).port;
  probe.close();

  assert.notEqual(deadPort, unreachablePort);
  await assert.rejects(
    CultMesh.createRudpPeer("timeout-peer", 0x43554c57, `rudp://127.0.0.1:${unreachablePort}`, {
      socket,
      connectTimeoutMs: 40,
      resendDelayMs: 10,
      resendPollMs: 5,
    }),
    /Timed out|closed before handshake/i,
  );
  await waitFor(() => closed, "timed-out createRudpPeer socket close");
  assert.equal(closed, true, "timed-out createRudpPeer must close its UDP socket and timer");
});

test("publishRudpDocumentOnce handles post-handshake transport error events without ERR_UNHANDLED_ERROR", async () => {
  const connectionId = 0x43554c58;
  const note = defineDocumentType({
    type: "cultmesh.post_handshake_error_note",
    schemaId: "cultmesh.post_handshake_error_note.v0",
    schema: z.object({ noteId: z.string(), text: z.string() }),
    name: "noteId",
  });
  const binding = defineCultNetDocumentBinding({ definition: note });

  const serverSocket = createSocket("udp4");
  await new Promise<void>(resolve => serverSocket.bind(0, "127.0.0.1", resolve));
  const serverPort = (serverSocket.address() as { port: number }).port;
  const serverSession = new CultNetRudpSession({ connectionId, resendDelayMs: 50 });

  const clientSocket = createSocket("udp4");
  await new Promise<void>(resolve => clientSocket.bind(0, "127.0.0.1", resolve));

  let emittedPostHandshakeError = false;
  serverSocket.on("message", (wire, remote) => {
    const packet = decodeRudpPacket(wire);
    if (packet.packetType === "connect") {
      serverSocket.send(
        encodeRudpPacket(serverSession.acceptConnect(packet, Date.now())),
        remote.port,
        remote.address,
      );
      return;
    }
    serverSession.receive(packet, Date.now());
    if (packet.packetType === "data" && !emittedPostHandshakeError) {
      emittedPostHandshakeError = true;
      clientSocket.emit(
        "error",
        Object.assign(new Error("connect ECONNREFUSED 127.0.0.1"), { code: "ECONNREFUSED" }),
      );
    }
  });

  try {
    const startedAt = Date.now();
    await assert.rejects(
      CultMesh.publishRudpDocumentOnce(
        "post-handshake-error-client",
        connectionId,
        `rudp://127.0.0.1:${serverPort}`,
        binding,
        "tests:post-handshake-error:a",
        { noteId: "a", text: "boom" },
        {
          socket: clientSocket,
          resendDelayMs: 50,
          resendPollMs: 5,
          connectTimeoutMs: 1_000,
          resultWindowMs: 500,
        },
      ),
      error => error instanceof CultMeshRudpWriteUnconfirmedError && error.reason === "local_send_failed",
    );
    const elapsedMs = Date.now() - startedAt;
    assert.ok(elapsedMs < 500, `expected fast rejection on transport error, took ${elapsedMs}ms`);
    assert.equal(emittedPostHandshakeError, true, "expected post-handshake transport error to be emitted");
  } finally {
    serverSocket.close();
  }
});

test("publishRudpDocumentAndWaitForReceipt rejects cleanly on post-handshake transport error without unhandled rejection", async () => {
  const connectionId = 0x43554c59;
  const note = defineDocumentType({
    type: "cultmesh.post_handshake_receipt_error_note",
    schemaId: "cultmesh.post_handshake_receipt_error_note.v0",
    schema: z.object({ noteId: z.string(), text: z.string() }),
    name: "noteId",
  });
  const binding = defineCultNetDocumentBinding({ definition: note });

  const serverSocket = createSocket("udp4");
  await new Promise<void>(resolve => serverSocket.bind(0, "127.0.0.1", resolve));
  const serverPort = (serverSocket.address() as { port: number }).port;
  const serverSession = new CultNetRudpSession({ connectionId, resendDelayMs: 50 });

  const clientSocket = createSocket("udp4");
  await new Promise<void>(resolve => clientSocket.bind(0, "127.0.0.1", resolve));

  let emittedPostHandshakeError = false;
  serverSocket.on("message", (wire, remote) => {
    const packet = decodeRudpPacket(wire);
    if (packet.packetType === "connect") {
      serverSocket.send(
        encodeRudpPacket(serverSession.acceptConnect(packet, Date.now())),
        remote.port,
        remote.address,
      );
      return;
    }
    serverSession.receive(packet, Date.now());
    if (packet.packetType === "data" && !emittedPostHandshakeError) {
      emittedPostHandshakeError = true;
      clientSocket.emit(
        "error",
        Object.assign(new Error("connect ECONNREFUSED 127.0.0.1"), { code: "ECONNREFUSED" }),
      );
    }
  });

  try {
    const startedAt = Date.now();
    await assert.rejects(
      CultMesh.publishRudpDocumentAndWaitForReceipt(
        "post-handshake-receipt-error-client",
        connectionId,
        `rudp://127.0.0.1:${serverPort}`,
        binding,
        "tests:post-handshake-receipt-error:a",
        { noteId: "a", text: "boom" },
        binding,
        {
          socket: clientSocket,
          resendDelayMs: 50,
          resendPollMs: 5,
          connectTimeoutMs: 1_000,
          receiptTimeoutMs: 2_000,
        },
      ),
      /ECONNREFUSED/,
    );
    const elapsedMs = Date.now() - startedAt;
    assert.ok(elapsedMs < 1_000, `expected fast rejection on transport error, took ${elapsedMs}ms`);
    assert.equal(emittedPostHandshakeError, true, "expected post-handshake transport error to be emitted");
  } finally {
    serverSocket.close();
  }
});

test("CultMeshProviderRudpTransport strips IPv6 brackets from endpoint and uses udp6", async () => {
  const connectionId = 0x43554c5a;
  const serverSocket = createSocket("udp6");
  try {
    await new Promise<void>(resolve => serverSocket.bind(0, "::1", resolve));
  } catch {
    serverSocket.close();
    return;
  }
  const serverPort = (serverSocket.address() as { port: number }).port;
  const serverSession = new CultNetRudpSession({ connectionId, resendDelayMs: 50 });
  let connectReceivedFrom: { address: string; port: number } | undefined;
  serverSocket.on("message", (wire, remote) => {
    const packet = decodeRudpPacket(wire);
    if (packet.packetType === "connect") {
      connectReceivedFrom = { address: remote.address, port: remote.port };
      serverSocket.send(
        encodeRudpPacket(serverSession.acceptConnect(packet, Date.now())),
        remote.port,
        remote.address,
      );
    }
  });

  const transport = new CultMeshProviderRudpTransport({
    endpoint: `rudp://[::1]:${serverPort}`,
    runtimeId: identity.serviceInstanceId,
    connectionId,
    connectTimeoutMs: 1_000,
  });
  const connection = await transport.connect(identity, new AbortController().signal);
  try {
    assert.ok(connectReceivedFrom);
    assert.equal(connectReceivedFrom!.address, "::1");
  } finally {
    connection.close();
    serverSocket.close();
  }
});

function deferred<T>(): { promise: Promise<T>; resolve(value: T): void } {
  let resolve!: (value: T) => void;
  return { promise: new Promise<T>(done => resolve = done), resolve };
}

async function waitFor(predicate: () => boolean, description: string): Promise<void> {
  const startedAt = Date.now();
  while (!predicate()) {
    if (Date.now() - startedAt > 1_000) throw new Error(`Timed out waiting for ${description}.`);
    await new Promise(resolve => setTimeout(resolve, 5));
  }
}
