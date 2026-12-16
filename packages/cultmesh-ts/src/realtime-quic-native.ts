// The koffi binding for `packages/cultnet-quic`'s C ABI v1
// (`include/cultnet_quic.h`). This file is the only place `koffi` is imported,
// and it is imported lazily, inside `loadBindings`, so a consumer that never
// touches QUIC (Odin, Stonks, weksa) loads no native module at all.
//
// No koffi callbacks. `cultnet_quic_next_event` is the single blocking export;
// `CultMeshQuicNativeRuntime` runs it on koffi's async thread pool in one loop
// per process-wide runtime and dispatches decoded events to registered
// endpoint/connection handlers by id. Every other export is a plain
// synchronous call.
//
// Binary resolution: `CULTMESH_QUIC_NATIVE_DIR` when set (pointing to a
// directory containing `cultnet_quic.dll` or `libcultnet_quic.so`), otherwise
// `path.join(__dirname, "..", "native", "<platform>-<arch>")` (`__dirname` is
// `dist/` at runtime, so this path holds in the repo, an `npm pack` tarball,
// and a pnpm `file:` copy alike). No `node_modules` lookup, no platform
// package, no registry.
//
// Two koffi quirks this file works around, both probed against the pinned
// 3.3.0 build: `_Out_` does not auto-allocate storage, so every out
// parameter is `koffi.alloc(type, 1)` written by the call and read back with
// `koffi.decode(buffer, type)`; and a decoded 64-bit value (`void *`,
// `uint64_t`) comes back as a plain `number` when it fits a safe integer,
// not a `bigint`. `toBigInt64` below is the one place that coerces either
// into the `bigint` every exported type in this module promises.

import { existsSync } from "node:fs";
import { join } from "node:path";

/** RFC 7250 Ed25519 Raw Public Key identity for CultMesh QUIC endpoints. */
export interface CultMeshQuicRpkIdentity {
  /** 32-byte Ed25519 secret seed. */
  readonly seed: Uint8Array;
  /** 32-byte peer identity: SHA-256 of the 44-byte RFC 8410 Ed25519 SPKI DER. */
  readonly peerId: Uint8Array;
  /** Lowercase 64-hex encoding of `peerId`. */
  readonly peerIdHex: string;
  /** 44-byte RFC 8410 Ed25519 SubjectPublicKeyInfo DER. */
  readonly spkiDer: Uint8Array;
}

/** One decoded native event, payload already sliced to `payload_length`. */
export interface CultMeshQuicNativeEvent {
  readonly type: number;
  readonly flags: number;
  readonly endpointId: bigint;
  readonly connectionId: bigint;
  readonly streamId: bigint;
  readonly code: bigint;
  readonly payload: Uint8Array;
  readonly peerId: Uint8Array;
}

export const CULTNET_QUIC_EVENT_CONNECTION_ACCEPTED = 1;
export const CULTNET_QUIC_EVENT_CONNECTION_CONNECTED = 2;
export const CULTNET_QUIC_EVENT_CONNECTION_SHUTDOWN = 3;
export const CULTNET_QUIC_EVENT_DATAGRAM_RECEIVED = 4;
export const CULTNET_QUIC_EVENT_STREAM_OPENED = 5;
export const CULTNET_QUIC_EVENT_STREAM_DATA = 6;
export const CULTNET_QUIC_EVENT_STREAM_CLOSED = 7;
export const CULTNET_QUIC_EVENT_ENDPOINT_CLOSED = 8;

export const CULTNET_QUIC_FLAG_NONE = 0;
export const CULTNET_QUIC_FLAG_FIN = 1;
export const CULTNET_QUIC_FLAG_UNIDIRECTIONAL = 2;

export const CULTNET_QUIC_ENDPOINT_CLIENT_ONLY = 0;
export const CULTNET_QUIC_ENDPOINT_ENABLE_SERVER = 1;

export const CULTNET_QUIC_TRUST_ALLOW_LIST = 0;
export const CULTNET_QUIC_TRUST_ALLOW_ANY_RPK = 1;

export const CULTNET_QUIC_OK = 0;
export const CULTNET_QUIC_EVENT_DELIVERED = 1;
export const CULTNET_QUIC_BUFFER_TOO_SMALL = 2;
export const CULTNET_QUIC_ERR_BAD_CALL = -1;
export const CULTNET_QUIC_ERR_BAD_ARGUMENT = -2;
export const CULTNET_QUIC_ERR_BACKPRESSURE = -3;

const DEFAULT_PUMP_PAYLOAD_CAPACITY = 64 * 1024;
const PEER_ID_BYTES = 32;
const SEED_BYTES = 32;
const SPKI_DER_BYTES = 44;
const PEER_ID_HEX_PATTERN = /^[0-9a-fA-F]{64}$/;

/** Formats a 32-byte peer id as lowercase 64-char hex. */
export function peerIdToHex(peerId: Uint8Array): string {
  if (peerId.length !== PEER_ID_BYTES) {
    throw new Error(`Expected a ${PEER_ID_BYTES}-byte peerId, got ${peerId.length} bytes.`);
  }
  return Buffer.from(peerId).toString("hex");
}

/** Parses a 64-char hex peer id into a 32-byte `Uint8Array`. */
export function parsePeerIdHex(hex: string): Uint8Array {
  if (!PEER_ID_HEX_PATTERN.test(hex)) {
    throw new Error(`Invalid QUIC peer-id '${hex}'; expected 64 hexadecimal characters.`);
  }
  return new Uint8Array(Buffer.from(hex, "hex"));
}

type NativeEventListener = (event: CultMeshQuicNativeEvent) => void;
/** Invoked once when a connection is faulted: a throwing listener, a malformed
 * frame, or any other error raised while dispatching an event for it. */
type NativeFaultHandler = (error: Error) => void;

/** koffi decodes a 64-bit value as `number` when it fits a safe integer and as
 * `bigint` otherwise (probed on the pinned 3.3.0 build); this is the single
 * place that coerces either into the `bigint` every exported type promises. */
function toBigInt64(value: number | bigint): bigint {
  return typeof value === "bigint" ? value : BigInt(value);
}

/** The opaque native runtime handle: a `void *`, decoded by koffi as a `bigint`. */
export type CultMeshQuicNativeHandle = bigint;

interface NativeEventStruct {
  event_type: number;
  flags: number;
  endpoint_id: bigint;
  connection_id: bigint;
  stream_id: bigint;
  code: bigint;
  payload_length: number;
  reserved: number;
  peer_id: Uint8Array | number[];
}

/** `nextEventAsync`'s signature, typed explicitly because `promisify` cannot
 * infer one from koffi's untyped (`any`) async export. */
type NextEventAsyncFn = (
  runtime: CultMeshQuicNativeHandle,
  timeoutMs: number,
  outEvent: unknown,
  payload: Uint8Array | null,
  payloadCapacity: number,
  outRequired: unknown,
) => Promise<number>;

/**
 * The loaded native library: koffi itself, the declared 80-byte event struct,
 * and all 16 `cultnet_quic_*` C ABI exports.
 */
// eslint-disable-next-line @typescript-eslint/no-use-before-define
type LoadedNativeLibrary = ReturnType<typeof buildLibrary>;

let libraryCache: LoadedNativeLibrary | undefined;

function platformArchDir(): string {
  return `${process.platform}-${process.arch}`;
}

function platformFileName(): string {
  if (process.platform === "win32") return "cultnet_quic.dll";
  if (process.platform === "linux") return "libcultnet_quic.so";
  throw new Error(`CultMesh QUIC native binding does not support platform '${process.platform}'.`);
}

function resolveNativeDir(): string {
  const configured = process.env.CULTMESH_QUIC_NATIVE_DIR;
  if (configured && configured.length > 0) return configured;
  const archDir = platformArchDir();
  const distCandidate = join(__dirname, "..", "native", archDir);
  if (existsSync(distCandidate)) return distCandidate;
  return join(__dirname, "..", "..", "native", archDir);
}

/** Loads koffi, resolves the single native binary, and declares the ABI. */
function buildLibrary() {
  // Untyped on purpose: koffi's own type declarations are ESM-flavored and
  // fight a CommonJS `typeof import(...)` reference under Node16 resolution.
  // eslint-disable-next-line @typescript-eslint/no-var-requires, @typescript-eslint/no-explicit-any
  const koffi: any = require("koffi");
  const fileName = platformFileName();
  const dir = resolveNativeDir();
  const nativePath = join(dir, fileName);
  if (!existsSync(nativePath)) {
    const envDir = process.env.CULTMESH_QUIC_NATIVE_DIR;
    throw new Error(
      "CultMesh QUIC native binary was not found. Tried " +
        `'${nativePath}' (${envDir ? "CULTMESH_QUIC_NATIVE_DIR" : "the package's committed native/ tree"}). ` +
        "Set CULTMESH_QUIC_NATIVE_DIR to a directory built by scripts/build-cultnet-quic-native.ps1 or " +
        "scripts/build-cultnet-quic-native.sh, or ship the committed native/ tree.",
    );
  }

  const lib = koffi.load(nativePath);

  const event = koffi.struct("cultnet_quic_event", {
    event_type: "uint32_t",
    flags: "uint32_t",
    endpoint_id: "uint64_t",
    connection_id: "uint64_t",
    stream_id: "uint64_t",
    code: "uint64_t",
    payload_length: "int32_t",
    reserved: "int32_t",
    peer_id: koffi.array("uint8_t", 32),
  });
  if (koffi.sizeof(event) !== 80) {
    throw new Error(`Expected cultnet_quic_event struct size 80, got ${koffi.sizeof(event)}.`);
  }

  const runtimeOpenFn = lib.func("int32_t cultnet_quic_runtime_open(void **out_runtime)");
  const runtimeCloseFn = lib.func("void cultnet_quic_runtime_close(void *runtime)");
  const generateSeedFn = lib.func("int32_t cultnet_quic_generate_seed(uint8_t *out_seed_32)");
  const peerIdFromSeedFn = lib.func(
    "int32_t cultnet_quic_peer_id_from_seed(uint8_t *seed_32, uint8_t *out_peer_id_32, uint8_t *out_spki_der_44)",
  );
  const endpointOpenFn = lib.func(
    "int32_t cultnet_quic_endpoint_open(void *runtime, str bind_addr_utf8, uint8_t *seed_32, " +
      "uint32_t flags, uint32_t trust_mode, uint8_t *allow_list_peer_ids, int32_t allow_list_count, " +
      "uint64_t *out_endpoint_id, uint16_t *out_bound_port, str alpn_utf8)",
  );
  const endpointSetPeerAllowedFn = lib.func(
    "int32_t cultnet_quic_endpoint_set_peer_allowed(void *runtime, uint64_t endpoint_id, uint8_t *peer_id_32, int32_t allowed)",
  );
  const endpointCloseFn = lib.func("void cultnet_quic_endpoint_close(void *runtime, uint64_t endpoint_id)");
  const connectionOpenFn = lib.func(
    "int32_t cultnet_quic_connection_open(void *runtime, uint64_t endpoint_id, str remote_addr_utf8, " +
      "str server_name_utf8, uint8_t *expected_peer_id_32, uint64_t *out_connection_id)",
  );
  const connectionCloseFn = lib.func(
    "void cultnet_quic_connection_close(void *runtime, uint64_t connection_id, uint64_t error_code, str reason_utf8)",
  );
  const connectionMaxDatagramSizeFn = lib.func(
    "int32_t cultnet_quic_connection_max_datagram_size(void *runtime, uint64_t connection_id, int32_t *out_max_size)",
  );
  const connectionSendDatagramFn = lib.func(
    "int32_t cultnet_quic_connection_send_datagram(void *runtime, uint64_t connection_id, uint8_t *payload, int32_t length)",
  );
  const streamOpenFn = lib.func(
    "int32_t cultnet_quic_stream_open(void *runtime, uint64_t connection_id, int32_t bidirectional, uint64_t *out_stream_id)",
  );
  const streamSendFn = lib.func(
    "int32_t cultnet_quic_stream_send(void *runtime, uint64_t stream_id, uint8_t *payload, int32_t length, int32_t fin)",
  );
  const streamCloseFn = lib.func("void cultnet_quic_stream_close(void *runtime, uint64_t stream_id, uint64_t error_code)");
  const nextEventFn = lib.func(
    "int32_t cultnet_quic_next_event(void *runtime, int32_t timeout_ms, " +
      `${event.name} *out_event, uint8_t *payload, int32_t payload_capacity, ` +
      "int32_t *out_required)",
  );
  const lastErrorFn = lib.func(
    "int32_t cultnet_quic_last_error(void *runtime, uint8_t *destination, int32_t capacity)",
  );

  // eslint-disable-next-line @typescript-eslint/no-var-requires
  const { promisify } = require("node:util") as typeof import("node:util");
  const nextEventAsync = promisify(nextEventFn.async) as NextEventAsyncFn;

  return {
    koffi,
    event,
    runtimeOpenFn,
    runtimeCloseFn,
    generateSeedFn,
    peerIdFromSeedFn,
    endpointOpenFn,
    endpointSetPeerAllowedFn,
    endpointCloseFn,
    connectionOpenFn,
    connectionCloseFn,
    connectionMaxDatagramSizeFn,
    connectionSendDatagramFn,
    streamOpenFn,
    streamSendFn,
    streamCloseFn,
    nextEventAsync,
    lastErrorFn,
  };
}

/** Lazily builds and caches the loaded native library. */
function loadBindings(): LoadedNativeLibrary {
  if (libraryCache) return libraryCache;
  libraryCache = buildLibrary();
  return libraryCache;
}

function readLastError(lib: LoadedNativeLibrary, runtime: CultMeshQuicNativeHandle): string {
  const buffer = Buffer.alloc(1024);
  const written = lib.lastErrorFn(runtime, buffer, buffer.length);
  return written > 0 ? buffer.subarray(0, written).toString("utf8") : "CultNet QUIC native call failed.";
}

/** Generates a random 32-byte Ed25519 RPK seed and derives its peer id and SPKI DER. */
export function generateQuicRpkIdentity(): CultMeshQuicRpkIdentity {
  const seed = CultMeshQuicNativeRuntime.generateSeed();
  return quicRpkIdentityFromSeed(seed);
}

/** Derives a `CultMeshQuicRpkIdentity` from a 32-byte Ed25519 seed. */
export function quicRpkIdentityFromSeed(seed: Uint8Array): CultMeshQuicRpkIdentity {
  const seedCopy = new Uint8Array(seed);
  const { peerId, peerIdHex, spkiDer } = CultMeshQuicNativeRuntime.peerIdFromSeed(seedCopy);
  return { seed: seedCopy, peerId, peerIdHex, spkiDer };
}

/**
 * One `cultnet_quic` Tokio/quinn runtime and one poll-queue event loop, shared
 * process-wide. `open`/`release` are reference-counted: the underlying runtime
 * opens on the first `open` and closes on the last matching `release`.
 * `open`/`release` calls do not need to be paired 1:1 by the same caller as
 * long as the counts balance overall.
 */
export class CultMeshQuicNativeRuntime {
  private static shared: CultMeshQuicNativeRuntime | undefined;
  private static refCountValue = 0;

  /** Outstanding `open()` references not yet matched by `release()`. Test-visible: the UAF and eviction regression tests assert it returns to its baseline. */
  static get refCount(): number {
    return CultMeshQuicNativeRuntime.refCountValue;
  }

  /** Generates a 32-byte Ed25519 seed via `cultnet_quic_generate_seed`. */
  static generateSeed(): Uint8Array {
    const lib = loadBindings();
    const outSeed = new Uint8Array(SEED_BYTES);
    const status = lib.generateSeedFn(outSeed);
    if (status !== CULTNET_QUIC_OK) {
      throw new Error(`cultnet_quic_generate_seed failed with status ${status}.`);
    }
    return outSeed;
  }

  /** Derives the 32-byte peer id and 44-byte RFC 8410 SPKI DER from a 32-byte Ed25519 seed. */
  static peerIdFromSeed(seed: Uint8Array): { peerId: Uint8Array; peerIdHex: string; spkiDer: Uint8Array } {
    if (seed.length !== SEED_BYTES) {
      throw new Error(`Expected a ${SEED_BYTES}-byte Ed25519 seed, got ${seed.length} bytes.`);
    }
    const lib = loadBindings();
    const peerId = new Uint8Array(PEER_ID_BYTES);
    const spkiDer = new Uint8Array(SPKI_DER_BYTES);
    const status = lib.peerIdFromSeedFn(seed, peerId, spkiDer);
    if (status !== CULTNET_QUIC_OK) {
      throw new Error(`cultnet_quic_peer_id_from_seed failed with status ${status}.`);
    }
    return { peerId, peerIdHex: peerIdToHex(peerId), spkiDer };
  }

  private readonly handle: CultMeshQuicNativeHandle;
  private readonly lib: LoadedNativeLibrary;
  private readonly endpointListeners = new Map<bigint, NativeEventListener>();
  private readonly connectionListeners = new Map<
    bigint,
    { listener: NativeEventListener; onFault?: NativeFaultHandler }
  >();
  private closed = false;
  private pumpLoop: Promise<void>;

  /** Whether `release()` has begun closing the native runtime handle. */
  get isClosed(): boolean {
    return this.closed;
  }

  /**
   * `nextEvent` buffers allocated once and reused across pump iterations: the
   * pump is single-threaded with at most one `nextEvent` in flight
   * (`nextEventAsync` is only ever awaited, never fired concurrently), and the
   * 64 KiB `pumpPayloadBuffer` avoids a second FFI trip on normal
   * `STREAM_DATA` / `DATAGRAM_RECEIVED` events. Freed once in `release()`
   * after the pump loop has exited.
   */
  private readonly outEventBuffer: unknown;
  private readonly outRequiredBuffer: unknown;
  private readonly pumpPayloadBuffer: Buffer;

  private constructor(handle: CultMeshQuicNativeHandle, lib: LoadedNativeLibrary) {
    this.handle = handle;
    this.lib = lib;
    this.outEventBuffer = lib.koffi.alloc(lib.event, 1);
    this.outRequiredBuffer = lib.koffi.alloc("int32_t", 1);
    this.pumpPayloadBuffer = Buffer.allocUnsafe(DEFAULT_PUMP_PAYLOAD_CAPACITY);
    this.pumpLoop = this.pump();
  }

  static async open(): Promise<CultMeshQuicNativeRuntime> {
    if (!CultMeshQuicNativeRuntime.shared) {
      const lib = loadBindings();
      const out = lib.koffi.alloc("void *", 1);
      const status = lib.runtimeOpenFn(out);
      if (status !== CULTNET_QUIC_OK) {
        lib.koffi.free(out);
        throw new Error(`cultnet_quic_runtime_open failed with status ${status}.`);
      }
      const handle = toBigInt64(lib.koffi.decode(out, "void *"));
      lib.koffi.free(out);
      CultMeshQuicNativeRuntime.shared = new CultMeshQuicNativeRuntime(handle, lib);
    }
    CultMeshQuicNativeRuntime.refCountValue += 1;
    return CultMeshQuicNativeRuntime.shared;
  }

  /**
   * Takes one more reference on this already-open runtime, synchronously —
   * unlike `open()`, this never awaits a runtime-open call, so a caller
   * already holding a live instance can attach it in the same synchronous turn.
   */
  retain(): CultMeshQuicNativeRuntime {
    if (this.closed) {
      throw new Error("CultMeshQuicNativeRuntime is closed.");
    }
    CultMeshQuicNativeRuntime.refCountValue += 1;
    return this;
  }

  /**
   * Drops one reference; closes the shared runtime once none remain. Refuses
   * a release when no reference is outstanding. No host call may begin once
   * `cultnet_quic_runtime_close` starts, so this marks the runtime closed and
   * awaits `pumpLoop` exit before closing the handle and freeing buffers.
   */
  async release(): Promise<void> {
    if (CultMeshQuicNativeRuntime.refCountValue === 0) {
      throw new Error("CultMeshQuicNativeRuntime.release called with no outstanding reference.");
    }
    if (this.closed) {
      throw new Error("CultMeshQuicNativeRuntime.release called on an already-closed runtime.");
    }
    CultMeshQuicNativeRuntime.refCountValue -= 1;
    if (CultMeshQuicNativeRuntime.refCountValue > 0) return;
    this.closed = true;
    CultMeshQuicNativeRuntime.shared = undefined;
    await this.pumpLoop;
    this.lib.runtimeCloseFn(this.handle);
    this.lib.koffi.free(this.outEventBuffer);
    this.lib.koffi.free(this.outRequiredBuffer);
  }

  onEndpointEvent(endpointId: bigint, listener: NativeEventListener): void {
    this.endpointListeners.set(endpointId, listener);
  }

  offEndpointEvent(endpointId: bigint): void {
    this.endpointListeners.delete(endpointId);
  }

  /**
   * Registers the event listener for one connection. `onFault`, if given, is
   * invoked exactly once if `listener` throws while dispatching an event for
   * this connection: the pump isolates the fault to this connection, closes it
   * at the native level, removes the listener, and keeps running for every
   * other connection.
   */
  onConnectionEvent(connectionId: bigint, listener: NativeEventListener, onFault?: NativeFaultHandler): void {
    this.connectionListeners.set(connectionId, { listener, onFault });
  }

  offConnectionEvent(connectionId: bigint): void {
    this.connectionListeners.delete(connectionId);
  }

  endpointOpen(
    bindAddr: string | null,
    seed32: Uint8Array,
    flags: number,
    trustMode: number,
    allowListPeerIds: readonly Uint8Array[] = [],
    alpn: string | null = null,
  ): { endpointId: bigint; boundPort: number } {
    if (this.closed) {
      throw new Error("CultMeshQuicNativeRuntime is closed.");
    }
    if (seed32.length !== SEED_BYTES) {
      throw new Error(`Expected a ${SEED_BYTES}-byte Ed25519 seed, got ${seed32.length} bytes.`);
    }
    let packedAllowList: Uint8Array | null = null;
    if (allowListPeerIds.length > 0) {
      packedAllowList = new Uint8Array(allowListPeerIds.length * PEER_ID_BYTES);
      for (let i = 0; i < allowListPeerIds.length; i += 1) {
        const peerId = allowListPeerIds[i];
        if (peerId.length !== PEER_ID_BYTES) {
          throw new Error(`Allow-list entry ${i} must be ${PEER_ID_BYTES} bytes, got ${peerId.length}.`);
        }
        packedAllowList.set(peerId, i * PEER_ID_BYTES);
      }
    }

    const outEndpointId = this.lib.koffi.alloc("uint64_t", 1);
    const outBoundPort = this.lib.koffi.alloc("uint16_t", 1);
    try {
      const status = this.lib.endpointOpenFn(
        this.handle,
        bindAddr,
        seed32,
        flags,
        trustMode,
        packedAllowList,
        allowListPeerIds.length,
        outEndpointId,
        outBoundPort,
        alpn,
      );
      if (status !== CULTNET_QUIC_OK) {
        throw new Error(`cultnet_quic_endpoint_open failed: ${readLastError(this.lib, this.handle)}`);
      }
      return {
        endpointId: toBigInt64(this.lib.koffi.decode(outEndpointId, "uint64_t")),
        boundPort: this.lib.koffi.decode(outBoundPort, "uint16_t") as number,
      };
    } finally {
      this.lib.koffi.free(outEndpointId);
      this.lib.koffi.free(outBoundPort);
    }
  }

  endpointSetPeerAllowed(endpointId: bigint, peerId32: Uint8Array, allowed: boolean): void {
    if (this.closed) {
      throw new Error("CultMeshQuicNativeRuntime is closed.");
    }
    if (peerId32.length !== PEER_ID_BYTES) {
      throw new Error(`Expected a ${PEER_ID_BYTES}-byte peerId, got ${peerId32.length} bytes.`);
    }
    const status = this.lib.endpointSetPeerAllowedFn(this.handle, endpointId, peerId32, allowed ? 1 : 0);
    if (status !== CULTNET_QUIC_OK) {
      throw new Error(`cultnet_quic_endpoint_set_peer_allowed failed: ${readLastError(this.lib, this.handle)}`);
    }
  }

  endpointClose(endpointId: bigint): void {
    this.offEndpointEvent(endpointId);
    if (this.closed) return;
    this.lib.endpointCloseFn(this.handle, endpointId);
  }

  connectionOpen(
    endpointId: bigint,
    remoteAddr: string,
    serverName: string | null = null,
    expectedPeerId32: Uint8Array | null = null,
  ): bigint {
    if (this.closed) {
      throw new Error("CultMeshQuicNativeRuntime is closed.");
    }
    if (expectedPeerId32 && expectedPeerId32.length !== PEER_ID_BYTES) {
      throw new Error(`Expected a ${PEER_ID_BYTES}-byte expectedPeerId, got ${expectedPeerId32.length} bytes.`);
    }
    const out = this.lib.koffi.alloc("uint64_t", 1);
    try {
      const status = this.lib.connectionOpenFn(
        this.handle,
        endpointId,
        remoteAddr,
        serverName,
        expectedPeerId32,
        out,
      );
      if (status !== CULTNET_QUIC_OK) {
        throw new Error(`cultnet_quic_connection_open failed: ${readLastError(this.lib, this.handle)}`);
      }
      return toBigInt64(this.lib.koffi.decode(out, "uint64_t"));
    } finally {
      this.lib.koffi.free(out);
    }
  }

  connectionClose(connectionId: bigint, errorCode: bigint, reason = "closed"): void {
    if (this.closed) return;
    this.lib.connectionCloseFn(this.handle, connectionId, errorCode, reason);
  }

  connectionMaxDatagramSize(connectionId: bigint): number {
    if (this.closed) {
      throw new Error("CultMeshQuicNativeRuntime is closed.");
    }
    const out = this.lib.koffi.alloc("int32_t", 1);
    try {
      const status = this.lib.connectionMaxDatagramSizeFn(this.handle, connectionId, out);
      if (status !== CULTNET_QUIC_OK) {
        throw new Error(
          `cultnet_quic_connection_max_datagram_size failed: ${readLastError(this.lib, this.handle)}`,
        );
      }
      return this.lib.koffi.decode(out, "int32_t") as number;
    } finally {
      this.lib.koffi.free(out);
    }
  }

  connectionSendDatagram(connectionId: bigint, payload: Uint8Array): void {
    if (this.closed) {
      throw new Error("CultMeshQuicNativeRuntime is closed.");
    }
    const status = this.lib.connectionSendDatagramFn(this.handle, connectionId, payload, payload.length);
    if (status !== CULTNET_QUIC_OK) {
      throw new Error(`cultnet_quic_connection_send_datagram failed: ${readLastError(this.lib, this.handle)}`);
    }
  }

  streamOpen(connectionId: bigint, bidirectional: boolean): bigint {
    if (this.closed) {
      throw new Error("CultMeshQuicNativeRuntime is closed.");
    }
    const out = this.lib.koffi.alloc("uint64_t", 1);
    try {
      const status = this.lib.streamOpenFn(this.handle, connectionId, bidirectional ? 1 : 0, out);
      if (status !== CULTNET_QUIC_OK) {
        throw new Error(`cultnet_quic_stream_open failed: ${readLastError(this.lib, this.handle)}`);
      }
      return toBigInt64(this.lib.koffi.decode(out, "uint64_t"));
    } finally {
      this.lib.koffi.free(out);
    }
  }

  /**
   * Queues `payload` on `streamId`. Returns `CULTNET_QUIC_OK` (0) on enqueue
   * or `CULTNET_QUIC_ERR_BACKPRESSURE` (-3) when the 256-item stream channel is
   * full; throws on any other failure.
   */
  streamSend(streamId: bigint, payload: Uint8Array, fin: boolean): number {
    if (this.closed) {
      throw new Error("CultMeshQuicNativeRuntime is closed.");
    }
    const status = this.lib.streamSendFn(this.handle, streamId, payload, payload.length, fin ? 1 : 0);
    if (status === CULTNET_QUIC_OK || status === CULTNET_QUIC_ERR_BACKPRESSURE) {
      return status;
    }
    throw new Error(`cultnet_quic_stream_send failed: ${readLastError(this.lib, this.handle)}`);
  }

  streamClose(streamId: bigint, errorCode: bigint): void {
    if (this.closed) return;
    this.lib.streamCloseFn(this.handle, streamId, errorCode);
  }

  /**
   * Isolates the faulting connection so one bad event never brings down the
   * pump: a malformed frame, a stream-kind/delivery mismatch, or a throwing
   * caller-supplied listener faults only its own connection.
   */
  private dispatch(event: NativeEventStruct, payload: Uint8Array): void {
    const decoded: CultMeshQuicNativeEvent = {
      type: event.event_type,
      flags: event.flags,
      endpointId: event.endpoint_id,
      connectionId: event.connection_id,
      streamId: event.stream_id,
      code: event.code,
      payload,
      peerId: Uint8Array.from(event.peer_id),
    };
    if (
      decoded.type === CULTNET_QUIC_EVENT_CONNECTION_ACCEPTED ||
      decoded.type === CULTNET_QUIC_EVENT_ENDPOINT_CLOSED
    ) {
      try {
        this.endpointListeners.get(decoded.endpointId)?.(decoded);
      } catch (error) {
        this.reportUnhandledDispatchError(error);
      }
      return;
    }
    const entry = this.connectionListeners.get(decoded.connectionId);
    if (!entry) return;
    try {
      entry.listener(decoded);
    } catch (error) {
      this.faultConnection(decoded.connectionId, error instanceof Error ? error : new Error(String(error)), entry.onFault);
    }
  }

  private faultConnection(connectionId: bigint, error: Error, onFault: NativeFaultHandler | undefined): void {
    this.connectionListeners.delete(connectionId);
    if (!this.closed) {
      try {
        this.lib.connectionCloseFn(this.handle, connectionId, 0n, "faulted");
      } catch {
        // Best-effort: the connection may already be gone.
      }
    }
    if (onFault) {
      try {
        onFault(error);
      } catch (handlerError) {
        this.reportUnhandledDispatchError(handlerError);
      }
    } else {
      this.reportUnhandledDispatchError(error);
    }
  }

  private reportUnhandledDispatchError(error: unknown): void {
    // eslint-disable-next-line no-console
    console.error("CultMesh QUIC native event dispatch failed with no fault handler registered:", error);
  }

  private async nextEvent(
    timeoutMs: number,
    payload: Uint8Array | null,
    payloadCapacity: number,
  ): Promise<{ status: number; event: NativeEventStruct | null; required: number }> {
    if (this.closed) {
      return { status: CULTNET_QUIC_ERR_BAD_CALL, event: null, required: 0 };
    }
    const status = await this.lib.nextEventAsync(
      this.handle,
      timeoutMs,
      this.outEventBuffer,
      payload,
      payloadCapacity,
      this.outRequiredBuffer,
    );
    const decoded =
      status === CULTNET_QUIC_EVENT_DELIVERED
        ? (this.lib.koffi.decode(this.outEventBuffer, this.lib.event) as NativeEventStruct)
        : null;
    return {
      status,
      event: decoded && {
        ...decoded,
        endpoint_id: toBigInt64(decoded.endpoint_id),
        connection_id: toBigInt64(decoded.connection_id),
        stream_id: toBigInt64(decoded.stream_id),
        code: toBigInt64(decoded.code),
      },
      required: this.lib.koffi.decode(this.outRequiredBuffer, "int32_t") as number,
    };
  }

  private async pump(): Promise<void> {
    while (!this.closed) {
      let first: Awaited<ReturnType<CultMeshQuicNativeRuntime["nextEvent"]>>;
      try {
        first = await this.nextEvent(250, this.pumpPayloadBuffer, this.pumpPayloadBuffer.length);
      } catch {
        if (this.closed) return;
        continue;
      }
      if (this.closed) return;
      if (first.status === CULTNET_QUIC_OK || first.status === CULTNET_QUIC_ERR_BAD_CALL) continue;
      if (first.status === CULTNET_QUIC_EVENT_DELIVERED && first.event) {
        const len = first.event.payload_length;
        const payload = len > 0 ? new Uint8Array(this.pumpPayloadBuffer.subarray(0, len)) : new Uint8Array(0);
        this.dispatch(first.event, payload);
        continue;
      }
      if (first.status === CULTNET_QUIC_BUFFER_TOO_SMALL && first.required > 0) {
        const buffer = Buffer.allocUnsafe(first.required);
        let second: Awaited<ReturnType<CultMeshQuicNativeRuntime["nextEvent"]>>;
        try {
          second = await this.nextEvent(0, buffer, buffer.length);
        } catch {
          if (this.closed) return;
          continue;
        }
        if (this.closed) return;
        if (second.status === CULTNET_QUIC_EVENT_DELIVERED && second.event) {
          const len = second.event.payload_length;
          const payload = len > 0 ? new Uint8Array(buffer.subarray(0, len)) : new Uint8Array(0);
          this.dispatch(second.event, payload);
        }
        continue;
      }
    }
  }
}
