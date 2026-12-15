# GameCult.Networking.Quic

`netstandard2.1` managed P/Invoke bindings and safe runtime pump for `cultnet_quic` (`quinn` + RFC 9221 unreliable datagrams + RFC 7250 Ed25519 Raw Public Keys).

## Features

- `QuicRpkIdentity` and `QuicPeerId`: deterministic 32-byte Ed25519 seeds and `SHA-256(RFC 8410 SPKI DER)` peer IDs.
- `QuicTrustPolicy`: fail-closed default allowlist with dynamic `SetPeerAllowed`, single-peer pinning, and explicit `AllowAnyRpkInsecureOptIn`.
- `QuicRuntime`: `SafeHandle`-backed native runtime with a single callback-free pump thread and clean quiesce on disposal.
- `QuicEndpoint`, `QuicConnection`, `QuicStream`, and `CultNetQuicFrameCodec`: bidirectional/unidirectional reliable streams, 4-byte BE length-prefixed framing, and RFC 9221 unreliable datagrams.
