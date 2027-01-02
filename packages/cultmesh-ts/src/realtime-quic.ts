// The Node QUIC realtime plane: a consumer transport and connector over the
// `cultnet_quic` FFI (`quinn` + RFC 7250 RPK + RFC 9221 datagrams), the
// provider listener, and the session manager that binds an advertised route to
// a connected, authority-verified transport.
//
// Provider and consumer semantics (which stream kind carries which delivery
// mode, the generation filter, ?peer-id= RPK identity binding, and unreliable
// datagrams) are pinned rule for rule against the C# reference,
// `src/GameCult.Mesh/CultMeshQuicRealtimeTransport.cs` and
// `src/GameCult.Mesh/CultMeshSessions.cs`.
//
// This module never touches `koffi` directly; every native call goes through
// `CultMeshQuicNativeRuntime` in `realtime-quic-native.ts`, which loads it
// lazily. No Odin WebSocket rendezvous lives here (Q7, ruled A): a lookup
// source is a port this module takes, not a transport it owns.

import { lookup } from "node:dns/promises";
import { isIP } from "node:net";

import {
  routeCertificateView,
  trimCSharp,
  verifyAuthorityRoute,
  type CultMeshAuthorityTrustPolicy,
} from "@gamecult/cultnet-ts";
import type { CultMeshVerseDescriptorMessage } from "@gamecult/cultnet-ts/contracts";

import {
  CULTMESH_REALTIME_ALPN,
  CULTMESH_REALTIME_CONNECTION_CLOSE_CODE,
  CULTMESH_REALTIME_LATEST_ONLY_STREAM,
  CULTMESH_REALTIME_MAX_ENCODED_FRAME_BYTES,
  CULTMESH_REALTIME_RELIABLE_STREAM,
  CULTMESH_REALTIME_STREAM_ABORT_CODE,
  decodeRealtimeFrame,
  encodeRealtimeFrame,
  type CultMeshRealtimeFrame,
} from "./realtime-wire";
import {
  CultMeshQuicNativeRuntime,
  CULTNET_QUIC_ENDPOINT_CLIENT_ONLY,
  CULTNET_QUIC_ENDPOINT_ENABLE_SERVER,
  CULTNET_QUIC_ERR_BACKPRESSURE,
  CULTNET_QUIC_EVENT_CONNECTION_ACCEPTED,
  CULTNET_QUIC_EVENT_CONNECTION_CONNECTED,
  CULTNET_QUIC_EVENT_CONNECTION_SHUTDOWN,
  CULTNET_QUIC_EVENT_DATAGRAM_RECEIVED,
  CULTNET_QUIC_EVENT_STREAM_CLOSED,
  CULTNET_QUIC_EVENT_STREAM_DATA,
  CULTNET_QUIC_EVENT_STREAM_OPENED,
  CULTNET_QUIC_FLAG_FIN,
  CULTNET_QUIC_OK,
  CULTNET_QUIC_TRUST_ALLOW_ANY_RPK,
  CULTNET_QUIC_TRUST_ALLOW_LIST,
  generateQuicRpkIdentity,
  parsePeerIdHex,
  peerIdToHex,
  type CultMeshQuicNativeEvent,
  type CultMeshQuicRpkIdentity,
} from "./realtime-quic-native";

/** `CultMeshProtocols.RealtimeState.Value` in the C# reference. */
export const CULTMESH_REALTIME_STATE_PROTOCOL_ID = "cultmesh.realtime_state.v1";

/** The QUIC realtime connector's discovery scheme; `CultMeshQuicRealtimeTransportConnector.Scheme`. */
export const CULTMESH_QUIC_REALTIME_SCHEME = "cultmesh-state+quic";

/** Stable provider identity inside one Verse; `CultMeshSessionTarget` in the C# reference. */
export interface CultMeshRealtimeTarget {
  readonly verseId: string;
  readonly authorityRuntimeId: string;
}

/** A physical route candidate; the TS analogue of `CultMeshTransportCandidate`. */
export interface CultMeshRealtimeCandidate {
  readonly endpoint: string;
  readonly authorityRuntimeId: string;
  readonly priority: number;
  readonly generation: string;
}

/** Transport-neutral realtime plane; the TS analogue of `ICultMeshRealtimeTransport`. */
export interface CultMeshRealtimeTransport {
  readonly transportId: string;
  readonly endpoint: string;
  sendFrame(frame: CultMeshRealtimeFrame): Promise<void>;
  receiveFrame(signal?: AbortSignal): Promise<CultMeshRealtimeFrame>;
  dispose(): void;
  isVerifiedFor(
    verseId: string,
    authorityRuntimeId: string,
    protocolId: string,
    routeGeneration: string,
  ): boolean;
  /**
   * Registers a handler invoked once this transport becomes unusable for any
   * reason (explicit `dispose()`, a peer-initiated shutdown, or an internal
   * fault). A session manager uses this to evict a dead cached session so the
   * next `connect()` redials, mirroring `CultMeshSessions.InvalidateRealtimeSession`.
   */
  onDisposed?(handler: () => void): void;
}

/** Creates realtime transports; the TS analogue of `ICultMeshRealtimeTransportConnector`. */
export interface CultMeshRealtimeTransportConnector {
  readonly connectorId: string;
  readonly priority: number;
  canConnect(candidate: CultMeshRealtimeCandidate): boolean;
  connect(
    candidate: CultMeshRealtimeCandidate,
    target: CultMeshRealtimeTarget,
    signal?: AbortSignal,
  ): Promise<CultMeshRealtimeTransport>;
}

/** A route source the session manager resolves against; Q7's lookup-source port. */
export interface ICultMeshRealtimeLookupSource {
  resolve(target: CultMeshRealtimeTarget): Promise<CultMeshVerseDescriptorMessage[]>;
}

function findQueryParamCaseInsensitive(searchParams: URLSearchParams, targetName: string): string | undefined {
  const lowered = targetName.toLowerCase();
  for (const [key, value] of searchParams.entries()) {
    if (key.toLowerCase() === lowered) return value;
  }
  return undefined;
}

function unbracketHost(hostname: string): string {
  if (hostname.startsWith("[") && hostname.endsWith("]")) {
    return hostname.slice(1, -1);
  }
  return hostname;
}

function formatEndpointHost(host: string): string {
  if (host.startsWith("[")) return host;
  return host.includes(":") ? `[${host}]` : host;
}

function formatSocketAddress(address: string, family: number, port: number): string {
  return family === 6 || address.includes(":") ? `[${address}]:${port}` : `${address}:${port}`;
}

/** `CultMeshQuicRealtimeTransportConnector.TryParseEndpoint` (`CultMeshQuicRealtimeTransport.cs`). */
export function parseQuicRealtimeEndpoint(
  endpoint: string,
): { host: string; port: number; peerIdHex?: string } {
  let parsed: URL;
  try {
    parsed = new URL(endpoint);
  } catch {
    throw new Error(`QUIC realtime connector does not support '${endpoint}'.`);
  }
  if (parsed.protocol.toLowerCase() !== `${CULTMESH_QUIC_REALTIME_SCHEME}:`) {
    throw new Error(`QUIC realtime connector does not support '${endpoint}'.`);
  }
  const host = unbracketHost(parsed.hostname);
  if (!host) {
    throw new Error(`QUIC realtime connector does not support '${endpoint}'.`);
  }
  const port = parsed.port ? Number.parseInt(parsed.port, 10) : Number.NaN;
  if (!Number.isInteger(port) || port <= 0) {
    throw new Error(`QUIC realtime connector does not support '${endpoint}'.`);
  }

  const legacyPin = findQueryParamCaseInsensitive(parsed.searchParams, "cert-sha256");
  if (legacyPin !== undefined) {
    throw new Error(
      `Legacy '?cert-sha256=' certificate pinning is not supported in '${endpoint}'; use '?peer-id=<64-hex>' with RFC 7250 RPK.`,
    );
  }

  const rawPeerId = findQueryParamCaseInsensitive(parsed.searchParams, "peer-id");
  let peerIdHex: string | undefined;
  if (rawPeerId !== undefined) {
    if (!/^[0-9a-fA-F]{64}$/.test(rawPeerId)) {
      throw new Error(
        `Invalid '?peer-id=' query parameter in '${endpoint}'; expected 64 hexadecimal characters.`,
      );
    }
    peerIdHex = rawPeerId.toLowerCase();
  }

  return { host, port, peerIdHex };
}

interface LatestGeneration {
  producerEpoch: bigint;
  sequence: bigint;
}

function compareGeneration(a: LatestGeneration, b: LatestGeneration): number {
  if (a.producerEpoch !== b.producerEpoch) return a.producerEpoch < b.producerEpoch ? -1 : 1;
  if (a.sequence === b.sequence) return 0;
  return a.sequence < b.sequence ? -1 : 1;
}

function frameRetentionKey(channelId: string, bodyId: string): string {
  return JSON.stringify([channelId, bodyId]);
}

type UnkeyedDeliveryClass = "unreliable" | "reliable-ordered";

/** A direct entry tagged with its delivery class, or a coalesced `key` to resolve against `pending` at delivery time. */
type InboxToken<T> =
  | { readonly value: T; readonly deliveryClass: UnkeyedDeliveryClass }
  | { readonly key: string };

/**
 * Mirrors the C# reference's `CultMeshRealtimeInbox`: publishing under `key`
 * coalesces to at most one pending entry per key, keeping that key's
 * first-arrival queue position while a later publish overwrites its value;
 * publishing with no `key` tracks `unreliable` and `reliable-ordered` counts
 * independently (each capped by `maxUnkeyedFrames`), so `"drop-oldest"` on
 * `unreliable` never evicts a queued `reliable-ordered` frame. `receive` drains
 * whatever is queued before a `complete(error)` rejects further calls.
 */
class CultMeshRealtimeInbox<T> {
  private readonly pending = new Map<string, T>();
  private readonly ready: InboxToken<T>[] = [];
  private readonly waiters: { resolve(value: T): void; reject(error: Error): void }[] = [];
  private readonly reliableCapacityWaiters: (() => void)[] = [];
  private readonly reliableByPeer = new Map<object, number>();
  private readonly reliableTokenPeers = new WeakMap<object, object>();
  private readonly maxUnkeyedFrames: number;
  private readonly maxKeyedEntries: number;
  private unreliableCount = 0;
  private reliableCount = 0;
  private completed = false;
  private terminalError: Error | undefined;

  constructor(maxUnkeyedFrames = 1024, maxKeyedEntries = 8192) {
    if (!Number.isInteger(maxUnkeyedFrames) || maxUnkeyedFrames <= 0) {
      throw new RangeError(`maxUnkeyedFrames must be a positive integer, got ${maxUnkeyedFrames}.`);
    }
    if (!Number.isInteger(maxKeyedEntries) || maxKeyedEntries <= 0) {
      throw new RangeError(`maxKeyedEntries must be a positive integer, got ${maxKeyedEntries}.`);
    }
    this.maxUnkeyedFrames = maxUnkeyedFrames;
    this.maxKeyedEntries = maxKeyedEntries;
  }

  /** Entries queued but not yet delivered: one per ready key, or one per unkeyed entry. Test-visible. */
  get size(): number {
    return this.ready.length;
  }

  /** Unkeyed entries currently queued in the inbox across unreliable + reliable-ordered. */
  get unkeyedSize(): number {
    return this.unreliableCount + this.reliableCount;
  }

  /** Configured reliable-ordered queue capacity. */
  get reliableCapacity(): number {
    return this.maxUnkeyedFrames;
  }

  /**
   * Publishes `value`, coalescing on `key` when given.
   * Unkeyed entries enforce `maxUnkeyedFrames` separately per delivery class:
   * - `"drop-oldest"` (`"unreliable"`) evicts only the oldest `"unreliable"` entry.
   * - `"reject"` (`"reliable-ordered"`) returns `false` when the `"reliable-ordered"` queue or per-peer share is at capacity.
   */
  publish(
    value: T,
    key?: string,
    overflowPolicy: "drop-oldest" | "reject" = "drop-oldest",
    peerKey?: object,
    maxReliablePerPeer = 0,
  ): boolean {
    if (this.completed) return false;
    if (key === undefined) {
      const deliveryClass: UnkeyedDeliveryClass =
        overflowPolicy === "reject" ? "reliable-ordered" : "unreliable";
      if (this.waiters.length > 0) {
        this.deliver({ value, deliveryClass });
        return true;
      }
      if (deliveryClass === "reliable-ordered") {
        if (this.reliableCount >= this.maxUnkeyedFrames) {
          return false;
        }
        if (peerKey !== undefined && maxReliablePerPeer > 0) {
          const peerCount = this.reliableByPeer.get(peerKey) ?? 0;
          if (peerCount >= maxReliablePerPeer) {
            return false;
          }
          this.reliableByPeer.set(peerKey, peerCount + 1);
        }
        const token: InboxToken<T> = { value, deliveryClass };
        if (peerKey !== undefined) {
          this.reliableTokenPeers.set(token, peerKey);
        }
        this.ready.push(token);
        this.reliableCount += 1;
        return true;
      }
      if (this.unreliableCount >= this.maxUnkeyedFrames) {
        const oldestIndex = this.ready.findIndex(
          (token) => "value" in token && token.deliveryClass === "unreliable",
        );
        if (oldestIndex >= 0) {
          this.ready.splice(oldestIndex, 1);
          this.unreliableCount -= 1;
        }
      }
      this.ready.push({ value, deliveryClass });
      this.unreliableCount += 1;
      return true;
    }
    const alreadyPending = this.pending.has(key);
    if (alreadyPending) {
      this.pending.delete(key);
    } else if (this.waiters.length > 0) {
      const waiter = this.waiters.shift()!;
      waiter.resolve(value);
      return true;
    } else if (this.pending.size >= this.maxKeyedEntries) {
      const oldestKey = this.pending.keys().next().value;
      if (oldestKey !== undefined) {
        this.pending.delete(oldestKey);
        const readyIndex = this.ready.findIndex((token) => "key" in token && token.key === oldestKey);
        if (readyIndex >= 0) {
          this.ready.splice(readyIndex, 1);
        }
      }
    }
    this.pending.set(key, value);
    if (!alreadyPending) this.deliver({ key });
    return true;
  }

  /** Waits until reliable-ordered unkeyed queue capacity opens up or the inbox completes. */
  async waitForUnkeyedCapacity(): Promise<void> {
    if (this.completed || this.reliableCount < this.maxUnkeyedFrames) return;
    await new Promise<void>((resolve) => {
      this.reliableCapacityWaiters.push(resolve);
    });
  }

  /** Resolves the oldest ready entry, or waits for one; rejects once `complete(error)` has drained the backlog. */
  async receive(signal?: AbortSignal): Promise<T> {
    if (this.ready.length > 0) return this.take(this.ready.shift()!);
    if (this.completed) throw this.terminalError ?? new Error("CultMesh realtime inbox is completed.");
    if (signal?.aborted) throw new Error("CultMesh realtime inbox receive aborted.");
    return await new Promise<T>((resolve, reject) => {
      const onAbort = (): void => {
        const index = this.waiters.indexOf(waiter);
        if (index >= 0) this.waiters.splice(index, 1);
        reject(new Error("CultMesh realtime inbox receive aborted."));
      };
      const waiter = {
        resolve: (value: T) => {
          signal?.removeEventListener("abort", onAbort);
          resolve(value);
        },
        reject: (error: Error) => {
          signal?.removeEventListener("abort", onAbort);
          reject(error);
        },
      };
      signal?.addEventListener("abort", onAbort, { once: true });
      this.waiters.push(waiter);
    });
  }

  /** Completes the inbox: entries already queued still drain via `receive`; every call after that rejects with `error`. */
  complete(error?: Error): void {
    if (this.completed) return;
    this.completed = true;
    this.terminalError = error;
    for (const waiter of this.waiters.splice(0, this.waiters.length)) {
      waiter.reject(error ?? new Error("CultMesh realtime inbox is completed."));
    }
    for (const wake of this.reliableCapacityWaiters.splice(0, this.reliableCapacityWaiters.length)) {
      wake();
    }
  }

  private deliver(token: InboxToken<T>): void {
    const waiter = this.waiters.shift();
    if (waiter) {
      waiter.resolve("value" in token ? token.value : this.takePending(token.key));
      return;
    }
    if ("value" in token) {
      if (token.deliveryClass === "reliable-ordered") {
        this.reliableCount += 1;
      } else {
        this.unreliableCount += 1;
      }
    }
    this.ready.push(token);
  }

  private take(token: InboxToken<T>): T {
    if ("value" in token) {
      if (token.deliveryClass === "reliable-ordered") {
        const peerKey = this.reliableTokenPeers.get(token);
        if (peerKey !== undefined) {
          this.reliableTokenPeers.delete(token);
          const peerCount = this.reliableByPeer.get(peerKey) ?? 0;
          if (peerCount <= 1) {
            this.reliableByPeer.delete(peerKey);
          } else {
            this.reliableByPeer.set(peerKey, peerCount - 1);
          }
        }
        this.reliableCount = Math.max(0, this.reliableCount - 1);
        if (this.reliableCount < this.maxUnkeyedFrames && this.reliableCapacityWaiters.length > 0) {
          for (const wake of this.reliableCapacityWaiters.splice(0, this.reliableCapacityWaiters.length)) {
            wake();
          }
        }
      } else {
        this.unreliableCount = Math.max(0, this.unreliableCount - 1);
      }
      return token.value;
    }
    return this.takePending(token.key);
  }

  private takePending(key: string): T {
    const value = this.pending.get(key)!;
    this.pending.delete(key);
    return value;
  }
}

/** RPK trust policy for `CultMeshQuicRealtimeConnector`. */
export type CultMeshQuicConnectorTrustPolicy = "require-peer-id" | "allow-list" | "allow-any-rpk";

/** Configures identity-bound RFC 7250 RPK QUIC client connections. */
export interface CultMeshQuicRealtimeConnectorOptions {
  readonly handshakeTimeoutMs?: number;
  readonly clientIdentity?: CultMeshQuicRpkIdentity;
  readonly trustPolicy?: CultMeshQuicConnectorTrustPolicy;
  readonly allowedPeerIds?: readonly string[];
  readonly applicationProtocol?: string;
  readonly validateRemotePeer?: (target: CultMeshRealtimeTarget, peerIdHex: string) => boolean;
}

interface ResolvedSocketTarget {
  readonly address: string;
  readonly family: number;
}

async function resolveRemoteAddresses(host: string): Promise<ResolvedSocketTarget[]> {
  const ipFamily = isIP(host);
  if (ipFamily !== 0) {
    return [{ address: host, family: ipFamily }];
  }
  const records = await lookup(host, { all: true });
  const results: ResolvedSocketTarget[] = [];
  const seen = new Set<string>();
  for (const record of records) {
    if ((record.family === 4 || record.family === 6) && !seen.has(record.address)) {
      seen.add(record.address);
      results.push({ address: record.address, family: record.family });
    }
  }
  if (results.length === 0) {
    throw new Error(`No IPv4 or IPv6 addresses resolved for '${host}'.`);
  }
  return results;
}

/** Creates Node-native quinn/RPK realtime connections. `connectorId` is `"quinn-quic-realtime"`. */
export class CultMeshQuicRealtimeConnector implements CultMeshRealtimeTransportConnector {
  private readonly options: CultMeshQuicRealtimeConnectorOptions;
  private readonly handshakeTimeoutMs: number;
  private readonly applicationProtocol: string;
  private readonly trustPolicy: CultMeshQuicConnectorTrustPolicy;
  private readonly allowedPeerSet: Set<string>;
  private readonly allowedPeerBytes: Uint8Array[];

  constructor(options: CultMeshQuicRealtimeConnectorOptions = {}) {
    this.options = options;
    this.handshakeTimeoutMs = options.handshakeTimeoutMs ?? 10_000;
    if (this.handshakeTimeoutMs <= 0) {
      throw new RangeError("QUIC handshakeTimeoutMs must be positive.");
    }
    this.applicationProtocol = options.applicationProtocol ?? CULTMESH_REALTIME_ALPN;
    if (this.applicationProtocol.trim().length === 0) {
      throw new Error("QUIC applicationProtocol is required.");
    }
    this.trustPolicy = options.trustPolicy ?? "require-peer-id";
    this.allowedPeerSet = new Set<string>();
    this.allowedPeerBytes = [];
    for (const rawPeerId of options.allowedPeerIds ?? []) {
      const bytes = parsePeerIdHex(rawPeerId);
      const normalized = peerIdToHex(bytes);
      if (!this.allowedPeerSet.has(normalized)) {
        this.allowedPeerSet.add(normalized);
        this.allowedPeerBytes.push(bytes);
      }
    }
  }

  readonly connectorId = "quinn-quic-realtime";
  readonly priority = 0;

  canConnect(candidate: CultMeshRealtimeCandidate): boolean {
    try {
      parseQuicRealtimeEndpoint(candidate.endpoint);
      return true;
    } catch {
      return false;
    }
  }

  async connect(
    candidate: CultMeshRealtimeCandidate,
    target: CultMeshRealtimeTarget,
    signal?: AbortSignal,
  ): Promise<CultMeshRealtimeTransport> {
    if (signal?.aborted) {
      throw new Error("CultMesh QUIC connect aborted.");
    }
    const { host, port, peerIdHex } = parseQuicRealtimeEndpoint(candidate.endpoint);

    let trustMode: number;
    let allowListPeerIds: Uint8Array[];
    let expectedPeerId: Uint8Array | null;
    if (peerIdHex !== undefined) {
      if (this.trustPolicy === "allow-list" && !this.allowedPeerSet.has(peerIdHex)) {
        throw new Error(
          `Advertised QUIC peer-id '${peerIdHex}' is not permitted by configured trustPolicy.`,
        );
      }
      expectedPeerId = parsePeerIdHex(peerIdHex);
      trustMode = CULTNET_QUIC_TRUST_ALLOW_LIST;
      allowListPeerIds = [expectedPeerId];
    } else if (this.trustPolicy === "allow-list") {
      expectedPeerId = null;
      trustMode = CULTNET_QUIC_TRUST_ALLOW_LIST;
      allowListPeerIds = this.allowedPeerBytes;
    } else if (this.trustPolicy === "allow-any-rpk" || this.options.validateRemotePeer !== undefined) {
      expectedPeerId = null;
      trustMode = CULTNET_QUIC_TRUST_ALLOW_ANY_RPK;
      allowListPeerIds = [];
    } else {
      throw new Error(
        `CultMesh QUIC endpoint '${candidate.endpoint}' omits '?peer-id=' and no permissive trustPolicy or validateRemotePeer was configured.`,
      );
    }

    const addresses = await resolveRemoteAddresses(host);
    if (signal?.aborted) {
      throw new Error("CultMesh QUIC connect aborted.");
    }

    const runtime = await CultMeshQuicNativeRuntime.open();
    try {
      return await this.connectAnyAddress(
        runtime,
        candidate.endpoint,
        host,
        port,
        addresses,
        expectedPeerId,
        trustMode,
        allowListPeerIds,
        target,
        candidate.generation,
        signal,
      );
    } finally {
      await runtime.release();
    }
  }

  private async connectAnyAddress(
    runtime: CultMeshQuicNativeRuntime,
    endpointUri: string,
    serverName: string,
    port: number,
    addresses: readonly ResolvedSocketTarget[],
    expectedPeerId: Uint8Array | null,
    trustMode: number,
    allowListPeerIds: readonly Uint8Array[],
    target: CultMeshRealtimeTarget,
    routeGeneration: string,
    signal?: AbortSignal,
  ): Promise<CultMeshQuicRealtimeTransport> {
    if (addresses.length === 1) {
      return await this.connectSingleAddress(
        runtime.retain(),
        endpointUri,
        serverName,
        port,
        addresses[0],
        expectedPeerId,
        trustMode,
        allowListPeerIds,
        target,
        routeGeneration,
        signal,
      );
    }

    // Happy-eyeballs staggered racing across resolved addresses (200ms stagger).
    const attemptAbort = new AbortController();
    const onParentAbort = (): void => attemptAbort.abort();
    signal?.addEventListener("abort", onParentAbort, { once: true });

    const deadlineTimer = setTimeout(() => attemptAbort.abort(), this.handshakeTimeoutMs);
    type AttemptOutcome = { ok: true; transport: CultMeshQuicRealtimeTransport } | { ok: false; error: Error };
    const inFlight = new Set<Promise<AttemptOutcome>>();
    const allAttempts: Promise<AttemptOutcome>[] = [];
    let nextIndex = 0;
    let lastError: Error | undefined;
    let winner: CultMeshQuicRealtimeTransport | undefined;

    const launchNext = (): void => {
      const addr = addresses[nextIndex];
      nextIndex += 1;
      const attempt = this.connectSingleAddress(
        runtime.retain(),
        endpointUri,
        serverName,
        port,
        addr,
        expectedPeerId,
        trustMode,
        allowListPeerIds,
        target,
        routeGeneration,
        attemptAbort.signal,
      ).then(
        (transport) => ({ ok: true as const, transport }),
        (error) => ({ ok: false as const, error: error instanceof Error ? error : new Error(String(error)) }),
      );
      allAttempts.push(attempt);
      inFlight.add(attempt);
    };

    try {
      launchNext();
      while (inFlight.size > 0) {
        let raceResult:
          | { kind: "stagger" }
          | { kind: "attempt"; attempt: Promise<AttemptOutcome>; outcome: AttemptOutcome };
        if (nextIndex < addresses.length && !attemptAbort.signal.aborted) {
          raceResult = await new Promise((resolve) => {
            const stagger = setTimeout(() => resolve({ kind: "stagger" }), 200);
            for (const p of inFlight) {
              void p.then((outcome) => {
                clearTimeout(stagger);
                resolve({ kind: "attempt", attempt: p, outcome });
              });
            }
          });
          if (raceResult.kind === "stagger") {
            if (nextIndex < addresses.length && !attemptAbort.signal.aborted) {
              launchNext();
            }
            continue;
          }
        } else {
          raceResult = await Promise.race(
            [...inFlight].map((attempt) =>
              attempt.then((outcome) => ({ kind: "attempt" as const, attempt, outcome })),
            ),
          );
        }

        inFlight.delete(raceResult.attempt);
        if (raceResult.outcome.ok) {
          winner = raceResult.outcome.transport;
          break;
        }
        lastError = raceResult.outcome.error;
        if (nextIndex < addresses.length && !attemptAbort.signal.aborted) {
          launchNext();
        }
      }
    } finally {
      clearTimeout(deadlineTimer);
      signal?.removeEventListener("abort", onParentAbort);
      attemptAbort.abort();
      for (const attempt of allAttempts) {
        const outcome = await attempt;
        if (outcome.ok && outcome.transport !== winner) {
          outcome.transport.dispose();
        }
      }
    }

    if (winner) return winner;
    if (signal?.aborted) {
      throw new Error("CultMesh QUIC connect aborted.");
    }
    throw lastError ?? new Error(`CultMesh QUIC handshake with '${endpointUri}' failed.`);
  }

  private connectSingleAddress(
    runtime: CultMeshQuicNativeRuntime,
    endpointUri: string,
    serverName: string,
    port: number,
    resolved: ResolvedSocketTarget,
    expectedPeerId: Uint8Array | null,
    trustMode: number,
    allowListPeerIds: readonly Uint8Array[],
    target: CultMeshRealtimeTarget,
    routeGeneration: string,
    signal?: AbortSignal,
  ): Promise<CultMeshQuicRealtimeTransport> {
    if (signal?.aborted) {
      void runtime.release();
      return Promise.reject(new Error("CultMesh QUIC connect aborted."));
    }
    const bindAddr = resolved.family === 6 ? "[::]:0" : "0.0.0.0:0";
    const remoteAddr = formatSocketAddress(resolved.address, resolved.family, port);
    const identity = this.options.clientIdentity ?? generateQuicRpkIdentity();

    let endpointId: bigint;
    let connectionId: bigint;
    try {
      ({ endpointId } = runtime.endpointOpen(
        bindAddr,
        identity.seed,
        CULTNET_QUIC_ENDPOINT_CLIENT_ONLY,
        trustMode,
        allowListPeerIds,
        this.applicationProtocol,
      ));
    } catch (error) {
      void runtime.release();
      return Promise.reject(error instanceof Error ? error : new Error(String(error)));
    }

    try {
      connectionId = runtime.connectionOpen(endpointId, remoteAddr, serverName, expectedPeerId);
    } catch (error) {
      runtime.endpointClose(endpointId);
      void runtime.release();
      return Promise.reject(error instanceof Error ? error : new Error(String(error)));
    }

    const validateRemotePeer = this.options.validateRemotePeer;
    const handshakeTimeoutMs = this.handshakeTimeoutMs;

    return new Promise<CultMeshQuicRealtimeTransport>((resolve, reject) => {
      let settled = false;

      const fail = (error: Error): void => {
        if (settled) return;
        settled = true;
        clearTimeout(timer);
        signal?.removeEventListener("abort", onAbort);
        runtime.offConnectionEvent(connectionId);
        runtime.connectionClose(connectionId, CULTMESH_REALTIME_CONNECTION_CLOSE_CODE, "connect failed");
        runtime.endpointClose(endpointId);
        void runtime.release();
        reject(error);
      };

      const succeed = (transport: CultMeshQuicRealtimeTransport): void => {
        if (settled) return;
        settled = true;
        clearTimeout(timer);
        signal?.removeEventListener("abort", onAbort);
        resolve(transport);
      };

      if (signal?.aborted) {
        fail(new Error("CultMesh QUIC connect aborted."));
        return;
      }

      const timer = setTimeout(
        () => fail(new Error(`CultMesh QUIC handshake with '${endpointUri}' timed out.`)),
        handshakeTimeoutMs,
      );
      const onAbort = (): void => fail(new Error("CultMesh QUIC connect aborted."));
      signal?.addEventListener("abort", onAbort, { once: true });

      const transport = new CultMeshQuicRealtimeTransport(
        endpointUri,
        runtime,
        connectionId,
        target,
        routeGeneration,
        "",
        endpointId,
      );

      const onFault = (error: Error): void => {
        if (!settled) {
          fail(error);
          return;
        }
        transport.fault(error);
      };

      runtime.onConnectionEvent(
        connectionId,
        (event) => {
          if (!settled && event.type === CULTNET_QUIC_EVENT_CONNECTION_SHUTDOWN) {
            const reason = Buffer.from(event.payload).toString("utf8");
            fail(new Error(`CultMesh QUIC connection closed during handshake: ${reason || event.code}`));
            return;
          }
          if (!settled && event.type === CULTNET_QUIC_EVENT_CONNECTION_CONNECTED) {
            const remotePeerIdHex = peerIdToHex(event.peerId);
            if (validateRemotePeer && !validateRemotePeer(target, remotePeerIdHex)) {
              fail(
                new Error(
                  `Remote QUIC peer '${remotePeerIdHex}' for '${target.authorityRuntimeId}' was rejected by validateRemotePeer.`,
                ),
              );
              return;
            }
            transport.setRemotePeerIdHex(remotePeerIdHex);
            succeed(transport);
            return;
          }
          transport.handleConnectionEvent(event);
        },
        onFault,
      );
    });
  }
}

interface InboundStreamState {
  kind: number | undefined;
  buffer: Buffer;
  framesDelivered: number;
  finished: boolean;
}

function buildStreamPacket(includeKind: boolean, kind: number, encodedFrame: Uint8Array): Uint8Array {
  const prefixBytes = includeKind ? 5 : 4;
  const packet = Buffer.allocUnsafe(prefixBytes + encodedFrame.length);
  let offset = 0;
  if (includeKind) {
    packet[0] = kind;
    offset = 1;
  }
  packet.writeInt32LE(encodedFrame.length, offset);
  Buffer.from(encodedFrame.buffer, encodedFrame.byteOffset, encodedFrame.byteLength).copy(packet, offset + 4);
  return packet;
}

/**
 * `CultMeshQuicRealtimeTransport`, over `cultnet_quic` (`quinn` + RFC 7250 RPK
 * + RFC 9221 datagrams). `transportId` is `"quinn-quic-realtime"`.
 */
export class CultMeshQuicRealtimeTransport implements CultMeshRealtimeTransport {
  readonly transportId = "quinn-quic-realtime";
  readonly endpoint: string;

  private readonly runtime: CultMeshQuicNativeRuntime;
  private readonly connectionId: bigint;
  private readonly target: CultMeshRealtimeTarget;
  private readonly routeGeneration: string;
  private readonly ownedEndpointId: bigint | undefined;
  private remotePeerIdHexValue: string;
  /** Serializes writes to the reliable-ordered outbound stream: each send chains onto this tail. */
  private reliableSendTail: Promise<void> = Promise.resolve();
  /** Peer-opened stream id to its framing parser state, pruned on `STREAM_CLOSED`. */
  private readonly streams = new Map<bigint, InboundStreamState>();
  private static readonly MAX_TRACKED_GENERATIONS = 8192;
  private static readonly BACKPRESSURE_TIMEOUT_MS = 5000;
  /** Generation staleness filter: the newest `(channel, body)` generation delivered so far (LRU-bounded). */
  private readonly latestGenerations = new Map<string, LatestGeneration>();
  /** Inbound frame queue: bounded to one pending latest-only frame per key. */
  private readonly inbox = new CultMeshRealtimeInbox<CultMeshRealtimeFrame>();
  private reliableOutboundStreamId: bigint | undefined;
  private disposed = false;
  private terminalError: Error | undefined;
  private readonly disposalHandlers = new Set<() => void>();

  constructor(
    endpoint: string,
    runtime: CultMeshQuicNativeRuntime,
    connectionId: bigint,
    target: CultMeshRealtimeTarget,
    routeGeneration: string,
    remotePeerIdHex = "",
    ownedEndpointId?: bigint,
  ) {
    this.endpoint = endpoint;
    this.runtime = runtime;
    this.connectionId = connectionId;
    this.target = target;
    this.routeGeneration = routeGeneration ?? "";
    this.remotePeerIdHexValue = remotePeerIdHex;
    this.ownedEndpointId = ownedEndpointId;
  }

  /** Lowercase 64-hex RFC 7250 RPK peer identity authenticated for the remote peer. */
  get remotePeerIdHex(): string {
    return this.remotePeerIdHexValue;
  }

  /** @internal Populated once `CONNECTION_CONNECTED` completes on client connections. */
  setRemotePeerIdHex(peerIdHex: string): void {
    this.remotePeerIdHexValue = peerIdHex;
  }

  isVerifiedFor(
    verseId: string,
    authorityRuntimeId: string,
    protocolId: string,
    routeGeneration: string,
  ): boolean {
    return (
      this.target.verseId === verseId &&
      this.target.authorityRuntimeId === authorityRuntimeId &&
      CULTMESH_REALTIME_STATE_PROTOCOL_ID === protocolId &&
      this.routeGeneration === routeGeneration
    );
  }

  /** Number of peer-opened streams still tracked. Test-visible: proves `STREAM_CLOSED` prunes `streams`. */
  get trackedStreamCount(): number {
    return this.streams.size;
  }

  async sendFrame(frame: CultMeshRealtimeFrame): Promise<void> {
    if (this.disposed) throw new Error("CultMesh QUIC realtime transport is disposed.");
    return this.sendEncodedFrame(frame.delivery, encodeRealtimeFrame(frame));
  }

  /**
   * @internal The primitive `sendFrame` itself calls, after encoding. Exposed
   * so callers that already hold encoded bytes (`CultMeshQuicRealtimeProvider.broadcast`
   * and `CultMeshQuicRealtimeProviderOutbox`) send without re-encoding per peer.
   */
  async sendEncodedFrame(
    delivery: "reliable-ordered" | "latest-only" | "unreliable",
    encoded: Uint8Array,
  ): Promise<void> {
    if (this.disposed) throw new Error("CultMesh QUIC realtime transport is disposed.");
    if (delivery === "unreliable") {
      const maxDatagramSize = this.runtime.connectionMaxDatagramSize(this.connectionId);
      if (encoded.length > maxDatagramSize) {
        throw new RangeError(
          `Unreliable realtime frame (${encoded.length} bytes) exceeds QUIC MaxDatagramSize (${maxDatagramSize} bytes).`,
        );
      }
      this.runtime.connectionSendDatagram(this.connectionId, encoded);
      return;
    }

    if (delivery === "reliable-ordered") {
      const send = this.reliableSendTail.then(async () => {
        if (this.disposed) {
          throw this.terminalError ?? new Error("CultMesh QUIC realtime transport is disposed.");
        }
        if (this.reliableOutboundStreamId === undefined) {
          const streamId = this.runtime.streamOpen(this.connectionId, false);
          const packet = buildStreamPacket(true, CULTMESH_REALTIME_RELIABLE_STREAM, encoded);
          try {
            await this.sendOnStream(streamId, packet, false);
          } catch (error) {
            if (!this.disposed && !this.runtime.isClosed) {
              try {
                this.runtime.streamClose(streamId, CULTMESH_REALTIME_STREAM_ABORT_CODE);
              } catch {
                // Best-effort cleanup.
              }
            }
            throw error;
          }
          this.reliableOutboundStreamId = streamId;
        } else {
          const packet = buildStreamPacket(false, 0, encoded);
          await this.sendOnStream(this.reliableOutboundStreamId, packet, false);
        }
      });
      // Advance the tail even if this send rejects so later queued sends are not blocked.
      this.reliableSendTail = send.catch(() => {});
      return send;
    }

    // latest-only: a fresh unidirectional stream per send, ending with FIN.
    const streamId = this.runtime.streamOpen(this.connectionId, false);
    const packet = buildStreamPacket(true, CULTMESH_REALTIME_LATEST_ONLY_STREAM, encoded);
    try {
      await this.sendOnStream(streamId, packet, true);
    } catch (error) {
      if (!this.disposed && !this.runtime.isClosed) {
        try {
          this.runtime.streamClose(streamId, CULTMESH_REALTIME_STREAM_ABORT_CODE);
        } catch {
          // Best-effort cleanup.
        }
      }
      throw error;
    }
  }

  private async sendOnStream(streamId: bigint, packet: Uint8Array, fin: boolean): Promise<void> {
    const deadline = Date.now() + CultMeshQuicRealtimeTransport.BACKPRESSURE_TIMEOUT_MS;
    for (;;) {
      if (this.disposed || this.runtime.isClosed) {
        throw this.terminalError ?? new Error("CultMesh QUIC realtime transport is disposed.");
      }
      const status = this.runtime.streamSend(streamId, packet, fin);
      if (status === CULTNET_QUIC_OK) return;
      if (status === CULTNET_QUIC_ERR_BACKPRESSURE) {
        if (Date.now() >= deadline) {
          const error = new Error("CultMesh QUIC stream send timed out under peer backpressure.");
          this.fault(error);
          throw error;
        }
        await new Promise((resolve) => setTimeout(resolve, 2));
        continue;
      }
      throw new Error(`CultMesh QUIC stream send returned unexpected status ${status}.`);
    }
  }

  async receiveFrame(signal?: AbortSignal): Promise<CultMeshRealtimeFrame> {
    return this.inbox.receive(signal);
  }

  /** Registers a handler invoked once, when this transport becomes unusable. */
  onDisposed(handler: () => void): void {
    if (this.disposed) {
      handler();
      return;
    }
    this.disposalHandlers.add(handler);
  }

  dispose(): void {
    this.cleanup(undefined, true);
  }

  /**
   * @internal Called when the native runtime faults this connection mid-dispatch
   * (a malformed frame, a stream-kind mismatch, truncation, or non-zero
   * STREAM_CLOSED).
   */
  fault(error: Error): void {
    this.cleanup(error, true);
  }

  private cleanup(error?: Error, closeConnection = true): void {
    if (this.disposed) return;
    this.disposed = true;
    this.terminalError = error;
    this.runtime.offConnectionEvent(this.connectionId);
    this.streams.clear();
    if (closeConnection && !this.runtime.isClosed) {
      if (this.reliableOutboundStreamId !== undefined) {
        try {
          this.runtime.streamClose(this.reliableOutboundStreamId, 0n);
        } catch {
          // Best-effort: the stream or connection may already be gone.
        }
      }
      try {
        this.runtime.connectionClose(
          this.connectionId,
          CULTMESH_REALTIME_CONNECTION_CLOSE_CODE,
          error ? "faulted" : "disposed",
        );
      } catch {
        // Best-effort: the connection may already be gone.
      }
    }
    if (this.ownedEndpointId !== undefined && !this.runtime.isClosed) {
      try {
        this.runtime.endpointClose(this.ownedEndpointId);
      } catch {
        // Best-effort: the endpoint may already be gone.
      }
    }
    const rejection = error ?? new Error("CultMesh QUIC realtime transport is disposed.");
    this.inbox.complete(rejection);
    void this.runtime.release();
    const handlers = [...this.disposalHandlers];
    this.disposalHandlers.clear();
    for (const handler of handlers) {
      try {
        handler();
      } catch (handlerError) {
        // eslint-disable-next-line no-console
        console.error("CultMesh QUIC realtime transport onDisposed handler threw:", handlerError);
      }
    }
  }

  /** @internal Routed here by the connector's or provider's connection-event registration. */
  handleConnectionEvent(event: CultMeshQuicNativeEvent): void {
    switch (event.type) {
      case CULTNET_QUIC_EVENT_STREAM_OPENED:
        this.streams.set(event.streamId, {
          kind: undefined,
          buffer: Buffer.alloc(0),
          framesDelivered: 0,
          finished: false,
        });
        return;
      case CULTNET_QUIC_EVENT_STREAM_DATA:
        this.onStreamData(event);
        return;
      case CULTNET_QUIC_EVENT_STREAM_CLOSED:
        this.onStreamClosed(event);
        return;
      case CULTNET_QUIC_EVENT_DATAGRAM_RECEIVED:
        this.onDatagramReceived(event);
        return;
      case CULTNET_QUIC_EVENT_CONNECTION_SHUTDOWN:
        this.cleanup(new Error("CultMesh QUIC connection was closed by the remote peer."), false);
        return;
      default:
        return;
    }
  }

  private onStreamData(event: CultMeshQuicNativeEvent): void {
    const state = this.streams.get(event.streamId);
    if (!state) return;

    if (event.payload.length > 0) {
      const chunk = Buffer.from(event.payload.buffer, event.payload.byteOffset, event.payload.byteLength);
      state.buffer = state.buffer.length === 0 ? chunk : Buffer.concat([state.buffer, chunk]);
    }

    if (!state.finished) {
      if (state.kind === undefined) {
        if (state.buffer.length >= 1) {
          const kind = state.buffer[0];
          if (kind !== CULTMESH_REALTIME_RELIABLE_STREAM && kind !== CULTMESH_REALTIME_LATEST_ONLY_STREAM) {
            throw new Error(`Unknown CultMesh QUIC stream kind ${kind}.`);
          }
          state.kind = kind;
          state.buffer = state.buffer.subarray(1);
        }
      }

      if (state.kind !== undefined) {
        for (;;) {
          if (state.buffer.length < 4) break;
          const length = state.buffer.readInt32LE(0);
          if (length <= 0 || length > CULTMESH_REALTIME_MAX_ENCODED_FRAME_BYTES) {
            throw new Error("Realtime QUIC frame length is invalid.");
          }
          if (state.buffer.length < 4 + length) break;
          const encodedFrame = state.buffer.subarray(4, 4 + length);
          state.buffer = state.buffer.subarray(4 + length);

          const frame = decodeRealtimeFrame(encodedFrame);
          if (state.kind === CULTMESH_REALTIME_RELIABLE_STREAM && frame.delivery !== "reliable-ordered") {
            throw new Error("Reliable QUIC stream carried incompatible delivery semantics.");
          }
          if (state.kind === CULTMESH_REALTIME_LATEST_ONLY_STREAM && frame.delivery !== "latest-only") {
            throw new Error("Latest-only QUIC stream carried incompatible delivery semantics.");
          }
          state.framesDelivered += 1;
          this.publishReceived(frame);

          if (state.kind === CULTMESH_REALTIME_LATEST_ONLY_STREAM) {
            state.finished = true;
            if (!this.disposed && !this.runtime.isClosed) {
              try {
                this.runtime.streamClose(event.streamId, 0n);
              } catch {
                // Best-effort: peer may have already sent FIN.
              }
            }
            break;
          }
        }
      }
    }

    const fin = (event.flags & CULTNET_QUIC_FLAG_FIN) !== 0;
    if (fin) {
      if (!state.finished) {
        if (state.kind === undefined && state.buffer.length === 0) {
          throw new Error("QUIC stream ended before its stream kind byte arrived.");
        }
        if (state.buffer.length > 0 || (state.kind === CULTMESH_REALTIME_LATEST_ONLY_STREAM && state.framesDelivered === 0)) {
          throw new Error("QUIC stream ended before its frame was complete.");
        }
      }
      state.finished = true;
    }
  }

  private onStreamClosed(event: CultMeshQuicNativeEvent): void {
    const state = this.streams.get(event.streamId);
    this.streams.delete(event.streamId);
    if (event.code !== 0n) {
      throw new Error(`CultMesh QUIC stream ${event.streamId} closed with error code ${event.code}.`);
    }
    if (state && !state.finished && state.buffer.length > 0) {
      throw new Error("QUIC stream ended before its frame was complete.");
    }
  }

  private onDatagramReceived(event: CultMeshQuicNativeEvent): void {
    const frame = decodeRealtimeFrame(event.payload);
    if (frame.delivery !== "unreliable") {
      throw new Error("QUIC datagram carried incompatible delivery semantics.");
    }
    this.publishReceived(frame);
  }

  private publishReceived(frame: CultMeshRealtimeFrame): void {
    if (frame.delivery === "latest-only") {
      const key = frameRetentionKey(frame.channelId, frame.bodyId);
      const candidate: LatestGeneration = { producerEpoch: frame.producerEpoch, sequence: frame.sequence };
      const current = this.latestGenerations.get(key);
      if (current && compareGeneration(candidate, current) <= 0) {
        return;
      }
      if (this.latestGenerations.has(key)) {
        this.latestGenerations.delete(key);
      } else if (this.latestGenerations.size >= CultMeshQuicRealtimeTransport.MAX_TRACKED_GENERATIONS) {
        const oldestKey = this.latestGenerations.keys().next().value;
        if (oldestKey !== undefined) this.latestGenerations.delete(oldestKey);
      }
      this.latestGenerations.set(key, candidate);
      this.inbox.publish(frame, key);
      return;
    }
    if (frame.delivery === "unreliable") {
      this.inbox.publish(frame, undefined, "drop-oldest");
      return;
    }
    if (!this.inbox.publish(frame, undefined, "reject")) {
      this.fault(new Error("CultMesh reliable-ordered receive queue exceeded maximum capacity."));
    }
  }
}

interface OutboxEntry {
  readonly frame: CultMeshRealtimeFrame;
  readonly encoded: Uint8Array;
}

class CultMeshQuicRealtimeProviderOutbox {
  private readonly inbox = new CultMeshRealtimeInbox<OutboxEntry>();
  private readonly latestGenerations = new Map<string, LatestGeneration>();
  private readonly transport: CultMeshQuicRealtimeTransport;
  private readonly onSendFailure: (error: Error) => void;
  private pumping = false;
  private disposed = false;

  constructor(transport: CultMeshQuicRealtimeTransport, onSendFailure: (error: Error) => void) {
    this.transport = transport;
    this.onSendFailure = onSendFailure;
  }

  publish(frame: CultMeshRealtimeFrame, encoded: Uint8Array): void {
    if (this.disposed) return;
    const key = frameRetentionKey(frame.channelId, frame.bodyId);
    const candidate: LatestGeneration = { producerEpoch: frame.producerEpoch, sequence: frame.sequence };
    const current = this.latestGenerations.get(key);
    if (current && compareGeneration(candidate, current) <= 0) {
      return;
    }
    if (this.latestGenerations.has(key)) {
      this.latestGenerations.delete(key);
    } else if (this.latestGenerations.size >= 8192) {
      const oldestKey = this.latestGenerations.keys().next().value;
      if (oldestKey !== undefined) this.latestGenerations.delete(oldestKey);
    }
    this.latestGenerations.set(key, candidate);
    this.inbox.publish({ frame, encoded }, key);
    if (!this.pumping) void this.pump();
  }

  dispose(): void {
    this.disposed = true;
    this.inbox.complete();
  }

  private async pump(): Promise<void> {
    this.pumping = true;
    try {
      for (;;) {
        if (this.disposed) return;
        let entry: OutboxEntry;
        try {
          entry = await this.inbox.receive();
        } catch {
          return;
        }
        try {
          await this.transport.sendEncodedFrame("latest-only", entry.encoded);
        } catch (error) {
          this.dispose();
          this.onSendFailure(error instanceof Error ? error : new Error(String(error)));
          return;
        }
      }
    } finally {
      this.pumping = false;
    }
  }
}

/** Stable placeholder target for a provider's accepted peer connections: `isVerifiedFor` is a consumer-side concept the provider never calls. */
const CULTMESH_PROVIDER_PEER_TARGET: CultMeshRealtimeTarget = { verseId: "", authorityRuntimeId: "" };

/** Client RPK trust mode for `CultMeshQuicRealtimeProvider`. */
export type CultMeshQuicProviderClientTrust = "allow-any-rpk" | "allow-list";

/** Configures a `CultMeshQuicRealtimeProvider` listener. */
export interface CultMeshQuicRealtimeProviderOptions {
  readonly host: string;
  readonly port: number;
  /** Server RFC 7250 Ed25519 RPK identity. Generates an ephemeral identity when omitted. */
  readonly serverIdentity?: CultMeshQuicRpkIdentity;
  /** Client RPK trust mode. Defaults to `"allow-list"` (fail-closed empty allowlist unless peers or `"allow-any-rpk"` are configured). */
  readonly clientTrust?: CultMeshQuicProviderClientTrust;
  /** Allowed client peer ids (64-hex) when `clientTrust` is `"allow-list"`. */
  readonly allowedClientPeerIds?: readonly string[];
  /** Application protocol negotiated during TLS 1.3. Defaults to `"cultmesh-state-v1"`. */
  readonly applicationProtocol?: string;
  readonly handshakeTimeoutMs?: number;
  readonly advertisedHost?: string;
  readonly acceptClientFrames?: boolean;
  readonly maxConnections?: number;
  /** Maximum distinct `(channelId, bodyId)` `latest-only` keys retained for late joiners (LRU-evicted). Defaults to `4096`. */
  readonly maxRetainedKeys?: number;
  /** Maximum unkeyed frames queued in the fan-in inbox (`receive()`). Defaults to `1024`. */
  readonly maxReceiveQueueFrames?: number;
}

/**
 * The StreamPixels role: a TypeScript listener that broadcasts with an
 * explicit delivery mode and cannot be backpressured by a slow consumer.
 * Rule for rule, this is `CultMeshQuicRealtimeServer` (`CultMeshQuicRealtimeTransport.cs`).
 */
export class CultMeshQuicRealtimeProvider {
  /** `cultmesh-state+quic://<host>:<boundPort>?peer-id=<lowercase-64-hex>`. */
  readonly advertisedEndpoint: string;
  /** Lowercase 64-hex Ed25519 RPK peer identity of this listener. */
  readonly localPeerIdHex: string;

  private readonly runtime: CultMeshQuicNativeRuntime;
  private readonly endpointId: bigint;
  private readonly peers = new Set<CultMeshQuicRealtimeTransport>();
  private readonly outboxes = new Map<CultMeshQuicRealtimeTransport, CultMeshQuicRealtimeProviderOutbox>();
  private readonly retained = new Map<string, { frame: CultMeshRealtimeFrame; encoded: Uint8Array; generation: LatestGeneration }>();
  private readonly received: CultMeshRealtimeInbox<CultMeshRealtimeFrame>;
  private readonly acceptClientFrames: boolean;
  private readonly maxConnections: number;
  private readonly maxRetainedKeys: number;
  private disposed = false;

  private constructor(
    runtime: CultMeshQuicNativeRuntime,
    endpointId: bigint,
    advertisedEndpoint: string,
    localPeerIdHex: string,
    acceptClientFrames: boolean,
    maxConnections: number,
    maxRetainedKeys: number,
    maxReceiveQueueFrames: number,
  ) {
    this.runtime = runtime;
    this.endpointId = endpointId;
    this.advertisedEndpoint = advertisedEndpoint;
    this.localPeerIdHex = localPeerIdHex;
    this.acceptClientFrames = acceptClientFrames;
    this.maxConnections = maxConnections;
    this.maxRetainedKeys = maxRetainedKeys;
    this.received = new CultMeshRealtimeInbox<CultMeshRealtimeFrame>(maxReceiveQueueFrames);
  }

  /** Number of currently accepted peer connections. */
  get connectionCount(): number {
    return this.peers.size;
  }

  /** Frames fanned in from peers but not yet drained by `receive()`. Test-visible: proves the fan-in queue is bounded. */
  get receiveQueueSize(): number {
    return this.received.size;
  }

  /** Number of `latest-only` keys currently retained for late joiners. */
  get retainedCount(): number {
    return this.retained.size;
  }

  /** Removes a retained `latest-only` entry so stale keys no longer replay to late joiners. */
  removeRetained(channelId: string, bodyId: string): boolean {
    return this.retained.delete(frameRetentionKey(channelId, bodyId));
  }

  static async listen(options: CultMeshQuicRealtimeProviderOptions): Promise<CultMeshQuicRealtimeProvider> {
    if (
      "serverCertificate" in (options as unknown as Record<string, unknown>) &&
      (options as unknown as Record<string, unknown>).serverCertificate !== undefined
    ) {
      throw new Error(
        "Legacy X.509 'serverCertificate' is not supported; pass RFC 7250 RPK 'serverIdentity' (or omit for an ephemeral identity).",
      );
    }

    const applicationProtocol = options.applicationProtocol ?? CULTMESH_REALTIME_ALPN;
    if (applicationProtocol.trim().length === 0) {
      throw new Error("QUIC applicationProtocol is required.");
    }
    const maxRetainedKeys = options.maxRetainedKeys ?? 4096;
    if (!Number.isInteger(maxRetainedKeys) || maxRetainedKeys < 0) {
      throw new RangeError(`maxRetainedKeys must be a non-negative integer, got ${maxRetainedKeys}.`);
    }
    const maxReceiveQueueFrames = options.maxReceiveQueueFrames ?? 1024;
    if (!Number.isInteger(maxReceiveQueueFrames) || maxReceiveQueueFrames <= 0) {
      throw new RangeError(`maxReceiveQueueFrames must be a positive integer, got ${maxReceiveQueueFrames}.`);
    }
    const clientTrust = options.clientTrust ?? "allow-list";
    const allowListBytes = (options.allowedClientPeerIds ?? []).map((hex) => parsePeerIdHex(hex));
    const trustMode = clientTrust === "allow-list" ? CULTNET_QUIC_TRUST_ALLOW_LIST : CULTNET_QUIC_TRUST_ALLOW_ANY_RPK;

    const bindHost = options.host && options.host.length > 0 ? unbracketHost(options.host) : "127.0.0.1";
    const advertisedHost =
      options.advertisedHost && options.advertisedHost.length > 0
        ? unbracketHost(options.advertisedHost)
        : bindHost;
    const bindAddr = `${formatEndpointHost(bindHost)}:${options.port}`;

    const runtime = await CultMeshQuicNativeRuntime.open();
    let endpointId: bigint;
    let boundPort: number;
    let identity: CultMeshQuicRpkIdentity;
    try {
      identity = options.serverIdentity ?? generateQuicRpkIdentity();
      ({ endpointId, boundPort } = runtime.endpointOpen(
        bindAddr,
        identity.seed,
        CULTNET_QUIC_ENDPOINT_ENABLE_SERVER,
        trustMode,
        allowListBytes,
        applicationProtocol,
      ));
    } catch (error) {
      await runtime.release();
      throw error;
    }

    const advertisedEndpoint = `${CULTMESH_QUIC_REALTIME_SCHEME}://${formatEndpointHost(advertisedHost)}:${boundPort}?peer-id=${identity.peerIdHex}`;
    const provider = new CultMeshQuicRealtimeProvider(
      runtime,
      endpointId,
      advertisedEndpoint,
      identity.peerIdHex,
      options.acceptClientFrames ?? true,
      options.maxConnections ?? 1024,
      maxRetainedKeys,
      maxReceiveQueueFrames,
    );
    runtime.onEndpointEvent(endpointId, (event) => {
      if (event.type === CULTNET_QUIC_EVENT_CONNECTION_ACCEPTED) {
        provider.acceptConnection(event.connectionId, event.peerId);
      }
    });
    return provider;
  }

  /**
   * `BroadcastAsync`: `latest-only` enqueues into each peer's outbox and returns
   * immediately (retaining the newest generation for late joiners);
   * `reliable-ordered` awaits every peer's stream enqueue (or eviction);
   * `unreliable` sends RFC 9221 datagrams per peer without retaining.
   */
  async broadcast(frame: CultMeshRealtimeFrame): Promise<void> {
    if (this.disposed) throw new Error("CultMesh QUIC realtime provider is disposed.");
    const encoded = encodeRealtimeFrame(frame);
    if (frame.delivery === "latest-only") {
      const key = frameRetentionKey(frame.channelId, frame.bodyId);
      const current = this.retained.get(key);
      const candidate: LatestGeneration = { producerEpoch: frame.producerEpoch, sequence: frame.sequence };
      if ((!current || compareGeneration(candidate, current.generation) > 0) && this.maxRetainedKeys > 0) {
        if (this.retained.has(key)) {
          this.retained.delete(key);
        } else if (this.retained.size >= this.maxRetainedKeys) {
          const oldestKey = this.retained.keys().next().value;
          if (oldestKey !== undefined) this.retained.delete(oldestKey);
        }
        this.retained.set(key, { frame, encoded, generation: candidate });
      }
      for (const outbox of this.outboxes.values()) outbox.publish(frame, encoded);
      return;
    }

    if (frame.delivery === "unreliable") {
      let sizeError: RangeError | undefined;
      const sends = [...this.peers].map(async (transport) => {
        try {
          await transport.sendEncodedFrame("unreliable", encoded);
        } catch (error) {
          if (error instanceof RangeError) {
            sizeError ??= error;
            return;
          }
          transport.dispose();
        }
      });
      if (sends.length > 0) await Promise.allSettled(sends);
      if (sizeError) throw sizeError;
      return;
    }

    const sends = [...this.peers].map(async (transport) => {
      try {
        await transport.sendEncodedFrame("reliable-ordered", encoded);
      } catch {
        transport.dispose();
      }
    });
    if (sends.length > 0) await Promise.allSettled(sends);
  }

  /** The next client-originated frame, fanned in from every accepted peer. */
  async receive(signal?: AbortSignal): Promise<CultMeshRealtimeFrame> {
    if (!this.acceptClientFrames) {
      throw new Error(
        "CultMesh QUIC realtime provider is publish-only (acceptClientFrames: false); it never accepts client frames.",
      );
    }
    return this.received.receive(signal);
  }

  dispose(): void {
    if (this.disposed) return;
    this.disposed = true;
    try {
      this.runtime.endpointClose(this.endpointId);
    } catch {
      // Best-effort: the endpoint may already be gone.
    }
    for (const transport of [...this.peers]) transport.dispose();
    this.received.complete(new Error("CultMesh QUIC realtime provider is disposed."));
    void this.runtime.release();
  }

  private async pumpReceivedFrom(transport: CultMeshQuicRealtimeTransport): Promise<void> {
    for (;;) {
      let frame: CultMeshRealtimeFrame;
      try {
        frame = await transport.receiveFrame();
      } catch {
        return;
      }
      if (frame.delivery === "latest-only") {
        this.received.publish(frame, frameRetentionKey(frame.channelId, frame.bodyId));
      } else if (frame.delivery === "unreliable") {
        this.received.publish(frame, undefined, "drop-oldest");
      } else {
        const cap = this.received.reliableCapacity;
        const perPeerCap =
          this.peers.size <= 1
            ? Math.max(16, cap - Math.min(256, Math.max(64, Math.floor(cap / 4))))
            : Math.min(256, Math.max(16, Math.floor(cap / this.peers.size)));
        if (!this.received.publish(frame, undefined, "reject", transport, perPeerCap)) {
          transport.fault(new Error("CultMesh reliable-ordered peer receive share exceeded."));
          return;
        }
      }
    }
  }

  /**
   * Handles `CONNECTION_ACCEPTED` synchronously: Quinn only emits
   * `CONNECTION_ACCEPTED` after TLS 1.3 RPK + ALPN completes, so the peer is
   * immediately authenticated and attached with its retained state seeded.
   */
  private acceptConnection(connectionId: bigint, peerId: Uint8Array): void {
    if (this.disposed) {
      this.runtime.connectionClose(connectionId, CULTMESH_REALTIME_CONNECTION_CLOSE_CODE, "provider disposed");
      return;
    }
    if (this.peers.size >= this.maxConnections) {
      this.runtime.connectionClose(connectionId, CULTMESH_REALTIME_CONNECTION_CLOSE_CODE, "max connections exceeded");
      return;
    }

    const remotePeerIdHex = peerIdToHex(peerId);
    const transport = new CultMeshQuicRealtimeTransport(
      `quic-peer-${connectionId}`,
      this.runtime.retain(),
      connectionId,
      CULTMESH_PROVIDER_PEER_TARGET,
      "",
      remotePeerIdHex,
    );

    transport.onDisposed(() => {
      this.peers.delete(transport);
      this.outboxes.get(transport)?.dispose();
      this.outboxes.delete(transport);
    });

    const outbox = new CultMeshQuicRealtimeProviderOutbox(transport, () => transport.dispose());
    for (const { frame, encoded } of this.retained.values()) outbox.publish(frame, encoded);
    this.outboxes.set(transport, outbox);
    this.peers.add(transport);

    this.runtime.onConnectionEvent(
      connectionId,
      (event) => {
        if (
          !this.acceptClientFrames &&
          (event.type === CULTNET_QUIC_EVENT_STREAM_OPENED || event.type === CULTNET_QUIC_EVENT_DATAGRAM_RECEIVED)
        ) {
          throw new Error(
            "CultMesh QUIC provider is publish-only (acceptClientFrames: false); it does not accept inbound frames from peers.",
          );
        }
        transport.handleConnectionEvent(event);
      },
      (error) => transport.fault(error),
    );

    if (this.acceptClientFrames) void this.pumpReceivedFrom(transport);
  }
}

/** `CultMeshStaticRealtimeLookupSource`: an array of pre-resolved Verse descriptors. */
export class CultMeshStaticRealtimeLookupSource implements ICultMeshRealtimeLookupSource {
  private readonly verses: readonly CultMeshVerseDescriptorMessage[];

  constructor(verses: readonly CultMeshVerseDescriptorMessage[]) {
    this.verses = verses;
  }

  async resolve(target: CultMeshRealtimeTarget): Promise<CultMeshVerseDescriptorMessage[]> {
    return this.verses.filter((verse) => verse.verseId === target.verseId);
  }
}

/** Options for `CultMeshQuicRealtimeSessionManager`. */
export interface CultMeshQuicRealtimeSessionManagerOptions {
  readonly lookupSource: ICultMeshRealtimeLookupSource;
  readonly trust: CultMeshAuthorityTrustPolicy;
  readonly connectors: readonly CultMeshRealtimeTransportConnector[];
  readonly maxRacedCandidates?: number;
}

/**
 * Binds an advertised route to a connected, authority-verified realtime
 * transport. Rule for rule, this is `CultMeshSessionManager`'s realtime path
 * in the C# reference (`ConnectRealtimeAsync`).
 */
export class CultMeshQuicRealtimeSessionManager {
  private readonly options: CultMeshQuicRealtimeSessionManagerOptions;
  private readonly sessions = new Map<string, CultMeshRealtimeTransport>();
  private readonly connecting = new Map<string, Promise<CultMeshRealtimeTransport>>();
  private readonly dialAborts = new Map<string, AbortController>();
  private disposed = false;

  constructor(options: CultMeshQuicRealtimeSessionManagerOptions) {
    if (options.connectors.length === 0) {
      throw new Error("CultMeshQuicRealtimeSessionManager requires at least one realtime connector.");
    }
    if ((options.maxRacedCandidates ?? 2) <= 0) {
      throw new Error("maxRacedCandidates must be positive.");
    }
    this.options = options;
  }

  private sessionKey(target: CultMeshRealtimeTarget): string {
    return target.verseId + "\u001f" + target.authorityRuntimeId;
  }

  async connect(target: CultMeshRealtimeTarget): Promise<CultMeshRealtimeTransport> {
    if (this.disposed) throw new Error("CultMeshQuicRealtimeSessionManager is disposed.");
    const key = this.sessionKey(target);
    const existing = this.sessions.get(key);
    if (existing) return existing;

    const inFlight = this.connecting.get(key);
    if (inFlight) return inFlight;

    const controller = new AbortController();
    this.dialAborts.set(key, controller);
    const attempt = this.connectOwnedAsync(key, target, controller.signal).finally(() => {
      this.connecting.delete(key);
      if (this.dialAborts.get(key) === controller) this.dialAborts.delete(key);
    });
    this.connecting.set(key, attempt);
    return attempt;
  }

  private async connectOwnedAsync(
    key: string,
    target: CultMeshRealtimeTarget,
    signal: AbortSignal,
  ): Promise<CultMeshRealtimeTransport> {
    const transport = await this.dialAsync(key, target, signal);
    if (this.disposed || signal.aborted) {
      transport.dispose();
      throw new Error(
        this.disposed
          ? "CultMeshQuicRealtimeSessionManager was disposed while connecting."
          : `Dial for '${key}' was cancelled while connecting.`,
      );
    }
    this.sessions.set(key, transport);
    transport.onDisposed?.(() => {
      if (this.sessions.get(key) === transport) this.sessions.delete(key);
    });
    return transport;
  }

  private async dialAsync(
    key: string,
    target: CultMeshRealtimeTarget,
    signal: AbortSignal,
  ): Promise<CultMeshRealtimeTransport> {
    const verses = await this.options.lookupSource.resolve(target);
    const routes = verses
      .flatMap((verse) => verse.authorityRoutes ?? [])
      .filter((route) => route.authorityRuntimeId === target.authorityRuntimeId)
      .filter((route) => route.protocolIds.includes(CULTMESH_REALTIME_STATE_PROTOCOL_ID));
    if (routes.length === 0) {
      throw new Error(`No realtime state route was advertised for '${key}'.`);
    }

    const verifiedCandidates: CultMeshRealtimeCandidate[] = [];
    const verificationFailures: Error[] = [];
    for (const route of routes) {
      const candidate: CultMeshRealtimeCandidate = {
        endpoint: route.endpoint,
        authorityRuntimeId: route.authorityRuntimeId,
        priority: route.priority,
        generation: trimCSharp(route.generation),
      };
      try {
        await verifyAuthorityRoute(
          {
            verseId: target.verseId,
            authorityRuntimeId: route.authorityRuntimeId,
            endpoint: route.endpoint,
            protocolIds: route.protocolIds,
            priority: route.priority,
            generation: route.generation,
            certificate: routeCertificateView(route.certificate),
          },
          this.options.trust,
        );
        verifiedCandidates.push(candidate);
      } catch (error) {
        verificationFailures.push(error instanceof Error ? error : new Error(String(error)));
      }
    }

    if (verifiedCandidates.length === 0) {
      throw new Error(
        `No trusted realtime route remained for '${key}': ${verificationFailures.map((error) => error.message).join("; ")}`,
      );
    }

    const tiers = new Map<number, Array<{ candidate: CultMeshRealtimeCandidate; connector: CultMeshRealtimeTransportConnector }>>();
    for (const candidate of verifiedCandidates) {
      for (const connector of this.options.connectors) {
        if (!connector.canConnect(candidate)) continue;
        const tier = connector.priority;
        const list = tiers.get(tier) ?? [];
        list.push({ candidate, connector });
        tiers.set(tier, list);
      }
    }
    if (tiers.size === 0) {
      throw new Error(`No realtime connector supports an advertised route for '${key}'.`);
    }

    const maxRaced = this.options.maxRacedCandidates ?? 2;
    const failures: Error[] = [];
    for (const tier of [...tiers.keys()].sort((a, b) => a - b)) {
      if (signal.aborted) break;
      const entries = [...(tiers.get(tier) ?? [])]
        .sort((a, b) => a.candidate.priority - b.candidate.priority)
        .slice(0, maxRaced);
      const winner = await this.raceFirstSuccessAsync(key, target, entries, failures, signal);
      if (winner) return winner;
    }
    throw new Error(
      `No realtime state path connected for '${key}': ${failures.map((error) => error.message).join("; ")}`,
    );
  }

  /**
   * Races one tier's candidates and returns the first verified success,
   * mirroring C#'s `Task.WhenAny` loop (`:851-866`): as soon as one candidate
   * both connects and proves `isVerifiedFor`, the rest are aborted (an
   * `AbortSignal` is threaded into `connector.connect`) and disposed once
   * they settle, without blocking the return. `Promise.allSettled` here would
   * instead wait out every candidate, including a dead route stalled on its
   * own handshake timeout.
   */
  private async raceFirstSuccessAsync(
    key: string,
    target: CultMeshRealtimeTarget,
    entries: ReadonlyArray<{ candidate: CultMeshRealtimeCandidate; connector: CultMeshRealtimeTransportConnector }>,
    failures: Error[],
    outerSignal: AbortSignal,
  ): Promise<CultMeshRealtimeTransport | undefined> {
    const controller = new AbortController();
    if (outerSignal.aborted) controller.abort();
    else outerSignal.addEventListener("abort", () => controller.abort(), { once: true });
    const pending = new Set(
      entries.map((entry) => this.connectCandidateAsync(key, target, entry, controller.signal)),
    );
    let winner: CultMeshRealtimeTransport | undefined;
    while (pending.size > 0 && !winner) {
      const settled = await Promise.race(
        [...pending].map((attempt) =>
          attempt.then(
            (value) => ({ attempt, ok: true as const, value }),
            (error) => ({ attempt, ok: false as const, error }),
          ),
        ),
      );
      pending.delete(settled.attempt);
      if (settled.ok) {
        winner = settled.value;
      } else {
        failures.push(settled.error instanceof Error ? settled.error : new Error(String(settled.error)));
      }
    }
    if (!winner) return undefined;

    controller.abort();
    // The remaining candidates may already be in flight past the point an
    // abort signal helps; dispose whatever they eventually produce, without
    // blocking the winner's return.
    for (const loser of pending) {
      loser.then((transport) => transport.dispose()).catch(() => {});
    }
    return winner;
  }

  private async connectCandidateAsync(
    key: string,
    target: CultMeshRealtimeTarget,
    entry: { candidate: CultMeshRealtimeCandidate; connector: CultMeshRealtimeTransportConnector },
    signal: AbortSignal,
  ): Promise<CultMeshRealtimeTransport> {
    const transport = await entry.connector.connect(entry.candidate, target, signal);
    if (!transport.isVerifiedFor(target.verseId, target.authorityRuntimeId, CULTMESH_REALTIME_STATE_PROTOCOL_ID, entry.candidate.generation)) {
      transport.dispose();
      throw new Error(`Transport did not prove CultMesh authority for '${key}'.`);
    }
    return transport;
  }

  /**
   * Marks the session for `target` offline, disposing its transport. Also
   * cancels a dial still in flight for `target`, so a connect racing this
   * call cannot cache a transport this call meant to discard.
   */
  disconnect(target: CultMeshRealtimeTarget): void {
    const key = this.sessionKey(target);
    const transport = this.sessions.get(key);
    if (transport) {
      this.sessions.delete(key);
      transport.dispose();
    }
    this.dialAborts.get(key)?.abort();
  }

  dispose(): void {
    this.disposed = true;
    for (const controller of this.dialAborts.values()) controller.abort();
    this.dialAborts.clear();
    for (const transport of this.sessions.values()) transport.dispose();
    this.sessions.clear();
  }
}
