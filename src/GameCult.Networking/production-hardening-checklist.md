# GameCult.Networking Production Hardening Checklist

This library is readying itself for trusted local mesh use: localhost, LAN, or
controlled self-hosted runtime clusters such as Epiphany and Aquarium. It is
not yet claiming sainthood on the public internet.

## Local-mesh baseline now covered

- separate connection-attempt and auth-attempt throttles in `Server`
- versioned session tokens that supersede older issued tokens
- bounded reconnect backoff with jitter in `Client`
- raw payload logging gated behind explicit diagnostic opt-in
- schema-first raw document/snapshot lane with exact `schemaId` routing

## Missing hostile-network organs

### Transport posture

- Plaintext custom RUDP and shared-key LiteNetLib remain strictly for **trusted loopback or private WireGuard networks**; neither provides transport-level TLS or asymmetric peer identity.
- For untrusted networks, **`cultnet-quic`** (`GameCult.Networking.Quic`, TLS 1.3 with mutual Ed25519 RPK) is the sole supported transport.
- Browser edges must terminate TLS (`wss://`) and enforce explicit `AllowedOrigins` (CSWSH protection) plus `AuthorizeAsync` in `GameCult.Networking.WebSockets`.

### Credential and replay posture

- login/register payloads are AES-GCM encrypted with per-message nonces derived via `DeriveFieldNonce` (`cultnet.field-nonce.v1` HMAC-SHA256, parity across C# / `cultnet-rs` / `cultnet-ts` / `cultnet-py`)
- session tokens are signed and versioned
- replay resistance is still scoped to token expiry + supersession semantics,
  not a broader anti-replay protocol

Before hostile exposure:

- define replay expectations explicitly
- add adversarial tests around token reuse, stale reconnects, and reordered
  message delivery

### Session rotation and revocation

- superseded tokens are rejected once a newer session version is issued
- there is still no broader account-session management surface for:
  - explicit logout-all
  - administrative revocation
  - multi-device policy

### Input abuse and malformed payload handling

- malformed MessagePack is rejected by the serializer path
- TCP framed, WebSocket, and RUDP transports enforce bounded frame/payload ceilings (`16 MiB` TCP framed default, `4 MiB` WebSocket default, `MaxPendingFragmentBytes = 4 MiB` / `MaxFragmentsPerSet = 4096` (C#, `cultnet-rs`) / `256` (`cultnet-ts`, `cultnet-py`) RUDP, and `MaxPasswordLength = 1024` before Argon2); legacy LiteNetLib still relies on its underlying peer packet boundary without an independent application envelope cap

Before hostile exposure:

- add configurable payload-size ceilings on legacy LiteNetLib envelopes as well
- add stress tests for sustained oversized and malformed inputs
- decide what gets dropped, logged, or disconnected across all transports

### Replication abuse cases

- raw snapshot/document replication assumes peers already share payload schema
  and trust boundaries
- there is not yet an adversarial policy for untrusted replication partners

Before hostile exposure:

- define peer authorization for raw snapshot/document lanes
- test unknown schema spam, snapshot flooding, and incompatible payload storms

### Missing tests

Still wanted before claiming internet-grade readiness:

- live client/server auth integration tests
- reconnect storm tests
- session supersession across multiple clients
- message-size and malformed-frame abuse tests
- load and soak tests for rate limiting and session refresh
