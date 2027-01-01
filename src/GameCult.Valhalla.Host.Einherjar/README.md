# GameCult.Valhalla.Host.Einherjar

`GameCult.Valhalla.Host.Einherjar` is the `netstandard2.1` Policy DSL compiler bridge for Valhalla hosts (`ValhallaPolicyDslCompiler`, `PolicySubmissionResult`).

## Bounded Primitives Only

Valhalla league policies are **bounded declarative arrangements of existing Einherjar and Valkyrja primitives** (`SubmissionKind.PolicyDsl` compiled from Pythonic Policy DSL, alongside `SubmissionKind.BuiltIn` host-registered baselines) — **not** arbitrary executable code or compiled DLL submissions.

If competitors participating in Valhalla leagues need additional policy expressiveness, new primitives are added to the shared Einherjar/Valkyrja runtime so every participant gets access to the same bounded surface.

## Ontology Digest Binding

`ValhallaPolicyDslCompiler.TryCompilePolicyDsl` / `CompilePolicyDsl` compiles DSL source via `PythonicPolicyParser.TryCompile` and computes canonical SHA-256 digests (`SourceSha256` and `SmartObjectOntology.ComputeCanonicalDigest()`) strictly on compilation success.
