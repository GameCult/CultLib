# Einherjar for Unity

This package provides the precompiled `GameCult.Einherjar.dll` (`netstandard2.1`)
managed plugin for Unity: deterministic tactical AI primitives (`IEinheri`,
`IEinheriMotionModel`, `EinheriObservation`, `EinheriAffordanceCatalog`,
`EinherjarSpatialTactics`, `EinherjarRegistry`, `EinherjarCoordinator`,
`EinherjarRng`, `GoapPlanner`, `UtilityCurves`, behavior-tree nodes, and
built-in GOAP, utility, and behavior-tree brains).

Build and inspect the package from the repository root:

```powershell
.\scripts\build-unity-package.ps1 -Package einherjar
```

Update the tracked plugin DLL from source with:

```powershell
.\scripts\build-unity-package.ps1 -Package einherjar -UpdateTemplate
```

Install version `0.1.0` through Unity Package Manager with:

```text
https://github.com/GameCult/CultLib.git?path=/unity/org.gamecult.einherjar#einherjar-unity-v0.1.0
```
