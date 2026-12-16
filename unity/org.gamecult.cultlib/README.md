# CultLib for Unity

This package is generated from the CultLib .NET projects. It carries the same
CultCache, CultNet, and CultMesh assemblies consumed through NuGet by normal
.NET applications, staged as Unity-compatible managed plugins. Windows x64
builds also receive `GameCult.Networking.Quic.dll` and `cultnet_quic.dll`
(built from `packages/cultnet-quic` over Rust `quinn`, `rustls` RFC 7250
Ed25519 Raw Public Keys, and RFC 9221 unreliable datagrams); third-party crate
notices are included under `Third Party Notices/CULTNET-QUIC-NOTICES.txt`.

Build it with `scripts/build-unity-package.ps1`. Do not edit generated plugin
assemblies in the package output.

Install version `4.0.0` through Unity Package Manager with:

```text
https://github.com/GameCult/CultLib.git?path=/unity/org.gamecult.cultlib#cultlib-unity-v4.0.0
```

The package depends on `org.gamecult.cultmath` (exactly 0.5.1) and does not
carry its own `CultMath.dll`. Unity Package Manager resolves git packages only
from the project manifest, so add CultMath beside CultLib in
`Packages/manifest.json`:

```text
"org.gamecult.cultmath": "https://github.com/GameCult/CultLib.git?path=/packages/cultmath/unity/org.gamecult.cultmath#cultmath-unity-v0.5.1"
```

CultMesh chooses mapped memory for reachable same-machine bodies and advertised
QUIC (`cultmesh-state+quic://host:port?peer-id=<64-hex>`) for remote realtime
state. Applications register `GameCult.Mesh.CultMeshQuicRealtimeTransportConnector`;
they do not load or configure native QUIC runtimes directly. Schemas, commands,
receipts, and immutable content remain on their typed control/content planes.
