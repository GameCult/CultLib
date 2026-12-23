using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using GameCult.Einherjar;
using GameCult.Einherjar.Policy;

namespace GameCult.Valhalla.Host
{
    /// <summary>
    /// Exception raised when a submitted policy or compiled assembly fails Valhalla security or contract auditing.
    /// </summary>
    public sealed class ValhallaAuditViolationException : InvalidOperationException
    {
        /// <summary>
        /// Initializes a <see cref="ValhallaAuditViolationException"/> with one or more diagnostic violations.
        /// </summary>
        public ValhallaAuditViolationException(IReadOnlyList<string> violations)
            : base($"Valhalla submission failed audit ({(violations ?? Array.Empty<string>()).Count} violation(s)): {string.Join("; ", violations ?? Array.Empty<string>())}")
        {
            Violations = violations ?? Array.Empty<string>();
        }

        /// <summary>Detailed audit violation messages.</summary>
        public IReadOnlyList<string> Violations { get; }
    }

    /// <summary>
    /// Result of Tier-1 Pythonic Policy DSL auditing and compilation.
    /// </summary>
    public sealed class PolicySubmissionResult
    {
        /// <summary>Compiled deterministic Einherjar policy bytecode.</summary>
        public CompiledPolicy Policy { get; }

        /// <summary>Lowercase SHA-256 hex digest of exact UTF-8 source bytes.</summary>
        public string SourceSha256 { get; }

        /// <summary>
        /// Initializes a <see cref="PolicySubmissionResult"/>.
        /// </summary>
        public PolicySubmissionResult(CompiledPolicy policy, string sourceSha256)
        {
            Policy = policy ?? throw new ArgumentNullException(nameof(policy));
            SourceSha256 = sourceSha256 ?? throw new ArgumentNullException(nameof(sourceSha256));
        }
    }

    /// <summary>
    /// Collectible handle wrapping an audited, isolated compiled assembly and its resolved brain type.
    /// Calling <see cref="Unload"/> or <see cref="Dispose"/> unloads the context and clears strong references
    /// so <see cref="LoadContextWeakReference"/> can be reclaimed by GC.
    /// </summary>
    public sealed class IsolatedSubmissionHandle : IDisposable
    {
        private IsolatedBotLoadContext? _loadContext;
        private Assembly? _assembly;
        private Type? _resolvedType;
        private bool _unloaded;

        internal IsolatedSubmissionHandle(
            IsolatedBotLoadContext loadContext,
            Assembly assembly,
            Type resolvedType,
            string sourceSha256,
            WeakReference loadContextWeakReference)
        {
            _loadContext = loadContext;
            _assembly = assembly;
            _resolvedType = resolvedType;
            SourceSha256 = sourceSha256;
            LoadContextWeakReference = loadContextWeakReference;
        }

        /// <summary>Loaded isolated assembly (throws if unloaded).</summary>
        public Assembly Assembly => _assembly ?? throw new ObjectDisposedException(nameof(IsolatedSubmissionHandle));

        /// <summary>Resolved single public parameterless brain type (throws if unloaded).</summary>
        public Type ResolvedType => _resolvedType ?? throw new ObjectDisposedException(nameof(IsolatedSubmissionHandle));

        /// <summary>Lowercase SHA-256 hex digest of the audited main assembly bytes.</summary>
        public string SourceSha256 { get; }

        /// <summary>Weak reference tracking the collectible <see cref="IsolatedBotLoadContext"/>.</summary>
        public WeakReference LoadContextWeakReference { get; }

        /// <summary>
        /// Instantiates a fresh instance of <see cref="ResolvedType"/> cast to <typeparamref name="TBrain"/>.
        /// </summary>
        public TBrain CreateInstance<TBrain>() where TBrain : class
        {
            Type type = ResolvedType;
            object? instance = Activator.CreateInstance(type);
            if (instance is TBrain typed)
            {
                return typed;
            }
            throw new InvalidOperationException($"Type '{type.FullName}' does not implement '{typeof(TBrain).FullName}'.");
        }

        /// <summary>
        /// Initiates unloading of the collectible <see cref="IsolatedBotLoadContext"/> and releases strong references.
        /// </summary>
        public void Unload()
        {
            if (_unloaded)
            {
                return;
            }
            _unloaded = true;
            _assembly = null;
            _resolvedType = null;
            IsolatedBotLoadContext? ctx = _loadContext;
            _loadContext = null;
            ctx?.Unload();
        }

        /// <inheritdoc />
        public void Dispose()
        {
            Unload();
        }
    }

    /// <summary>
    /// Two-tier submission auditor for Valhalla: Tier-1 Pythonic Policy DSL bytecode compilation
    /// and Tier-2 PE/IL metadata auditing plus collectible <see cref="IsolatedBotLoadContext"/> loading.
    /// </summary>
    public static class ValhallaSubmissionAuditor
    {
        /// <summary>
        /// Attempts to compile Pythonic Policy DSL <paramref name="source"/> into <see cref="PolicySubmissionResult"/>
        /// with exact UTF-8 SHA-256 digest and line/column error reporting (zero disk/ALC/clock usage).
        /// </summary>
        public static bool TryCompilePolicyDsl(
            string? source,
            out PolicySubmissionResult? result,
            out PolicyCompileError error,
            SmartObjectOntology? ontology = null)
        {
            byte[] utf8 = Encoding.UTF8.GetBytes(source ?? string.Empty);
            string sha256 = ComputeSha256Hex(utf8);

            if (!PythonicPolicyParser.TryCompile(source, out CompiledPolicy compiled, out error, ontology))
            {
                result = null;
                return false;
            }

            result = new PolicySubmissionResult(compiled, sha256);
            return true;
        }

        /// <summary>
        /// Audits and compiles Pythonic Policy DSL <paramref name="source"/>, throwing
        /// <see cref="ValhallaAuditViolationException"/> with line/column detail on failure.
        /// </summary>
        public static PolicySubmissionResult AuditAndCompilePolicyDsl(
            string source,
            SmartObjectOntology? ontology = null)
        {
            if (!TryCompilePolicyDsl(source, out PolicySubmissionResult? result, out PolicyCompileError error, ontology) ||
                result == null)
            {
                throw new ValhallaAuditViolationException(new[] { error.ToString() });
            }
            return result;
        }

        /// <summary>
        /// Inspects a compiled assembly on disk and all non-allowlisted sibling DLLs recursively.
        /// Returns an empty list if clean.
        /// </summary>
        public static IReadOnlyList<string> InspectAssembly(string dllPath, ValhallaAuditPolicy? policy = null)
        {
            if (string.IsNullOrWhiteSpace(dllPath))
            {
                return new[] { "Assembly path cannot be null or whitespace." };
            }

            ValhallaAuditPolicy effective = policy ?? ValhallaAuditPolicy.Default;
            var violations = new List<string>();
            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            InspectAssemblyPathRecursive(dllPath, effective, violations, visited);
            return violations;
        }

        /// <summary>
        /// Audits a compiled assembly on disk and throws <see cref="ValhallaAuditViolationException"/> on any violation.
        /// </summary>
        public static void AuditAssembly(string dllPath, ValhallaAuditPolicy? policy = null)
        {
            IReadOnlyList<string> violations = InspectAssembly(dllPath, policy);
            if (violations.Count > 0)
            {
                throw new ValhallaAuditViolationException(violations);
            }
        }

        /// <summary>
        /// Inspects in-memory PE/IL assembly bytes (and optional sibling DLLs under <paramref name="siblingBaseDir"/>).
        /// </summary>
        public static IReadOnlyList<string> InspectAssemblyBytes(
            byte[] assemblyBytes,
            string assemblyLabel,
            ValhallaAuditPolicy? policy = null,
            string? siblingBaseDir = null)
        {
            if (assemblyBytes == null) throw new ArgumentNullException(nameof(assemblyBytes));

            ValhallaAuditPolicy effective = policy ?? ValhallaAuditPolicy.Default;
            string label = string.IsNullOrWhiteSpace(assemblyLabel) ? "<memory>" : assemblyLabel;
            var violations = new List<string>();
            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            InspectAssemblyBytesInternal(assemblyBytes, label, siblingBaseDir, effective, violations, visited);
            return violations;
        }

        /// <summary>
        /// Audits in-memory PE/IL assembly bytes and throws <see cref="ValhallaAuditViolationException"/> on any violation.
        /// </summary>
        public static void AuditAssemblyBytes(
            byte[] assemblyBytes,
            string assemblyLabel,
            ValhallaAuditPolicy? policy = null,
            string? siblingBaseDir = null)
        {
            IReadOnlyList<string> violations = InspectAssemblyBytes(assemblyBytes, assemblyLabel, policy, siblingBaseDir);
            if (violations.Count > 0)
            {
                throw new ValhallaAuditViolationException(violations);
            }
        }

        /// <summary>
        /// Reads <paramref name="dllPath"/> once into memory, audits its bytes and any non-allowlisted sibling DLLs
        /// under <paramref name="policy"/>, loads it into a collectible <see cref="IsolatedBotLoadContext"/>,
        /// and resolves the single public parameterless concrete <typeparamref name="TBrain"/> type.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static IsolatedSubmissionHandle LoadIsolatedBrain<TBrain>(
            string dllPath,
            ValhallaAuditPolicy? policy = null)
            where TBrain : class
        {
            if (string.IsNullOrWhiteSpace(dllPath))
            {
                throw new ArgumentException("Assembly path cannot be null or whitespace.", nameof(dllPath));
            }

            string fullPath = Path.GetFullPath(dllPath);
            if (!File.Exists(fullPath))
            {
                throw new FileNotFoundException($"Submitted assembly not found: '{fullPath}'.", fullPath);
            }

            ValhallaAuditPolicy effective = policy ?? ValhallaAuditPolicy.Default;
            byte[] mainBytes = File.ReadAllBytes(fullPath);
            string sha256 = ComputeSha256Hex(mainBytes);
            string? baseDir = Path.GetDirectoryName(fullPath);

            AuditAssemblyBytes(mainBytes, Path.GetFileName(fullPath), effective, baseDir);

            var loadContext = new IsolatedBotLoadContext(fullPath, effective);
            var weakRef = new WeakReference(loadContext, trackResurrection: true);
            try
            {
                Assembly asm;
                using (var ms = new MemoryStream(mainBytes, writable: false))
                {
                    asm = loadContext.LoadFromStream(ms);
                }

                Type brainType = ResolveSingleBrainType<TBrain>(asm);
                return new IsolatedSubmissionHandle(loadContext, asm, brainType, sha256, weakRef);
            }
            catch
            {
                loadContext.Unload();
                throw;
            }
        }

        internal static bool ContainsPathTraversal(string refName)
        {
            return refName.IndexOf('/') >= 0 ||
                refName.IndexOf('\\') >= 0 ||
                refName.IndexOf(':') >= 0 ||
                refName.IndexOf("..", StringComparison.Ordinal) >= 0;
        }

        private static string ComputeSha256Hex(byte[] bytes)
        {
            byte[] hash = SHA256.HashData(bytes);
            return Convert.ToHexString(hash).ToLowerInvariant();
        }

        private static Type ResolveSingleBrainType<TBrain>(Assembly asm) where TBrain : class
        {
            var found = new List<Type>();
            Type[] exported = asm.GetExportedTypes();
            for (int i = 0; i < exported.Length; i++)
            {
                Type t = exported[i];
                if (!t.IsAbstract && !t.IsInterface && typeof(TBrain).IsAssignableFrom(t))
                {
                    if (t.GetConstructor(Type.EmptyTypes) != null)
                    {
                        found.Add(t);
                    }
                }
            }

            if (found.Count == 0)
            {
                throw new ValhallaAuditViolationException(new[]
                {
                    $"Submitted assembly contains zero public parameterless {typeof(TBrain).Name} implementations."
                });
            }

            if (found.Count > 1)
            {
                string names = string.Join(", ", found.ConvertAll(static x => x.Name));
                throw new ValhallaAuditViolationException(new[]
                {
                    $"Submitted assembly contains multiple {typeof(TBrain).Name} types ({names}). Export exactly one."
                });
            }

            return found[0];
        }

        private static void InspectAssemblyPathRecursive(
            string dllPath,
            ValhallaAuditPolicy policy,
            List<string> violations,
            HashSet<string> visited)
        {
            string fullPath = Path.GetFullPath(dllPath);
            if (!visited.Add(fullPath))
            {
                return;
            }

            if (!File.Exists(fullPath))
            {
                violations.Add($"Assembly not found: '{fullPath}'.");
                return;
            }

            byte[] bytes = File.ReadAllBytes(fullPath);
            InspectAssemblyBytesInternal(
                bytes,
                Path.GetFileName(fullPath),
                Path.GetDirectoryName(fullPath),
                policy,
                violations,
                visited);
        }

        private static void InspectAssemblyBytesInternal(
            byte[] assemblyBytes,
            string asmLabel,
            string? baseDir,
            ValhallaAuditPolicy policy,
            List<string> violations,
            HashSet<string> visited)
        {
            using var stream = new MemoryStream(assemblyBytes, writable: false);
            using var peReader = new PEReader(stream);
            if (!peReader.HasMetadata)
            {
                violations.Add($"[{asmLabel}] File is not a valid managed .NET assembly.");
                return;
            }

            MetadataReader reader = peReader.GetMetadataReader();
            var sigProvider = new PointerDetectingTypeProvider();

            // 1. AssemblyReference allowlist + recursive sibling audit with path-traversal guard
            foreach (AssemblyReferenceHandle handle in reader.AssemblyReferences)
            {
                AssemblyReference aref = reader.GetAssemblyReference(handle);
                string refName = reader.GetString(aref.Name);
                if (policy.AllowedAssemblyReferences.Contains(refName))
                {
                    continue;
                }

                if (ContainsPathTraversal(refName))
                {
                    violations.Add($"[{asmLabel}] Disallowed assembly reference with invalid path characters: '{refName}'.");
                    continue;
                }

                string? siblingPath = !string.IsNullOrEmpty(baseDir)
                    ? Path.Combine(baseDir, refName + ".dll")
                    : null;

                if (!string.IsNullOrEmpty(siblingPath) && File.Exists(siblingPath))
                {
                    InspectAssemblyPathRecursive(siblingPath, policy, violations, visited);
                }
                else
                {
                    violations.Add($"[{asmLabel}] Disallowed assembly reference outside allowlist: '{refName}'.");
                }
            }

            // 2. TypeReference namespace allowlist + forbidden types & prefixes
            foreach (TypeReferenceHandle handle in reader.TypeReferences)
            {
                TypeReference tref = reader.GetTypeReference(handle);
                string fullName = FormatTypeRefName(reader, tref);
                if (policy.AllowedExactMetadataTypes.Contains(fullName))
                {
                    continue;
                }

                if (policy.ForbiddenTypesInAllowedNamespaces.Contains(fullName) ||
                    policy.IsUnderForbiddenPrefix(fullName))
                {
                    violations.Add($"[{asmLabel}] Forbidden type reference: '{fullName}'.");
                    continue;
                }

                string rootNamespace = GetRootNamespace(reader, tref);
                if (!policy.AllowedTypeNamespaces.Contains(rootNamespace))
                {
                    if (!IsFromSiblingAssembly(reader, tref, baseDir, policy))
                    {
                        violations.Add($"[{asmLabel}] Type reference outside allowlisted namespaces: '{fullName}' (namespace '{rootNamespace}').");
                    }
                }
            }

            // 3. MemberReference audit
            foreach (MemberReferenceHandle handle in reader.MemberReferences)
            {
                MemberReference mref = reader.GetMemberReference(handle);
                string memberName = reader.GetString(mref.Name);
                string? parentTypeName = ResolveParentTypeName(reader, mref.Parent);
                if (string.IsNullOrEmpty(parentTypeName))
                {
                    continue;
                }

                if (string.Equals(parentTypeName, "System.Type", StringComparison.Ordinal))
                {
                    if (!policy.AllowedSystemTypeMembers.Contains(memberName))
                    {
                        violations.Add($"[{asmLabel}] Forbidden System.Type reflection member reference: 'System.Type::{memberName}'.");
                    }
                }
                else if (string.Equals(parentTypeName, "System.Delegate", StringComparison.Ordinal) ||
                         string.Equals(parentTypeName, "System.MulticastDelegate", StringComparison.Ordinal))
                {
                    if (policy.ForbiddenDelegateMembers.Contains(memberName))
                    {
                        violations.Add($"[{asmLabel}] Forbidden delegate dynamic-binding member reference: '{parentTypeName}::{memberName}'.");
                    }
                }
                else if (string.Equals(parentTypeName, "System.Runtime.CompilerServices.RuntimeHelpers", StringComparison.Ordinal))
                {
                    if (!policy.AllowedRuntimeHelpersMembers.Contains(memberName))
                    {
                        violations.Add($"[{asmLabel}] Forbidden RuntimeHelpers member reference: 'System.Runtime.CompilerServices.RuntimeHelpers::{memberName}'.");
                    }
                }
            }

            // 4. Custom attributes
            foreach (CustomAttributeHandle caHandle in reader.CustomAttributes)
            {
                CustomAttribute ca = reader.GetCustomAttribute(caHandle);
                string attrTypeName = ResolveAttributeTypeName(reader, ca.Constructor);
                if (!string.IsNullOrEmpty(attrTypeName) && policy.ForbiddenCustomAttributes.Contains(attrTypeName))
                {
                    violations.Add($"[{asmLabel}] Forbidden custom attribute: '{attrTypeName}'.");
                }
            }

            // 5. Method definitions: P/Invoke, MethodImport, pointer signatures, IL opcode scan
            foreach (MethodDefinitionHandle methodHandle in reader.MethodDefinitions)
            {
                MethodDefinition mdef = reader.GetMethodDefinition(methodHandle);
                string methodName = reader.GetString(mdef.Name);
                if ((mdef.Attributes & MethodAttributes.PinvokeImpl) != 0)
                {
                    violations.Add($"[{asmLabel}] Forbidden P/Invoke method definition: '{methodName}'.");
                }
                else
                {
                    MethodImport import = mdef.GetImport();
                    if (!import.Name.IsNil)
                    {
                        violations.Add($"[{asmLabel}] Forbidden native MethodImport on '{methodName}'.");
                    }
                }

                if (MethodSignatureContainsPointer(reader, mdef.Signature, sigProvider))
                {
                    violations.Add($"[{asmLabel}] Forbidden pointer/function-pointer signature in method '{methodName}'.");
                }

                if (mdef.RelativeVirtualAddress != 0)
                {
                    InspectMethodBodyIl(peReader, mdef.RelativeVirtualAddress, asmLabel, methodName, violations);
                }
            }

            // 6. Field definitions: pointer/fn-pointer field types
            foreach (FieldDefinitionHandle fieldHandle in reader.FieldDefinitions)
            {
                FieldDefinition fdef = reader.GetFieldDefinition(fieldHandle);
                string fieldName = reader.GetString(fdef.Name);
                try
                {
                    if (fdef.DecodeSignature(sigProvider, genericContext: null))
                    {
                        violations.Add($"[{asmLabel}] Forbidden pointer/function-pointer type on field '{fieldName}'.");
                    }
                }
                catch (BadImageFormatException)
                {
                    violations.Add($"[{asmLabel}] Unverifiable or malformed field signature on '{fieldName}'.");
                }
            }

            // 7. Standalone signatures: unsafe local variables and calli signatures
            int standaloneSigCount = reader.GetTableRowCount(TableIndex.StandAloneSig);
            for (int row = 1; row <= standaloneSigCount; row++)
            {
                StandaloneSignatureHandle sigHandle = MetadataTokens.StandaloneSignatureHandle(row);
                StandaloneSignature ssig = reader.GetStandaloneSignature(sigHandle);
                StandaloneSignatureKind kind = ssig.GetKind();
                try
                {
                    if (kind == StandaloneSignatureKind.LocalVariables)
                    {
                        ImmutableArray<bool> locals = ssig.DecodeLocalSignature(sigProvider, genericContext: null);
                        for (int i = 0; i < locals.Length; i++)
                        {
                            if (locals[i])
                            {
                                violations.Add($"[{asmLabel}] Forbidden unsafe pointer/function-pointer local variable detected in IL metadata.");
                                break;
                            }
                        }
                    }
                    else if (kind == StandaloneSignatureKind.Method)
                    {
                        MethodSignature<bool> msig = ssig.DecodeMethodSignature(sigProvider, genericContext: null);
                        if (msig.ReturnType || AnyTrue(msig.ParameterTypes))
                        {
                            violations.Add($"[{asmLabel}] Forbidden pointer/function-pointer standalone method signature (calli) detected.");
                        }
                    }
                }
                catch (BadImageFormatException)
                {
                    violations.Add($"[{asmLabel}] Unverifiable or malformed standalone signature detected in assembly.");
                }
            }
        }

        private static void InspectMethodBodyIl(
            PEReader peReader,
            int rva,
            string asmLabel,
            string methodName,
            List<string> violations)
        {
            MethodBodyBlock body;
            try
            {
                body = peReader.GetMethodBody(rva);
            }
            catch (BadImageFormatException)
            {
                violations.Add($"[{asmLabel}] Malformed IL body on method '{methodName}'.");
                return;
            }

            BlobReader il = body.GetILReader();
            while (il.RemainingBytes > 0)
            {
                byte op = il.ReadByte();
                if (op == 0xFE)
                {
                    if (il.RemainingBytes == 0)
                    {
                        violations.Add($"[{asmLabel}] Truncated 2-byte IL opcode in '{methodName}'.");
                        return;
                    }
                    byte op2 = il.ReadByte();
                    switch (op2)
                    {
                        case 0x00:
                            violations.Add($"[{asmLabel}] Forbidden IL opcode 'arglist' in '{methodName}'.");
                            break;
                        case 0x0F:
                            violations.Add($"[{asmLabel}] Forbidden IL opcode 'localloc' in '{methodName}'.");
                            break;
                        case 0x17:
                            violations.Add($"[{asmLabel}] Forbidden IL opcode 'cpblk' in '{methodName}'.");
                            break;
                        case 0x18:
                            violations.Add($"[{asmLabel}] Forbidden IL opcode 'initblk' in '{methodName}'.");
                            break;
                        case 0x1D:
                            violations.Add($"[{asmLabel}] Forbidden IL opcode 'refanytype' (__reftype) in '{methodName}'.");
                            break;
                        case 0x01: case 0x02: case 0x03: case 0x04: case 0x05:
                        case 0x11: case 0x13: case 0x14: case 0x1A: case 0x1E:
                            break;
                        case 0x12:
                        case 0x19:
                            if (!SkipIlBytes(ref il, 1)) return;
                            break;
                        case 0x09: case 0x0A: case 0x0B: case 0x0C: case 0x0D: case 0x0E:
                            if (!SkipIlBytes(ref il, 2)) return;
                            break;
                        case 0x06: case 0x07: case 0x15: case 0x16: case 0x1C:
                            if (!SkipIlBytes(ref il, 4)) return;
                            break;
                        default:
                            violations.Add($"[{asmLabel}] Unrecognized 2-byte IL opcode 0xFE 0x{op2:X2} in '{methodName}'.");
                            return;
                    }
                    continue;
                }

                switch (op)
                {
                    case 0x27:
                        violations.Add($"[{asmLabel}] Forbidden IL opcode 'jmp' in '{methodName}'.");
                        if (!SkipIlBytes(ref il, 4)) return;
                        break;
                    case 0x29:
                        violations.Add($"[{asmLabel}] Forbidden IL opcode 'calli' in '{methodName}'.");
                        if (!SkipIlBytes(ref il, 4)) return;
                        break;
                    case 0xC2:
                        violations.Add($"[{asmLabel}] Forbidden IL opcode 'refanyval' (__refvalue) in '{methodName}'.");
                        if (!SkipIlBytes(ref il, 4)) return;
                        break;
                    case 0xC6:
                        violations.Add($"[{asmLabel}] Forbidden IL opcode 'mkrefany' (__makeref) in '{methodName}'.");
                        if (!SkipIlBytes(ref il, 4)) return;
                        break;
                    case 0x45:
                    {
                        if (il.RemainingBytes < 4) return;
                        uint count = il.ReadUInt32();
                        long skip = (long)count * 4L;
                        if (skip < 0 || skip > il.RemainingBytes) return;
                        il.Offset += (int)skip;
                        break;
                    }
                    case 0x0E: case 0x0F: case 0x10: case 0x11: case 0x12: case 0x13:
                    case 0x1F:
                    case 0x2B: case 0x2C: case 0x2D: case 0x2E: case 0x2F: case 0x30:
                    case 0x31: case 0x32: case 0x33: case 0x34: case 0x35: case 0x36: case 0x37:
                    case 0xDE:
                        if (!SkipIlBytes(ref il, 1)) return;
                        break;
                    case 0x20: case 0x22: case 0x28:
                    case 0x38: case 0x39: case 0x3A: case 0x3B: case 0x3C: case 0x3D:
                    case 0x3E: case 0x3F: case 0x40: case 0x41: case 0x42: case 0x43: case 0x44:
                    case 0x6F: case 0x70: case 0x71: case 0x72: case 0x73: case 0x74: case 0x75:
                    case 0x79: case 0x7B: case 0x7C: case 0x7D: case 0x7E: case 0x7F: case 0x80: case 0x81:
                    case 0x8C: case 0x8D: case 0x8F:
                    case 0xA3: case 0xA4: case 0xA5:
                    case 0xD0: case 0xDD:
                        if (!SkipIlBytes(ref il, 4)) return;
                        break;
                    case 0x21: case 0x23:
                        if (!SkipIlBytes(ref il, 8)) return;
                        break;
                    default:
                        break;
                }
            }
        }

        private static bool SkipIlBytes(ref BlobReader il, int count)
        {
            if (il.RemainingBytes < count)
            {
                return false;
            }
            il.Offset += count;
            return true;
        }

        private static bool IsFromSiblingAssembly(
            MetadataReader reader,
            TypeReference tref,
            string? baseDir,
            ValhallaAuditPolicy policy)
        {
            if (string.IsNullOrEmpty(baseDir))
            {
                return false;
            }

            EntityHandle scope = tref.ResolutionScope;
            while (scope.Kind == HandleKind.TypeReference)
            {
                scope = reader.GetTypeReference((TypeReferenceHandle)scope).ResolutionScope;
            }

            if (scope.Kind != HandleKind.AssemblyReference)
            {
                return false;
            }

            string refName = reader.GetString(reader.GetAssemblyReference((AssemblyReferenceHandle)scope).Name);
            if (policy.AllowedAssemblyReferences.Contains(refName) || ContainsPathTraversal(refName))
            {
                return false;
            }

            return File.Exists(Path.Combine(baseDir, refName + ".dll"));
        }

        private static string GetRootNamespace(MetadataReader reader, TypeReference tref)
        {
            while (tref.ResolutionScope.Kind == HandleKind.TypeReference)
            {
                tref = reader.GetTypeReference((TypeReferenceHandle)tref.ResolutionScope);
            }
            return reader.GetString(tref.Namespace);
        }

        private static string? ResolveParentTypeName(MetadataReader reader, EntityHandle parent)
        {
            if (parent.Kind == HandleKind.TypeReference)
            {
                return FormatTypeRefName(reader, reader.GetTypeReference((TypeReferenceHandle)parent));
            }
            if (parent.Kind == HandleKind.TypeDefinition)
            {
                TypeDefinition tdef = reader.GetTypeDefinition((TypeDefinitionHandle)parent);
                string ns = reader.GetString(tdef.Namespace);
                string name = reader.GetString(tdef.Name);
                return string.IsNullOrEmpty(ns) ? name : $"{ns}.{name}";
            }
            return null;
        }

        private static bool MethodSignatureContainsPointer(
            MetadataReader reader,
            BlobHandle signatureHandle,
            PointerDetectingTypeProvider provider)
        {
            try
            {
                BlobReader blob = reader.GetBlobReader(signatureHandle);
                var decoder = new SignatureDecoder<bool, object?>(provider, reader, genericContext: null);
                MethodSignature<bool> sig = decoder.DecodeMethodSignature(ref blob);
                return sig.ReturnType || AnyTrue(sig.ParameterTypes);
            }
            catch (BadImageFormatException)
            {
                return true;
            }
        }

        private static bool AnyTrue(ImmutableArray<bool> items)
        {
            for (int i = 0; i < items.Length; i++)
            {
                if (items[i]) return true;
            }
            return false;
        }

        private static string FormatTypeRefName(MetadataReader reader, TypeReference tref)
        {
            string name = reader.GetString(tref.Name);
            if (tref.ResolutionScope.Kind == HandleKind.TypeReference)
            {
                TypeReference parent = reader.GetTypeReference((TypeReferenceHandle)tref.ResolutionScope);
                return $"{FormatTypeRefName(reader, parent)}+{name}";
            }
            string ns = reader.GetString(tref.Namespace);
            return string.IsNullOrEmpty(ns) ? name : $"{ns}.{name}";
        }

        private static string ResolveAttributeTypeName(MetadataReader reader, EntityHandle ctorHandle)
        {
            if (ctorHandle.Kind == HandleKind.MemberReference)
            {
                MemberReference mref = reader.GetMemberReference((MemberReferenceHandle)ctorHandle);
                return ResolveParentTypeName(reader, mref.Parent) ?? string.Empty;
            }
            if (ctorHandle.Kind == HandleKind.MethodDefinition)
            {
                MethodDefinition mdef = reader.GetMethodDefinition((MethodDefinitionHandle)ctorHandle);
                TypeDefinition tdef = reader.GetTypeDefinition(mdef.GetDeclaringType());
                string ns = reader.GetString(tdef.Namespace);
                string name = reader.GetString(tdef.Name);
                return string.IsNullOrEmpty(ns) ? name : $"{ns}.{name}";
            }
            return string.Empty;
        }

        private sealed class PointerDetectingTypeProvider : ISignatureTypeProvider<bool, object?>
        {
            public bool GetArrayType(bool elementType, ArrayShape shape) => elementType;
            public bool GetByReferenceType(bool elementType) => elementType;
            public bool GetFunctionPointerType(MethodSignature<bool> signature) => true;
            public bool GetGenericInstantiation(bool genericType, ImmutableArray<bool> typeArguments) => genericType || AnyTrue(typeArguments);
            public bool GetGenericMethodParameter(object? genericContext, int index) => false;
            public bool GetGenericTypeParameter(object? genericContext, int index) => false;
            public bool GetModifiedType(bool modifier, bool unmodifiedType, bool isRequired) => modifier || unmodifiedType;
            public bool GetPinnedType(bool elementType) => elementType;
            public bool GetPointerType(bool elementType) => true;
            public bool GetPrimitiveType(PrimitiveTypeCode typeCode) => typeCode == PrimitiveTypeCode.TypedReference;
            public bool GetSZArrayType(bool elementType) => elementType;
            public bool GetTypeFromDefinition(MetadataReader reader, TypeDefinitionHandle handle, byte rawTypeKind) => false;
            public bool GetTypeFromReference(MetadataReader reader, TypeReferenceHandle handle, byte rawTypeKind) => false;
            public bool GetTypeFromSpecification(MetadataReader reader, object? genericContext, TypeSpecificationHandle handle, byte rawTypeKind)
            {
                TypeSpecification spec = reader.GetTypeSpecification(handle);
                return spec.DecodeSignature(this, genericContext);
            }
        }
    }
}
