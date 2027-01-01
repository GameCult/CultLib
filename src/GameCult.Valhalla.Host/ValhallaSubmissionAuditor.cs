using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;

namespace GameCult.Valhalla.Host
{
    /// <summary>
    /// Exception thrown when a compiled bot submission violates the closed-world
    /// metadata, bundle, or CIL audit policy.
    /// </summary>
    public sealed class ValhallaAuditViolationException : Exception
    {
        /// <summary>Initializes a new <see cref="ValhallaAuditViolationException"/> with a message.</summary>
        public ValhallaAuditViolationException(string message)
            : base(message)
        {
        }

        /// <summary>Initializes a new <see cref="ValhallaAuditViolationException"/> with a message and inner exception.</summary>
        public ValhallaAuditViolationException(string message, Exception innerException)
            : base(message, innerException)
        {
        }
    }

    /// <summary>
    /// Immutable digest metadata for a single audited assembly within a submission bundle.
    /// </summary>
    public sealed class BundleAssemblyDigest
    {
        /// <summary>Canonical PE assembly simple name.</summary>
        public string Name { get; }

        /// <summary>Exact assembly file length in bytes.</summary>
        public int ByteLength { get; }

        /// <summary>Lowercase 64-character SHA-256 hex digest of the assembly bytes.</summary>
        public string Sha256 { get; }

        /// <summary>Initializes a <see cref="BundleAssemblyDigest"/>.</summary>
        public BundleAssemblyDigest(string name, int byteLength, string sha256)
        {
            Name = name;
            ByteLength = byteLength;
            Sha256 = sha256;
        }
    }

    /// <summary>
    /// Base lifecycle handle for a collectible isolated bot submission loaded by <see cref="ValhallaSubmissionAuditor"/>.
    /// </summary>
    public abstract class IsolatedSubmissionHandle : IDisposable
    {
        /// <summary>Canonical 64-character lowercase SHA-256 hex digest over the audited submission bundle.</summary>
        public string SourceSha256 { get; }

        /// <summary>Digests of all assemblies in the audited bundle (main assembly plus any siblings).</summary>
        public IReadOnlyList<BundleAssemblyDigest> AssemblyDigests { get; }

        /// <summary>Weak reference tracking collectibility of the underlying load context.</summary>
        public WeakReference WeakReference { get; }

        /// <summary>True once <see cref="Unload"/> has been called.</summary>
        public abstract bool IsDisposed { get; }

        /// <summary>Initializes an <see cref="IsolatedSubmissionHandle"/>.</summary>
        protected IsolatedSubmissionHandle(
            string sourceSha256,
            IReadOnlyList<BundleAssemblyDigest> assemblyDigests,
            WeakReference weakReference)
        {
            SourceSha256 = sourceSha256;
            AssemblyDigests = assemblyDigests;
            WeakReference = weakReference;
        }

        /// <summary>Unloads the collectible load context and clears retained references so GC can reclaim it.</summary>
        public abstract void Unload();

        /// <inheritdoc />
        public void Dispose()
        {
            Unload();
        }
    }

    /// <summary>
    /// Typed lifecycle handle for an isolated bot submission implementing <typeparamref name="TBrain"/>.
    /// </summary>
    public sealed class IsolatedSubmissionHandle<TBrain> : IsolatedSubmissionHandle
    {
        private readonly object _sync = new object();
        private IsolatedBotLoadContext? _loadContext;
        private Assembly? _loadedAssembly;
        private Type? _resolvedType;
        private Func<Type, TBrain>? _instanceFactory;
        private int _activeActivations;
        private bool _unloadRequested;
        private bool _disposed;

        /// <summary>Resolved public concrete bot type implementing <typeparamref name="TBrain"/>.</summary>
        public Type ResolvedType
        {
            get
            {
                lock (_sync)
                {
                    if (_disposed || _resolvedType == null)
                    {
                        throw new ObjectDisposedException(nameof(IsolatedSubmissionHandle<TBrain>));
                    }
                    return _resolvedType;
                }
            }
        }

        /// <summary>Loaded main bot assembly.</summary>
        public Assembly LoadedAssembly
        {
            get
            {
                lock (_sync)
                {
                    if (_disposed || _loadedAssembly == null)
                    {
                        throw new ObjectDisposedException(nameof(IsolatedSubmissionHandle<TBrain>));
                    }
                    return _loadedAssembly;
                }
            }
        }

        /// <inheritdoc />
        public override bool IsDisposed
        {
            get
            {
                lock (_sync)
                {
                    return _disposed;
                }
            }
        }

        internal IsolatedSubmissionHandle(
            string sourceSha256,
            IReadOnlyList<BundleAssemblyDigest> assemblyDigests,
            IsolatedBotLoadContext loadContext,
            Assembly loadedAssembly,
            Type resolvedType,
            Func<Type, TBrain>? instanceFactory)
            : base(sourceSha256, assemblyDigests, new WeakReference(loadContext, trackResurrection: true))
        {
            _loadContext = loadContext;
            _loadedAssembly = loadedAssembly;
            _resolvedType = resolvedType;
            _instanceFactory = instanceFactory;
        }

        /// <summary>
        /// Instantiates a fresh <typeparamref name="TBrain"/> instance using the configured factory
        /// or parameterless constructor activation.
        /// </summary>
        public TBrain CreateInstance()
        {
            Type resolvedType;
            Func<Type, TBrain>? instanceFactory;
            lock (_sync)
            {
                if (_disposed || _unloadRequested || _resolvedType == null)
                {
                    throw new ObjectDisposedException(nameof(IsolatedSubmissionHandle<TBrain>));
                }

                resolvedType = _resolvedType;
                instanceFactory = _instanceFactory;
                _activeActivations++;
            }

            IsolatedBotLoadContext? deferredUnload = null;
            try
            {
                object? raw = instanceFactory != null
                    ? instanceFactory(resolvedType)
                    : Activator.CreateInstance(resolvedType);

                if (raw is TBrain typed)
                {
                    return typed;
                }

                throw new ValhallaAuditViolationException(
                    $"Activation of '{resolvedType.FullName}' produced null or incompatible instance for '{typeof(TBrain).FullName}'.");
            }
            finally
            {
                lock (_sync)
                {
                    _activeActivations--;
                    if (_activeActivations == 0 && _unloadRequested && _loadContext != null)
                    {
                        deferredUnload = _loadContext;
                        _loadContext = null;
                        _loadedAssembly = null;
                        _resolvedType = null;
                        _instanceFactory = null;
                    }
                }

                deferredUnload?.Unload();
            }
        }

        /// <inheritdoc />
        [MethodImpl(MethodImplOptions.NoInlining)]
        public override void Unload()
        {
            IsolatedBotLoadContext? alc = null;
            lock (_sync)
            {
                if (_disposed)
                {
                    return;
                }

                _disposed = true;
                _unloadRequested = true;
                if (_activeActivations == 0)
                {
                    alc = _loadContext;
                    _loadContext = null;
                    _loadedAssembly = null;
                    _resolvedType = null;
                    _instanceFactory = null;
                }
            }

            alc?.Unload();
        }
    }

    /// <summary>
    /// Closed-world submission auditor and collectible isolated loader for compiled Tier-2 bot DLL bundles.
    /// <para>
    /// Trust boundary: metadata and CIL opcode scanning enforces API surface and determinism compliance for
    /// C#-compiled Tier-2 bots and blocks known bypass vectors. Memory safety against adversarial
    /// hand-crafted unverifiable CIL (such as arbitrary pointer-conversion and indirect-store sequences)
    /// requires ILVerify or OS process isolation (deferred to a follow-up).
    /// </para>
    /// <para>
    /// Accepted residual: direct <c>MemberRef</c>s targeting <c>ToString</c> on <c>Exception</c> subtypes are
    /// rejected, whereas virtual dispatch to <c>Exception.ToString()</c> through <c>System.Object::ToString()</c>
    /// (including C# <c>ex.ToString()</c>, <c>string.Format(object)</c>, <c>string.Concat(object)</c>, and
    /// <c>DefaultInterpolatedStringHandler.AppendFormatted&lt;object&gt;</c>) remains reachable as an accepted
    /// consequence of <see cref="ValhallaAuditPolicy"/> allowing <c>System.Object.ToString</c>.
    /// </para>
    /// </summary>
    public static class ValhallaSubmissionAuditor
    {
        private const int MaxTypeRefDepth = 64;
        private const int MaxTypeSpecDepth = 32;
        private const int MaxClassLayoutBytes = 65536;
        private const int MaxSwitchCases = 4096;

        private static readonly HashSet<string> s_universalBannedMemberRefNames = new HashSet<string>(StringComparer.Ordinal)
        {
            "GetType",
            "MemberwiseClone",
            "Finalize"
        };

        private static readonly HashSet<string> s_delegateTypeNames = BuildDelegateTypeNames();

        private static readonly HashSet<string> s_delegateForbiddenMembers = new HashSet<string>(StringComparer.Ordinal)
        {
            "get_Method",
            "get_Target",
            "DynamicInvoke",
            "GetInvocationList",
            "Combine",
            "Remove",
            "BeginInvoke",
            "EndInvoke",
            "CreateDelegate"
        };

        private static readonly HashSet<string> s_exceptionBaseTypeNames = new HashSet<string>(StringComparer.Ordinal)
        {
            "System.Exception",
            "System.SystemException",
            "System.InvalidOperationException",
            "System.ArgumentException",
            "System.ArgumentNullException",
            "System.ArgumentOutOfRangeException",
            "System.NotSupportedException",
            "System.NotImplementedException",
            "System.IndexOutOfRangeException",
            "System.DivideByZeroException",
            "System.OverflowException",
            "System.FormatException",
            "System.KeyNotFoundException",
            "System.ApplicationException"
        };

        private static readonly HashSet<string> s_exceptionForbiddenMembers = new HashSet<string>(StringComparer.Ordinal)
        {
            "get_TargetSite",
            "get_StackTrace",
            "StackTrace",
            "get_Data",
            "Data",
            "get_Source",
            "set_Source",
            "Source",
            "get_HResult",
            "set_HResult",
            "HResult",
            "GetBaseException",
            "get_HelpLink",
            "set_HelpLink",
            "HelpLink",
            "ToString"
        };

        private static readonly HashSet<string> s_getHashCodeAllowedExternalTypes = BuildGetHashCodeAllowedExternalTypes();

        private static readonly HashSet<string> s_immutableStaticExternalTypes = new HashSet<string>(StringComparer.Ordinal)
        {
            "System.String",
            "System.Boolean",
            "System.Byte",
            "System.SByte",
            "System.Int16",
            "System.UInt16",
            "System.Int32",
            "System.UInt32",
            "System.Int64",
            "System.UInt64",
            "System.IntPtr",
            "System.UIntPtr",
            "System.Single",
            "System.Double",
            "System.Decimal",
            "System.Char",
            "System.TimeSpan",
            "System.Range",
            "System.Index",
            "System.StringComparison",
            "System.StringSplitOptions",
            "System.MidpointRounding",
            "System.Globalization.NumberStyles",
            "System.Numerics.Vector2",
            "System.Numerics.Vector3",
            "System.Numerics.Vector4",
            "System.Numerics.Matrix3x2",
            "System.Numerics.Matrix4x4",
            "System.Numerics.Plane",
            "System.Numerics.Quaternion",
            "System.ValueTuple"
        };

        /// <summary>
        /// Reads, audits, and loads an isolated bot DLL bundle into a collectible <see cref="IsolatedBotLoadContext"/>,
        /// resolving the unique public concrete implementation of <typeparamref name="TBrain"/>.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static IsolatedSubmissionHandle<TBrain> LoadIsolatedBrain<TBrain>(
            string dllPath,
            ValhallaAuditPolicy? policy = null,
            Func<Type, TBrain>? instanceFactory = null)
        {
            if (typeof(TBrain).ContainsGenericParameters)
            {
                throw new ArgumentException("TBrain cannot be an open generic type.", nameof(TBrain));
            }
            if (string.IsNullOrWhiteSpace(dllPath))
            {
                throw new ArgumentException("DLL path cannot be null or whitespace.", nameof(dllPath));
            }

            ValhallaAuditPolicy effectivePolicy = policy ?? ValhallaAuditPolicy.Default;
            SubmissionBundle bundle = BuildAndAuditBundle(dllPath, effectivePolicy);

            var alc = new IsolatedBotLoadContext(bundle.SiblingsByName, effectivePolicy);
            try
            {
                Assembly loadedAssembly;
                try
                {
                    using (var mainStream = new MemoryStream(bundle.MainBytes, writable: false))
                    {
                        loadedAssembly = alc.LoadFromStream(mainStream);
                    }
                }
                catch (BadImageFormatException ex)
                {
                    throw new ValhallaAuditViolationException(
                        $"Malformed PE image in assembly '{bundle.MainAssemblyName}': {ex.Message}", ex);
                }

                try
                {
                    foreach (string siblingName in bundle.SiblingsByName.Keys)
                    {
                        alc.LoadFromAssemblyName(new AssemblyName(siblingName));
                    }
                }
                catch (BadImageFormatException ex)
                {
                    throw new ValhallaAuditViolationException(
                        $"Malformed PE image in sibling assembly of '{bundle.MainAssemblyName}': {ex.Message}", ex);
                }
                catch (FileLoadException ex) when (ex.InnerException is ValhallaAuditViolationException)
                {
                    throw ex.InnerException;
                }
                catch (FileLoadException ex)
                {
                    throw new ValhallaAuditViolationException(
                        $"Failed to load sibling assembly of '{bundle.MainAssemblyName}': {ex.Message}", ex);
                }
                catch (ArgumentException ex)
                {
                    throw new ValhallaAuditViolationException(
                        $"Invalid sibling assembly name in bundle '{bundle.MainAssemblyName}': {ex.Message}", ex);
                }

                Type resolvedType = ResolveUniqueBrainType<TBrain>(loadedAssembly, bundle.MainAssemblyName);
                return new IsolatedSubmissionHandle<TBrain>(
                    bundle.SourceSha256,
                    bundle.Digests,
                    alc,
                    loadedAssembly,
                    resolvedType,
                    instanceFactory);
            }
            catch
            {
                alc.Unload();
                throw;
            }
        }

        private static Type ResolveUniqueBrainType<TBrain>(Assembly assembly, string mainAssemblyName)
        {
            Type targetType = typeof(TBrain);
            Type[] types;
            try
            {
                types = assembly.GetTypes();
            }
            catch (ReflectionTypeLoadException ex)
            {
                throw new ValhallaAuditViolationException(
                    $"Failed to load types from audited assembly '{mainAssemblyName}': {ex.Message}", ex);
            }
            catch (BadImageFormatException ex)
            {
                throw new ValhallaAuditViolationException(
                    $"Malformed PE image while loading types from audited assembly '{mainAssemblyName}': {ex.Message}", ex);
            }
            catch (FileLoadException ex) when (ex.InnerException is ValhallaAuditViolationException)
            {
                throw ex.InnerException;
            }
            catch (FileLoadException ex)
            {
                throw new ValhallaAuditViolationException(
                    $"Failed to load dependency while inspecting '{mainAssemblyName}': {ex.Message}", ex);
            }

            var matches = new List<Type>();
            for (int i = 0; i < types.Length; i++)
            {
                Type candidate = types[i];
                if (!targetType.IsAssignableFrom(candidate))
                {
                    continue;
                }
                if (candidate.IsInterface || candidate.IsAbstract || (!candidate.IsPublic && !candidate.IsNestedPublic) || !candidate.IsVisible)
                {
                    continue;
                }
                if (candidate.ContainsGenericParameters)
                {
                    throw new ValhallaAuditViolationException(
                        $"Bot type '{candidate.FullName}' in '{mainAssemblyName}' cannot contain open generic parameters.");
                }
                matches.Add(candidate);
            }

            if (matches.Count == 0)
            {
                throw new ValhallaAuditViolationException(
                    $"No public concrete implementation of '{targetType.FullName}' was found in '{mainAssemblyName}'.");
            }
            if (matches.Count > 1)
            {
                string names = string.Join(", ", matches.Select(m => m.FullName ?? m.Name));
                throw new ValhallaAuditViolationException(
                    $"Expected a single public concrete implementation of '{targetType.FullName}' in '{mainAssemblyName}', found {matches.Count}: {names}.");
            }

            return matches[0];
        }

        private static SubmissionBundle BuildAndAuditBundle(string dllPath, ValhallaAuditPolicy policy)
        {
            string fullMainPath = Path.GetFullPath(dllPath);
            string baseDir = Path.GetFullPath(Path.GetDirectoryName(fullMainPath) ?? ".");
            EnsureNotReparsePoint(fullMainPath, $"Main assembly '{Path.GetFileName(fullMainPath)}'");

            byte[] mainBytes = ReadFileBounded(fullMainPath, policy.MaxAssemblyBytes);
            BundleAssembly mainAsm = ParseAssembly(mainBytes, expectedExactName: null, pathForError: fullMainPath);

            var parsedAssemblies = new Dictionary<string, BundleAssembly>(StringComparer.OrdinalIgnoreCase)
            {
                [mainAsm.Name] = mainAsm
            };

            try
            {
                if (policy.AllowedAssemblyReferences.Contains(mainAsm.Name) ||
                    policy.HostAssemblyBindings.ContainsKey(mainAsm.Name))
                {
                    throw new ValhallaAuditViolationException(
                        $"Submission main assembly name '{mainAsm.Name}' collides with a reserved host or framework assembly name.");
                }

                Dictionary<string, List<string>>? diskDllIndex = null;
                int totalBundleBytes = mainBytes.Length;
                var siblingsByName = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
                var siblingExactNames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                var queue = new Queue<BundleAssembly>();
                queue.Enqueue(mainAsm);

                while (queue.Count > 0)
                {
                    BundleAssembly current = queue.Dequeue();
                    MetadataReader md = current.MetadataReader;
                    var seenRefs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                    foreach (AssemblyReferenceHandle refHandle in md.AssemblyReferences)
                    {
                        AssemblyReference asmRef = md.GetAssemblyReference(refHandle);
                        string refName = md.GetString(asmRef.Name);

                        if (string.IsNullOrWhiteSpace(refName) || IsInvalidAssemblyName(refName))
                        {
                            throw new ValhallaAuditViolationException(
                                $"Assembly '{current.Name}' contains invalid AssemblyReference name '{refName}'.");
                        }

                        if (!seenRefs.Add(refName))
                        {
                            throw new ValhallaAuditViolationException(
                                $"Assembly '{current.Name}' contains duplicate case-insensitive AssemblyReference '{refName}'.");
                        }

                        if (policy.AllowedAssemblyReferences.Contains(refName) ||
                            policy.HostAssemblyBindings.ContainsKey(refName))
                        {
                            continue;
                        }

                        if (string.Equals(refName, mainAsm.Name, StringComparison.OrdinalIgnoreCase))
                        {
                            throw new ValhallaAuditViolationException(
                                $"Assembly '{current.Name}' cannot reference main assembly '{refName}' as a sibling dependency.");
                        }

                        if (siblingExactNames.TryGetValue(refName, out string? existingExactName))
                        {
                            if (!string.Equals(existingExactName, refName, StringComparison.Ordinal))
                            {
                                throw new ValhallaAuditViolationException(
                                    $"Sibling assembly reference casing mismatch: '{existingExactName}' vs '{refName}'.");
                            }
                            continue;
                        }

                        if (siblingsByName.Count >= policy.MaxSiblingAssemblies)
                        {
                            throw new ValhallaAuditViolationException(
                                $"Submission exceeds MaxSiblingAssemblies ({policy.MaxSiblingAssemblies}).");
                        }

                        diskDllIndex ??= BuildDiskDllIndex(baseDir);
                        string siblingPath = ResolveSafeSiblingPath(baseDir, refName, diskDllIndex);

                        byte[] siblingBytes = ReadFileBounded(siblingPath, policy.MaxAssemblyBytes);
                        totalBundleBytes += siblingBytes.Length;
                        if (totalBundleBytes > policy.MaxTotalBundleBytes)
                        {
                            throw new ValhallaAuditViolationException(
                                $"Submission bundle exceeds MaxTotalBundleBytes ({policy.MaxTotalBundleBytes} bytes).");
                        }

                        BundleAssembly siblingAsm = ParseAssembly(siblingBytes, expectedExactName: refName, pathForError: siblingPath);
                        siblingsByName.Add(refName, siblingBytes);
                        siblingExactNames.Add(refName, siblingAsm.Name);
                        parsedAssemblies.Add(siblingAsm.Name, siblingAsm);
                        queue.Enqueue(siblingAsm);
                    }
                }

                InspectBundle(mainAsm, parsedAssemblies, policy);

                var digests = new List<BundleAssemblyDigest>(1 + siblingsByName.Count)
                {
                    new BundleAssemblyDigest(mainAsm.Name, mainAsm.Bytes.Length, mainAsm.Sha256)
                };

                var sortedSiblings = new List<BundleAssembly>();
                foreach (KeyValuePair<string, byte[]> kv in siblingsByName)
                {
                    sortedSiblings.Add(parsedAssemblies[kv.Key]);
                }
                sortedSiblings.Sort((a, b) => StringComparer.Ordinal.Compare(a.Name, b.Name));
                for (int i = 0; i < sortedSiblings.Count; i++)
                {
                    BundleAssembly s = sortedSiblings[i];
                    digests.Add(new BundleAssemblyDigest(s.Name, s.Bytes.Length, s.Sha256));
                }

                string sourceSha256 = ComputeBundleSourceSha256(mainAsm, sortedSiblings);
                return new SubmissionBundle(mainAsm.Name, mainAsm.Bytes, siblingsByName, digests, sourceSha256);
            }
            finally
            {
                foreach (BundleAssembly asm in parsedAssemblies.Values)
                {
                    asm.Dispose();
                }
            }
        }

        private static string ComputeBundleSourceSha256(BundleAssembly mainAsm, List<BundleAssembly> sortedSiblings)
        {
            if (sortedSiblings.Count == 0)
            {
                return mainAsm.Sha256;
            }

            using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            hasher.AppendData(Encoding.ASCII.GetBytes("valhalla.bundle.v1\0"));
            AppendAssemblyFrame(hasher, mainAsm);
            for (int i = 0; i < sortedSiblings.Count; i++)
            {
                AppendAssemblyFrame(hasher, sortedSiblings[i]);
            }
            byte[] digest = hasher.GetHashAndReset();
            return ToLowerHex(digest);
        }

        private static void AppendAssemblyFrame(IncrementalHash hasher, BundleAssembly asm)
        {
            int utf8NameLen = Encoding.UTF8.GetByteCount(asm.Name);
            string frame = string.Format(
                CultureInfo.InvariantCulture,
                "{0}:{1}:{2}:{3}\n",
                utf8NameLen,
                asm.Name,
                asm.Bytes.Length,
                asm.Sha256);
            hasher.AppendData(Encoding.UTF8.GetBytes(frame));
        }

        private static Dictionary<string, List<string>> BuildDiskDllIndex(string baseDir)
        {
            var index = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            foreach (string file in Directory.EnumerateFiles(baseDir, "*.dll", SearchOption.TopDirectoryOnly))
            {
                string stem = Path.GetFileNameWithoutExtension(file);
                if (!index.TryGetValue(stem, out List<string>? list))
                {
                    list = new List<string>(1);
                    index.Add(stem, list);
                }
                list.Add(stem);
            }
            return index;
        }

        private static string ResolveSafeSiblingPath(
            string baseDir,
            string refName,
            Dictionary<string, List<string>> diskDllIndex)
        {
            if (IsInvalidAssemblyName(refName))
            {
                throw new ValhallaAuditViolationException($"Sibling assembly name '{refName}' contains invalid characters.");
            }

            StringComparison pathCmp = OperatingSystem.IsWindows()
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal;

            string candidate = Path.GetFullPath(Path.Combine(baseDir, refName + ".dll"));
            string candidateDir = Path.GetFullPath(Path.GetDirectoryName(candidate) ?? string.Empty);
            if (!string.Equals(candidateDir, baseDir, pathCmp))
            {
                throw new ValhallaAuditViolationException($"Sibling assembly '{refName}' escaped base directory.");
            }

            if (!diskDllIndex.TryGetValue(refName, out List<string>? matches) || matches.Count == 0)
            {
                throw new ValhallaAuditViolationException($"Missing sibling assembly '{refName}.dll' in submission directory.");
            }

            if (matches.Count > 1)
            {
                throw new ValhallaAuditViolationException(
                    $"Multiple sibling DLL files on disk collide case-insensitively with '{refName}.dll'.");
            }

            if (!string.Equals(matches[0], refName, StringComparison.Ordinal))
            {
                throw new ValhallaAuditViolationException(
                    $"Sibling DLL filename on disk '{matches[0]}.dll' does not match AssemblyReference '{refName}' by exact Ordinal casing.");
            }

            if (!File.Exists(candidate))
            {
                throw new ValhallaAuditViolationException($"Missing sibling assembly '{refName}.dll' in submission directory.");
            }

            EnsureNotReparsePoint(candidate, $"Sibling assembly '{refName}.dll'");

            return candidate;
        }

        private static void EnsureNotReparsePoint(string path, string label)
        {
            if (!File.Exists(path))
            {
                return;
            }

            try
            {
                if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                {
                    throw new ValhallaAuditViolationException($"{label} cannot be a symlink or reparse point.");
                }
            }
            catch (IOException ex)
            {
                throw new ValhallaAuditViolationException($"{label} attributes could not be verified: {ex.Message}", ex);
            }
            catch (UnauthorizedAccessException ex)
            {
                throw new ValhallaAuditViolationException($"{label} attributes could not be verified: {ex.Message}", ex);
            }
        }

        private static bool IsInvalidAssemblyName(string name)
        {
            return name.IndexOf('/') >= 0 ||
                   name.IndexOf('\\') >= 0 ||
                   name.IndexOf(':') >= 0 ||
                   name.IndexOf('\0') >= 0 ||
                   name.IndexOf(',') >= 0 ||
                   name.IndexOf('=') >= 0 ||
                   name.IndexOf('"') >= 0 ||
                   name.IndexOf('\'') >= 0 ||
                   name.Contains("..", StringComparison.Ordinal);
        }

        private static byte[] ReadFileBounded(string path, int maxBytes)
        {
            if (!File.Exists(path))
            {
                throw new ValhallaAuditViolationException($"Assembly file not found: '{path}'.");
            }

            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (stream.CanSeek && stream.Length > maxBytes)
            {
                throw new ValhallaAuditViolationException(
                    $"Assembly '{Path.GetFileName(path)}' ({stream.Length} bytes) exceeds MaxAssemblyBytes ({maxBytes} bytes).");
            }

            using var ms = new MemoryStream(stream.CanSeek ? (int)Math.Min(stream.Length, maxBytes) : 4096);
            byte[] buffer = new byte[16384];
            int totalRead = 0;
            while (true)
            {
                int remainingAllowed = (maxBytes + 1) - totalRead;
                int toRead = Math.Min(buffer.Length, remainingAllowed);
                int read = stream.Read(buffer, 0, toRead);
                if (read <= 0)
                {
                    break;
                }
                totalRead += read;
                if (totalRead > maxBytes)
                {
                    throw new ValhallaAuditViolationException(
                        $"Assembly '{Path.GetFileName(path)}' exceeds MaxAssemblyBytes ({maxBytes} bytes).");
                }
                ms.Write(buffer, 0, read);
            }

            if (totalRead == 0)
            {
                throw new ValhallaAuditViolationException($"Assembly '{Path.GetFileName(path)}' is empty.");
            }

            return ms.ToArray();
        }

        private static BundleAssembly ParseAssembly(byte[] bytes, string? expectedExactName, string pathForError)
        {
            if (bytes.Length == 0)
            {
                throw new ValhallaAuditViolationException($"Assembly '{Path.GetFileName(pathForError)}' is empty.");
            }

            PEReader? peReader = null;
            try
            {
                peReader = new PEReader(ImmutableArray.Create(bytes));
                if (!peReader.HasMetadata)
                {
                    throw new ValhallaAuditViolationException($"File '{Path.GetFileName(pathForError)}' does not contain CLI metadata.");
                }

                MetadataReader md = peReader.GetMetadataReader();
                if (!md.IsAssembly)
                {
                    throw new ValhallaAuditViolationException($"File '{Path.GetFileName(pathForError)}' is a module, not a CLI assembly.");
                }

                string actualName = md.GetString(md.GetAssemblyDefinition().Name);
                if (string.IsNullOrWhiteSpace(actualName) || IsInvalidAssemblyName(actualName))
                {
                    throw new ValhallaAuditViolationException($"Assembly '{Path.GetFileName(pathForError)}' has an invalid or empty AssemblyDefinition name '{actualName}'.");
                }

                if (expectedExactName != null && !string.Equals(actualName, expectedExactName, StringComparison.Ordinal))
                {
                    throw new ValhallaAuditViolationException(
                        $"Sibling assembly '{Path.GetFileName(pathForError)}' has internal AssemblyDefinition name '{actualName}', expected '{expectedExactName}'.");
                }

                string sha256 = ComputeSha256Hex(bytes);
                return new BundleAssembly(actualName, bytes, peReader, md, sha256);
            }
            catch (BadImageFormatException ex)
            {
                peReader?.Dispose();
                throw new ValhallaAuditViolationException(
                    $"Malformed PE/CLI image in '{Path.GetFileName(pathForError)}': {ex.Message}", ex);
            }
            catch
            {
                peReader?.Dispose();
                throw;
            }
        }

        private static void InspectBundle(
            BundleAssembly mainAsm,
            Dictionary<string, BundleAssembly> parsedAssemblies,
            ValhallaAuditPolicy policy)
        {
            var inspector = new BundleInspector(parsedAssemblies, policy);
            inspector.PreScanAll(mainAsm, parsedAssemblies);
            inspector.InspectAssembly(mainAsm);
            foreach (KeyValuePair<string, BundleAssembly> kv in parsedAssemblies)
            {
                if (!ReferenceEquals(kv.Value, mainAsm))
                {
                    inspector.InspectAssembly(kv.Value);
                }
            }
        }

        private static string ComputeSha256Hex(byte[] bytes)
        {
            using var sha = SHA256.Create();
            return ToLowerHex(sha.ComputeHash(bytes));
        }

        private static string ToLowerHex(byte[] hash)
        {
            var sb = new StringBuilder(hash.Length * 2);
            for (int i = 0; i < hash.Length; i++)
            {
                sb.Append(hash[i].ToString("x2", CultureInfo.InvariantCulture));
            }
            return sb.ToString();
        }

        private static HashSet<string> BuildDelegateTypeNames()
        {
            var set = new HashSet<string>(StringComparer.Ordinal)
            {
                "System.Delegate",
                "System.MulticastDelegate",
                "System.Action",
                "System.Comparison`1",
                "System.Predicate`1",
                "System.Converter`2"
            };
            for (int i = 1; i <= 16; i++)
            {
                set.Add($"System.Action`{i}");
            }
            for (int i = 1; i <= 17; i++)
            {
                set.Add($"System.Func`{i}");
            }
            return set;
        }

        private static HashSet<string> BuildGetHashCodeAllowedExternalTypes()
        {
            return new HashSet<string>(StringComparer.Ordinal)
            {
                "System.Boolean",
                "System.Char",
                "System.Byte",
                "System.SByte",
                "System.Int16",
                "System.UInt16",
                "System.Int32",
                "System.UInt32",
                "System.Int64",
                "System.UInt64",
                "System.Single",
                "System.Double",
                "System.Decimal",
                "System.TimeSpan"
            };
        }

        private sealed class BundleAssembly : IDisposable
        {
            public string Name { get; }
            public byte[] Bytes { get; }
            public PEReader PeReader { get; }
            public MetadataReader MetadataReader { get; }
            public string Sha256 { get; }

            public BundleAssembly(string name, byte[] bytes, PEReader peReader, MetadataReader metadataReader, string sha256)
            {
                Name = name;
                Bytes = bytes;
                PeReader = peReader;
                MetadataReader = metadataReader;
                Sha256 = sha256;
            }

            public void Dispose()
            {
                PeReader.Dispose();
            }
        }

        private sealed class SubmissionBundle
        {
            public string MainAssemblyName { get; }
            public byte[] MainBytes { get; }
            public Dictionary<string, byte[]> SiblingsByName { get; }
            public IReadOnlyList<BundleAssemblyDigest> Digests { get; }
            public string SourceSha256 { get; }

            public SubmissionBundle(
                string mainAssemblyName,
                byte[] mainBytes,
                Dictionary<string, byte[]> siblingsByName,
                IReadOnlyList<BundleAssemblyDigest> digests,
                string sourceSha256)
            {
                MainAssemblyName = mainAssemblyName;
                MainBytes = mainBytes;
                SiblingsByName = siblingsByName;
                Digests = digests;
                SourceSha256 = sourceSha256;
            }
        }

        private enum VisitColor : byte
        {
            Unvisited = 0,
            Visiting = 1,
            Visited = 2
        }

        private sealed class TypeAuditResult
        {
            public string FullName { get; }
            public string? OuterNamespace { get; }
            public bool IsPointer { get; }
            public bool IsTypedReference { get; }
            public bool IsMetadataOnly { get; }
            public bool IsGenericParameter { get; }
            public bool IsArray { get; }
            public BundleAssembly? OwningAssembly { get; }
            public TypeDefinitionHandle LocalOrSiblingTypeDef { get; }
            public bool IsExemptedRoslynAttribute { get; }
            public ImmutableArray<TypeAuditResult> TypeArguments { get; }

            public TypeAuditResult(
                string fullName,
                string? outerNamespace,
                bool isPointer = false,
                bool isTypedReference = false,
                bool isMetadataOnly = false,
                bool isGenericParameter = false,
                bool isArray = false,
                BundleAssembly? owningAssembly = null,
                TypeDefinitionHandle localOrSiblingTypeDef = default,
                bool isExemptedRoslynAttribute = false,
                ImmutableArray<TypeAuditResult> typeArguments = default)
            {
                FullName = fullName;
                OuterNamespace = outerNamespace;
                IsPointer = isPointer;
                IsTypedReference = isTypedReference;
                IsMetadataOnly = isMetadataOnly;
                IsGenericParameter = isGenericParameter;
                IsArray = isArray;
                OwningAssembly = owningAssembly;
                LocalOrSiblingTypeDef = localOrSiblingTypeDef;
                IsExemptedRoslynAttribute = isExemptedRoslynAttribute;
                TypeArguments = typeArguments.IsDefault ? ImmutableArray<TypeAuditResult>.Empty : typeArguments;
            }

            public TypeAuditResult WithMetadataOnly(bool isMetadataOnly)
            {
                return IsMetadataOnly == isMetadataOnly
                    ? this
                    : new TypeAuditResult(
                        FullName,
                        OuterNamespace,
                        IsPointer,
                        IsTypedReference,
                        isMetadataOnly,
                        IsGenericParameter,
                        IsArray,
                        OwningAssembly,
                        LocalOrSiblingTypeDef,
                        IsExemptedRoslynAttribute,
                        TypeArguments);
            }

            public TypeAuditResult WithTypeArguments(ImmutableArray<TypeAuditResult> typeArguments)
            {
                return new TypeAuditResult(
                    FullName,
                    OuterNamespace,
                    IsPointer,
                    IsTypedReference,
                    IsMetadataOnly,
                    IsGenericParameter,
                    IsArray,
                    OwningAssembly,
                    LocalOrSiblingTypeDef,
                    IsExemptedRoslynAttribute,
                    typeArguments);
            }
        }

        private readonly struct EvalContext
        {
            public readonly BundleAssembly Assembly;
            public readonly int Depth;
            public readonly bool AllowMetadataOnly;

            public EvalContext(BundleAssembly assembly, int depth, bool allowMetadataOnly)
            {
                Assembly = assembly;
                Depth = depth;
                AllowMetadataOnly = allowMetadataOnly;
            }
        }

        private sealed class AssemblyAuditState
        {
            public readonly BundleAssembly Assembly;
            public readonly Dictionary<TypeReferenceHandle, VisitColor> TypeRefColors = new Dictionary<TypeReferenceHandle, VisitColor>();
            public readonly Dictionary<TypeReferenceHandle, TypeAuditResult> TypeRefMemo = new Dictionary<TypeReferenceHandle, TypeAuditResult>();
            public readonly Dictionary<TypeSpecificationHandle, VisitColor> TypeSpecColors = new Dictionary<TypeSpecificationHandle, VisitColor>();
            public readonly Dictionary<TypeSpecificationHandle, TypeAuditResult> TypeSpecMemo = new Dictionary<TypeSpecificationHandle, TypeAuditResult>();
            public readonly HashSet<TypeDefinitionHandle> ExemptedRoslynAttributeTypes = new HashSet<TypeDefinitionHandle>();
            public readonly HashSet<MethodDefinitionHandle> ExemptedRoslynAttributeCtors = new HashSet<MethodDefinitionHandle>();
            public readonly HashSet<MemberReferenceHandle> MetadataOnlyMemberRefs = new HashSet<MemberReferenceHandle>();
            public readonly HashSet<MemberReferenceHandle> ObjectGetHashCodeMemberRefs = new HashSet<MemberReferenceHandle>();
            public readonly Dictionary<TypeDefinitionHandle, string> TypeDefFullNames = new Dictionary<TypeDefinitionHandle, string>();
            public readonly Dictionary<TypeDefinitionHandle, string?> TypeDefOuterNamespaces = new Dictionary<TypeDefinitionHandle, string?>();

            public AssemblyAuditState(BundleAssembly assembly)
            {
                Assembly = assembly;
            }
        }

        private sealed class BundleInspector
        {
            private readonly Dictionary<string, BundleAssembly> _bundleAssemblies;
            private readonly ValhallaAuditPolicy _policy;
            private readonly Dictionary<BundleAssembly, AssemblyAuditState> _states = new Dictionary<BundleAssembly, AssemblyAuditState>();
            private readonly HashSet<string> _knownImmutableStaticTypes = new HashSet<string>(StringComparer.Ordinal);
            private readonly PointerDetectingTypeProvider _typeProvider;

            public BundleInspector(Dictionary<string, BundleAssembly> bundleAssemblies, ValhallaAuditPolicy policy)
            {
                _bundleAssemblies = bundleAssemblies;
                _policy = policy;
                _typeProvider = new PointerDetectingTypeProvider(this);
            }

            public AssemblyAuditState GetState(BundleAssembly asm)
            {
                if (!_states.TryGetValue(asm, out AssemblyAuditState? state))
                {
                    state = new AssemblyAuditState(asm);
                    _states.Add(asm, state);
                }
                return state;
            }

            public void PreScanAll(BundleAssembly mainAsm, Dictionary<string, BundleAssembly> parsedAssemblies)
            {
                try
                {
                    PreScanTypeDefs(mainAsm, GetState(mainAsm));
                    foreach (KeyValuePair<string, BundleAssembly> kv in parsedAssemblies)
                    {
                        if (!ReferenceEquals(kv.Value, mainAsm))
                        {
                            PreScanTypeDefs(kv.Value, GetState(kv.Value));
                        }
                    }
                }
                catch (BadImageFormatException ex)
                {
                    throw new ValhallaAuditViolationException($"Malformed metadata during type pre-scan: {ex.Message}", ex);
                }
            }

            public void InspectAssembly(BundleAssembly asm)
            {
                try
                {
                    InspectAssemblyCore(asm);
                }
                catch (BadImageFormatException ex)
                {
                    throw new ValhallaAuditViolationException(
                        $"Malformed metadata in assembly '{asm.Name}': {ex.Message}", ex);
                }
            }

            private void InspectAssemblyCore(BundleAssembly asm)
            {
                PEReader pe = asm.PeReader;
                MetadataReader md = asm.MetadataReader;
                AssemblyAuditState state = GetState(asm);

                CorHeader? cor = pe.PEHeaders.CorHeader;
                if (cor == null)
                {
                    throw new ValhallaAuditViolationException($"Assembly '{asm.Name}' is missing a COR20 header.");
                }
                if ((cor.Flags & CorFlags.ILOnly) == 0)
                {
                    throw new ValhallaAuditViolationException($"Assembly '{asm.Name}' must have CorFlags.ILOnly set.");
                }
                if ((cor.Flags & CorFlags.NativeEntryPoint) != 0)
                {
                    throw new ValhallaAuditViolationException($"Assembly '{asm.Name}' cannot have CorFlags.NativeEntryPoint set.");
                }
                if (cor.VtableFixupsDirectory.Size != 0)
                {
                    throw new ValhallaAuditViolationException($"Assembly '{asm.Name}' cannot contain VTableFixups.");
                }
                if (cor.ManagedNativeHeaderDirectory.Size != 0)
                {
                    throw new ValhallaAuditViolationException($"Assembly '{asm.Name}' cannot contain a ManagedNativeHeader.");
                }

                RejectNonEmptyTable(md, TableIndex.ExportedType, asm.Name, "ExportedType");
                RejectNonEmptyTable(md, TableIndex.ModuleRef, asm.Name, "ModuleRef");
                RejectNonEmptyTable(md, TableIndex.File, asm.Name, "File");
                RejectNonEmptyTable(md, TableIndex.ImplMap, asm.Name, "ImplMap");
                RejectNonEmptyTable(md, TableIndex.FieldLayout, asm.Name, "FieldLayout");

                // Validate TypeRef and TypeSpec tables using 3-color O(N) memoized DAG walks
                foreach (TypeReferenceHandle trHandle in md.TypeReferences)
                {
                    VisitTypeRef(asm, trHandle, depth: 0);
                }

                int typeSpecCount = md.GetTableRowCount(TableIndex.TypeSpec);
                for (int row = 1; row <= typeSpecCount; row++)
                {
                    TypeSpecificationHandle tsHandle = MetadataTokens.TypeSpecificationHandle(row);
                    TypeAuditResult res = VisitTypeSpec(asm, tsHandle, depth: 0);
                    EnsureNoDisallowedTypeShape(res, asm.Name, $"TypeSpec#{row}", allowMetadataOnly: true);
                }

                // Validate StandAloneSig table
                int standAloneCount = md.GetTableRowCount(TableIndex.StandAloneSig);
                for (int row = 1; row <= standAloneCount; row++)
                {
                    StandaloneSignatureHandle sigHandle = MetadataTokens.StandaloneSignatureHandle(row);
                    StandaloneSignature sig = md.GetStandaloneSignature(sigHandle);
                    var ctx = new EvalContext(asm, 0, allowMetadataOnly: false);
                    if (sig.GetKind() == StandaloneSignatureKind.LocalVariables)
                    {
                        ImmutableArray<TypeAuditResult> locals = sig.DecodeLocalSignature(_typeProvider, ctx);
                        for (int i = 0; i < locals.Length; i++)
                        {
                            EnsureNoDisallowedTypeShape(locals[i], asm.Name, $"StandAloneSig#{row}.Local[{i}]", allowMetadataOnly: false);
                        }
                    }
                    else
                    {
                        MethodSignature<TypeAuditResult> msig = sig.DecodeMethodSignature(_typeProvider, ctx);
                        EnsureMethodSignatureSafe(msig, asm.Name, $"StandAloneSig#{row}");
                    }
                }

                // Validate MemberRef table
                foreach (MemberReferenceHandle mrHandle in md.MemberReferences)
                {
                    InspectMemberRef(asm, state, mrHandle);
                }

                // Validate MethodSpec table
                int methodSpecCount = md.GetTableRowCount(TableIndex.MethodSpec);
                for (int row = 1; row <= methodSpecCount; row++)
                {
                    MethodSpecificationHandle msHandle = MetadataTokens.MethodSpecificationHandle(row);
                    MethodSpecification ms = md.GetMethodSpecification(msHandle);
                    EnsureNotMetadataOnlyMethodEntity(state, ms.Method, asm.Name, $"MethodSpec#{row}");
                    ImmutableArray<TypeAuditResult> args = ms.DecodeSignature(_typeProvider, new EvalContext(asm, 0, allowMetadataOnly: false));
                    for (int i = 0; i < args.Length; i++)
                    {
                        EnsureNoDisallowedTypeShape(args[i], asm.Name, $"MethodSpec#{row}.Arg[{i}]", allowMetadataOnly: false);
                    }
                }

                // Validate CustomAttributes
                foreach (CustomAttributeHandle caHandle in md.CustomAttributes)
                {
                    InspectCustomAttribute(asm, state, caHandle);
                }

                // Validate TypeDefs, fields, properties, methods, constraints, interface impls, MethodImpls, and IL
                InspectTypeDefsDetails(asm, state);
            }

            private void PreScanTypeDefs(BundleAssembly asm, AssemblyAuditState state)
            {
                MetadataReader md = asm.MetadataReader;
                int classLayoutRows = md.GetTableRowCount(TableIndex.ClassLayout);
                int foundClassLayouts = 0;
                long totalClassLayoutBytes = 0;

                foreach (TypeDefinitionHandle tdHandle in md.TypeDefinitions)
                {
                    TypeDefinition td = md.GetTypeDefinition(tdHandle);
                    string tdName = md.GetString(td.Name);
                    string tdNs = md.GetString(td.Namespace);
                    bool isNested = td.IsNested;

                    string fullName = BuildTypeDefFullName(md, tdHandle, out string? outerNs);
                    state.TypeDefFullNames[tdHandle] = fullName;
                    state.TypeDefOuterNamespaces[tdHandle] = outerNs;

                    if (!isNested && string.IsNullOrEmpty(tdNs) && string.Equals(tdName, "<Module>", StringComparison.Ordinal))
                    {
                        if (td.GetMethods().Count > 0)
                        {
                            throw new ValhallaAuditViolationException(
                                $"Assembly '{asm.Name}' cannot define methods (including .cctor) on <Module>.");
                        }
                    }

                    TypeLayout layout = td.GetLayout();
                    if (!layout.IsDefault)
                    {
                        foundClassLayouts++;
                        if (!IsAllowedCompilerClassLayout(md, td, tdName, layout))
                        {
                            throw new ValhallaAuditViolationException(
                                $"Assembly '{asm.Name}' contains forbidden ClassLayout on type '{fullName}' (Size={layout.Size}, Packing={layout.PackingSize}).");
                        }
                        totalClassLayoutBytes += layout.Size;
                        if (totalClassLayoutBytes > MaxClassLayoutBytes)
                        {
                            throw new ValhallaAuditViolationException(
                                $"Assembly '{asm.Name}' cumulative ClassLayout size ({totalClassLayoutBytes}) exceeds {MaxClassLayoutBytes} bytes.");
                        }
                    }

                    if (IsSystemOrMicrosoftType(tdNs, tdName, isNested, outerNs))
                    {
                        if (isNested)
                        {
                            throw new ValhallaAuditViolationException(
                                $"Assembly '{asm.Name}' defines forbidden nested System/Microsoft type '{fullName}'.");
                        }

                        if (!TryValidateExemptedRoslynAttributeShape(md, tdHandle, td, fullName, state))
                        {
                            throw new ValhallaAuditViolationException(
                                $"Assembly '{asm.Name}' defines forbidden System/Microsoft type '{fullName}'.");
                        }
                    }
                }

                if (classLayoutRows != foundClassLayouts)
                {
                    throw new ValhallaAuditViolationException(
                        $"Assembly '{asm.Name}' has orphaned or unexpected ClassLayout table rows ({classLayoutRows} != {foundClassLayouts}).");
                }
            }

            private static bool IsAllowedCompilerClassLayout(MetadataReader md, TypeDefinition td, string tdName, TypeLayout layout)
            {
                if (!td.IsNested)
                {
                    return false;
                }
                if (layout.Size < 0 || layout.Size > MaxClassLayoutBytes)
                {
                    return false;
                }
                if (td.GetFields().Count != 0 || td.GetMethods().Count != 0)
                {
                    return false;
                }
                if (!tdName.StartsWith("__StaticArrayInitTypeSize=", StringComparison.Ordinal))
                {
                    return false;
                }

                TypeDefinitionHandle declaringHandle = td.GetDeclaringType();
                if (declaringHandle.IsNil)
                {
                    return false;
                }
                TypeDefinition declaring = md.GetTypeDefinition(declaringHandle);
                return !declaring.IsNested &&
                       string.IsNullOrEmpty(md.GetString(declaring.Namespace)) &&
                       string.Equals(md.GetString(declaring.Name), "<PrivateImplementationDetails>", StringComparison.Ordinal);
            }

            private static bool IsSystemOrMicrosoftType(string tdNs, string tdName, bool isNested, string? outerNs)
            {
                if (IsSystemOrMicrosoftNamespaceOrName(tdNs) || IsSystemOrMicrosoftNamespaceOrName(tdName))
                {
                    return true;
                }
                if (isNested && !string.IsNullOrEmpty(outerNs) && IsSystemOrMicrosoftNamespaceOrName(outerNs!))
                {
                    return true;
                }
                return false;
            }

            private static bool IsSystemOrMicrosoftNamespaceOrName(string value)
            {
                return string.Equals(value, "System", StringComparison.OrdinalIgnoreCase) ||
                       string.Equals(value, "Microsoft", StringComparison.OrdinalIgnoreCase) ||
                       value.StartsWith("System.", StringComparison.OrdinalIgnoreCase) ||
                       value.StartsWith("Microsoft.", StringComparison.OrdinalIgnoreCase);
            }

            private bool TryValidateExemptedRoslynAttributeShape(
                MetadataReader md,
                TypeDefinitionHandle tdHandle,
                TypeDefinition td,
                string fullName,
                AssemblyAuditState state)
            {
                bool isEmbedded = string.Equals(fullName, "Microsoft.CodeAnalysis.EmbeddedAttribute", StringComparison.Ordinal);
                bool isRefSafety = string.Equals(fullName, "System.Runtime.CompilerServices.RefSafetyRulesAttribute", StringComparison.Ordinal);
                bool isNullable = string.Equals(fullName, "System.Runtime.CompilerServices.NullableAttribute", StringComparison.Ordinal);
                bool isNullableContext = string.Equals(fullName, "System.Runtime.CompilerServices.NullableContextAttribute", StringComparison.Ordinal);

                if (!isEmbedded && !isRefSafety && !isNullable && !isNullableContext)
                {
                    return false;
                }

                if ((td.Attributes & TypeAttributes.Sealed) == 0 ||
                    (td.Attributes & TypeAttributes.Interface) != 0)
                {
                    return false;
                }
                if (td.GetProperties().Count != 0 ||
                    td.GetEvents().Count != 0 ||
                    td.GetInterfaceImplementations().Count != 0 ||
                    td.GetGenericParameters().Count != 0 ||
                    td.GetMethodImplementations().Count != 0)
                {
                    return false;
                }

                if (td.BaseType.Kind != HandleKind.TypeReference)
                {
                    return false;
                }
                TypeAuditResult baseRes = VisitTypeRef(state.Assembly, (TypeReferenceHandle)td.BaseType, 0);
                if (!string.Equals(baseRes.FullName, "System.Attribute", StringComparison.Ordinal))
                {
                    return false;
                }

                var fields = new List<(string Name, string TypeName, bool IsStatic)>();
                var ctx = new EvalContext(state.Assembly, 0, allowMetadataOnly: false);
                foreach (FieldDefinitionHandle fh in td.GetFields())
                {
                    FieldDefinition fd = md.GetFieldDefinition(fh);
                    if (fd.Attributes.HasFlag(FieldAttributes.Static))
                    {
                        return false;
                    }
                    TypeAuditResult fieldType = fd.DecodeSignature(_typeProvider, ctx);
                    fields.Add((md.GetString(fd.Name), fieldType.FullName, false));
                }

                var methods = new List<(MethodDefinitionHandle Handle, string Name, MethodImplAttributes Impl, bool IsStatic, string ReturnType, string[] ParamTypes)>();
                foreach (MethodDefinitionHandle mh in td.GetMethods())
                {
                    MethodDefinition m = md.GetMethodDefinition(mh);
                    string mName = md.GetString(m.Name);
                    MethodImplAttributes impl = m.ImplAttributes;
                    if ((impl & MethodImplAttributes.CodeTypeMask) != MethodImplAttributes.IL ||
                        (impl & MethodImplAttributes.ManagedMask) != MethodImplAttributes.Managed)
                    {
                        return false;
                    }
                    if (!string.Equals(mName, ".ctor", StringComparison.Ordinal) ||
                        m.Attributes.HasFlag(MethodAttributes.Static))
                    {
                        return false;
                    }
                    MethodSignature<TypeAuditResult> sig = m.DecodeSignature(_typeProvider, ctx);
                    if (sig.GenericParameterCount != 0 ||
                        !string.Equals(sig.ReturnType.FullName, "System.Void", StringComparison.Ordinal))
                    {
                        return false;
                    }
                    string[] paramNames = new string[sig.ParameterTypes.Length];
                    for (int i = 0; i < sig.ParameterTypes.Length; i++)
                    {
                        paramNames[i] = sig.ParameterTypes[i].FullName;
                    }
                    methods.Add((mh, mName, impl, false, sig.ReturnType.FullName, paramNames));
                }

                bool validShape = false;
                if (isEmbedded)
                {
                    validShape = fields.Count == 0 &&
                                 methods.Count == 1 &&
                                 methods[0].ParamTypes.Length == 0;
                }
                else if (isRefSafety)
                {
                    validShape = fields.Count == 1 &&
                                 string.Equals(fields[0].Name, "Version", StringComparison.Ordinal) &&
                                 string.Equals(fields[0].TypeName, "System.Int32", StringComparison.Ordinal) &&
                                 methods.Count == 1 &&
                                 methods[0].ParamTypes.Length == 1 &&
                                 string.Equals(methods[0].ParamTypes[0], "System.Int32", StringComparison.Ordinal);
                }
                else if (isNullableContext)
                {
                    validShape = fields.Count == 1 &&
                                 string.Equals(fields[0].Name, "Flag", StringComparison.Ordinal) &&
                                 string.Equals(fields[0].TypeName, "System.Byte", StringComparison.Ordinal) &&
                                 methods.Count == 1 &&
                                 methods[0].ParamTypes.Length == 1 &&
                                 string.Equals(methods[0].ParamTypes[0], "System.Byte", StringComparison.Ordinal);
                }
                else if (isNullable)
                {
                    if (fields.Count == 1 &&
                        string.Equals(fields[0].Name, "NullableFlags", StringComparison.Ordinal) &&
                        string.Equals(fields[0].TypeName, "System.Byte[]", StringComparison.Ordinal) &&
                        (methods.Count == 1 || methods.Count == 2))
                    {
                        bool hasByteCtor = false;
                        bool hasByteArrayCtor = false;
                        bool extra = false;
                        for (int i = 0; i < methods.Count; i++)
                        {
                            string[] ps = methods[i].ParamTypes;
                            if (ps.Length == 1 && string.Equals(ps[0], "System.Byte", StringComparison.Ordinal) && !hasByteCtor)
                            {
                                hasByteCtor = true;
                            }
                            else if (ps.Length == 1 && string.Equals(ps[0], "System.Byte[]", StringComparison.Ordinal) && !hasByteArrayCtor)
                            {
                                hasByteArrayCtor = true;
                            }
                            else
                            {
                                extra = true;
                            }
                        }
                        validShape = hasByteCtor && !extra && (methods.Count == 1 || hasByteArrayCtor);
                    }
                }

                if (!validShape)
                {
                    return false;
                }

                state.ExemptedRoslynAttributeTypes.Add(tdHandle);
                for (int i = 0; i < methods.Count; i++)
                {
                    state.ExemptedRoslynAttributeCtors.Add(methods[i].Handle);
                }
                return true;
            }

            private void InspectTypeDefsDetails(BundleAssembly asm, AssemblyAuditState state)
            {
                MetadataReader md = asm.MetadataReader;
                var ctx = new EvalContext(asm, 0, allowMetadataOnly: false);

                foreach (TypeDefinitionHandle tdHandle in md.TypeDefinitions)
                {
                    TypeDefinition td = md.GetTypeDefinition(tdHandle);
                    string fullName = state.TypeDefFullNames[tdHandle];
                    bool isExemptedRoslynAttr = state.ExemptedRoslynAttributeTypes.Contains(tdHandle);

                    if (!isExemptedRoslynAttr && !td.BaseType.IsNil)
                    {
                        TypeAuditResult baseType = ResolveEntityType(asm, td.BaseType, allowMetadataOnly: false);
                        EnsureNoDisallowedTypeShape(baseType, asm.Name, $"TypeDef({fullName}).BaseType", allowMetadataOnly: false);
                    }

                    foreach (InterfaceImplementationHandle iiHandle in td.GetInterfaceImplementations())
                    {
                        InterfaceImplementation ii = md.GetInterfaceImplementation(iiHandle);
                        TypeAuditResult ifaceType = ResolveEntityType(asm, ii.Interface, allowMetadataOnly: false);
                        EnsureNoDisallowedTypeShape(ifaceType, asm.Name, $"TypeDef({fullName}).InterfaceImpl", allowMetadataOnly: false);
                    }

                    foreach (GenericParameterHandle gpHandle in td.GetGenericParameters())
                    {
                        InspectGenericParamConstraints(asm, md, gpHandle, $"TypeDef({fullName})");
                    }

                    foreach (MethodImplementationHandle miHandle in td.GetMethodImplementations())
                    {
                        MethodImplementation mi = md.GetMethodImplementation(miHandle);
                        EnsureNotMetadataOnlyMethodEntity(state, mi.MethodBody, asm.Name, $"MethodImpl({fullName}).MethodBody");
                        EnsureNotMetadataOnlyMethodEntity(state, mi.MethodDeclaration, asm.Name, $"MethodImpl({fullName}).MethodDeclaration");
                        string declName = GetMethodEntityName(md, mi.MethodDeclaration);
                        if (string.Equals(declName, "Finalize", StringComparison.Ordinal))
                        {
                            throw new ValhallaAuditViolationException(
                                $"Assembly '{asm.Name}' forbids MethodImpl override of Finalize on '{fullName}'.");
                        }
                    }

                    foreach (FieldDefinitionHandle fh in td.GetFields())
                    {
                        if (isExemptedRoslynAttr)
                        {
                            continue;
                        }
                        FieldDefinition fd = md.GetFieldDefinition(fh);
                        string fieldName = md.GetString(fd.Name);
                        TypeAuditResult fieldType = fd.DecodeSignature(_typeProvider, ctx);
                        EnsureNoDisallowedTypeShape(fieldType, asm.Name, $"Field({fullName}.{fieldName})", allowMetadataOnly: false);

                        if (fd.Attributes.HasFlag(FieldAttributes.Static))
                        {
                            bool isConst = fd.Attributes.HasFlag(FieldAttributes.Literal);
                            bool isReadOnly = fd.Attributes.HasFlag(FieldAttributes.InitOnly);
                            bool isRva = fd.Attributes.HasFlag(FieldAttributes.HasFieldRVA);
                            if (!isConst && !isReadOnly && !isRva)
                            {
                                throw new ValhallaAuditViolationException(
                                    $"Assembly '{asm.Name}' defines mutable static field '{fullName}.{fieldName}'.");
                            }

                            if (!isConst && !IsImmutableStaticFieldType(
                                    fieldType,
                                    ImmutableArray<TypeAuditResult>.Empty,
                                    new HashSet<(BundleAssembly, TypeDefinitionHandle)>(),
                                    _knownImmutableStaticTypes,
                                    depth: 0))
                            {
                                throw new ValhallaAuditViolationException(
                                    $"Assembly '{asm.Name}' defines static field '{fullName}.{fieldName}' of potentially mutable or disallowed type '{fieldType.FullName}'.");
                            }
                        }
                    }

                    foreach (PropertyDefinitionHandle ph in td.GetProperties())
                    {
                        PropertyDefinition pd = md.GetPropertyDefinition(ph);
                        string propName = md.GetString(pd.Name);
                        MethodSignature<TypeAuditResult> propSig = pd.DecodeSignature(_typeProvider, ctx);
                        EnsureMethodSignatureSafe(propSig, asm.Name, $"Property({fullName}.{propName})");
                    }

                    foreach (MethodDefinitionHandle mh in td.GetMethods())
                    {
                        MethodDefinition method = md.GetMethodDefinition(mh);
                        string methodName = md.GetString(method.Name);

                        MethodImplAttributes impl = method.ImplAttributes;
                        if ((impl & MethodImplAttributes.CodeTypeMask) != MethodImplAttributes.IL ||
                            (impl & MethodImplAttributes.ManagedMask) != MethodImplAttributes.Managed ||
                            (impl & (MethodImplAttributes.InternalCall | MethodImplAttributes.ForwardRef | MethodImplAttributes.Synchronized)) != 0 ||
                            method.Attributes.HasFlag(MethodAttributes.PinvokeImpl))
                        {
                            throw new ValhallaAuditViolationException(
                                $"Method '{fullName}.{methodName}' in '{asm.Name}' has forbidden MethodImplAttributes ({impl}).");
                        }

                        if (isExemptedRoslynAttr)
                        {
                            if (method.RelativeVirtualAddress != 0)
                            {
                                InspectMethodBodyIl(asm, state, tdHandle, mh, method, fullName, methodName, isStaticConstructor: false);
                            }
                            continue;
                        }

                        MethodSignature<TypeAuditResult> sig = method.DecodeSignature(_typeProvider, ctx);
                        EnsureMethodSignatureSafe(sig, asm.Name, $"Method({fullName}.{methodName})");

                        if (!method.Attributes.HasFlag(MethodAttributes.Static) &&
                            string.Equals(methodName, "Finalize", StringComparison.Ordinal) &&
                            (method.Attributes.HasFlag(MethodAttributes.Virtual) || sig.RequiredParameterCount == 0))
                        {
                            throw new ValhallaAuditViolationException(
                                $"Finalizer/destructor method '{fullName}.Finalize' is forbidden in '{asm.Name}'.");
                        }

                        bool isStaticCtorName = string.Equals(methodName, ".cctor", StringComparison.Ordinal);
                        if (isStaticCtorName)
                        {
                            byte[] rawCctorSig = md.GetBlobBytes(method.Signature);
                            bool validStaticCtorShape =
                                method.Attributes.HasFlag(MethodAttributes.Static) &&
                                method.Attributes.HasFlag(MethodAttributes.SpecialName) &&
                                method.Attributes.HasFlag(MethodAttributes.RTSpecialName) &&
                                !sig.Header.IsInstance &&
                                !sig.Header.HasExplicitThis &&
                                sig.Header.CallingConvention == SignatureCallingConvention.Default &&
                                sig.RequiredParameterCount == 0 &&
                                sig.ParameterTypes.Length == 0 &&
                                sig.GenericParameterCount == 0 &&
                                string.Equals(sig.ReturnType.FullName, "System.Void", StringComparison.Ordinal) &&
                                rawCctorSig.Length == 3 &&
                                rawCctorSig[0] == 0x00 &&
                                rawCctorSig[1] == 0x00 &&
                                rawCctorSig[2] == 0x01;
                            if (!validStaticCtorShape)
                            {
                                throw new ValhallaAuditViolationException(
                                    $"Static constructor '{fullName}.cctor' in '{asm.Name}' must be Static | SpecialName | RTSpecialName with exact parameterless void default signature.");
                            }
                        }

                        foreach (GenericParameterHandle gpHandle in method.GetGenericParameters())
                        {
                            InspectGenericParamConstraints(asm, md, gpHandle, $"Method({fullName}.{methodName})");
                        }

                        if (method.RelativeVirtualAddress != 0)
                        {
                            InspectMethodBodyIl(asm, state, tdHandle, mh, method, fullName, methodName, isStaticCtorName);
                        }
                    }
                }
            }

            private void InspectGenericParamConstraints(BundleAssembly asm, MetadataReader md, GenericParameterHandle gpHandle, string ownerLabel)
            {
                GenericParameter gp = md.GetGenericParameter(gpHandle);
                foreach (GenericParameterConstraintHandle cHandle in gp.GetConstraints())
                {
                    GenericParameterConstraint constraint = md.GetGenericParameterConstraint(cHandle);
                    TypeAuditResult type = ResolveEntityType(asm, constraint.Type, allowMetadataOnly: false);
                    EnsureNoDisallowedTypeShape(type, asm.Name, $"{ownerLabel}.GenericConstraint", allowMetadataOnly: false);
                }
            }

            private void InspectMemberRef(BundleAssembly asm, AssemblyAuditState state, MemberReferenceHandle mrHandle)
            {
                MetadataReader md = asm.MetadataReader;
                MemberReference mr = md.GetMemberReference(mrHandle);
                string memberName = md.GetString(mr.Name);

                if (mr.Parent.IsNil ||
                    mr.Parent.Kind == HandleKind.MethodDefinition ||
                    mr.Parent.Kind == HandleKind.ModuleReference)
                {
                    throw new ValhallaAuditViolationException(
                        $"Assembly '{asm.Name}' has forbidden MemberRef '{memberName}' with parent kind {mr.Parent.Kind}.");
                }

                TypeAuditResult parentType = ResolveEntityType(asm, mr.Parent, allowMetadataOnly: true);
                EnsureNoDisallowedTypeShape(parentType, asm.Name, $"MemberRef({memberName}).Parent", allowMetadataOnly: true);

                // Decode MemberRef signature
                string[]? paramTypeNames = null;
                MethodSignature<TypeAuditResult>? decodedMethodSig = null;
                bool allowMetadataOnlyInSig = parentType.IsMetadataOnly || parentType.IsExemptedRoslynAttribute;
                var ctx = new EvalContext(asm, 0, allowMetadataOnly: allowMetadataOnlyInSig);
                if (mr.GetKind() == MemberReferenceKind.Method)
                {
                    MethodSignature<TypeAuditResult> msig = mr.DecodeMethodSignature(_typeProvider, ctx);
                    EnsureMethodSignatureSafe(msig, asm.Name, $"MemberRef({parentType.FullName}.{memberName})", allowMetadataOnly: allowMetadataOnlyInSig);
                    decodedMethodSig = msig;
                    paramTypeNames = new string[msig.ParameterTypes.Length];
                    for (int i = 0; i < msig.ParameterTypes.Length; i++)
                    {
                        paramTypeNames[i] = msig.ParameterTypes[i].FullName;
                    }
                }
                else
                {
                    TypeAuditResult fieldType = mr.DecodeFieldSignature(_typeProvider, ctx);
                    EnsureNoDisallowedTypeShape(fieldType, asm.Name, $"MemberRef({parentType.FullName}.{memberName}).Field", allowMetadataOnly: allowMetadataOnlyInSig);
                }

                // Universal MemberRef bans (all parents)
                if (s_universalBannedMemberRefNames.Contains(memberName))
                {
                    throw new ValhallaAuditViolationException(
                        $"Assembly '{asm.Name}' calls forbidden universal Object member '{parentType.FullName}.{memberName}'.");
                }

                // Defer System.Object::GetHashCode to IL validation so constrained.<deterministicValueType> + callvirt is permitted while unconstrained/class calls remain rejected
                if (string.Equals(parentType.FullName, "System.Object", StringComparison.Ordinal) &&
                    string.Equals(memberName, "GetHashCode", StringComparison.Ordinal))
                {
                    if (!decodedMethodSig.HasValue ||
                        !IsExactInstanceInt32ParameterlessSignature(md, mr.Signature))
                    {
                        throw new ValhallaAuditViolationException(
                            $"Assembly '{asm.Name}' has invalid System.Object.GetHashCode MemberRef signature.");
                    }
                    state.ObjectGetHashCodeMemberRefs.Add(mrHandle);
                    return;
                }

                // Subtype-aware Delegate / Exception / GetHashCode bans
                CheckSubtypeMemberRefBans(asm, parentType, memberName);

                // Exempted Roslyn attribute or MetadataOnly TypeRef: allow .ctor ONLY and mark metadata-only
                if (parentType.IsExemptedRoslynAttribute || parentType.IsMetadataOnly)
                {
                    if (!string.Equals(memberName, ".ctor", StringComparison.Ordinal))
                    {
                        throw new ValhallaAuditViolationException(
                            $"Assembly '{asm.Name}' references non-constructor member '{parentType.FullName}.{memberName}' on metadata-only type.");
                    }
                    state.MetadataOnlyMemberRefs.Add(mrHandle);
                    return;
                }

                // Local or sibling TypeDef parent: already audited as part of the bundle
                if (parentType.OwningAssembly != null)
                {
                    return;
                }

                // Array TypeSpec (e.g. multidimensional array Get/Set/Address/.ctor)
                if (parentType.IsArray)
                {
                    if (string.Equals(memberName, ".ctor", StringComparison.Ordinal) ||
                        string.Equals(memberName, "Get", StringComparison.Ordinal) ||
                        string.Equals(memberName, "Set", StringComparison.Ordinal) ||
                        string.Equals(memberName, "Address", StringComparison.Ordinal))
                    {
                        return;
                    }
                }

                // Generic parameter MemberRef parent (cannot call arbitrary members unless constrained, except GetHashCode already blocked)
                if (parentType.IsGenericParameter)
                {
                    throw new ValhallaAuditViolationException(
                        $"Assembly '{asm.Name}' contains forbidden MemberRef '{memberName}' directly on generic parameter '{parentType.FullName}'.");
                }

                // External / host TypeRef or TypeSpec: check ValhallaAuditPolicy
                if (!_policy.IsMemberAllowed(parentType.FullName, parentType.OuterNamespace, memberName, paramTypeNames, out string? rejectionReason))
                {
                    throw new ValhallaAuditViolationException(
                        $"Assembly '{asm.Name}' violated member policy: {rejectionReason}");
                }
            }

            private void CheckSubtypeMemberRefBans(BundleAssembly asm, TypeAuditResult parentType, string memberName)
            {
                bool isDelegateParent = s_delegateTypeNames.Contains(parentType.FullName) ||
                                        IsTypeDefSubtypeOf(parentType, s_delegateTypeNames);
                if (isDelegateParent && s_delegateForbiddenMembers.Contains(memberName))
                {
                    throw new ValhallaAuditViolationException(
                        $"Assembly '{asm.Name}' calls forbidden Delegate member '{parentType.FullName}.{memberName}'.");
                }

                bool isExceptionParent = s_exceptionBaseTypeNames.Contains(parentType.FullName) ||
                                         IsTypeDefSubtypeOf(parentType, s_exceptionBaseTypeNames);
                if (isExceptionParent && s_exceptionForbiddenMembers.Contains(memberName))
                {
                    throw new ValhallaAuditViolationException(
                        $"Assembly '{asm.Name}' calls forbidden Exception member '{parentType.FullName}.{memberName}'.");
                }

                if (string.Equals(memberName, "GetHashCode", StringComparison.Ordinal))
                {
                    if (parentType.IsGenericParameter ||
                        parentType.IsArray ||
                        isDelegateParent ||
                        isExceptionParent ||
                        IsTypeWithoutGetHashCodeOverride(parentType))
                    {
                        throw new ValhallaAuditViolationException(
                            $"Assembly '{asm.Name}' calls forbidden GetHashCode on '{parentType.FullName}'.");
                    }
                }
            }

            private bool IsTypeDefSubtypeOf(TypeAuditResult typeResult, HashSet<string> targetBaseNames)
            {
                if (typeResult.OwningAssembly == null || typeResult.LocalOrSiblingTypeDef.IsNil)
                {
                    return false;
                }

                var visited = new HashSet<(BundleAssembly, TypeDefinitionHandle)>();
                BundleAssembly currentAsm = typeResult.OwningAssembly;
                TypeDefinitionHandle currentHandle = typeResult.LocalOrSiblingTypeDef;
                for (int hops = 0; hops < 32; hops++)
                {
                    if (!visited.Add((currentAsm, currentHandle)))
                    {
                        throw new ValhallaAuditViolationException(
                            $"Type '{typeResult.FullName}' contains a cyclic inheritance chain.");
                    }

                    MetadataReader md = currentAsm.MetadataReader;
                    TypeDefinition td = md.GetTypeDefinition(currentHandle);
                    if (td.BaseType.IsNil)
                    {
                        return false;
                    }
                    TypeAuditResult baseRes = ResolveEntityType(currentAsm, td.BaseType, allowMetadataOnly: false);
                    if (targetBaseNames.Contains(baseRes.FullName))
                    {
                        return true;
                    }
                    if (baseRes.OwningAssembly == null || baseRes.LocalOrSiblingTypeDef.IsNil)
                    {
                        return false;
                    }
                    currentAsm = baseRes.OwningAssembly;
                    currentHandle = baseRes.LocalOrSiblingTypeDef;
                }

                throw new ValhallaAuditViolationException(
                    $"Type '{typeResult.FullName}' exceeds maximum inheritance depth (32).");
            }

            private bool IsTypeWithoutGetHashCodeOverride(TypeAuditResult typeResult)
            {
                if (typeResult.OwningAssembly == null || typeResult.LocalOrSiblingTypeDef.IsNil)
                {
                    return !s_getHashCodeAllowedExternalTypes.Contains(typeResult.FullName);
                }

                var visited = new HashSet<(BundleAssembly, TypeDefinitionHandle)>();
                BundleAssembly currentAsm = typeResult.OwningAssembly;
                TypeDefinitionHandle currentHandle = typeResult.LocalOrSiblingTypeDef;
                for (int hops = 0; hops < 32; hops++)
                {
                    if (!visited.Add((currentAsm, currentHandle)))
                    {
                        throw new ValhallaAuditViolationException(
                            $"Type '{typeResult.FullName}' contains a cyclic inheritance chain.");
                    }

                    MetadataReader md = currentAsm.MetadataReader;
                    TypeDefinition td = md.GetTypeDefinition(currentHandle);

                    foreach (MethodDefinitionHandle mh in td.GetMethods())
                    {
                        MethodDefinition m = md.GetMethodDefinition(mh);
                        if (!m.Attributes.HasFlag(MethodAttributes.Static) &&
                            m.Attributes.HasFlag(MethodAttributes.Virtual) &&
                            !m.Attributes.HasFlag(MethodAttributes.NewSlot) &&
                            string.Equals(md.GetString(m.Name), "GetHashCode", StringComparison.Ordinal) &&
                            IsExactInstanceInt32ParameterlessSignature(md, m.Signature))
                        {
                            return false;
                        }
                    }

                    if (td.BaseType.IsNil)
                    {
                        return true;
                    }

                    TypeAuditResult baseRes = ResolveEntityType(currentAsm, td.BaseType, allowMetadataOnly: false);
                    if (string.Equals(baseRes.FullName, "System.ValueType", StringComparison.Ordinal) ||
                        string.Equals(baseRes.FullName, "System.Enum", StringComparison.Ordinal))
                    {
                        return true;
                    }
                    if (baseRes.OwningAssembly == null || baseRes.LocalOrSiblingTypeDef.IsNil)
                    {
                        return true;
                    }
                    currentAsm = baseRes.OwningAssembly;
                    currentHandle = baseRes.LocalOrSiblingTypeDef;
                }
                return true;
            }

            private void InspectCustomAttribute(BundleAssembly asm, AssemblyAuditState state, CustomAttributeHandle caHandle)
            {
                MetadataReader md = asm.MetadataReader;
                CustomAttribute ca = md.GetCustomAttribute(caHandle);
                EntityHandle ctor = ca.Constructor;

                if (ctor.Kind == HandleKind.MemberReference)
                {
                    MemberReference mr = md.GetMemberReference((MemberReferenceHandle)ctor);
                    TypeAuditResult parent = ResolveEntityType(asm, mr.Parent, allowMetadataOnly: true);
                    EnsureNoDisallowedTypeShape(parent, asm.Name, "CustomAttribute.Type", allowMetadataOnly: true);
                }
                else if (ctor.Kind == HandleKind.MethodDefinition)
                {
                    MethodDefinition m = md.GetMethodDefinition((MethodDefinitionHandle)ctor);
                    TypeDefinitionHandle decl = m.GetDeclaringType();
                    if (!decl.IsNil)
                    {
                        string declName = state.TypeDefFullNames[decl];
                        if (_policy.IsTypeForbidden(declName))
                        {
                            throw new ValhallaAuditViolationException($"Forbidden CustomAttribute type '{declName}'.");
                        }
                    }
                }
                else
                {
                    throw new ValhallaAuditViolationException(
                        $"Assembly '{asm.Name}' has CustomAttribute with unexpected constructor kind {ctor.Kind}.");
                }
            }

            private void InspectMethodBodyIl(
                BundleAssembly asm,
                AssemblyAuditState state,
                TypeDefinitionHandle declaringTypeHandle,
                MethodDefinitionHandle methodHandle,
                MethodDefinition method,
                string typeFullName,
                string methodName,
                bool isStaticConstructor)
            {
                MethodBodyBlock body = asm.PeReader.GetMethodBody(method.RelativeVirtualAddress);
                if (!body.LocalSignature.IsNil)
                {
                    StandaloneSignature localSig = asm.MetadataReader.GetStandaloneSignature(body.LocalSignature);
                    ImmutableArray<TypeAuditResult> locals = localSig.DecodeLocalSignature(_typeProvider, new EvalContext(asm, 0, false));
                    for (int i = 0; i < locals.Length; i++)
                    {
                        EnsureNoDisallowedTypeShape(locals[i], asm.Name, $"IL({typeFullName}.{methodName}).Local[{i}]", allowMetadataOnly: false);
                    }
                }

                ImmutableArray<ExceptionRegion> regions = body.ExceptionRegions;
                for (int i = 0; i < regions.Length; i++)
                {
                    if (regions[i].Kind == ExceptionRegionKind.Catch && !regions[i].CatchType.IsNil)
                    {
                        TypeAuditResult catchType = ResolveEntityType(asm, regions[i].CatchType, allowMetadataOnly: false);
                        EnsureNoDisallowedTypeShape(catchType, asm.Name, $"IL({typeFullName}.{methodName}).CatchType", allowMetadataOnly: false);
                    }
                }

                byte[] il = body.GetILBytes() ?? Array.Empty<byte>();
                var branchTargets = new HashSet<int>();
                for (int i = 0; i < regions.Length; i++)
                {
                    branchTargets.Add(regions[i].TryOffset);
                    branchTargets.Add(regions[i].HandlerOffset);
                    if (regions[i].Kind == ExceptionRegionKind.Filter)
                    {
                        branchTargets.Add(regions[i].FilterOffset);
                    }
                }

                List<int>? constrainedObjectGetHashCodeOffsets = null;
                TypeAuditResult? constrainedType = null;
                int offset = 0;
                while (offset < il.Length)
                {
                    int instrOffset = offset;
                    TypeAuditResult? activeConstrainedType = constrainedType;
                    constrainedType = null;

                    byte op = il[offset++];

                    if (op == 0xFE)
                    {
                        if (offset >= il.Length)
                        {
                            throw new ValhallaAuditViolationException(
                                $"Method '{typeFullName}.{methodName}' in '{asm.Name}' has truncated 0xFE opcode prefix.");
                        }

                        byte op2 = il[offset++];
                        switch (op2)
                        {
                            case 0x00: // arglist
                            case 0x0F: // localloc
                            case 0x12: // unaligned.
                            case 0x13: // volatile.
                            case 0x17: // cpblk
                            case 0x18: // initblk
                            case 0x19: // no.
                            case 0x1D: // refanytype
                                throw new ValhallaAuditViolationException(
                                    $"Method '{typeFullName}.{methodName}' in '{asm.Name}' uses forbidden CIL opcode 0xFE 0x{op2:X2}.");

                            case 0x01: // ceq
                            case 0x02: // cgt
                            case 0x03: // cgt.un
                            case 0x04: // clt
                            case 0x05: // clt.un
                            case 0x11: // endfilter
                            case 0x14: // tail.
                            case 0x1A: // rethrow
                            case 0x1E: // readonly.
                                break;

                            case 0x06: // ldftn
                            case 0x07: // ldvirtftn
                            {
                                int token = ReadInt32Token(il, ref offset, asm.Name, typeFullName, methodName, op2);
                                ValidateIlMethodToken(asm, state, token, typeFullName, methodName, isCallVirt: false, constrainedType: null, out _);
                                break;
                            }

                            case 0x09: // ldarg
                            case 0x0A: // ldarga
                            case 0x0B: // starg
                            case 0x0C: // ldloc
                            case 0x0D: // ldloca
                            case 0x0E: // stloc
                                SkipBytes(il, ref offset, 2, asm.Name, typeFullName, methodName);
                                break;

                            case 0x16: // constrained.
                            {
                                if (activeConstrainedType != null)
                                {
                                    throw new ValhallaAuditViolationException(
                                        $"Method '{typeFullName}.{methodName}' in '{asm.Name}' contains consecutive constrained. prefixes.");
                                }
                                int token = ReadInt32Token(il, ref offset, asm.Name, typeFullName, methodName, op2);
                                constrainedType = ValidateIlTypeToken(asm, state, token, typeFullName, methodName);
                                break;
                            }

                            case 0x15: // initobj
                            case 0x1C: // sizeof
                            {
                                int token = ReadInt32Token(il, ref offset, asm.Name, typeFullName, methodName, op2);
                                ValidateIlTypeToken(asm, state, token, typeFullName, methodName);
                                break;
                            }

                            default:
                                throw new ValhallaAuditViolationException(
                                    $"Method '{typeFullName}.{methodName}' in '{asm.Name}' uses unassigned/unsupported CIL opcode 0xFE 0x{op2:X2}.");
                        }
                        continue;
                    }

                    if (op >= 0xF8)
                    {
                        throw new ValhallaAuditViolationException(
                            $"Method '{typeFullName}.{methodName}' in '{asm.Name}' uses reserved CIL opcode 0x{op:X2}.");
                    }

                    switch (op)
                    {
                        case 0x27: // jmp
                        case 0x29: // calli
                        case 0x7F: // ldsflda
                        case 0xC2: // refanyval
                        case 0xC6: // mkrefany
                            throw new ValhallaAuditViolationException(
                                $"Method '{typeFullName}.{methodName}' in '{asm.Name}' uses forbidden CIL opcode 0x{op:X2}.");

                        case 0x80: // stsfld
                        {
                            if (!isStaticConstructor)
                            {
                                throw new ValhallaAuditViolationException(
                                    $"Method '{typeFullName}.{methodName}' in '{asm.Name}' uses stsfld outside a static constructor.");
                            }
                            int token = ReadInt32Token(il, ref offset, asm.Name, typeFullName, methodName, op);
                            ValidateStsfldInCctor(asm, state, token, declaringTypeHandle, typeFullName, methodName);
                            break;
                        }

                        case 0x28: // call
                        case 0x6F: // callvirt
                        case 0x73: // newobj
                        {
                            int token = ReadInt32Token(il, ref offset, asm.Name, typeFullName, methodName, op);
                            ValidateIlMethodToken(
                                asm,
                                state,
                                token,
                                typeFullName,
                                methodName,
                                isCallVirt: op == 0x6F,
                                constrainedType: activeConstrainedType,
                                out bool usedConstrainedObjectGetHashCode);
                            if (usedConstrainedObjectGetHashCode)
                            {
                                constrainedObjectGetHashCodeOffsets ??= new List<int>(1);
                                constrainedObjectGetHashCodeOffsets.Add(instrOffset);
                            }
                            break;
                        }

                        case 0x70: // cpobj
                        case 0x71: // ldobj
                        case 0x74: // castclass
                        case 0x75: // isinst
                        case 0x79: // unbox
                        case 0x81: // stobj
                        case 0x8C: // box
                        case 0x8D: // newarr
                        case 0x8F: // ldelema
                        case 0xA3: // ldelem
                        case 0xA4: // stelem
                        case 0xA5: // unbox.any
                        {
                            int token = ReadInt32Token(il, ref offset, asm.Name, typeFullName, methodName, op);
                            ValidateIlTypeToken(asm, state, token, typeFullName, methodName);
                            break;
                        }

                        case 0xD0: // ldtoken
                        {
                            int token = ReadInt32Token(il, ref offset, asm.Name, typeFullName, methodName, op);
                            EntityHandle handle = MetadataTokens.EntityHandle(token);
                            if (handle.Kind == HandleKind.TypeReference ||
                                handle.Kind == HandleKind.TypeDefinition ||
                                handle.Kind == HandleKind.TypeSpecification)
                            {
                                ValidateIlTypeToken(asm, state, token, typeFullName, methodName);
                            }
                            else if (handle.Kind == HandleKind.MethodDefinition ||
                                     handle.Kind == HandleKind.MemberReference ||
                                     handle.Kind == HandleKind.MethodSpecification)
                            {
                                ValidateIlMethodToken(asm, state, token, typeFullName, methodName, isCallVirt: false, constrainedType: null, out _);
                            }
                            else if (handle.Kind != HandleKind.FieldDefinition)
                            {
                                throw new ValhallaAuditViolationException(
                                    $"Method '{typeFullName}.{methodName}' in '{asm.Name}' uses ldtoken with unsupported handle kind {handle.Kind}.");
                            }
                            break;
                        }

                        case 0x38: // br
                        case 0x39: // brfalse
                        case 0x3A: // brtrue
                        case 0x3B: // beq
                        case 0x3C: // bge
                        case 0x3D: // bgt
                        case 0x3E: // ble
                        case 0x3F: // blt
                        case 0x40: // bne.un
                        case 0x41: // bge.un
                        case 0x42: // bgt.un
                        case 0x43: // ble.un
                        case 0x44: // blt.un
                        case 0xDD: // leave
                        {
                            int rel = ReadInt32Token(il, ref offset, asm.Name, typeFullName, methodName, op);
                            branchTargets.Add(offset + rel);
                            break;
                        }

                        case 0x72: // ldstr
                        case 0x7B: // ldfld
                        case 0x7C: // ldflda
                        case 0x7D: // stfld
                        case 0x7E: // ldsfld
                        case 0x20: // ldc.i4
                        case 0x22: // ldc.r4
                            SkipBytes(il, ref offset, 4, asm.Name, typeFullName, methodName);
                            break;

                        case 0x21: // ldc.i8
                        case 0x23: // ldc.r8
                            SkipBytes(il, ref offset, 8, asm.Name, typeFullName, methodName);
                            break;

                        case 0x2B: // br.s
                        case 0x2C: // brfalse.s
                        case 0x2D: // brtrue.s
                        case 0x2E: // beq.s
                        case 0x2F: // bge.s
                        case 0x30: // bgt.s
                        case 0x31: // ble.s
                        case 0x32: // blt.s
                        case 0x33: // bne.un.s
                        case 0x34: // bge.un.s
                        case 0x35: // bgt.un.s
                        case 0x36: // ble.un.s
                        case 0x37: // blt.un.s
                        case 0xDE: // leave.s
                        {
                            if (offset >= il.Length)
                            {
                                throw new ValhallaAuditViolationException(
                                    $"Method '{typeFullName}.{methodName}' in '{asm.Name}' has truncated IL operand.");
                            }
                            sbyte rel = unchecked((sbyte)il[offset++]);
                            branchTargets.Add(offset + rel);
                            break;
                        }

                        case 0x0E: // ldarg.s
                        case 0x0F: // ldarga.s
                        case 0x10: // starg.s
                        case 0x11: // ldloc.s
                        case 0x12: // ldloca.s
                        case 0x13: // stloc.s
                        case 0x1F: // ldc.i4.s
                            SkipBytes(il, ref offset, 1, asm.Name, typeFullName, methodName);
                            break;

                        case 0x45: // switch
                        {
                            if (offset + 4 > il.Length)
                            {
                                throw new ValhallaAuditViolationException(
                                    $"Method '{typeFullName}.{methodName}' in '{asm.Name}' has truncated switch operand.");
                            }
                            uint count = (uint)(il[offset] | (il[offset + 1] << 8) | (il[offset + 2] << 16) | (il[offset + 3] << 24));
                            offset += 4;
                            if (count > MaxSwitchCases || (long)count * 4L > (il.Length - offset))
                            {
                                throw new ValhallaAuditViolationException(
                                    $"Method '{typeFullName}.{methodName}' in '{asm.Name}' has oversized or truncated switch table (count={count}).");
                            }
                            int tableEnd = offset + (int)(count * 4);
                            for (uint c = 0; c < count; c++)
                            {
                                int rel = il[offset] | (il[offset + 1] << 8) | (il[offset + 2] << 16) | (il[offset + 3] << 24);
                                offset += 4;
                                branchTargets.Add(tableEnd + rel);
                            }
                            break;
                        }

                        default:
                            if (!IsValidZeroOperandOpcode(op))
                            {
                                throw new ValhallaAuditViolationException(
                                    $"Method '{typeFullName}.{methodName}' in '{asm.Name}' uses unassigned CIL opcode 0x{op:X2}.");
                            }
                            break;
                    }
                }

                if (constrainedType != null)
                {
                    throw new ValhallaAuditViolationException(
                        $"Method '{typeFullName}.{methodName}' in '{asm.Name}' ends with a dangling constrained. prefix.");
                }

                if (constrainedObjectGetHashCodeOffsets != null)
                {
                    for (int i = 0; i < constrainedObjectGetHashCodeOffsets.Count; i++)
                    {
                        if (branchTargets.Contains(constrainedObjectGetHashCodeOffsets[i]))
                        {
                            throw new ValhallaAuditViolationException(
                                $"Method '{typeFullName}.{methodName}' in '{asm.Name}' branches into a constrained. Object.GetHashCode callvirt sequence.");
                        }
                    }
                }
            }

            private static bool IsValidZeroOperandOpcode(byte op)
            {
                if (op <= 0x0D) return true;
                if (op >= 0x14 && op <= 0x1E) return true;
                if (op == 0x25 || op == 0x26 || op == 0x2A) return true;
                if (op >= 0x46 && op <= 0x6E) return true;
                if (op == 0x76 || op == 0x7A) return true;
                if (op >= 0x82 && op <= 0x89) return true;
                if (op == 0x8E) return true;
                if (op >= 0x90 && op <= 0xA2) return true;
                if (op >= 0xB3 && op <= 0xBA) return true;
                if (op == 0xC3) return true;
                if (op == 0xD1 || op == 0xD2 || (op >= 0xD6 && op <= 0xDC)) return true;
                if (op == 0xDF) return true;
                return false;
            }

            private static int ReadInt32Token(byte[] il, ref int offset, string asmName, string typeName, string methodName, byte op)
            {
                if (offset + 4 > il.Length)
                {
                    throw new ValhallaAuditViolationException(
                        $"Method '{typeName}.{methodName}' in '{asmName}' has truncated operand for opcode 0x{op:X2}.");
                }
                int token = il[offset] | (il[offset + 1] << 8) | (il[offset + 2] << 16) | (il[offset + 3] << 24);
                offset += 4;
                return token;
            }

            private static void SkipBytes(byte[] il, ref int offset, int count, string asmName, string typeName, string methodName)
            {
                if (offset + count > il.Length)
                {
                    throw new ValhallaAuditViolationException(
                        $"Method '{typeName}.{methodName}' in '{asmName}' has truncated IL operand.");
                }
                offset += count;
            }

            private static void ValidateStsfldInCctor(
                BundleAssembly asm,
                AssemblyAuditState state,
                int token,
                TypeDefinitionHandle declaringTypeHandle,
                string typeName,
                string methodName)
            {
                EntityHandle handle = MetadataTokens.EntityHandle(token);
                if (handle.Kind != HandleKind.FieldDefinition)
                {
                    throw new ValhallaAuditViolationException(
                        $"Static constructor '{typeName}.{methodName}' in '{asm.Name}' cannot stsfld non-local field kind {handle.Kind}.");
                }
                FieldDefinition fd = asm.MetadataReader.GetFieldDefinition((FieldDefinitionHandle)handle);
                if (fd.GetDeclaringType() != declaringTypeHandle)
                {
                    throw new ValhallaAuditViolationException(
                        $"Static constructor '{typeName}.{methodName}' in '{asm.Name}' cannot stsfld field '{asm.MetadataReader.GetString(fd.Name)}' declared on another type.");
                }
                if (!fd.Attributes.HasFlag(FieldAttributes.Static) || !fd.Attributes.HasFlag(FieldAttributes.InitOnly))
                {
                    throw new ValhallaAuditViolationException(
                        $"Static constructor '{typeName}.{methodName}' in '{asm.Name}' can only stsfld InitOnly static fields.");
                }
            }

            private void ValidateIlMethodToken(
                BundleAssembly asm,
                AssemblyAuditState state,
                int token,
                string typeName,
                string methodName,
                bool isCallVirt,
                TypeAuditResult? constrainedType,
                out bool usedConstrainedObjectGetHashCode)
            {
                usedConstrainedObjectGetHashCode = false;
                EntityHandle handle = MetadataTokens.EntityHandle(token);
                if (handle.Kind == HandleKind.MethodSpecification)
                {
                    MethodSpecification ms = asm.MetadataReader.GetMethodSpecification((MethodSpecificationHandle)handle);
                    handle = ms.Method;
                }

                if (handle.Kind == HandleKind.MethodDefinition)
                {
                    MethodDefinitionHandle mh = (MethodDefinitionHandle)handle;
                    if (state.ExemptedRoslynAttributeCtors.Contains(mh))
                    {
                        throw new ValhallaAuditViolationException(
                            $"Method '{typeName}.{methodName}' in '{asm.Name}' cannot invoke exempted Roslyn attribute constructor in IL.");
                    }
                    MethodDefinition targetMethod = asm.MetadataReader.GetMethodDefinition(mh);
                    if (string.Equals(asm.MetadataReader.GetString(targetMethod.Name), ".cctor", StringComparison.Ordinal))
                    {
                        throw new ValhallaAuditViolationException(
                            $"Method '{typeName}.{methodName}' in '{asm.Name}' cannot reference static constructor '.cctor' in IL.");
                    }
                    return;
                }

                if (handle.Kind == HandleKind.MemberReference)
                {
                    MemberReferenceHandle mrHandle = (MemberReferenceHandle)handle;
                    if (state.MetadataOnlyMemberRefs.Contains(mrHandle))
                    {
                        throw new ValhallaAuditViolationException(
                            $"Method '{typeName}.{methodName}' in '{asm.Name}' cannot invoke metadata-only MemberRef in IL.");
                    }
                    if (state.ObjectGetHashCodeMemberRefs.Contains(mrHandle))
                    {
                        if (!isCallVirt || constrainedType == null || !IsAllowedConstrainedObjectGetHashCodeType(constrainedType))
                        {
                            throw new ValhallaAuditViolationException(
                                $"Method '{typeName}.{methodName}' in '{asm.Name}' calls forbidden GetHashCode on '{constrainedType?.FullName ?? "System.Object"}'.");
                        }
                        usedConstrainedObjectGetHashCode = true;
                        return;
                    }
                    MemberReference targetMr = asm.MetadataReader.GetMemberReference(mrHandle);
                    if (string.Equals(asm.MetadataReader.GetString(targetMr.Name), ".cctor", StringComparison.Ordinal))
                    {
                        throw new ValhallaAuditViolationException(
                            $"Method '{typeName}.{methodName}' in '{asm.Name}' cannot reference static constructor '.cctor' in IL.");
                    }
                    return;
                }

                throw new ValhallaAuditViolationException(
                    $"Method '{typeName}.{methodName}' in '{asm.Name}' references invalid method token kind {handle.Kind}.");
            }

            private bool IsAllowedConstrainedObjectGetHashCodeType(TypeAuditResult constrainedType)
            {
                if (constrainedType.IsPointer ||
                    constrainedType.IsTypedReference ||
                    constrainedType.IsArray ||
                    constrainedType.IsGenericParameter ||
                    constrainedType.IsMetadataOnly ||
                    constrainedType.IsExemptedRoslynAttribute)
                {
                    return false;
                }

                if (constrainedType.OwningAssembly == null || constrainedType.LocalOrSiblingTypeDef.IsNil)
                {
                    return s_getHashCodeAllowedExternalTypes.Contains(constrainedType.FullName);
                }

                return IsUserValueType(constrainedType) && !IsTypeWithoutGetHashCodeOverride(constrainedType);
            }

            private bool IsImmutableStaticFieldType(
                TypeAuditResult type,
                ImmutableArray<TypeAuditResult> genericContextArgs,
                HashSet<(BundleAssembly, TypeDefinitionHandle)> visiting,
                HashSet<string> knownImmutable,
                int depth)
            {
                if (depth > MaxTypeSpecDepth)
                {
                    return false;
                }

                TypeAuditResult? resolved = SubstituteGenericArgs(type, genericContextArgs, depth: 0);
                if (resolved == null)
                {
                    return false;
                }

                if (resolved.IsGenericParameter ||
                    resolved.IsArray ||
                    resolved.IsPointer ||
                    resolved.IsTypedReference ||
                    resolved.IsMetadataOnly ||
                    resolved.IsExemptedRoslynAttribute)
                {
                    return false;
                }

                if (resolved.OwningAssembly != null && !resolved.LocalOrSiblingTypeDef.IsNil)
                {
                    string? memoKey = BuildStaticTypeMemoKey(resolved, depth: 0);
                    if (memoKey != null && knownImmutable.Contains(memoKey))
                    {
                        return true;
                    }

                    TypeDefinition td = resolved.OwningAssembly.MetadataReader.GetTypeDefinition(resolved.LocalOrSiblingTypeDef);
                    if (!td.Attributes.HasFlag(TypeAttributes.Sealed) || td.Attributes.HasFlag(TypeAttributes.Interface) || td.BaseType.IsNil)
                    {
                        return false;
                    }

                    TypeAuditResult baseRes = ResolveEntityType(resolved.OwningAssembly, td.BaseType, allowMetadataOnly: false);
                    if (string.Equals(baseRes.FullName, "System.Enum", StringComparison.Ordinal))
                    {
                        if (memoKey != null) knownImmutable.Add(memoKey);
                        return true;
                    }

                    if (!string.Equals(baseRes.FullName, "System.ValueType", StringComparison.Ordinal))
                    {
                        return false;
                    }

                    (BundleAssembly, TypeDefinitionHandle) visitKey = (resolved.OwningAssembly, resolved.LocalOrSiblingTypeDef);
                    if (!visiting.Add(visitKey))
                    {
                        return false;
                    }

                    try
                    {
                        MetadataReader md = resolved.OwningAssembly.MetadataReader;
                        var ctx = new EvalContext(resolved.OwningAssembly, 0, allowMetadataOnly: false);
                        foreach (FieldDefinitionHandle fh in td.GetFields())
                        {
                            FieldDefinition fd = md.GetFieldDefinition(fh);
                            if (fd.Attributes.HasFlag(FieldAttributes.Static))
                            {
                                continue;
                            }
                            TypeAuditResult instFieldType = fd.DecodeSignature(_typeProvider, ctx);
                            if (!IsImmutableStaticFieldType(instFieldType, resolved.TypeArguments, visiting, knownImmutable, depth + 1))
                            {
                                return false;
                            }
                        }

                        if (memoKey != null) knownImmutable.Add(memoKey);
                        return true;
                    }
                    finally
                    {
                        visiting.Remove(visitKey);
                    }
                }

                if (resolved.TypeArguments.IsEmpty)
                {
                    return s_immutableStaticExternalTypes.Contains(resolved.FullName);
                }

                if (string.Equals(resolved.FullName, "System.Collections.Immutable.ImmutableArray`1", StringComparison.Ordinal) ||
                    string.Equals(resolved.FullName, "System.Nullable`1", StringComparison.Ordinal))
                {
                    return resolved.TypeArguments.Length == 1 &&
                           IsImmutableStaticFieldType(resolved.TypeArguments[0], ImmutableArray<TypeAuditResult>.Empty, visiting, knownImmutable, depth + 1);
                }

                if (resolved.FullName.StartsWith("System.ValueTuple`", StringComparison.Ordinal))
                {
                    for (int i = 0; i < resolved.TypeArguments.Length; i++)
                    {
                        if (!IsImmutableStaticFieldType(resolved.TypeArguments[i], ImmutableArray<TypeAuditResult>.Empty, visiting, knownImmutable, depth + 1))
                        {
                            return false;
                        }
                    }
                    return resolved.TypeArguments.Length > 0;
                }

                return false;
            }

            private static TypeAuditResult? SubstituteGenericArgs(
                TypeAuditResult type,
                ImmutableArray<TypeAuditResult> genericContextArgs,
                int depth)
            {
                if (depth > MaxTypeSpecDepth)
                {
                    return null;
                }

                if (type.IsGenericParameter)
                {
                    if (type.FullName.StartsWith("!", StringComparison.Ordinal) &&
                        !type.FullName.StartsWith("!!", StringComparison.Ordinal) &&
                        int.TryParse(type.FullName.Substring(1), NumberStyles.None, CultureInfo.InvariantCulture, out int argIdx) &&
                        argIdx >= 0 &&
                        argIdx < genericContextArgs.Length)
                    {
                        return genericContextArgs[argIdx];
                    }
                    return type;
                }

                if (type.TypeArguments.IsEmpty || genericContextArgs.IsEmpty)
                {
                    return type;
                }

                var builder = ImmutableArray.CreateBuilder<TypeAuditResult>(type.TypeArguments.Length);
                bool changed = false;
                for (int i = 0; i < type.TypeArguments.Length; i++)
                {
                    TypeAuditResult orig = type.TypeArguments[i];
                    TypeAuditResult? sub = SubstituteGenericArgs(orig, genericContextArgs, depth + 1);
                    if (sub == null)
                    {
                        return null;
                    }
                    if (!ReferenceEquals(sub, orig))
                    {
                        changed = true;
                    }
                    builder.Add(sub);
                }

                return changed ? type.WithTypeArguments(builder.MoveToImmutable()) : type;
            }

            private static string? BuildStaticTypeMemoKey(TypeAuditResult type, int depth)
            {
                if (depth > MaxTypeSpecDepth)
                {
                    return null;
                }

                string head = (type.OwningAssembly != null && !type.LocalOrSiblingTypeDef.IsNil)
                    ? $"{type.OwningAssembly.Name}:0x{MetadataTokens.GetToken(type.LocalOrSiblingTypeDef):X8}"
                    : type.FullName;

                if (type.TypeArguments.IsEmpty)
                {
                    return head;
                }

                var sb = new StringBuilder(head);
                sb.Append('<');
                for (int i = 0; i < type.TypeArguments.Length; i++)
                {
                    if (i > 0) sb.Append(',');
                    string? argKey = BuildStaticTypeMemoKey(type.TypeArguments[i], depth + 1);
                    if (argKey == null)
                    {
                        return null;
                    }
                    sb.Append(argKey);
                }
                sb.Append('>');
                return sb.ToString();
            }

            private static bool IsExactInstanceInt32ParameterlessSignature(MetadataReader md, BlobHandle signature)
            {
                byte[] bytes = md.GetBlobBytes(signature);
                return bytes.Length == 3 && bytes[0] == 0x20 && bytes[1] == 0x00 && bytes[2] == 0x08;
            }

            private bool IsUserValueType(TypeAuditResult typeResult)
            {
                if (typeResult.OwningAssembly == null || typeResult.LocalOrSiblingTypeDef.IsNil)
                {
                    return false;
                }
                TypeDefinition td = typeResult.OwningAssembly.MetadataReader.GetTypeDefinition(typeResult.LocalOrSiblingTypeDef);
                if (!td.Attributes.HasFlag(TypeAttributes.Sealed) || td.BaseType.IsNil)
                {
                    return false;
                }
                TypeAuditResult baseRes = ResolveEntityType(typeResult.OwningAssembly, td.BaseType, allowMetadataOnly: false);
                return string.Equals(baseRes.FullName, "System.ValueType", StringComparison.Ordinal);
            }

            private TypeAuditResult ValidateIlTypeToken(BundleAssembly asm, AssemblyAuditState state, int token, string typeName, string methodName)
            {
                EntityHandle handle = MetadataTokens.EntityHandle(token);
                TypeAuditResult res = ResolveEntityType(asm, handle, allowMetadataOnly: false);
                EnsureNoDisallowedTypeShape(res, asm.Name, $"IL({typeName}.{methodName})", allowMetadataOnly: false);
                return res;
            }

            private static void EnsureNotMetadataOnlyMethodEntity(AssemblyAuditState state, EntityHandle handle, string asmName, string contextLabel)
            {
                if (handle.Kind == HandleKind.MethodDefinition)
                {
                    if (state.ExemptedRoslynAttributeCtors.Contains((MethodDefinitionHandle)handle))
                    {
                        throw new ValhallaAuditViolationException(
                            $"Assembly '{asmName}' cannot reference exempted Roslyn attribute constructor in {contextLabel}.");
                    }
                }
                else if (handle.Kind == HandleKind.MemberReference)
                {
                    MemberReferenceHandle mrHandle = (MemberReferenceHandle)handle;
                    if (state.MetadataOnlyMemberRefs.Contains(mrHandle))
                    {
                        throw new ValhallaAuditViolationException(
                            $"Assembly '{asmName}' cannot reference metadata-only attribute constructor in {contextLabel}.");
                    }
                    if (state.ObjectGetHashCodeMemberRefs.Contains(mrHandle))
                    {
                        throw new ValhallaAuditViolationException(
                            $"Assembly '{asmName}' cannot reference System.Object.GetHashCode in {contextLabel}.");
                    }
                }
            }

            private static string GetMethodEntityName(MetadataReader md, EntityHandle handle)
            {
                if (handle.Kind == HandleKind.MethodDefinition)
                {
                    return md.GetString(md.GetMethodDefinition((MethodDefinitionHandle)handle).Name);
                }
                if (handle.Kind == HandleKind.MemberReference)
                {
                    return md.GetString(md.GetMemberReference((MemberReferenceHandle)handle).Name);
                }
                return string.Empty;
            }

            private void EnsureMethodSignatureSafe(
                MethodSignature<TypeAuditResult> sig,
                string asmName,
                string label,
                bool allowMetadataOnly = false)
            {
                EnsureNoDisallowedTypeShape(sig.ReturnType, asmName, $"{label}.ReturnType", allowMetadataOnly);
                for (int i = 0; i < sig.ParameterTypes.Length; i++)
                {
                    EnsureNoDisallowedTypeShape(sig.ParameterTypes[i], asmName, $"{label}.Param[{i}]", allowMetadataOnly);
                }
            }

            private static void EnsureNoDisallowedTypeShape(TypeAuditResult res, string asmName, string label, bool allowMetadataOnly)
            {
                if (res.IsPointer)
                {
                    throw new ValhallaAuditViolationException(
                        $"Assembly '{asmName}' contains forbidden unmanaged/function pointer type in {label}.");
                }
                if (res.IsTypedReference)
                {
                    throw new ValhallaAuditViolationException(
                        $"Assembly '{asmName}' contains forbidden TypedReference type in {label}.");
                }
                if (res.IsExemptedRoslynAttribute && !allowMetadataOnly)
                {
                    throw new ValhallaAuditViolationException(
                        $"Assembly '{asmName}' references exempted Roslyn attribute '{res.FullName}' outside CustomAttribute context in {label}.");
                }
                if (res.IsMetadataOnly && !allowMetadataOnly)
                {
                    throw new ValhallaAuditViolationException(
                        $"Assembly '{asmName}' uses metadata-only type '{res.FullName}' outside CustomAttribute/modifier context in {label}.");
                }
            }

            private TypeAuditResult ResolveEntityType(BundleAssembly asm, EntityHandle handle, bool allowMetadataOnly)
            {
                if (handle.IsNil)
                {
                    throw new ValhallaAuditViolationException($"Assembly '{asm.Name}' contains a nil type handle.");
                }

                switch (handle.Kind)
                {
                    case HandleKind.TypeReference:
                        TypeAuditResult tr = VisitTypeRef(asm, (TypeReferenceHandle)handle, 0);
                        if ((tr.IsMetadataOnly || tr.IsExemptedRoslynAttribute) && !allowMetadataOnly)
                        {
                            throw new ValhallaAuditViolationException(
                                $"Assembly '{asm.Name}' uses metadata-only TypeRef '{tr.FullName}' in non-metadata context.");
                        }
                        return tr;

                    case HandleKind.TypeDefinition:
                        return ResolveLocalTypeDef(asm, (TypeDefinitionHandle)handle);

                    case HandleKind.TypeSpecification:
                        TypeAuditResult ts = VisitTypeSpec(asm, (TypeSpecificationHandle)handle, 0);
                        if ((ts.IsMetadataOnly || ts.IsExemptedRoslynAttribute) && !allowMetadataOnly)
                        {
                            throw new ValhallaAuditViolationException(
                                $"Assembly '{asm.Name}' uses metadata-only TypeSpec '{ts.FullName}' in non-metadata context.");
                        }
                        return ts;

                    default:
                        throw new ValhallaAuditViolationException(
                            $"Assembly '{asm.Name}' contains unsupported type handle kind {handle.Kind}.");
                }
            }

            private TypeAuditResult ResolveLocalTypeDef(BundleAssembly asm, TypeDefinitionHandle tdHandle)
            {
                AssemblyAuditState state = GetState(asm);
                if (!state.TypeDefFullNames.TryGetValue(tdHandle, out string? fullName))
                {
                    fullName = BuildTypeDefFullName(asm.MetadataReader, tdHandle, out string? outerNs);
                    state.TypeDefFullNames[tdHandle] = fullName;
                    state.TypeDefOuterNamespaces[tdHandle] = outerNs;
                }
                string? ns = state.TypeDefOuterNamespaces[tdHandle];
                bool isExempted = state.ExemptedRoslynAttributeTypes.Contains(tdHandle);
                return new TypeAuditResult(
                    fullName,
                    ns,
                    owningAssembly: asm,
                    localOrSiblingTypeDef: tdHandle,
                    isExemptedRoslynAttribute: isExempted);
            }

            public TypeAuditResult VisitTypeRef(BundleAssembly asm, TypeReferenceHandle handle, int depth)
            {
                if (depth > MaxTypeRefDepth)
                {
                    throw new ValhallaAuditViolationException(
                        $"Assembly '{asm.Name}' exceeds maximum TypeRef depth ({MaxTypeRefDepth}).");
                }

                AssemblyAuditState state = GetState(asm);
                if (state.TypeRefColors.TryGetValue(handle, out VisitColor color))
                {
                    if (color == VisitColor.Visiting)
                    {
                        throw new ValhallaAuditViolationException($"Assembly '{asm.Name}' contains a cyclic TypeRef chain.");
                    }
                    return state.TypeRefMemo[handle];
                }

                state.TypeRefColors[handle] = VisitColor.Visiting;
                TypeAuditResult result;

                MetadataReader md = asm.MetadataReader;
                TypeReference tr = md.GetTypeReference(handle);
                string name = md.GetString(tr.Name);
                string ns = md.GetString(tr.Namespace);

                if (tr.ResolutionScope.IsNil)
                {
                    throw new ValhallaAuditViolationException(
                        $"Assembly '{asm.Name}' contains TypeRef '{name}' with nil ResolutionScope.");
                }

                if (tr.ResolutionScope.Kind == HandleKind.TypeReference)
                {
                    TypeAuditResult outer = VisitTypeRef(asm, (TypeReferenceHandle)tr.ResolutionScope, depth + 1);
                    if (!string.IsNullOrEmpty(ns))
                    {
                        throw new ValhallaAuditViolationException(
                            $"Nested TypeRef '{ns}.{name}' in '{asm.Name}' cannot have a non-empty namespace.");
                    }
                    string fullName = $"{outer.FullName}+{name}";
                    if (outer.OwningAssembly != null)
                    {
                        TypeDefinitionHandle nestedTd = FindNestedTypeDef(outer.OwningAssembly.MetadataReader, outer.LocalOrSiblingTypeDef, name);
                        if (nestedTd.IsNil)
                        {
                            throw new ValhallaAuditViolationException(
                                $"Sibling TypeRef '{fullName}' in '{asm.Name}' does not resolve to a concrete TypeDef in '{outer.OwningAssembly.Name}'.");
                        }
                        bool isExemptedNested = GetState(outer.OwningAssembly).ExemptedRoslynAttributeTypes.Contains(nestedTd);
                        result = new TypeAuditResult(
                            fullName,
                            outer.OuterNamespace,
                            owningAssembly: outer.OwningAssembly,
                            localOrSiblingTypeDef: nestedTd,
                            isExemptedRoslynAttribute: isExemptedNested);
                    }
                    else
                    {
                        if (!_policy.IsTypeAllowed(fullName, outer.OuterNamespace, allowMetadataOnly: true, out bool isMetadataOnly))
                        {
                            throw new ValhallaAuditViolationException(
                                $"Assembly '{asm.Name}' references disallowed nested type '{fullName}'.");
                        }
                        result = new TypeAuditResult(fullName, outer.OuterNamespace, isMetadataOnly: isMetadataOnly);
                    }
                }
                else if (tr.ResolutionScope.Kind == HandleKind.AssemblyReference)
                {
                    AssemblyReference asmRef = md.GetAssemblyReference((AssemblyReferenceHandle)tr.ResolutionScope);
                    string targetAsmName = md.GetString(asmRef.Name);
                    string fullName = string.IsNullOrEmpty(ns) ? name : $"{ns}.{name}";

                    if (_bundleAssemblies.TryGetValue(targetAsmName, out BundleAssembly? siblingAsm))
                    {
                        TypeDefinitionHandle targetTd = FindTopLevelTypeDef(siblingAsm.MetadataReader, ns, name);
                        if (targetTd.IsNil)
                        {
                            throw new ValhallaAuditViolationException(
                                $"Sibling TypeRef '{fullName}' in '{asm.Name}' does not resolve to a concrete TypeDef in '{targetAsmName}'.");
                        }
                        if (_policy.IsTypeForbidden(fullName))
                        {
                            throw new ValhallaAuditViolationException($"Forbidden sibling TypeRef '{fullName}'.");
                        }
                        bool isExemptedSibling = GetState(siblingAsm).ExemptedRoslynAttributeTypes.Contains(targetTd);
                        result = new TypeAuditResult(
                            fullName,
                            ns,
                            owningAssembly: siblingAsm,
                            localOrSiblingTypeDef: targetTd,
                            isExemptedRoslynAttribute: isExemptedSibling);
                    }
                    else
                    {
                        if (!_policy.AllowedAssemblyReferences.Contains(targetAsmName) &&
                            !_policy.HostAssemblyBindings.ContainsKey(targetAsmName))
                        {
                            throw new ValhallaAuditViolationException(
                                $"Assembly '{asm.Name}' references type '{fullName}' in disallowed assembly '{targetAsmName}'.");
                        }
                        if (!_policy.IsTypeAllowed(fullName, ns, allowMetadataOnly: true, out bool isMetadataOnly))
                        {
                            throw new ValhallaAuditViolationException(
                                $"Assembly '{asm.Name}' references disallowed type '{fullName}' from '{targetAsmName}'.");
                        }
                        result = new TypeAuditResult(fullName, ns, isMetadataOnly: isMetadataOnly);
                    }
                }
                else if (tr.ResolutionScope.Kind == HandleKind.ModuleDefinition)
                {
                    TypeDefinitionHandle localTd = FindTopLevelTypeDef(md, ns, name);
                    if (localTd.IsNil)
                    {
                        throw new ValhallaAuditViolationException(
                            $"Module TypeRef '{ns}.{name}' in '{asm.Name}' does not resolve to a local TypeDef.");
                    }
                    string fullName = string.IsNullOrEmpty(ns) ? name : $"{ns}.{name}";
                    bool isExemptedLocal = state.ExemptedRoslynAttributeTypes.Contains(localTd);
                    result = new TypeAuditResult(
                        fullName,
                        ns,
                        owningAssembly: asm,
                        localOrSiblingTypeDef: localTd,
                        isExemptedRoslynAttribute: isExemptedLocal);
                }
                else
                {
                    throw new ValhallaAuditViolationException(
                        $"Assembly '{asm.Name}' has TypeRef '{name}' with disallowed ResolutionScope kind {tr.ResolutionScope.Kind}.");
                }

                state.TypeRefColors[handle] = VisitColor.Visited;
                state.TypeRefMemo[handle] = result;
                return result;
            }

            public TypeAuditResult VisitTypeSpec(BundleAssembly asm, TypeSpecificationHandle handle, int depth)
            {
                if (depth > MaxTypeSpecDepth)
                {
                    throw new ValhallaAuditViolationException(
                        $"Assembly '{asm.Name}' exceeds maximum TypeSpec depth ({MaxTypeSpecDepth}).");
                }

                AssemblyAuditState state = GetState(asm);
                if (state.TypeSpecColors.TryGetValue(handle, out VisitColor color))
                {
                    if (color == VisitColor.Visiting)
                    {
                        throw new ValhallaAuditViolationException($"Assembly '{asm.Name}' contains a cyclic TypeSpec chain.");
                    }
                    return state.TypeSpecMemo[handle];
                }

                state.TypeSpecColors[handle] = VisitColor.Visiting;
                TypeSpecification ts = asm.MetadataReader.GetTypeSpecification(handle);
                TypeAuditResult result = ts.DecodeSignature(_typeProvider, new EvalContext(asm, depth + 1, allowMetadataOnly: true));
                state.TypeSpecColors[handle] = VisitColor.Visited;
                state.TypeSpecMemo[handle] = result;
                return result;
            }

            private static TypeDefinitionHandle FindTopLevelTypeDef(MetadataReader md, string ns, string name)
            {
                foreach (TypeDefinitionHandle tdHandle in md.TypeDefinitions)
                {
                    TypeDefinition td = md.GetTypeDefinition(tdHandle);
                    if (!td.IsNested &&
                        string.Equals(md.GetString(td.Namespace), ns, StringComparison.Ordinal) &&
                        string.Equals(md.GetString(td.Name), name, StringComparison.Ordinal))
                    {
                        return tdHandle;
                    }
                }
                return default;
            }

            private static TypeDefinitionHandle FindNestedTypeDef(MetadataReader md, TypeDefinitionHandle parentHandle, string name)
            {
                TypeDefinition parent = md.GetTypeDefinition(parentHandle);
                foreach (TypeDefinitionHandle nestedHandle in parent.GetNestedTypes())
                {
                    TypeDefinition nested = md.GetTypeDefinition(nestedHandle);
                    if (string.Equals(md.GetString(nested.Name), name, StringComparison.Ordinal))
                    {
                        return nestedHandle;
                    }
                }
                return default;
            }

            private static string BuildTypeDefFullName(MetadataReader md, TypeDefinitionHandle tdHandle, out string? outerNs)
            {
                var parts = new Stack<string>();
                var visited = new HashSet<TypeDefinitionHandle>();
                TypeDefinitionHandle cur = tdHandle;
                outerNs = null;
                int depth = 0;
                while (!cur.IsNil)
                {
                    if (!visited.Add(cur))
                    {
                        throw new ValhallaAuditViolationException("Assembly contains a cyclic NestedClass TypeDefinition chain.");
                    }
                    if (++depth > MaxTypeRefDepth)
                    {
                        throw new ValhallaAuditViolationException(
                            $"Assembly exceeds maximum nested TypeDefinition depth ({MaxTypeRefDepth}).");
                    }

                    TypeDefinition td = md.GetTypeDefinition(cur);
                    string name = md.GetString(td.Name);
                    parts.Push(name);
                    if (!td.IsNested)
                    {
                        outerNs = md.GetString(td.Namespace);
                        break;
                    }
                    cur = td.GetDeclaringType();
                }

                string joined = string.Join("+", parts);
                return string.IsNullOrEmpty(outerNs) ? joined : $"{outerNs}.{joined}";
            }

            private static void RejectNonEmptyTable(MetadataReader md, TableIndex table, string asmName, string tableName)
            {
                if (md.GetTableRowCount(table) != 0)
                {
                    throw new ValhallaAuditViolationException(
                        $"Assembly '{asmName}' contains forbidden non-empty metadata table {tableName}.");
                }
            }

            private sealed class PointerDetectingTypeProvider : ISignatureTypeProvider<TypeAuditResult, EvalContext>
            {
                private readonly BundleInspector _inspector;

                public PointerDetectingTypeProvider(BundleInspector inspector)
                {
                    _inspector = inspector;
                }

                public TypeAuditResult GetArrayType(TypeAuditResult elementType, ArrayShape shape)
                {
                    CheckElementType(elementType, "ArrayType");
                    return new TypeAuditResult($"{elementType.FullName}[]", elementType.OuterNamespace, isArray: true);
                }

                public TypeAuditResult GetByReferenceType(TypeAuditResult elementType)
                {
                    CheckElementType(elementType, "ByRef");
                    return new TypeAuditResult($"{elementType.FullName}&", elementType.OuterNamespace);
                }

                public TypeAuditResult GetFunctionPointerType(MethodSignature<TypeAuditResult> signature)
                {
                    return new TypeAuditResult("fnptr*", null, isPointer: true);
                }

                public TypeAuditResult GetGenericInstantiation(TypeAuditResult genericType, ImmutableArray<TypeAuditResult> typeArguments)
                {
                    CheckElementType(genericType, "GenericDefinition", allowMetadataOnly: genericType.IsMetadataOnly);
                    for (int i = 0; i < typeArguments.Length; i++)
                    {
                        CheckElementType(typeArguments[i], "GenericTypeArgument");
                    }
                    return new TypeAuditResult(
                        genericType.FullName,
                        genericType.OuterNamespace,
                        isMetadataOnly: genericType.IsMetadataOnly,
                        owningAssembly: genericType.OwningAssembly,
                        localOrSiblingTypeDef: genericType.LocalOrSiblingTypeDef,
                        typeArguments: typeArguments);
                }

                public TypeAuditResult GetGenericMethodParameter(EvalContext genericContext, int index)
                {
                    return new TypeAuditResult($"!!{index}", null, isGenericParameter: true);
                }

                public TypeAuditResult GetGenericTypeParameter(EvalContext genericContext, int index)
                {
                    return new TypeAuditResult($"!{index}", null, isGenericParameter: true);
                }

                public TypeAuditResult GetModifiedType(TypeAuditResult modifier, TypeAuditResult unmodifiedType, bool isRequired)
                {
                    if (modifier.IsPointer || modifier.IsTypedReference || unmodifiedType.IsPointer || unmodifiedType.IsTypedReference)
                    {
                        return new TypeAuditResult(
                            unmodifiedType.FullName,
                            unmodifiedType.OuterNamespace,
                            isPointer: modifier.IsPointer || unmodifiedType.IsPointer,
                            isTypedReference: modifier.IsTypedReference || unmodifiedType.IsTypedReference);
                    }

                    // Modifier is valid if it passed TypeRef/TypeDef as AllowedExactTypes OR AllowedExactMetadataTypes (e.g. InAttribute).
                    // Reject if modifier was an exempted Roslyn internal attribute type.
                    if (modifier.IsExemptedRoslynAttribute)
                    {
                        throw new ValhallaAuditViolationException(
                            $"Custom modifier cannot reference Roslyn internal attribute '{modifier.FullName}'.");
                    }

                    return unmodifiedType;
                }

                public TypeAuditResult GetPinnedType(TypeAuditResult elementType)
                {
                    CheckElementType(elementType, "PinnedType");
                    return elementType;
                }

                public TypeAuditResult GetPointerType(TypeAuditResult elementType)
                {
                    return new TypeAuditResult($"{elementType.FullName}*", elementType.OuterNamespace, isPointer: true);
                }

                public TypeAuditResult GetPrimitiveType(PrimitiveTypeCode typeCode)
                {
                    if (typeCode == PrimitiveTypeCode.TypedReference)
                    {
                        return new TypeAuditResult("System.TypedReference", "System", isTypedReference: true);
                    }

                    string fullName = typeCode switch
                    {
                        PrimitiveTypeCode.Void => "System.Void",
                        PrimitiveTypeCode.Boolean => "System.Boolean",
                        PrimitiveTypeCode.Char => "System.Char",
                        PrimitiveTypeCode.SByte => "System.SByte",
                        PrimitiveTypeCode.Byte => "System.Byte",
                        PrimitiveTypeCode.Int16 => "System.Int16",
                        PrimitiveTypeCode.UInt16 => "System.UInt16",
                        PrimitiveTypeCode.Int32 => "System.Int32",
                        PrimitiveTypeCode.UInt32 => "System.UInt32",
                        PrimitiveTypeCode.Int64 => "System.Int64",
                        PrimitiveTypeCode.UInt64 => "System.UInt64",
                        PrimitiveTypeCode.Single => "System.Single",
                        PrimitiveTypeCode.Double => "System.Double",
                        PrimitiveTypeCode.String => "System.String",
                        PrimitiveTypeCode.IntPtr => "System.IntPtr",
                        PrimitiveTypeCode.UIntPtr => "System.UIntPtr",
                        PrimitiveTypeCode.Object => "System.Object",
                        _ => throw new ValhallaAuditViolationException($"Unsupported primitive type code '{typeCode}'.")
                    };

                    return new TypeAuditResult(fullName, "System");
                }

                public TypeAuditResult GetSZArrayType(TypeAuditResult elementType)
                {
                    CheckElementType(elementType, "SZArrayType");
                    return new TypeAuditResult($"{elementType.FullName}[]", elementType.OuterNamespace, isArray: true);
                }

                public TypeAuditResult GetTypeFromDefinition(MetadataReader reader, TypeDefinitionHandle handle, byte rawTypeKind)
                {
                    return _inspector.ResolveLocalTypeDef(FindOwningAssembly(reader), handle);
                }

                public TypeAuditResult GetTypeFromReference(MetadataReader reader, TypeReferenceHandle handle, byte rawTypeKind)
                {
                    return _inspector.VisitTypeRef(FindOwningAssembly(reader), handle, 0);
                }

                public TypeAuditResult GetTypeFromSpecification(MetadataReader reader, EvalContext genericContext, TypeSpecificationHandle handle, byte rawTypeKind)
                {
                    return _inspector.VisitTypeSpec(FindOwningAssembly(reader), handle, genericContext.Depth);
                }

                private BundleAssembly FindOwningAssembly(MetadataReader reader)
                {
                    foreach (BundleAssembly asm in _inspector._bundleAssemblies.Values)
                    {
                        if (ReferenceEquals(asm.MetadataReader, reader))
                        {
                            return asm;
                        }
                    }
                    throw new ValhallaAuditViolationException("Internal error: unknown MetadataReader instance.");
                }

                private static void CheckElementType(TypeAuditResult res, string contextLabel, bool allowMetadataOnly = false)
                {
                    if (res.IsPointer)
                    {
                        throw new ValhallaAuditViolationException($"Forbidden pointer type in {contextLabel}.");
                    }
                    if (res.IsTypedReference)
                    {
                        throw new ValhallaAuditViolationException($"Forbidden TypedReference type in {contextLabel}.");
                    }
                    if (res.IsMetadataOnly && !allowMetadataOnly)
                    {
                        throw new ValhallaAuditViolationException($"Metadata-only type '{res.FullName}' is forbidden in {contextLabel}.");
                    }
                    if (res.IsExemptedRoslynAttribute)
                    {
                        throw new ValhallaAuditViolationException($"Exempted Roslyn attribute '{res.FullName}' is forbidden in {contextLabel}.");
                    }
                }
            }
        }
    }
}
