# cultnet-quic

Unified CultNet QUIC substrate built on `quinn` 0.11, `rustls` 0.23 (`ring`), RFC 9221 unreliable datagrams, and RFC 7250 Ed25519 Raw Public Keys (RPK), exposed natively as a Rust crate (`rlib`) and as a callback-free poll-queue C ABI (`cdylib`, `include/cultnet_quic.h`).

## Identity & Trust

- `PeerId([u8; 32]) = SHA-256(RFC 8410 Ed25519 44-byte SPKI DER)`.
- `RpkIdentity::from_seed` matches `ed25519_dalek::SigningKey::from_bytes(&seed)` byte-for-byte and scrubs private seed material on drop via `zeroize`.
- `TrustPolicy` defaults to fail-closed (`AllowList` empty). Peers are verified via `RpkVerifier` (`requires_raw_public_keys() == true`, `client_auth_mandatory() == true`, `verify_tls13_signature_with_raw_key`). `AllowAnyRpk` requires explicit caller opt-in.

## Transport & Framing

- ALPN: defaults to `cultnet-quic-v1`, with an optional per-endpoint ALPN override in `cultnet_quic_endpoint_open` (`alpn_utf8`, used by CultMesh for `cultmesh-state-v1`).
- Unreliable messages: RFC 9221 connection datagrams (`send_datagram` / `recv_datagram` / `max_datagram_size`), failing closed when payload exceeds `max_datagram_size()`.
- Reliable streams: `open_bi`/`accept_bi` and `open_uni`/`accept_uni` plus 4-byte big-endian length-prefixed framing (`encode_frame`, `LengthPrefixedMessageFramer`) matching `cultnet-rs/src/framing.rs`.
- Native C ABI (`include/cultnet_quic.h`): 80-byte `cultnet_quic_event`, monotonic non-zero `u64` IDs, 16 callback-free exports, `in_flight` quiesce on `cultnet_quic_runtime_close`, and `CONNECTION_SHUTDOWN` emitted once per connection ID.

## Build & Test

```sh
cargo test --locked --manifest-path packages/cultnet-quic/Cargo.toml
```
