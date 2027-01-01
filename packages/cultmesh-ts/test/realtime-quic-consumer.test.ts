// The TypeScript QUIC realtime consumer, proven two ways: directly against a
// raw listener opened through the native runtime (no provider semantics yet,
// mirrors `CultMeshNativeQuicRealtimeTransportTests.cs`), and through
// `CultMeshQuicRealtimeSessionManager` with a static lookup source and routes
// signed with `node:crypto`, mirroring `CultMeshQuicRealtimeTransportTests.cs`
// and `CultMeshSessions.cs`'s realtime binding.
//
// Skips instead of failing when no native bridge is available; see
// `realtime-quic-native.test.ts` for why.

import assert from "node:assert/strict";
import { spawn } from "node:child_process";
import { generateKeyPairSync, sign as cryptoSign, type KeyObject } from "node:crypto";
import { lookup } from "node:dns/promises";
import { join } from "node:path";
import test from "node:test";

import { documentPayloadFromBytes } from "@gamecult/cultcache-ts";

import {
  canonicalRoute,
  type CultMeshAuthorityRouteView,
  type CultMeshAuthorityTrustPolicy,
  type CultMeshP256PublicKey,
} from "@gamecult/cultnet-ts";
import type { CultMeshAuthorityRouteMessage, CultMeshVerseDescriptorMessage } from "@gamecult/cultnet-ts/contracts";

import {
  CultMeshQuicNativeRuntime,
  CULTNET_QUIC_ENDPOINT_ENABLE_SERVER,
  CULTNET_QUIC_ERR_BACKPRESSURE,
  CULTNET_QUIC_EVENT_CONNECTION_ACCEPTED,
  CULTNET_QUIC_EVENT_CONNECTION_CONNECTED,
  CULTNET_QUIC_OK,
  CULTNET_QUIC_TRUST_ALLOW_ANY_RPK,
  generateQuicRpkIdentity,
  type CultMeshQuicNativeEvent,
  type CultMeshQuicRpkIdentity,
} from "../src/realtime-quic-native";
import {
  CultMeshQuicRealtimeConnector,
  CultMeshQuicRealtimeProvider,
  CultMeshQuicRealtimeSessionManager,
  CultMeshStaticRealtimeLookupSource,
  CULTMESH_REALTIME_STATE_PROTOCOL_ID,
  parseQuicRealtimeEndpoint,
  type CultMeshQuicRealtimeTransport,
  type CultMeshRealtimeCandidate,
  type CultMeshRealtimeTarget,
  type CultMeshRealtimeTransport,
  type CultMeshRealtimeTransportConnector,
} from "../src/realtime-quic";
import {
  CULTMESH_REALTIME_ALPN,
  CULTMESH_REALTIME_LATEST_ONLY_STREAM,
  CULTMESH_REALTIME_RELIABLE_STREAM,
  encodeRealtimeFrame,
  type CultMeshRealtimeFrame,
} from "../src/realtime-wire";
import { nativeBridgeAvailable } from "./support/native-bridge";

function packetizeFrame(kind: number, encoded: Uint8Array): Uint8Array {
  const packet = Buffer.allocUnsafe(5 + encoded.length);
  packet[0] = kind;
  packet.writeInt32LE(encoded.length, 1);
  Buffer.from(encoded.buffer, encoded.byteOffset, encoded.byteLength).copy(packet, 5);
  return packet;
}

/** A bare loopback listener over the raw native runtime, no provider semantics. */
class RawQuicListener {
  private constructor(
    private readonly runtime: CultMeshQuicNativeRuntime,
    private readonly endpointId: bigint,
    readonly boundPort: number,
    readonly identity: CultMeshQuicRpkIdentity,
  ) {}

  get peerIdHex(): string {
    return this.identity.peerIdHex;
  }

  endpoint(host = "127.0.0.1"): string {
    return `cultmesh-state+quic://${host}:${this.boundPort}?peer-id=${this.identity.peerIdHex}`;
  }

  static async open(applicationProtocol = CULTMESH_REALTIME_ALPN): Promise<RawQuicListener> {
    const runtime = await CultMeshQuicNativeRuntime.open();
    try {
      const identity = generateQuicRpkIdentity();
      const { endpointId, boundPort } = runtime.endpointOpen(
        "127.0.0.1:0",
        identity.seed,
        CULTNET_QUIC_ENDPOINT_ENABLE_SERVER,
        CULTNET_QUIC_TRUST_ALLOW_ANY_RPK,
        [],
        applicationProtocol,
      );
      return new RawQuicListener(runtime, endpointId, boundPort, identity);
    } catch (error) {
      await runtime.release();
      throw error;
    }
  }

  /** Waits for one inbound connection and returns its native connection id. */
  async acceptOnce(): Promise<bigint> {
    return await new Promise<bigint>((resolve) => {
      this.runtime.onEndpointEvent(this.endpointId, (event) => {
        if (event.type === CULTNET_QUIC_EVENT_CONNECTION_ACCEPTED) resolve(event.connectionId);
      });
    });
  }

  /** Sends one frame to an accepted connection on a fresh uni stream of `kind`. */
  sendFrame(connectionId: bigint, frame: CultMeshRealtimeFrame, kind: number): void {
    const streamId = this.runtime.streamOpen(connectionId, false);
    const packet = packetizeFrame(kind, encodeRealtimeFrame(frame));
    const status = this.runtime.streamSend(streamId, packet, true);
    assert.equal(status, CULTNET_QUIC_OK);
  }

  /** Sends arbitrary raw bytes on a fresh uni stream. */
  sendRaw(connectionId: bigint, bytes: Uint8Array, fin = true): bigint {
    const streamId = this.runtime.streamOpen(connectionId, false);
    const status = this.runtime.streamSend(streamId, bytes, fin);
    assert.equal(status, CULTNET_QUIC_OK);
    return streamId;
  }

  /** Aborts/closes an open stream with `code`. */
  closeStream(streamId: bigint, code = 0n): void {
    this.runtime.streamClose(streamId, code);
  }

  /** Sends an RFC 9221 datagram to an accepted connection. */
  sendDatagram(connectionId: bigint, bytes: Uint8Array): void {
    this.runtime.connectionSendDatagram(connectionId, bytes);
  }

  /** Shuts down one accepted connection from this side, as a peer disconnect. */
  shutdownConnection(connectionId: bigint, code = 0n): void {
    this.runtime.connectionClose(connectionId, code, "peer shutdown");
  }

  async close(): Promise<void> {
    this.runtime.endpointClose(this.endpointId);
    await this.runtime.release();
  }
}

/**
 * `assert.rejects`, but safe against a mutant or a real regression that
 * makes the promise resolve instead: a transport that unexpectedly connects
 * is disposed before the assertion fails, rather than left live with an open
 * native connection and an outstanding runtime reference. A bare
 * `assert.rejects(connector.connect(...))` hung the whole file exactly this
 * way under M1 (the certificate-accept mutation): three tests failed their
 * assertion correctly, but each left a connected, undisposed transport
 * behind, and Node's test runner refuses to exit while any promise or
 * native handle is still outstanding.
 */
async function assertRejectsAndDisposes(
  promise: Promise<{ dispose(): void }>,
  match?: RegExp,
): Promise<void> {
  let resolved: { dispose(): void } | undefined;
  try {
    resolved = await promise;
  } catch (error) {
    if (match) assert.match(error instanceof Error ? error.message : String(error), match);
    return;
  }
  resolved.dispose();
  assert.fail("expected the promise to reject, but it resolved (the resolved value has been disposed)");
}

/**
 * `transport.receiveFrame()`, bounded: a fault-path regression that leaves a
 * malformed frame undelivered-but-not-rejected would otherwise hang this
 * call (and, through a bare `assert.rejects`, the whole test file) forever,
 * rather than fail the one assertion it was supposed to fail.
 */
function receiveFrameOrTimeout(transport: { receiveFrame(signal?: AbortSignal): Promise<unknown> }, ms = 3_000): Promise<unknown> {
  const controller = new AbortController();
  const timer = setTimeout(() => controller.abort(), ms);
  return transport.receiveFrame(controller.signal).finally(() => clearTimeout(timer));
}

function testFrame(overrides: Partial<CultMeshRealtimeFrame> = {}): CultMeshRealtimeFrame {
  return {
    channelId: "aetheria.entities",
    schemaId: "eve.entity_soa.v1",
    bodyId: "body:aetheria:entities",
    producerEpoch: 7n,
    sequence: 1n,
    delivery: "latest-only",
    payload: documentPayloadFromBytes(new Uint8Array([3, 4, 5])),
    ...overrides,
  };
}

test("connect with the correct peer-id succeeds and receives a frame", async (t) => {
  if (!nativeBridgeAvailable()) return void t.skip("no native bridge available");
  const listener = await RawQuicListener.open();
  try {
    const target: CultMeshRealtimeTarget = { verseId: "aetheria", authorityRuntimeId: "service:aetheria.daemon" };
    const candidate: CultMeshRealtimeCandidate = {
      endpoint: listener.endpoint(),
      authorityRuntimeId: target.authorityRuntimeId,
      priority: 0,
      generation: "gen-1",
    };
    const connector = new CultMeshQuicRealtimeConnector();
    const accepted = listener.acceptOnce();
    const transport = await connector.connect(candidate, target);
    try {
      assert.equal(connector.connectorId, "quinn-quic-realtime");
      assert.equal(transport.transportId, "quinn-quic-realtime");
      const connectionId = await accepted;
      listener.sendFrame(connectionId, testFrame(), CULTMESH_REALTIME_LATEST_ONLY_STREAM);
      const received = await transport.receiveFrame();
      assert.equal(received.bodyId, "body:aetheria:entities");
      assert.equal(received.sequence, 1n);
    } finally {
      transport.dispose();
    }
  } finally {
    await listener.close();
  }
});

test("connect refuses a wrong advertised peer-id", async (t) => {
  if (!nativeBridgeAvailable()) return void t.skip("no native bridge available");
  const listener = await RawQuicListener.open();
  try {
    const target: CultMeshRealtimeTarget = { verseId: "aetheria", authorityRuntimeId: "service:aetheria.daemon" };
    const candidate: CultMeshRealtimeCandidate = {
      endpoint: `cultmesh-state+quic://127.0.0.1:${listener.boundPort}?peer-id=${"0".repeat(64)}`,
      authorityRuntimeId: target.authorityRuntimeId,
      priority: 0,
      generation: "gen-1",
    };
    const connector = new CultMeshQuicRealtimeConnector();
    await assertRejectsAndDisposes(connector.connect(candidate, target), /closed|timed out|peer|rejected/i);
  } finally {
    await listener.close();
  }
});

test("connect fails closed on legacy ?cert-sha256= and malformed ?peer-id=", async (t) => {
  if (!nativeBridgeAvailable()) return void t.skip("no native bridge available");
  const listener = await RawQuicListener.open();
  try {
    const target: CultMeshRealtimeTarget = { verseId: "aetheria", authorityRuntimeId: "service:aetheria.daemon" };
    const connector = new CultMeshQuicRealtimeConnector();
    const legacyCandidate: CultMeshRealtimeCandidate = {
      endpoint: `cultmesh-state+quic://127.0.0.1:${listener.boundPort}?cert-sha256=${"a".repeat(64)}`,
      authorityRuntimeId: target.authorityRuntimeId,
      priority: 0,
      generation: "gen-1",
    };
    assert.equal(connector.canConnect(legacyCandidate), false);
    await assertRejectsAndDisposes(connector.connect(legacyCandidate, target), /cert-sha256/i);

    const malformedCandidate: CultMeshRealtimeCandidate = {
      endpoint: `cultmesh-state+quic://127.0.0.1:${listener.boundPort}?peer-id=not-hex`,
      authorityRuntimeId: target.authorityRuntimeId,
      priority: 0,
      generation: "gen-1",
    };
    assert.equal(connector.canConnect(malformedCandidate), false);
    await assertRejectsAndDisposes(connector.connect(malformedCandidate, target), /Invalid '\?peer-id='/i);
  } finally {
    await listener.close();
  }
});

test("connect refuses a missing peer-id when trustPolicy defaults to require-peer-id", async (t) => {
  if (!nativeBridgeAvailable()) return void t.skip("no native bridge available");
  const listener = await RawQuicListener.open();
  try {
    const target: CultMeshRealtimeTarget = { verseId: "aetheria", authorityRuntimeId: "service:aetheria.daemon" };
    const candidate: CultMeshRealtimeCandidate = {
      endpoint: `cultmesh-state+quic://127.0.0.1:${listener.boundPort}`,
      authorityRuntimeId: target.authorityRuntimeId,
      priority: 0,
      generation: "gen-1",
    };
    const connector = new CultMeshQuicRealtimeConnector();
    await assertRejectsAndDisposes(connector.connect(candidate, target), /peer-id|require-peer-id/i);
  } finally {
    await listener.close();
  }
});

test("ALPN mismatch (cultnet-quic-v1 vs cultmesh-state-v1) fails closed", async (t) => {
  if (!nativeBridgeAvailable()) return void t.skip("no native bridge available");
  const listener = await RawQuicListener.open("cultnet-quic-v1");
  try {
    const target: CultMeshRealtimeTarget = { verseId: "aetheria", authorityRuntimeId: "service:aetheria.daemon" };
    const candidate: CultMeshRealtimeCandidate = {
      endpoint: listener.endpoint(),
      authorityRuntimeId: target.authorityRuntimeId,
      priority: 0,
      generation: "gen-1",
    };
    const connector = new CultMeshQuicRealtimeConnector();
    await assertRejectsAndDisposes(connector.connect(candidate, target), /closed|alpn|handshake/i);
  } finally {
    await listener.close();
  }
});

test("validateRemotePeer and allow-list trustPolicy enforce RPK peer identity", async (t) => {
  if (!nativeBridgeAvailable()) return void t.skip("no native bridge available");
  const listener = await RawQuicListener.open();
  try {
    const target: CultMeshRealtimeTarget = { verseId: "aetheria", authorityRuntimeId: "service:aetheria.daemon" };
    const unpinnedCandidate: CultMeshRealtimeCandidate = {
      endpoint: `cultmesh-state+quic://127.0.0.1:${listener.boundPort}`,
      authorityRuntimeId: target.authorityRuntimeId,
      priority: 0,
      generation: "gen-1",
    };
    let observedTarget: CultMeshRealtimeTarget | undefined;
    let observedPeerId = "";
    const validatorConnector = new CultMeshQuicRealtimeConnector({
      validateRemotePeer: (validatorTarget, peerIdHex) => {
        observedTarget = validatorTarget;
        observedPeerId = peerIdHex;
        return true;
      },
    });
    const transport = await validatorConnector.connect(unpinnedCandidate, target);
    transport.dispose();
    assert.deepEqual(observedTarget, target);
    assert.equal(observedPeerId, listener.peerIdHex);

    const allowListConnector = new CultMeshQuicRealtimeConnector({
      trustPolicy: "allow-list",
      allowedPeerIds: [listener.peerIdHex],
    });
    const listedTransport = await allowListConnector.connect(unpinnedCandidate, target);
    listedTransport.dispose();

    const deniedAllowListConnector = new CultMeshQuicRealtimeConnector({
      trustPolicy: "allow-list",
      allowedPeerIds: ["f".repeat(64)],
    });
    await assertRejectsAndDisposes(
      deniedAllowListConnector.connect(
        { ...unpinnedCandidate, endpoint: listener.endpoint() },
        target,
      ),
      /not permitted|trustPolicy/i,
    );
  } finally {
    await listener.close();
  }
});

test("RFC 9221 unreliable datagram delivery and DNS localhost connect work end to end", async (t) => {
  if (!nativeBridgeAvailable()) return void t.skip("no native bridge available");
  const listener = await RawQuicListener.open();
  try {
    const target: CultMeshRealtimeTarget = { verseId: "aetheria", authorityRuntimeId: "service:aetheria.daemon" };
    const candidate: CultMeshRealtimeCandidate = {
      endpoint: listener.endpoint("localhost"),
      authorityRuntimeId: target.authorityRuntimeId,
      priority: 0,
      generation: "gen-1",
    };
    const connector = new CultMeshQuicRealtimeConnector();
    const accepted = listener.acceptOnce();
    const transport = await connector.connect(candidate, target);
    try {
      const connectionId = await accepted;
      listener.sendDatagram(connectionId, encodeRealtimeFrame(testFrame({ delivery: "unreliable", sequence: 42n })));
      const received = await transport.receiveFrame();
      assert.equal(received.delivery, "unreliable");
      assert.equal(received.sequence, 42n);
    } finally {
      transport.dispose();
    }
  } finally {
    await listener.close();
  }
});

test("a late older generation is dropped by the receive-side filter", async (t) => {
  if (!nativeBridgeAvailable()) return void t.skip("no native bridge available");
  const listener = await RawQuicListener.open();
  try {
    const target: CultMeshRealtimeTarget = { verseId: "aetheria", authorityRuntimeId: "service:aetheria.daemon" };
    const candidate: CultMeshRealtimeCandidate = {
      endpoint: listener.endpoint(),
      authorityRuntimeId: target.authorityRuntimeId,
      priority: 0,
      generation: "gen-1",
    };
    const connector = new CultMeshQuicRealtimeConnector();
    const accepted = listener.acceptOnce();
    const transport = await connector.connect(candidate, target);
    try {
      const connectionId = await accepted;
      listener.sendFrame(connectionId, testFrame({ producerEpoch: 8n, sequence: 0n }), CULTMESH_REALTIME_LATEST_ONLY_STREAM);
      const latest = await transport.receiveFrame();
      assert.equal(latest.producerEpoch, 8n);
      assert.equal(latest.sequence, 0n);

      listener.sendFrame(connectionId, testFrame({ producerEpoch: 7n, sequence: 999n }), CULTMESH_REALTIME_LATEST_ONLY_STREAM);
      const staleTimeout = new AbortController();
      const timer = setTimeout(() => staleTimeout.abort(), 300);
      await assert.rejects(transport.receiveFrame(staleTimeout.signal));
      clearTimeout(timer);
    } finally {
      transport.dispose();
    }
  } finally {
    await listener.close();
  }
});

// ---------------------------------------------------------------------------
// Trust negatives, through the session manager with a static lookup source.
// ---------------------------------------------------------------------------

function base64UrlToBase64(value: string): string {
  let base64 = value.replace(/-/g, "+").replace(/_/g, "/");
  while (base64.length % 4 !== 0) base64 += "=";
  return base64;
}

let odinRootSequence = 0;

function generateOdinRoot(): { privateKey: KeyObject; publicKey: CultMeshP256PublicKey } {
  const { publicKey, privateKey } = generateKeyPairSync("ec", { namedCurve: "prime256v1" });
  const jwk = publicKey.export({ format: "jwk" }) as { x: string; y: string };
  odinRootSequence += 1;
  return {
    privateKey,
    publicKey: {
      keyId: `odin-root-${odinRootSequence}`,
      x: base64UrlToBase64(jwk.x),
      y: base64UrlToBase64(jwk.y),
    },
  };
}

interface SignedRouteOptions {
  readonly verseId: string;
  readonly authorityRuntimeId: string;
  readonly endpoint: string;
  readonly protocolIds: readonly string[];
  readonly privateKey: KeyObject;
  readonly odinKeyId: string;
  readonly priority?: number;
  readonly generation?: string;
  readonly issuedAtUnixMilliseconds?: number;
  readonly expiresAtUnixMilliseconds?: number;
  readonly providerKey?: CultMeshP256PublicKey;
  readonly corruptSignature?: boolean;
}

function signRoute(options: SignedRouteOptions): CultMeshAuthorityRouteMessage {
  const priority = options.priority ?? 0;
  const generation = options.generation ?? "";
  const issuedAt = options.issuedAtUnixMilliseconds ?? Date.now() - 60_000;
  const expiresAt = options.expiresAtUnixMilliseconds ?? Date.now() + 3_600_000;
  const providerKey = options.providerKey ?? { keyId: "provider-1", x: "unused", y: "unused" };
  const view: CultMeshAuthorityRouteView = {
    verseId: options.verseId,
    authorityRuntimeId: options.authorityRuntimeId,
    endpoint: options.endpoint,
    protocolIds: options.protocolIds,
    priority,
    generation,
    certificate: {
      providerKey,
      odinKeyId: options.odinKeyId,
      issuedAtUnixMilliseconds: issuedAt,
      expiresAtUnixMilliseconds: expiresAt,
      signature: "",
    },
  };
  const payload = canonicalRoute(view);
  const signatureBytes = options.corruptSignature
    ? Buffer.alloc(64, 0x41)
    : (cryptoSign("sha256", Buffer.from(payload), { key: options.privateKey, dsaEncoding: "ieee-p1363" }) as Buffer);
  return {
    authorityRuntimeId: options.authorityRuntimeId,
    endpoint: options.endpoint,
    protocolIds: [...options.protocolIds],
    priority,
    generation,
    certificate: {
      providerKeyId: providerKey.keyId,
      providerPublicKeyX: providerKey.x,
      providerPublicKeyY: providerKey.y,
      odinKeyId: options.odinKeyId,
      issuedAtUnixMilliseconds: issuedAt,
      expiresAtUnixMilliseconds: expiresAt,
      signature: signatureBytes.toString("base64"),
    },
  };
}

function verseWithRoute(verseId: string, route: CultMeshAuthorityRouteMessage): CultMeshVerseDescriptorMessage {
  return {
    verseId,
    displayName: verseId,
    authorityModel: "operator-cluster",
    compatibility: { transportVersion: "cultmesh.v1", rulesHash: "test", compatibleVerseIds: [], requiredPluginIds: [], optionalPluginIds: [] },
    discoveryEndpoints: [route.endpoint],
    authorityRuntimeIds: [route.authorityRuntimeId],
    authorityRoutes: [route],
  };
}

const unreachableConnector: CultMeshRealtimeTransportConnector = {
  connectorId: "unreachable",
  priority: 0,
  canConnect: () => true,
  connect: async () => {
    throw new Error("a trust-refused route must never reach a connector");
  },
};

test("trust negative (a): an expired certificate is refused", async () => {
  const target: CultMeshRealtimeTarget = { verseId: "aetheria", authorityRuntimeId: "service:aetheria.daemon" };
  const root = generateOdinRoot();
  const route = signRoute({
    verseId: target.verseId,
    authorityRuntimeId: target.authorityRuntimeId,
    endpoint: "cultmesh-state+quic://127.0.0.1:9443",
    protocolIds: [CULTMESH_REALTIME_STATE_PROTOCOL_ID],
    privateKey: root.privateKey,
    odinKeyId: root.publicKey.keyId,
    issuedAtUnixMilliseconds: Date.now() - 120_000,
    expiresAtUnixMilliseconds: Date.now() - 60_000,
  });
  const trust: CultMeshAuthorityTrustPolicy = { mode: "authenticated-remote", odinRoots: [root.publicKey] };
  const manager = new CultMeshQuicRealtimeSessionManager({
    lookupSource: new CultMeshStaticRealtimeLookupSource([verseWithRoute(target.verseId, route)]),
    trust,
    connectors: [unreachableConnector],
  });
  await assertRejectsAndDisposes(manager.connect(target), /valid|expired/i);
});

test("trust negative (b): an unsigned remote route is refused", async () => {
  const target: CultMeshRealtimeTarget = { verseId: "aetheria", authorityRuntimeId: "service:aetheria.daemon" };
  const route: CultMeshAuthorityRouteMessage = {
    authorityRuntimeId: target.authorityRuntimeId,
    endpoint: "cultmesh-state+quic://198.51.100.7:9443",
    protocolIds: [CULTMESH_REALTIME_STATE_PROTOCOL_ID],
    priority: 0,
    generation: "gen-1",
  };
  const trust: CultMeshAuthorityTrustPolicy = { mode: "authenticated-remote", odinRoots: [] };
  const manager = new CultMeshQuicRealtimeSessionManager({
    lookupSource: new CultMeshStaticRealtimeLookupSource([verseWithRoute(target.verseId, route)]),
    trust,
    connectors: [unreachableConnector],
  });
  await assertRejectsAndDisposes(manager.connect(target), /Odin-signed/i);
});

test("trust negative (c): a route signed by an untrusted Odin root is refused", async () => {
  const target: CultMeshRealtimeTarget = { verseId: "aetheria", authorityRuntimeId: "service:aetheria.daemon" };
  const signer = generateOdinRoot();
  const trustedRoot = generateOdinRoot();
  const route = signRoute({
    verseId: target.verseId,
    authorityRuntimeId: target.authorityRuntimeId,
    endpoint: "cultmesh-state+quic://127.0.0.1:9443",
    protocolIds: [CULTMESH_REALTIME_STATE_PROTOCOL_ID],
    privateKey: signer.privateKey,
    odinKeyId: signer.publicKey.keyId,
  });
  const trust: CultMeshAuthorityTrustPolicy = { mode: "authenticated-remote", odinRoots: [trustedRoot.publicKey] };
  const manager = new CultMeshQuicRealtimeSessionManager({
    lookupSource: new CultMeshStaticRealtimeLookupSource([verseWithRoute(target.verseId, route)]),
    trust,
    connectors: [unreachableConnector],
  });
  await assertRejectsAndDisposes(manager.connect(target), /not trusted/i);
});

test("trust negative (d): a route that verifies but pins the wrong peer-id is refused at the transport", async (t) => {
  if (!nativeBridgeAvailable()) return void t.skip("no native bridge available");
  const listener = await RawQuicListener.open();
  try {
    const target: CultMeshRealtimeTarget = { verseId: "aetheria", authorityRuntimeId: "service:aetheria.daemon" };
    const root = generateOdinRoot();
    const route = signRoute({
      verseId: target.verseId,
      authorityRuntimeId: target.authorityRuntimeId,
      endpoint: `cultmesh-state+quic://127.0.0.1:${listener.boundPort}?peer-id=${"0".repeat(64)}`,
      protocolIds: [CULTMESH_REALTIME_STATE_PROTOCOL_ID],
      privateKey: root.privateKey,
      odinKeyId: root.publicKey.keyId,
    });
    const trust: CultMeshAuthorityTrustPolicy = { mode: "authenticated-remote", odinRoots: [root.publicKey] };
    const manager = new CultMeshQuicRealtimeSessionManager({
      lookupSource: new CultMeshStaticRealtimeLookupSource([verseWithRoute(target.verseId, route)]),
      trust,
      connectors: [new CultMeshQuicRealtimeConnector()],
    });
    await assertRejectsAndDisposes(manager.connect(target), /closed|timed out|peer|rejected/i);
  } finally {
    await listener.close();
  }
});

test("trust negative (e): a transport that fails isVerifiedFor is disposed and rejected", async () => {
  const target: CultMeshRealtimeTarget = { verseId: "aetheria", authorityRuntimeId: "service:aetheria.daemon" };
  const root = generateOdinRoot();
  const route = signRoute({
    verseId: target.verseId,
    authorityRuntimeId: target.authorityRuntimeId,
    endpoint: "cultmesh-state+quic://127.0.0.1:9443",
    protocolIds: [CULTMESH_REALTIME_STATE_PROTOCOL_ID],
    privateKey: root.privateKey,
    odinKeyId: root.publicKey.keyId,
    generation: "route-generation-1",
  });
  const trust: CultMeshAuthorityTrustPolicy = { mode: "authenticated-remote", odinRoots: [root.publicKey] };

  let disposed = false;
  const staleTransport: CultMeshRealtimeTransport = {
    transportId: "quinn-quic-realtime",
    endpoint: route.endpoint,
    async sendFrame() {},
    async receiveFrame() {
      return testFrame();
    },
    dispose() {
      disposed = true;
    },
    // A replayed/stale generation: the transport proves a different route
    // generation than the one the session manager just verified.
    isVerifiedFor: () => false,
  };
  const staleConnector: CultMeshRealtimeTransportConnector = {
    connectorId: "stale",
    priority: 0,
    canConnect: () => true,
    connect: async () => staleTransport,
  };
  const manager = new CultMeshQuicRealtimeSessionManager({
    lookupSource: new CultMeshStaticRealtimeLookupSource([verseWithRoute(target.verseId, route)]),
    trust,
    connectors: [staleConnector],
  });

  await assertRejectsAndDisposes(manager.connect(target), /did not prove|No realtime state path/i);
  assert.equal(disposed, true, "the session manager must dispose a transport that fails isVerifiedFor");
});

test("M3: a real connected transport's isVerifiedFor rejects a generation other than the one it connected with", async (t) => {
  if (!nativeBridgeAvailable()) return void t.skip("no native bridge available");
  const listener = await RawQuicListener.open();
  try {
    const target: CultMeshRealtimeTarget = { verseId: "aetheria", authorityRuntimeId: "service:aetheria.daemon" };
    const candidate: CultMeshRealtimeCandidate = {
      endpoint: listener.endpoint(),
      authorityRuntimeId: target.authorityRuntimeId,
      priority: 0,
      generation: "route-generation-1",
    };
    const connector = new CultMeshQuicRealtimeConnector();
    const transport = await connector.connect(candidate, target);
    try {
      assert.equal(
        transport.isVerifiedFor(target.verseId, target.authorityRuntimeId, CULTMESH_REALTIME_STATE_PROTOCOL_ID, "route-generation-1"),
        true,
        "the generation it actually connected with must verify",
      );
      assert.equal(
        transport.isVerifiedFor(target.verseId, target.authorityRuntimeId, CULTMESH_REALTIME_STATE_PROTOCOL_ID, "route-generation-2"),
        false,
        "a mutated/replayed generation must not verify against a real transport",
      );
    } finally {
      transport.dispose();
    }
  } finally {
    await listener.close();
  }
});

test("trust negative (e2): a real transport whose generation no longer matches the freshly verified route is disposed", async (t) => {
  if (!nativeBridgeAvailable()) return void t.skip("no native bridge available");
  const listener = await RawQuicListener.open();
  try {
    const target: CultMeshRealtimeTarget = { verseId: "aetheria", authorityRuntimeId: "service:aetheria.daemon" };
    const root = generateOdinRoot();
    const signedRoute = signRoute({
      verseId: target.verseId,
      authorityRuntimeId: target.authorityRuntimeId,
      endpoint: listener.endpoint(),
      protocolIds: [CULTMESH_REALTIME_STATE_PROTOCOL_ID],
      privateKey: root.privateKey,
      odinKeyId: root.publicKey.keyId,
      generation: "route-generation-1",
    });
    const trust: CultMeshAuthorityTrustPolicy = { mode: "authenticated-remote", odinRoots: [root.publicKey] };
    const realConnector = new CultMeshQuicRealtimeConnector();
    let connectedTransport: CultMeshRealtimeTransport | undefined;
    // A real transport, connected for real against the raw listener, but
    // stamped with a generation different from the one the session manager
    // just verified — the way a stale cached transport would look after its
    // route rotated underneath it.
    const replayConnector: CultMeshRealtimeTransportConnector = {
      connectorId: "replay",
      priority: 0,
      canConnect: (c) => realConnector.canConnect(c),
      connect: async (c, t, signal) => {
        const accepted = listener.acceptOnce();
        const transport = await realConnector.connect({ ...c, generation: "route-generation-1-stale" }, t, signal);
        await accepted;
        connectedTransport = transport;
        return transport;
      },
    };
    const manager = new CultMeshQuicRealtimeSessionManager({
      lookupSource: new CultMeshStaticRealtimeLookupSource([verseWithRoute(target.verseId, signedRoute)]),
      trust,
      connectors: [replayConnector],
    });

    await assertRejectsAndDisposes(manager.connect(target), /did not prove|No realtime state path/i);
    assert.ok(connectedTransport, "a real transport must have connected");
    // Real cleanup ran: receiveFrame on the disposed transport rejects.
    await assert.rejects(connectedTransport!.receiveFrame(), /disposed/i);
  } finally {
    await listener.close();
  }
});

test("the advertised peer-id is matched case-insensitively (M2)", async (t) => {
  if (!nativeBridgeAvailable()) return void t.skip("no native bridge available");
  const listener = await RawQuicListener.open();
  try {
    const target: CultMeshRealtimeTarget = { verseId: "aetheria", authorityRuntimeId: "service:aetheria.daemon" };
    const candidate: CultMeshRealtimeCandidate = {
      endpoint: listener.endpoint().replace(listener.peerIdHex, listener.peerIdHex.toUpperCase()),
      authorityRuntimeId: target.authorityRuntimeId,
      priority: 0,
      generation: "gen-1",
    };
    const connector = new CultMeshQuicRealtimeConnector();
    const transport = await connector.connect(candidate, target);
    transport.dispose();
  } finally {
    await listener.close();
  }
});

// ---------------------------------------------------------------------------
// Fix batch: pump/dispatch isolation (1), peer-shutdown cleanup (3), the
// bounded receive backlog and stream-kind pruning (6).
// ---------------------------------------------------------------------------

test("fix 1 / M4: a stream-kind/delivery mismatch faults only that connection; the pump keeps running", async (t) => {
  if (!nativeBridgeAvailable()) return void t.skip("no native bridge available");
  const listener = await RawQuicListener.open();
  try {
    const target: CultMeshRealtimeTarget = { verseId: "aetheria", authorityRuntimeId: "service:aetheria.daemon" };
    const endpoint = (): string => listener.endpoint();

    const connectorA = new CultMeshQuicRealtimeConnector();
    const acceptedA = listener.acceptOnce();
    const transportA = await connectorA.connect(
      { endpoint: endpoint(), authorityRuntimeId: target.authorityRuntimeId, priority: 0, generation: "gen-1" },
      target,
    );
    try {
      const connectionIdA = await acceptedA;
      listener.sendFrame(connectionIdA, testFrame({ delivery: "latest-only" }), CULTMESH_REALTIME_RELIABLE_STREAM);
      await assert.rejects(receiveFrameOrTimeout(transportA), /incompatible delivery semantics/i);
      await assert.rejects(receiveFrameOrTimeout(transportA), /incompatible delivery semantics/i);
    } finally {
      transportA.dispose();
    }

    const connectorB = new CultMeshQuicRealtimeConnector();
    const acceptedB = listener.acceptOnce();
    const transportB = await connectorB.connect(
      { endpoint: endpoint(), authorityRuntimeId: target.authorityRuntimeId, priority: 0, generation: "gen-1" },
      target,
    );
    try {
      const connectionIdB = await acceptedB;
      listener.sendFrame(connectionIdB, testFrame(), CULTMESH_REALTIME_LATEST_ONLY_STREAM);
      const received = await transportB.receiveFrame();
      assert.equal(received.bodyId, "body:aetheria:entities");
    } finally {
      transportB.dispose();
    }
  } finally {
    await listener.close();
  }
});

test("M4b: a latest-only stream carrying a reliable-ordered frame faults only that connection", async (t) => {
  if (!nativeBridgeAvailable()) return void t.skip("no native bridge available");
  const listener = await RawQuicListener.open();
  try {
    const target: CultMeshRealtimeTarget = { verseId: "aetheria", authorityRuntimeId: "service:aetheria.daemon" };
    const endpoint = (): string => listener.endpoint();

    const connectorA = new CultMeshQuicRealtimeConnector();
    const acceptedA = listener.acceptOnce();
    const transportA = await connectorA.connect(
      { endpoint: endpoint(), authorityRuntimeId: target.authorityRuntimeId, priority: 0, generation: "gen-1" },
      target,
    );
    try {
      const connectionIdA = await acceptedA;
      listener.sendFrame(connectionIdA, testFrame({ delivery: "reliable-ordered" }), CULTMESH_REALTIME_LATEST_ONLY_STREAM);
      await assert.rejects(receiveFrameOrTimeout(transportA), /incompatible delivery semantics/i);
    } finally {
      transportA.dispose();
    }

    const connectorB = new CultMeshQuicRealtimeConnector();
    const acceptedB = listener.acceptOnce();
    const transportB = await connectorB.connect(
      { endpoint: endpoint(), authorityRuntimeId: target.authorityRuntimeId, priority: 0, generation: "gen-1" },
      target,
    );
    try {
      const connectionIdB = await acceptedB;
      listener.sendFrame(connectionIdB, testFrame(), CULTMESH_REALTIME_LATEST_ONLY_STREAM);
      const received = await transportB.receiveFrame();
      assert.equal(received.bodyId, "body:aetheria:entities");
    } finally {
      transportB.dispose();
    }
  } finally {
    await listener.close();
  }
});

test("fix 1: a throwing onDisposed handler cannot crash the pump when a malformed frame faults a connection", async (t) => {
  if (!nativeBridgeAvailable()) return void t.skip("no native bridge available");
  const listener = await RawQuicListener.open();
  try {
    const target: CultMeshRealtimeTarget = { verseId: "aetheria", authorityRuntimeId: "service:aetheria.daemon" };
    const endpoint = (): string => listener.endpoint();

    const connectorA = new CultMeshQuicRealtimeConnector();
    const acceptedA = listener.acceptOnce();
    const transportA = await connectorA.connect(
      { endpoint: endpoint(), authorityRuntimeId: target.authorityRuntimeId, priority: 0, generation: "gen-1" },
      target,
    );
    let secondHandlerRan = false;
    transportA.onDisposed?.(() => {
      throw new Error("first onDisposed handler throws on purpose");
    });
    transportA.onDisposed?.(() => {
      secondHandlerRan = true;
    });

    try {
      const connectionIdA = await acceptedA;
      listener.sendRaw(connectionIdA, new Uint8Array([9, 9, 9, 9, 9, 9, 9, 9]), true);
      await assert.rejects(receiveFrameOrTimeout(transportA));
      assert.equal(secondHandlerRan, true, "a throwing handler must not stop the next onDisposed handler from running");
    } finally {
      transportA.dispose();
    }

    const connectorB = new CultMeshQuicRealtimeConnector();
    const acceptedB = listener.acceptOnce();
    const transportB = await connectorB.connect(
      { endpoint: endpoint(), authorityRuntimeId: target.authorityRuntimeId, priority: 0, generation: "gen-1" },
      target,
    );
    try {
      const connectionIdB = await acceptedB;
      listener.sendFrame(connectionIdB, testFrame(), CULTMESH_REALTIME_LATEST_ONLY_STREAM);
      const received = await transportB.receiveFrame();
      assert.equal(received.bodyId, "body:aetheria:entities");
    } finally {
      transportB.dispose();
    }
  } finally {
    await listener.close();
  }
});

test("EOF truncation and non-zero STREAM_CLOSED fault only the offending connection", async (t) => {
  if (!nativeBridgeAvailable()) return void t.skip("no native bridge available");
  const listener = await RawQuicListener.open();
  try {
    const target: CultMeshRealtimeTarget = { verseId: "aetheria", authorityRuntimeId: "service:aetheria.daemon" };
    const connector = new CultMeshQuicRealtimeConnector();

    const acceptedTruncated = listener.acceptOnce();
    const transportTruncated = await connector.connect(
      { endpoint: listener.endpoint(), authorityRuntimeId: target.authorityRuntimeId, priority: 0, generation: "gen-1" },
      target,
    );
    try {
      const connTruncated = await acceptedTruncated;
      listener.sendRaw(connTruncated, new Uint8Array([CULTMESH_REALTIME_LATEST_ONLY_STREAM, 12, 0, 0, 0, 1, 2]), true);
      await assert.rejects(receiveFrameOrTimeout(transportTruncated), /ended before its frame was complete/i);
    } finally {
      transportTruncated.dispose();
    }

    const acceptedReset = listener.acceptOnce();
    const transportReset = await connector.connect(
      { endpoint: listener.endpoint(), authorityRuntimeId: target.authorityRuntimeId, priority: 0, generation: "gen-1" },
      target,
    );
    try {
      const connReset = await acceptedReset;
      const streamId = listener.sendRaw(connReset, new Uint8Array([CULTMESH_REALTIME_RELIABLE_STREAM]), false);
      const tracked = transportReset as CultMeshQuicRealtimeTransport;
      const openDeadline = Date.now() + 2_000;
      while (tracked.trackedStreamCount === 0 && Date.now() < openDeadline) {
        await new Promise((resolve) => setTimeout(resolve, 10));
      }
      assert.equal(tracked.trackedStreamCount, 1, "expected stream to be tracked before sending reset");
      listener.closeStream(streamId, 42n);
      await assert.rejects(receiveFrameOrTimeout(transportReset), /error code 42/i);
    } finally {
      transportReset.dispose();
    }
  } finally {
    await listener.close();
  }
});

test("fix 1: a throwing onDisposed handler on a peer shutdown still releases the runtime and runs every handler", async (t) => {
  if (!nativeBridgeAvailable()) return void t.skip("no native bridge available");
  const listener = await RawQuicListener.open();
  try {
    const target: CultMeshRealtimeTarget = { verseId: "aetheria", authorityRuntimeId: "service:aetheria.daemon" };
    const candidate: CultMeshRealtimeCandidate = {
      endpoint: listener.endpoint(),
      authorityRuntimeId: target.authorityRuntimeId,
      priority: 0,
      generation: "gen-1",
    };
    const connector = new CultMeshQuicRealtimeConnector();
    const accepted = listener.acceptOnce();
    const transport = await connector.connect(candidate, target);
    try {
      const connectionId = await accepted;

      let secondHandlerRan = false;
      transport.onDisposed?.(() => {
        throw new Error("first onDisposed handler throws on purpose");
      });
      transport.onDisposed?.(() => {
        secondHandlerRan = true;
      });

      const before = CultMeshQuicNativeRuntime.refCount;
      listener.shutdownConnection(connectionId);
      // Wait for cleanup() to run (driven by the pump's CONNECTION_SHUTDOWN
      // dispatch), rather than asserting immediately. Bounded: if the
      // shutdown-cleanup path regresses (F3) and never rejects, this would
      // otherwise hang instead of failing the assertion below it.
      await assert.rejects(receiveFrameOrTimeout(transport));
      assert.equal(
        CultMeshQuicNativeRuntime.refCount,
        before - 1,
        "the runtime reference must be released even though a handler threw",
      );
      assert.equal(secondHandlerRan, true, "every onDisposed handler must still run despite an earlier one throwing");
    } finally {
      transport.dispose();
    }
  } finally {
    await listener.close();
  }
});

test("M10: an equal generation delivered after the first was already consumed is dropped, not redelivered", async (t) => {
  if (!nativeBridgeAvailable()) return void t.skip("no native bridge available");
  const listener = await RawQuicListener.open();
  try {
    const target: CultMeshRealtimeTarget = { verseId: "aetheria", authorityRuntimeId: "service:aetheria.daemon" };
    const candidate: CultMeshRealtimeCandidate = {
      endpoint: listener.endpoint(),
      authorityRuntimeId: target.authorityRuntimeId,
      priority: 0,
      generation: "gen-1",
    };
    const connector = new CultMeshQuicRealtimeConnector();
    const accepted = listener.acceptOnce();
    const transport = await connector.connect(candidate, target);
    try {
      const connectionId = await accepted;

      // Send one frame and consume it, so the coalescer no longer holds
      // anything pending for this key: the generation filter's own record
      // (`latestGenerations`) is the only thing left that could still know
      // this generation was already seen. Sending a frame back-to-back with
      // an unconsumed duplicate would mask a broken filter behind the
      // coalescer overwriting the pending value with an identical one; this
      // sequencing is what M10 needs to be observable at all (Soul's note).
      listener.sendFrame(connectionId, testFrame({ producerEpoch: 1n, sequence: 3n }), CULTMESH_REALTIME_LATEST_ONLY_STREAM);
      const first = await transport.receiveFrame();
      assert.equal(first.sequence, 3n);

      // The exact same generation, sent again after consumption: the
      // filter must drop it outright rather than deliver it as new.
      listener.sendFrame(connectionId, testFrame({ producerEpoch: 1n, sequence: 3n }), CULTMESH_REALTIME_LATEST_ONLY_STREAM);
      await new Promise((resolve) => setTimeout(resolve, 200));

      const timeout = new AbortController();
      const timer = setTimeout(() => timeout.abort(), 300);
      await assert.rejects(
        transport.receiveFrame(timeout.signal),
        "an equal generation already consumed must not be redelivered",
      );
      clearTimeout(timer);
    } finally {
      transport.dispose();
    }
  } finally {
    await listener.close();
  }
});

// F7 ("a canceled send must not resolve as success") is covered in
// realtime-quic-native.test.ts, at the native binding layer, not here.
// A consumer-level scenario was attempted first: prime the reliable stream,
// start a second send, and shut the connection down from the peer mid-flight.
// It proved unreliable on this host regardless of payload size or added
// delay before the shutdown call — the native stack accepts and locally
// complete a `StreamSend` (marking it as a plain, non-canceled
// SEND_COMPLETE) faster than any JS-observable window can reliably land a
// shutdown ahead of it, and a delay long enough to guarantee the shutdown
// wins just lets the send finish first instead. This is recorded as not yet
// reached at the consumer layer, not as unreachable: the native-layer test
// asserts the exact field (`code`, decoded through the same struct decode
// F7 mutates) that this scenario would also exercise, so the fix itself is
// defended; only the end-to-end SEND_CANCELED proof through the consumer's
// own `sendFrame()` promise is the open gap.

test("fix 3: a peer-initiated shutdown rejects a pending receive and cleans up exactly once", async (t) => {
  if (!nativeBridgeAvailable()) return void t.skip("no native bridge available");
  const listener = await RawQuicListener.open();
  try {
    const target: CultMeshRealtimeTarget = { verseId: "aetheria", authorityRuntimeId: "service:aetheria.daemon" };
    const candidate: CultMeshRealtimeCandidate = {
      endpoint: listener.endpoint(),
      authorityRuntimeId: target.authorityRuntimeId,
      priority: 0,
      generation: "gen-1",
    };
    const connector = new CultMeshQuicRealtimeConnector();
    const accepted = listener.acceptOnce();
    const transport = await connector.connect(candidate, target);
    try {
      const connectionId = await accepted;

      // Bounded: this is F3's own mutant target (removing the
      // CONNECTION_SHUTDOWN cleanup call), and a broken cleanup path means
      // this receive never settles.
      const pendingReceive = receiveFrameOrTimeout(transport);
      listener.shutdownConnection(connectionId);
      await assert.rejects(pendingReceive, /closed by the remote peer/i);

      // Cleanup already ran: a further explicit dispose is a harmless no-op,
      // and a fresh receive rejects immediately instead of hanging forever
      // (the leak fix 3 exists for).
      transport.dispose();
      await assert.rejects(receiveFrameOrTimeout(transport), /closed by the remote peer/i);
    } finally {
      transport.dispose();
    }
  } finally {
    await listener.close();
  }
});

test("fix 6: a slow latest-only reader accumulates at most one pending frame per key, and an equal generation is dropped", async (t) => {
  if (!nativeBridgeAvailable()) return void t.skip("no native bridge available");
  const listener = await RawQuicListener.open();
  try {
    const target: CultMeshRealtimeTarget = { verseId: "aetheria", authorityRuntimeId: "service:aetheria.daemon" };
    const candidate: CultMeshRealtimeCandidate = {
      endpoint: listener.endpoint(),
      authorityRuntimeId: target.authorityRuntimeId,
      priority: 0,
      generation: "gen-1",
    };
    const connector = new CultMeshQuicRealtimeConnector();
    const accepted = listener.acceptOnce();
    const transport = await connector.connect(candidate, target);
    try {
      const connectionId = await accepted;

      // Three increasing-sequence frames for the same (channel, body),
      // published while nothing reads: an unbounded queue would deliver all
      // three in order; the coalescing inbox keeps only the newest.
      listener.sendFrame(connectionId, testFrame({ producerEpoch: 1n, sequence: 1n }), CULTMESH_REALTIME_LATEST_ONLY_STREAM);
      listener.sendFrame(connectionId, testFrame({ producerEpoch: 1n, sequence: 2n }), CULTMESH_REALTIME_LATEST_ONLY_STREAM);
      listener.sendFrame(connectionId, testFrame({ producerEpoch: 1n, sequence: 3n }), CULTMESH_REALTIME_LATEST_ONLY_STREAM);
      // An equal generation, sent last: it must be dropped outright, not
      // queued as a fourth pending frame.
      listener.sendFrame(connectionId, testFrame({ producerEpoch: 1n, sequence: 3n }), CULTMESH_REALTIME_LATEST_ONLY_STREAM);

      // Give the pump time to process all four sends before reading.
      await new Promise((resolve) => setTimeout(resolve, 200));

      const first = await transport.receiveFrame();
      assert.equal(first.sequence, 3n, "only the newest pending frame for the key is kept");

      const timeout = new AbortController();
      const timer = setTimeout(() => timeout.abort(), 300);
      await assert.rejects(transport.receiveFrame(timeout.signal), "nothing else should be pending");
      clearTimeout(timer);
    } finally {
      transport.dispose();
    }
  } finally {
    await listener.close();
  }
});

test("fix 6: a stream shutdown prunes its entry so streamKinds does not grow without bound", async (t) => {
  if (!nativeBridgeAvailable()) return void t.skip("no native bridge available");
  const listener = await RawQuicListener.open();
  try {
    const target: CultMeshRealtimeTarget = { verseId: "aetheria", authorityRuntimeId: "service:aetheria.daemon" };
    const candidate: CultMeshRealtimeCandidate = {
      endpoint: listener.endpoint(),
      authorityRuntimeId: target.authorityRuntimeId,
      priority: 0,
      generation: "gen-1",
    };
    const connector = new CultMeshQuicRealtimeConnector();
    const accepted = listener.acceptOnce();
    const transport = await connector.connect(candidate, target);
    try {
      const connectionId = await accepted;
      listener.sendFrame(connectionId, testFrame(), CULTMESH_REALTIME_LATEST_ONLY_STREAM);
      const received = await transport.receiveFrame();
      assert.equal(received.sequence, 1n);

      // The server-side stream the frame arrived on is a fresh latest-only
      // stream the listener opened and finished with `fin: true`; the native
      // native runtime emits its own shutdown event once teardown completes.
      // Wait for that STREAM_SHUTDOWN to actually land, then assert the
      // internal map was pruned, not just that a second frame still works
      // (F6kinds's removed prune line has no behavioural symptom until a
      // stream id is reused, which QUIC never does within one connection).
      await new Promise((resolve) => setTimeout(resolve, 300));
      assert.equal(
        (transport as CultMeshQuicRealtimeTransport).trackedStreamCount,
        0,
        "streamKinds must be pruned once the stream shuts down, not accumulate one entry per stream",
      );

      listener.sendFrame(connectionId, testFrame({ sequence: 2n }), CULTMESH_REALTIME_LATEST_ONLY_STREAM);
      const second = await transport.receiveFrame();
      assert.equal(second.sequence, 2n);
    } finally {
      transport.dispose();
    }
  } finally {
    await listener.close();
  }
});

test("P8: a reliable send still queued behind reliableSendTail rejects instead of hanging when disposal wins the race", async (t) => {
  if (!nativeBridgeAvailable()) return void t.skip("no native bridge available");
  const listener = await RawQuicListener.open();
  try {
    const target: CultMeshRealtimeTarget = { verseId: "aetheria", authorityRuntimeId: "service:aetheria.daemon" };
    const candidate: CultMeshRealtimeCandidate = {
      endpoint: listener.endpoint(),
      authorityRuntimeId: target.authorityRuntimeId,
      priority: 0,
      generation: "gen-1",
    };
    const connector = new CultMeshQuicRealtimeConnector();
    const transport = await connector.connect(candidate, target);
    try {
      // Prime the reliable outbound stream and let it fully settle, so its
      // id is already cached: a second reliable send then chains straight
      // onto `sendOnStream` with no `streamOpen` call of its own in between
      // (a `streamOpen` against an already-shut-down connection fails with
      // its own native error, which would mask the guard this test targets).
      await transport.sendFrame(testFrame({ delivery: "reliable-ordered", sequence: 1n }));

      // `sendFrame` chains onto `reliableSendTail`, which resolves as a
      // microtask; calling `dispose()` synchronously right after, in the
      // same turn, guarantees `cleanup()` has already set `disposed = true`
      // by the time that microtask runs `sendOnStream`. Without the
      // `this.disposed` guard `sendOnStream` registers (P8's target), this
      // send would sit in `pendingSends` forever: `cleanup()`'s reject sweep
      // already ran once before this send was ever registered, and no later
      // native event can reach it either, since `offConnectionEvent` already
      // ran too.
      const send = transport.sendFrame(testFrame({ delivery: "reliable-ordered", sequence: 2n }));
      transport.dispose();
      // Bounded: without the guard, `send` never settles (nothing left to
      // reject it), so a bare `assert.rejects(send, ...)` would hang this
      // whole file instead of failing this one test by assertion. Racing
      // against a timeout that rejects with a different message turns a
      // regression into a prompt, loud assertion mismatch.
      const bounded = Promise.race([
        send,
        new Promise((_, reject) =>
          setTimeout(() => reject(new Error("P8 guard timed out instead of rejecting")), 3_000),
        ),
      ]);
      await assert.rejects(bounded, /disposed/i);
    } finally {
      transport.dispose();
    }
  } finally {
    await listener.close();
  }
});

test("ERR_BACKPRESSURE (-3) retries on clear and never calls streamClose after concurrent dispose() releases runtime", async (t) => {
  if (!nativeBridgeAvailable()) return void t.skip("no native bridge available");
  const provider = await CultMeshQuicRealtimeProvider.listen({
    host: "127.0.0.1",
    port: 0,
    clientTrust: "allow-any-rpk",
  });
  try {
    const target: CultMeshRealtimeTarget = { verseId: "aetheria", authorityRuntimeId: "service:aetheria.daemon" };
    const candidate: CultMeshRealtimeCandidate = {
      endpoint: provider.advertisedEndpoint,
      authorityRuntimeId: target.authorityRuntimeId,
      priority: 0,
      generation: "gen-1",
    };
    const connector = new CultMeshQuicRealtimeConnector();

    // Part A: ERR_BACKPRESSURE (-3) retries and delivers once backpressure clears.
    const transportRetry = await connector.connect(candidate, target);
    try {
      const runtime = (transportRetry as unknown as { runtime: CultMeshQuicNativeRuntime }).runtime;
      const origStreamSend = runtime.streamSend.bind(runtime);
      let backpressureInjected = 0;
      runtime.streamSend = (streamId: bigint, payload: Uint8Array, fin: boolean): number => {
        if (backpressureInjected < 2) {
          backpressureInjected += 1;
          return CULTNET_QUIC_ERR_BACKPRESSURE;
        }
        return origStreamSend(streamId, payload, fin);
      };
      try {
        await transportRetry.sendFrame(testFrame({ delivery: "reliable-ordered", sequence: 10n }));
      } finally {
        runtime.streamSend = origStreamSend;
      }
      assert.equal(backpressureInjected, 2);
      const received = await provider.receive();
      assert.equal(received.sequence, 10n);
    } finally {
      transportRetry.dispose();
    }

    // Part B: child process where transport holds the ONLY runtime reference (refCount 1 -> 0)
    // under MALLOC_PERTURB_=165. When -3 backpressure yields and dispose() frees the handle,
    // sendEncodedFrame / CultMeshQuicNativeRuntime must never call native streamCloseFn.
    const nativeModPath = join(__dirname, "..", "src", "realtime-quic-native");
    const quicModPath = join(__dirname, "..", "src", "realtime-quic");
    const wireModPath = join(__dirname, "..", "src", "realtime-wire");
    const cacheModPath = require.resolve("@gamecult/cultcache-ts");
    const childScript = `
      const assert = require("node:assert/strict");
      const { documentPayloadFromBytes } = require(${JSON.stringify(cacheModPath)});
      const nativeMod = require(${JSON.stringify(nativeModPath)});
      const { CultMeshQuicRealtimeConnector } = require(${JSON.stringify(quicModPath)});
      const { encodeRealtimeFrame } = require(${JSON.stringify(wireModPath)});
      (async () => {
        const connector = new CultMeshQuicRealtimeConnector();
        const target = { verseId: "aetheria", authorityRuntimeId: "service:aetheria.daemon" };
        const transport = await connector.connect(
          { endpoint: process.argv[1], authorityRuntimeId: target.authorityRuntimeId, priority: 0, generation: "gen-1" },
          target,
        );
        assert.equal(nativeMod.CultMeshQuicNativeRuntime.refCount, 1);
        const runtime = transport.runtime;
        let streamCloseCalls = 0;
        let streamCloseFnWhileClosed = 0;
        const origStreamClose = runtime.streamClose.bind(runtime);
        runtime.streamClose = (sid, code) => {
          streamCloseCalls += 1;
          return origStreamClose(sid, code);
        };
        const origStreamCloseFn = runtime.lib.streamCloseFn;
        runtime.lib.streamCloseFn = (...args) => {
          if (runtime.isClosed) streamCloseFnWhileClosed += 1;
          return origStreamCloseFn(...args);
        };

        let resolveBackpressure;
        const sawBackpressure = new Promise((r) => { resolveBackpressure = r; });
        runtime.streamSend = () => {
          resolveBackpressure();
          return nativeMod.CULTNET_QUIC_ERR_BACKPRESSURE;
        };

        const encoded = encodeRealtimeFrame({
          channelId: "aetheria.entities",
          schemaId: "eve.entity_soa.v1",
          bodyId: "body:aetheria:entities",
          producerEpoch: 1n,
          sequence: 1n,
          delivery: "reliable-ordered",
          payload: documentPayloadFromBytes(new Uint8Array([1, 2, 3])),
        });
        const sendPromise = transport.sendEncodedFrame("reliable-ordered", encoded);
        await sawBackpressure;
        streamCloseCalls = 0;
        transport.dispose();
        await assert.rejects(sendPromise, /disposed/i);
        const deadline = Date.now() + 3000;
        while ((!runtime.isClosed || nativeMod.CultMeshQuicNativeRuntime.refCount > 0) && Date.now() < deadline) {
          await new Promise((r) => setTimeout(r, 10));
        }
        await new Promise((r) => setTimeout(r, 25));
        assert.equal(runtime.isClosed, true);
        assert.equal(nativeMod.CultMeshQuicNativeRuntime.refCount, 0);
        assert.equal(streamCloseCalls, 0, "sendEncodedFrame must not call streamClose after dispose");
        assert.equal(streamCloseFnWhileClosed, 0, "native streamCloseFn must never be called after runtime closed");
      })().catch((err) => {
        console.error(err);
        process.exit(1);
      });
    `;

    const child = spawn(process.execPath, ["-e", childScript, provider.advertisedEndpoint], {
      env: { ...process.env, MALLOC_PERTURB_: "165" },
      stdio: ["ignore", "pipe", "pipe"],
    });
    let stderr = "";
    child.stderr.on("data", (chunk: Buffer) => {
      stderr += chunk.toString("utf8");
    });
    const exitResult = await new Promise<{ code: number | null; signal: NodeJS.Signals | null }>((resolve, reject) => {
      const timer = setTimeout(() => {
        child.kill("SIGKILL");
        reject(new Error(`Backpressure UAF child timed out (possible deadlock). stderr:\n${stderr}`));
      }, 15_000);
      child.on("exit", (code, signal) => {
        clearTimeout(timer);
        resolve({ code, signal });
      });
    });
    assert.equal(exitResult.code, 0, `child exited ${exitResult.code} (${exitResult.signal}):\n${stderr}`);
  } finally {
    provider.dispose();
  }
});

test("connectAnyAddress dual-stack localhost disposes settled losing attempt and leaks zero connections", async (t) => {
  if (!nativeBridgeAvailable()) return void t.skip("no native bridge available");
  const records = await lookup("localhost", { all: true });
  const hasV4 = records.some((r) => r.family === 4);
  const hasV6 = records.some((r) => r.family === 6);
  if (!hasV4 || !hasV6) {
    return void t.skip("localhost does not resolve to both IPv4 and IPv6 on this host");
  }

  const serverIdentity = generateQuicRpkIdentity();
  const clientIdentity = generateQuicRpkIdentity();
  let providerV6: CultMeshQuicRealtimeProvider | undefined;
  let providerV4: CultMeshQuicRealtimeProvider | undefined;
  let sharedPort = 0;

  for (let attempt = 0; attempt < 5; attempt += 1) {
    const v6 = await CultMeshQuicRealtimeProvider.listen({
      host: "::1",
      port: 0,
      serverIdentity,
      clientTrust: "allow-list",
      allowedClientPeerIds: [clientIdentity.peerIdHex],
    });
    const port = parseQuicRealtimeEndpoint(v6.advertisedEndpoint).port;
    try {
      const v4 = await CultMeshQuicRealtimeProvider.listen({
        host: "127.0.0.1",
        port,
        serverIdentity,
        clientTrust: "allow-list",
        allowedClientPeerIds: [clientIdentity.peerIdHex],
      });
      providerV6 = v6;
      providerV4 = v4;
      sharedPort = port;
      break;
    } catch {
      v6.dispose();
    }
  }
  assert.ok(providerV6 && providerV4 && sharedPort > 0, "expected dual-stack loopback listeners on shared port");

  const keeper = await CultMeshQuicNativeRuntime.open();
  const baselineRefCount = CultMeshQuicNativeRuntime.refCount;
  try {
    // Hold the first attempt's CONNECTION_CONNECTED until the second attempt's
    // CONNECTION_CONNECTED also arrives after the 200ms stagger, then flush both
    // in the same synchronous turn so both connectSingleAddress promises settle ok:true.
    const origOnConn = keeper.onConnectionEvent.bind(keeper);
    const pendingConnected: Array<() => void> = [];
    keeper.onConnectionEvent = (connectionId, listener, onFault) => {
      origOnConn(
        connectionId,
        (event: CultMeshQuicNativeEvent) => {
          if (event.type === CULTNET_QUIC_EVENT_CONNECTION_CONNECTED && pendingConnected.length < 2) {
            pendingConnected.push(() => listener(event));
            if (pendingConnected.length === 2) {
              keeper.onConnectionEvent = origOnConn;
              const flush = pendingConnected.splice(0, pendingConnected.length);
              for (const deliver of flush) deliver();
            }
            return;
          }
          listener(event);
        },
        onFault,
      );
    };

    const connector = new CultMeshQuicRealtimeConnector({ clientIdentity, handshakeTimeoutMs: 5_000 });
    const target: CultMeshRealtimeTarget = { verseId: "aetheria", authorityRuntimeId: "service:aetheria.daemon" };
    const winner = await connector.connect(
      {
        endpoint: `cultmesh-state+quic://localhost:${sharedPort}?peer-id=${serverIdentity.peerIdHex}`,
        authorityRuntimeId: target.authorityRuntimeId,
        priority: 0,
        generation: "gen-1",
      },
      target,
    );
    try {
      // Wait for the losing connection's CONNECTION_CLOSE to settle on its provider.
      const loserDeadline = Date.now() + 3_000;
      while (providerV6.connectionCount + providerV4.connectionCount > 1 && Date.now() < loserDeadline) {
        await new Promise((r) => setTimeout(r, 10));
      }
      assert.equal(
        providerV6.connectionCount + providerV4.connectionCount,
        1,
        `expected exactly 1 winning connection remaining, got v6=${providerV6.connectionCount}, v4=${providerV4.connectionCount}`,
      );
    } finally {
      winner.dispose();
    }

    const closeDeadline = Date.now() + 3_000;
    while (providerV6.connectionCount + providerV4.connectionCount > 0 && Date.now() < closeDeadline) {
      await new Promise((r) => setTimeout(r, 10));
    }
    assert.equal(providerV6.connectionCount, 0, "IPv6 listener must report 0 connections after winner.dispose()");
    assert.equal(providerV4.connectionCount, 0, "IPv4 listener must report 0 connections after winner.dispose()");
    assert.equal(CultMeshQuicNativeRuntime.refCount, baselineRefCount, "runtime refCount must return to baseline");
  } finally {
    providerV6.dispose();
    providerV4.dispose();
    await keeper.release();
  }
});

test("connectAnyAddress returns winning Attempt 2 when Attempt 1 rejects in the same turn", async (t) => {
  if (!nativeBridgeAvailable()) return void t.skip("no native bridge available");
  const records = await lookup("localhost", { all: true });
  const hasV4 = records.some((r) => r.family === 4);
  const hasV6 = records.some((r) => r.family === 6);
  if (!hasV4 || !hasV6) {
    return void t.skip("localhost does not resolve to both IPv4 and IPv6 on this host");
  }

  const serverIdentity = generateQuicRpkIdentity();
  const clientIdentity = generateQuicRpkIdentity();
  let providerV6: CultMeshQuicRealtimeProvider | undefined;
  let providerV4: CultMeshQuicRealtimeProvider | undefined;
  let sharedPort = 0;

  for (let attempt = 0; attempt < 5; attempt += 1) {
    const v6 = await CultMeshQuicRealtimeProvider.listen({
      host: "::1",
      port: 0,
      serverIdentity,
      clientTrust: "allow-list",
      allowedClientPeerIds: [clientIdentity.peerIdHex],
    });
    const port = parseQuicRealtimeEndpoint(v6.advertisedEndpoint).port;
    try {
      const v4 = await CultMeshQuicRealtimeProvider.listen({
        host: "127.0.0.1",
        port,
        serverIdentity,
        clientTrust: "allow-list",
        allowedClientPeerIds: [clientIdentity.peerIdHex],
      });
      providerV6 = v6;
      providerV4 = v4;
      sharedPort = port;
      break;
    } catch {
      v6.dispose();
    }
  }
  assert.ok(providerV6 && providerV4 && sharedPort > 0, "expected dual-stack loopback listeners on shared port");

  const keeper = await CultMeshQuicNativeRuntime.open();
  const baselineRefCount = CultMeshQuicNativeRuntime.refCount;
  try {
    // Hold Attempt 1's CONNECTION_CONNECTED, then when Attempt 2's CONNECTION_CONNECTED
    // arrives after the 200ms stagger, reject Attempt 1 via onFault and deliver Attempt 2's
    // CONNECTION_CONNECTED in the same synchronous turn.
    const origOnConn = keeper.onConnectionEvent.bind(keeper);
    let firstFault: ((error: Error) => void) | undefined;
    let seenFirstConnected = false;
    keeper.onConnectionEvent = (connectionId, listener, onFault) => {
      origOnConn(
        connectionId,
        (event: CultMeshQuicNativeEvent) => {
          if (event.type === CULTNET_QUIC_EVENT_CONNECTION_CONNECTED) {
            if (!seenFirstConnected) {
              seenFirstConnected = true;
              firstFault = onFault;
              return;
            }
            keeper.onConnectionEvent = origOnConn;
            firstFault?.(new Error("injected same-turn attempt 1 failure"));
            listener(event);
            return;
          }
          listener(event);
        },
        onFault,
      );
    };

    const connector = new CultMeshQuicRealtimeConnector({ clientIdentity, handshakeTimeoutMs: 5_000 });
    const target: CultMeshRealtimeTarget = { verseId: "aetheria", authorityRuntimeId: "service:aetheria.daemon" };
    const winner = await connector.connect(
      {
        endpoint: `cultmesh-state+quic://localhost:${sharedPort}?peer-id=${serverIdentity.peerIdHex}`,
        authorityRuntimeId: target.authorityRuntimeId,
        priority: 0,
        generation: "gen-1",
      },
      target,
    );
    try {
      assert.equal(
        winner.isVerifiedFor(
          target.verseId,
          target.authorityRuntimeId,
          CULTMESH_REALTIME_STATE_PROTOCOL_ID,
          "gen-1",
        ),
        true,
      );
      const loserDeadline = Date.now() + 3_000;
      while (providerV6.connectionCount + providerV4.connectionCount > 1 && Date.now() < loserDeadline) {
        await new Promise((r) => setTimeout(r, 10));
      }
      assert.equal(
        providerV6.connectionCount + providerV4.connectionCount,
        1,
        `expected exactly 1 winning connection remaining, got v6=${providerV6.connectionCount}, v4=${providerV4.connectionCount}`,
      );
    } finally {
      winner.dispose();
    }

    const closeDeadline = Date.now() + 3_000;
    while (providerV6.connectionCount + providerV4.connectionCount > 0 && Date.now() < closeDeadline) {
      await new Promise((r) => setTimeout(r, 10));
    }
    assert.equal(providerV6.connectionCount, 0, "IPv6 listener must report 0 connections after winner.dispose()");
    assert.equal(providerV4.connectionCount, 0, "IPv4 listener must report 0 connections after winner.dispose()");
    assert.equal(CultMeshQuicNativeRuntime.refCount, baselineRefCount, "runtime refCount must return to baseline");
  } finally {
    providerV6.dispose();
    providerV4.dispose();
    await keeper.release();
  }
});
