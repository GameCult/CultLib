// FFI smoke tests for `CultMeshQuicNativeRuntime` over `cultnet_quic`:
// open/release runtime, generate RFC 7250 RPK seeds/peer ids, open endpoints
// with ALPN `cultmesh-state-v1`, establish RPK loopback connections, exchange
// stream bytes and RFC 9221 datagrams, enforce ALPN mismatch fail-closed,
// verify 64-bit code round-trips, P10b fault isolation, and RSS leak bounds.
//
// Runs directly against the packaged `packages/cultmesh-ts/native/<platform>-<arch>`
// binary (or `CULTMESH_QUIC_NATIVE_DIR` when overridden).

import assert from "node:assert/strict";
import { spawnSync } from "node:child_process";
import { readFileSync } from "node:fs";
import { join } from "node:path";
import test from "node:test";

import {
  CultMeshQuicNativeRuntime,
  CULTNET_QUIC_ENDPOINT_CLIENT_ONLY,
  CULTNET_QUIC_ENDPOINT_ENABLE_SERVER,
  CULTNET_QUIC_ERR_BAD_CALL,
  CULTNET_QUIC_EVENT_CONNECTION_ACCEPTED,
  CULTNET_QUIC_EVENT_CONNECTION_CONNECTED,
  CULTNET_QUIC_EVENT_CONNECTION_SHUTDOWN,
  CULTNET_QUIC_EVENT_DATAGRAM_RECEIVED,
  CULTNET_QUIC_EVENT_STREAM_DATA,
  CULTNET_QUIC_EVENT_STREAM_OPENED,
  CULTNET_QUIC_FLAG_UNIDIRECTIONAL,
  CULTNET_QUIC_OK,
  CULTNET_QUIC_TRUST_ALLOW_ANY_RPK,
  CULTNET_QUIC_TRUST_ALLOW_LIST,
  generateQuicRpkIdentity,
  peerIdToHex,
} from "../src/realtime-quic-native";
import { CULTMESH_REALTIME_ALPN } from "../src/realtime-wire";
import { nativeBridgeAvailable } from "./support/native-bridge";

async function waitFor<T>(collect: (resolve: (value: T) => void) => void, timeoutMs = 5_000): Promise<T> {
  return await new Promise<T>((resolve, reject) => {
    const timer = setTimeout(() => reject(new Error("timed out waiting for a native QUIC event")), timeoutMs);
    collect((value) => {
      clearTimeout(timer);
      resolve(value);
    });
  });
}

test("CultMeshQuicNativeRuntime opens and closes with no endpoint or connection", async (t) => {
  if (!nativeBridgeAvailable()) {
    t.skip("No native cultnet_quic binary is available.");
    return;
  }
  const runtime = await CultMeshQuicNativeRuntime.open();
  await runtime.release();
});

test("generateSeed and peerIdFromSeed produce deterministic 32B peerId and 44B SPKI DER", (t) => {
  if (!nativeBridgeAvailable()) {
    t.skip("No native cultnet_quic binary is available.");
    return;
  }
  const seed = CultMeshQuicNativeRuntime.generateSeed();
  assert.equal(seed.length, 32);
  const first = CultMeshQuicNativeRuntime.peerIdFromSeed(seed);
  const second = CultMeshQuicNativeRuntime.peerIdFromSeed(seed);
  assert.equal(first.peerId.length, 32);
  assert.equal(first.spkiDer.length, 44);
  assert.match(first.peerIdHex, /^[0-9a-f]{64}$/);
  assert.deepEqual(first.peerId, second.peerId);
  assert.deepEqual(first.spkiDer, second.spkiDer);
});

test("CultMeshQuicNativeRuntime opens and closes an RPK endpoint with ALPN cultmesh-state-v1", async (t) => {
  if (!nativeBridgeAvailable()) {
    t.skip("No native cultnet_quic binary is available.");
    return;
  }
  const runtime = await CultMeshQuicNativeRuntime.open();
  try {
    const identity = generateQuicRpkIdentity();
    const { endpointId, boundPort } = runtime.endpointOpen(
      "127.0.0.1:0",
      identity.seed,
      CULTNET_QUIC_ENDPOINT_ENABLE_SERVER,
      CULTNET_QUIC_TRUST_ALLOW_ANY_RPK,
      [],
      CULTMESH_REALTIME_ALPN,
    );
    assert.ok(boundPort > 0);
    runtime.endpointClose(endpointId);
  } finally {
    await runtime.release();
  }
});

test("loopback RPK connection delivers stream bytes and RFC 9221 datagrams end to end", async (t) => {
  if (!nativeBridgeAvailable()) {
    t.skip("No native cultnet_quic binary is available.");
    return;
  }
  const runtime = await CultMeshQuicNativeRuntime.open();
  try {
    const serverId = generateQuicRpkIdentity();
    const clientId = generateQuicRpkIdentity();
    const { endpointId: serverEndpoint, boundPort } = runtime.endpointOpen(
      "127.0.0.1:0",
      serverId.seed,
      CULTNET_QUIC_ENDPOINT_ENABLE_SERVER,
      CULTNET_QUIC_TRUST_ALLOW_ANY_RPK,
      [],
      CULTMESH_REALTIME_ALPN,
    );
    const { endpointId: clientEndpoint } = runtime.endpointOpen(
      "0.0.0.0:0",
      clientId.seed,
      CULTNET_QUIC_ENDPOINT_CLIENT_ONLY,
      CULTNET_QUIC_TRUST_ALLOW_LIST,
      [serverId.peerId],
      CULTMESH_REALTIME_ALPN,
    );

    const accepted = waitFor<{ connectionId: bigint; peerId: Uint8Array }>((resolve) => {
      runtime.onEndpointEvent(serverEndpoint, (event) => {
        if (event.type === CULTNET_QUIC_EVENT_CONNECTION_ACCEPTED) {
          resolve({ connectionId: event.connectionId, peerId: event.peerId });
        }
      });
    });

    const clientConn = runtime.connectionOpen(
      clientEndpoint,
      `127.0.0.1:${boundPort}`,
      "127.0.0.1",
      serverId.peerId,
    );
    const clientConnected = waitFor<Uint8Array>((resolve) => {
      runtime.onConnectionEvent(clientConn, (event) => {
        if (event.type === CULTNET_QUIC_EVENT_CONNECTION_CONNECTED) resolve(event.peerId);
      });
    });

    const { connectionId: serverConn, peerId: acceptedPeerId } = await accepted;
    const connectedPeerId = await clientConnected;
    assert.equal(peerIdToHex(acceptedPeerId), clientId.peerIdHex);
    assert.equal(peerIdToHex(connectedPeerId), serverId.peerIdHex);

    const serverChunks: Uint8Array[] = [];
    let openedFlags = 0;
    const serverStreamDone = waitFor<Uint8Array>((resolve) => {
      runtime.onConnectionEvent(serverConn, (event) => {
        if (event.type === CULTNET_QUIC_EVENT_STREAM_OPENED) {
          openedFlags = event.flags;
          return;
        }
        if (event.type === CULTNET_QUIC_EVENT_STREAM_DATA) {
          if (event.payload.length > 0) serverChunks.push(event.payload);
          if (serverChunks.reduce((n, b) => n + b.length, 0) >= 4) {
            resolve(Buffer.concat(serverChunks));
          }
        }
      });
    });

    const streamId = runtime.streamOpen(clientConn, false);
    assert.equal(runtime.streamSend(streamId, new Uint8Array([1, 2, 3, 4]), true), CULTNET_QUIC_OK);

    const receivedStream = await serverStreamDone;
    assert.notEqual(openedFlags & CULTNET_QUIC_FLAG_UNIDIRECTIONAL, 0);
    assert.deepEqual(Array.from(receivedStream), [1, 2, 3, 4]);

    // RFC 9221 datagram round-trip
    const maxDatagramSize = runtime.connectionMaxDatagramSize(clientConn);
    assert.ok(maxDatagramSize > 0, `expected positive MaxDatagramSize, got ${maxDatagramSize}`);
    const serverDatagram = waitFor<Uint8Array>((resolve) => {
      runtime.onConnectionEvent(serverConn, (event) => {
        if (event.type === CULTNET_QUIC_EVENT_DATAGRAM_RECEIVED) resolve(event.payload);
      });
    });
    runtime.connectionSendDatagram(clientConn, new Uint8Array([9, 8, 7]));
    assert.deepEqual(Array.from(await serverDatagram), [9, 8, 7]);

    runtime.connectionClose(clientConn, 0n);
    runtime.connectionClose(serverConn, 0n);
    runtime.endpointClose(clientEndpoint);
    runtime.endpointClose(serverEndpoint);
  } finally {
    await runtime.release();
  }
});

test("ALPN mismatch (cultnet-quic-v1 vs cultmesh-state-v1) fails closed during handshake", async (t) => {
  if (!nativeBridgeAvailable()) {
    t.skip("No native cultnet_quic binary is available.");
    return;
  }
  const runtime = await CultMeshQuicNativeRuntime.open();
  try {
    const serverId = generateQuicRpkIdentity();
    const clientId = generateQuicRpkIdentity();
    const { endpointId: serverEndpoint, boundPort } = runtime.endpointOpen(
      "127.0.0.1:0",
      serverId.seed,
      CULTNET_QUIC_ENDPOINT_ENABLE_SERVER,
      CULTNET_QUIC_TRUST_ALLOW_ANY_RPK,
      [],
      CULTMESH_REALTIME_ALPN,
    );
    const { endpointId: clientEndpoint } = runtime.endpointOpen(
      "0.0.0.0:0",
      clientId.seed,
      CULTNET_QUIC_ENDPOINT_CLIENT_ONLY,
      CULTNET_QUIC_TRUST_ALLOW_LIST,
      [serverId.peerId],
      "cultnet-quic-v1",
    );

    const clientConn = runtime.connectionOpen(
      clientEndpoint,
      `127.0.0.1:${boundPort}`,
      "127.0.0.1",
      serverId.peerId,
    );
    const outcome = await waitFor<string>((resolve) => {
      runtime.onConnectionEvent(clientConn, (event) => {
        if (event.type === CULTNET_QUIC_EVENT_CONNECTION_CONNECTED) resolve("connected");
        if (event.type === CULTNET_QUIC_EVENT_CONNECTION_SHUTDOWN) resolve("shutdown");
      });
    });
    assert.equal(outcome, "shutdown", "mismatched ALPN must fail closed with CONNECTION_SHUTDOWN");

    runtime.endpointClose(clientEndpoint);
    runtime.endpointClose(serverEndpoint);
  } finally {
    await runtime.release();
  }
});

test("F7: a 64-bit event code round-trips exactly through the struct decode", async (t) => {
  if (!nativeBridgeAvailable()) {
    t.skip("No native cultnet_quic binary is available.");
    return;
  }
  const runtime = await CultMeshQuicNativeRuntime.open();
  try {
    const serverId = generateQuicRpkIdentity();
    const clientId = generateQuicRpkIdentity();
    const { endpointId: serverEndpoint, boundPort } = runtime.endpointOpen(
      "127.0.0.1:0",
      serverId.seed,
      CULTNET_QUIC_ENDPOINT_ENABLE_SERVER,
      CULTNET_QUIC_TRUST_ALLOW_ANY_RPK,
      [],
      CULTMESH_REALTIME_ALPN,
    );
    const { endpointId: clientEndpoint } = runtime.endpointOpen(
      "0.0.0.0:0",
      clientId.seed,
      CULTNET_QUIC_ENDPOINT_CLIENT_ONLY,
      CULTNET_QUIC_TRUST_ALLOW_LIST,
      [serverId.peerId],
      CULTMESH_REALTIME_ALPN,
    );

    for (const code of [(1n << 53n) + 1n, (1n << 62n) - 1n]) {
      const accepted = waitFor<bigint>((resolve) => {
        runtime.onEndpointEvent(serverEndpoint, (event) => {
          if (event.type === CULTNET_QUIC_EVENT_CONNECTION_ACCEPTED) resolve(event.connectionId);
        });
      });
      const clientConn = runtime.connectionOpen(
        clientEndpoint,
        `127.0.0.1:${boundPort}`,
        "127.0.0.1",
        serverId.peerId,
      );
      const clientConnected = waitFor<void>((resolve) => {
        runtime.onConnectionEvent(clientConn, (event) => {
          if (event.type === CULTNET_QUIC_EVENT_CONNECTION_CONNECTED) resolve();
        });
      });
      const serverConn = await accepted;
      await clientConnected;

      const seenOnClient = waitFor<bigint>((resolve) => {
        runtime.onConnectionEvent(clientConn, (event) => {
          if (event.type === CULTNET_QUIC_EVENT_CONNECTION_SHUTDOWN) resolve(event.code);
        });
      });
      runtime.connectionClose(serverConn, code, "f7");
      const seen = await seenOnClient;
      assert.equal(typeof seen, "bigint", "a decoded event code must always be bigint, never number");
      assert.equal(seen, code, `shutdown code ${code} must round-trip exactly through the struct decode`);
    }

    runtime.endpointClose(clientEndpoint);
    runtime.endpointClose(serverEndpoint);
  } finally {
    await runtime.release();
  }
});

test(
  "P10b: a throwing onFault handler is isolated — the pump survives and other connections' handlers still run",
  { timeout: 10_000 },
  async (t) => {
    if (!nativeBridgeAvailable()) {
      t.skip("No native cultnet_quic binary is available.");
      return;
    }
    const runtime = await CultMeshQuicNativeRuntime.open();
    try {
      const serverId = generateQuicRpkIdentity();
      const clientId = generateQuicRpkIdentity();
      const { endpointId: serverEndpoint, boundPort } = runtime.endpointOpen(
        "127.0.0.1:0",
        serverId.seed,
        CULTNET_QUIC_ENDPOINT_ENABLE_SERVER,
        CULTNET_QUIC_TRUST_ALLOW_ANY_RPK,
        [],
        CULTMESH_REALTIME_ALPN,
      );
      const { endpointId: clientEndpoint } = runtime.endpointOpen(
        "0.0.0.0:0",
        clientId.seed,
        CULTNET_QUIC_ENDPOINT_CLIENT_ONLY,
        CULTNET_QUIC_TRUST_ALLOW_LIST,
        [serverId.peerId],
        CULTMESH_REALTIME_ALPN,
      );

      // Connection B: established before A faults.
      const acceptedB = waitFor<bigint>((resolve) => {
        runtime.onEndpointEvent(serverEndpoint, (event) => {
          if (event.type === CULTNET_QUIC_EVENT_CONNECTION_ACCEPTED) resolve(event.connectionId);
        });
      });
      const clientB = runtime.connectionOpen(
        clientEndpoint,
        `127.0.0.1:${boundPort}`,
        "127.0.0.1",
        serverId.peerId,
      );
      const clientBConnected = waitFor<void>((resolve) => {
        runtime.onConnectionEvent(clientB, (event) => {
          if (event.type === CULTNET_QUIC_EVENT_CONNECTION_CONNECTED) resolve();
        });
      });
      const serverB = await acceptedB;
      const serverBData = waitFor<Uint8Array>((resolve) => {
        runtime.onConnectionEvent(serverB, (event) => {
          if (event.type === CULTNET_QUIC_EVENT_STREAM_DATA && event.payload.length > 0) {
            resolve(event.payload);
          }
        });
      });
      await clientBConnected;

      // Connection A: both its connection listener and its onFault throw on first event.
      const serverAFaulted = waitFor<void>((resolve) => {
        runtime.onEndpointEvent(serverEndpoint, (event) => {
          if (event.type !== CULTNET_QUIC_EVENT_CONNECTION_ACCEPTED) return;
          runtime.onConnectionEvent(
            event.connectionId,
            () => {
              throw new Error("P10b: connection A's listener always throws.");
            },
            () => {
              resolve();
              throw new Error("P10b: connection A's onFault also throws.");
            },
          );
        });
      });
      const clientA = runtime.connectionOpen(
        clientEndpoint,
        `127.0.0.1:${boundPort}`,
        "127.0.0.1",
        serverId.peerId,
      );
      const clientAConnected = waitFor<void>((resolve) => {
        runtime.onConnectionEvent(clientA, (event) => {
          if (event.type === CULTNET_QUIC_EVENT_CONNECTION_CONNECTED) resolve();
        });
      });
      await clientAConnected;
      const streamA = runtime.streamOpen(clientA, false);
      runtime.streamSend(streamA, new Uint8Array([1]), true);
      await serverAFaulted;

      // Prove B's handler is still live after A's onFault threw.
      const streamB = runtime.streamOpen(clientB, false);
      runtime.streamSend(streamB, new Uint8Array([9, 9, 9]), true);
      const payload = await serverBData;
      assert.deepEqual(
        Array.from(payload),
        [9, 9, 9],
        "connection B must still deliver frames after A's onFault threw",
      );

      runtime.connectionClose(clientA, 0n);
      runtime.connectionClose(clientB, 0n);
      runtime.connectionClose(serverB, 0n);
      runtime.endpointClose(clientEndpoint);
      runtime.endpointClose(serverEndpoint);
    } finally {
      await runtime.release();
    }
  },
);

test("fix 2: release() refuses a call with no outstanding reference", async (t) => {
  if (!nativeBridgeAvailable()) {
    t.skip("No native cultnet_quic binary is available.");
    return;
  }
  const runtime = await CultMeshQuicNativeRuntime.open();
  await runtime.release();
  await assert.rejects(runtime.release(), /no outstanding reference/i);
});

test("post-release FFI guard: all host FFI methods refuse or safely no-op after release() closes the handle", async (t) => {
  if (!nativeBridgeAvailable()) {
    t.skip("No native cultnet_quic binary is available.");
    return;
  }
  const id = generateQuicRpkIdentity();
  const runtime = await CultMeshQuicNativeRuntime.open();
  assert.equal(runtime.isClosed, false);
  await runtime.release();
  assert.equal(runtime.isClosed, true);
  assert.equal(CultMeshQuicNativeRuntime.refCount, 0);

  // Retain and all non-close host FFI methods must reject/throw without touching the freed handle.
  assert.throws(() => runtime.retain(), /closed/i);
  assert.throws(
    () =>
      runtime.endpointOpen(
        "127.0.0.1:0",
        id.seed,
        CULTNET_QUIC_ENDPOINT_CLIENT_ONLY,
        CULTNET_QUIC_TRUST_ALLOW_ANY_RPK,
        [],
        CULTMESH_REALTIME_ALPN,
      ),
    /closed/i,
  );
  assert.throws(() => runtime.endpointSetPeerAllowed(1n, id.peerId, true), /closed/i);
  assert.throws(() => runtime.connectionOpen(1n, "127.0.0.1:1234", "localhost", id.peerId), /closed/i);
  assert.throws(() => runtime.connectionMaxDatagramSize(1n), /closed/i);
  assert.throws(() => runtime.connectionSendDatagram(1n, new Uint8Array([1, 2, 3])), /closed/i);
  assert.throws(() => runtime.streamOpen(1n, false), /closed/i);
  assert.throws(() => runtime.streamSend(1n, new Uint8Array([1, 2, 3]), false), /closed/i);

  // Close methods must safely no-op instead of passing a freed handle to koffi.
  assert.doesNotThrow(() => runtime.endpointClose(1n));
  assert.doesNotThrow(() => runtime.connectionClose(1n, 0n));
  assert.doesNotThrow(() => runtime.streamClose(1n, 42n));

  // nextEvent must also refuse to call koffi after close.
  const next = await (
    runtime as unknown as {
      nextEvent(timeoutMs: number, payload: Uint8Array | null, capacity: number): Promise<{ status: number }>;
    }
  ).nextEvent(0, null, 0);
  assert.equal(next.status, CULTNET_QUIC_ERR_BAD_CALL);

  // Shared runtime remains cleanly reopenable afterwards.
  const reopened = await CultMeshQuicNativeRuntime.open();
  try {
    assert.equal(reopened.isClosed, false);
    assert.equal(CultMeshQuicNativeRuntime.refCount, 1);
  } finally {
    await reopened.release();
    assert.equal(CultMeshQuicNativeRuntime.refCount, 0);
  }
});

test("negative grep: no koffi callbacks, .async only on nextEvent", () => {
  const source = readFileSync(join(__dirname, "..", "..", "src", "realtime-quic-native.ts"), "utf8");
  const asyncUses = [...source.matchAll(/\.async\b/g)];
  assert.ok(asyncUses.length > 0, "expected at least one .async use for nextEvent");
  for (const match of asyncUses) {
    const before = source.slice(Math.max(0, match.index! - 40), match.index!);
    assert.match(before, /nextEvent/i, "the only .async reference must be nextEvent");
  }
  assert.doesNotMatch(source, /koffi\.register/, "no koffi callbacks");
});

const MEMORY_PROBE_SCRIPT = `
const { CultMeshQuicNativeRuntime } = require(process.argv[1]);
(async () => {
  const runtime = await CultMeshQuicNativeRuntime.open();
  const nextEvent = runtime.nextEvent.bind(runtime);
  try {
    for (let i = 0; i < 2000; i += 1) await nextEvent(0, null, 0);
    global.gc();
    const before = process.memoryUsage().rss;
    const ITERATIONS = 200000;
    for (let i = 0; i < ITERATIONS; i += 1) await nextEvent(0, null, 0);
    global.gc();
    const after = process.memoryUsage().rss;
    process.stdout.write(JSON.stringify({ before, after, growthBytes: after - before, ITERATIONS }));
  } finally {
    await runtime.release();
  }
})().catch((error) => {
  console.error(error);
  process.exit(1);
});
`;

test(
  "memory: sustained nextEvent calls do not leak koffi-allocated out-parameter buffers",
  { timeout: 60_000 },
  (t) => {
    if (!nativeBridgeAvailable()) {
      t.skip("No native cultnet_quic binary is available.");
      return;
    }

    const modulePath = require.resolve("../src/realtime-quic-native");
    const result = spawnSync(process.execPath, ["--expose-gc", "-e", MEMORY_PROBE_SCRIPT, modulePath], {
      encoding: "utf8",
      env: process.env,
    });
    if (result.status !== 0 || typeof result.stdout !== "string" || result.stdout.trim().length === 0) {
      if (/--expose-gc/.test(result.stderr ?? "")) {
        t.skip("this Node build does not support --expose-gc.");
        return;
      }
      assert.fail(
        `memory probe child process failed (status ${String(result.status)}):\n${result.stderr ?? "(no stderr)"}`,
      );
    }

    const { before, after, growthBytes, ITERATIONS } = JSON.parse(result.stdout.trim()) as {
      before: number;
      after: number;
      growthBytes: number;
      ITERATIONS: number;
    };
    const BOUND_BYTES = 18 * 1024 * 1024;
    assert.ok(
      growthBytes < BOUND_BYTES,
      `RSS grew by ${growthBytes} bytes (${(growthBytes / 1024 / 1024).toFixed(2)} MiB, from ${before} to ${after}) ` +
        `over ${ITERATIONS} nextEvent calls; expected it to stay under ${BOUND_BYTES / 1024 / 1024} MiB once ` +
        "out-parameter buffers are reused instead of allocated per call.",
    );
  },
);
