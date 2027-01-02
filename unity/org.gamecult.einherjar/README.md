# Einherjar for Unity

This package provides the precompiled `GameCult.Einherjar.dll` (`netstandard2.1`)
managed plugin for Unity: deterministic tactical AI primitives (`IEinheri`,
`IEinheriMotionModel`, `EinheriObservation`, `SmartObjectOntology`,
`EinherjarSpatialTactics`, `EinherjarRegistry`, `EinherjarCoordinator`,
`EinherjarRng`, `GoapPlanner`, `UtilityCurves`, behavior-tree nodes,
built-in GOAP/utility/behavior-tree brains, and the reactive `GameCult.Einherjar.Policy` DSL (`EinherjarPolicyBrain`)).

Build and inspect the package from the repository root:

```powershell
.\scripts\build-unity-package.ps1 -Package einherjar
```

Update the tracked plugin DLL from source with:

```powershell
.\scripts\build-unity-package.ps1 -Package einherjar -UpdateTemplate
```

Install version `0.4.0` through Unity Package Manager with:

```text
https://github.com/GameCult/CultLib.git?path=/unity/org.gamecult.einherjar#einherjar-unity-v0.4.0
```

(Note: the `einherjar-unity-v0.4.0` release tag is published on merge.)
