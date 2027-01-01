# GameCult.Valhalla.Host

`GameCult.Valhalla.Host` provides closed-world assembly auditing (`ValhallaSubmissionAuditor`, `ValhallaAuditPolicy`) and collectible in-process loading (`IsolatedBotLoadContext`, `IsolatedSubmissionHandle<TBrain>`) for compiled .NET bot submissions.

## Trust Boundary

**`ValhallaSubmissionAuditor` is a determinism and API-surface policy checker for trusted or first-party bots — it is NOT a memory-safe OS sandbox for hostile third-party DLLs.**

- The auditor inspects PE/CLI headers, metadata tables, type/member references, and CIL opcodes to enforce closed-world determinism rules (blocking non-deterministic APIs such as `Random`, `DateTime`, `EqualityComparer<T>.Default`, `Comparer<T>.Default`, unsealed/mutable static state, P/Invoke, unmanaged pointers, and symlink/reparse-point sibling escapes) and loads audited bundles into a collectible `AssemblyLoadContext`.
- However, in-process CoreCLR metadata/IL scanning without full runtime verification (`ILVerify`) and OS isolation cannot guarantee memory safety, stack-overflow containment, or hard resource isolation against maliciously hand-crafted binaries.
- **Untrusted or adversarial third-party bots MUST be executed out-of-process inside an OS container or dedicated subprocess with OS-enforced CPU, memory, and filesystem/network quotas.**
