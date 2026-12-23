using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Collections.ObjectModel;
using System.Reflection;

namespace GameCult.Valhalla.Host
{
    /// <summary>
    /// Immutable security and determinism audit policy governing compiled assembly submissions
    /// and isolated assembly loading in <see cref="ValhallaSubmissionAuditor"/> and <see cref="IsolatedBotLoadContext"/>.
    /// </summary>
    public sealed class ValhallaAuditPolicy
    {
        private static readonly ImmutableHashSet<string> DefaultAllowedAssemblies = ImmutableHashSet.Create(
            StringComparer.OrdinalIgnoreCase,
            "System.Runtime",
            "System.Private.CoreLib",
            "netstandard",
            "System.Collections",
            "System.Collections.Concurrent",
            "System.Collections.Immutable",
            "System.Linq",
            "System.Memory",
            "System.Numerics",
            "System.Numerics.Vectors",
            "System.Text.Json",
            "System.Text.RegularExpressions");

        private static readonly ImmutableHashSet<string> DefaultAllowedTypeNamespaces = ImmutableHashSet.Create(
            StringComparer.Ordinal,
            "System",
            "System.Buffers",
            "System.Collections",
            "System.Collections.Generic",
            "System.Collections.Concurrent",
            "System.Collections.Immutable",
            "System.Diagnostics.CodeAnalysis",
            "System.Globalization",
            "System.Linq",
            "System.Numerics",
            "System.Runtime.CompilerServices",
            "System.Runtime.Versioning",
            "System.Text",
            "System.Text.Json",
            "System.Text.Json.Serialization",
            "System.Text.RegularExpressions");

        private static readonly ImmutableHashSet<string> DefaultAllowedExactMetadataTypes = ImmutableHashSet.Create(
            StringComparer.Ordinal,
            "System.Reflection.AssemblyCompanyAttribute",
            "System.Reflection.AssemblyConfigurationAttribute",
            "System.Reflection.AssemblyCopyrightAttribute",
            "System.Reflection.AssemblyDescriptionAttribute",
            "System.Reflection.AssemblyFileVersionAttribute",
            "System.Reflection.AssemblyInformationalVersionAttribute",
            "System.Reflection.AssemblyMetadataAttribute",
            "System.Reflection.AssemblyProductAttribute",
            "System.Reflection.AssemblyTitleAttribute",
            "System.Reflection.AssemblyTrademarkAttribute",
            "System.Reflection.AssemblyVersionAttribute",
            "System.Runtime.InteropServices.InAttribute",
            "System.Runtime.InteropServices.OutAttribute",
            "System.Runtime.InteropServices.OptionalAttribute",
            "System.Diagnostics.DebuggableAttribute",
            "System.Diagnostics.DebuggableAttribute+DebuggingModes",
            "System.Diagnostics.DebuggerHiddenAttribute",
            "System.Diagnostics.DebuggerBrowsableAttribute",
            "System.Diagnostics.DebuggerBrowsableState",
            "System.Diagnostics.DebuggerDisplayAttribute",
            "System.Diagnostics.DebuggerStepThroughAttribute",
            "System.Diagnostics.DebuggerNonUserCodeAttribute",
            "System.Diagnostics.ConditionalAttribute");

        private static readonly ImmutableHashSet<string> DefaultForbiddenTypesInAllowedNamespaces = ImmutableHashSet.Create(
            StringComparer.Ordinal,
            "System.Activator",
            "System.TypedReference",
            "System.ArgIterator",
            "System.RuntimeArgumentHandle",
            "System.Environment",
            "System.AppDomain",
            "System.GC",
            "System.OperatingSystem",
            "System.ModuleHandle",
            "System.Runtime.CompilerServices.Unsafe",
            "System.Runtime.CompilerServices.DynamicAttribute",
            "System.Runtime.CompilerServices.CallSite",
            "System.Runtime.CompilerServices.CallSite`1",
            "System.Runtime.CompilerServices.CallSiteBinder");

        private static readonly ImmutableHashSet<string> DefaultForbiddenTypePrefixes = ImmutableHashSet.Create(
            StringComparer.Ordinal,
            "System.Runtime.CompilerServices.CallSite",
            "System.Runtime.CompilerServices.Unsafe");

        private static readonly ImmutableHashSet<string> DefaultAllowedRuntimeHelpersMembers = ImmutableHashSet.Create(
            StringComparer.Ordinal,
            "InitializeArray",
            "CreateSpan",
            "GetSubArray",
            "IsReferenceOrContainsReferences",
            "EnsureSufficientExecutionStack",
            "TryEnsureSufficientExecutionStack",
            "Equals",
            "GetHashCode");

        private static readonly ImmutableHashSet<string> DefaultAllowedSystemTypeMembers = ImmutableHashSet.Create(
            StringComparer.Ordinal,
            "GetTypeFromHandle",
            "op_Equality",
            "op_Inequality",
            "Equals",
            "get_Name",
            "get_FullName");

        private static readonly ImmutableHashSet<string> DefaultForbiddenDelegateMembers = ImmutableHashSet.Create(
            StringComparer.Ordinal,
            "CreateDelegate",
            "DynamicInvoke",
            "get_Method");

        private static readonly ImmutableHashSet<string> DefaultForbiddenCustomAttributes = ImmutableHashSet.Create(
            StringComparer.Ordinal,
            "System.Security.UnverifiableCodeAttribute",
            "System.Runtime.InteropServices.DllImportAttribute",
            "System.Runtime.InteropServices.LibraryImportAttribute",
            "System.Runtime.InteropServices.UnmanagedCallersOnlyAttribute",
            "System.Runtime.CompilerServices.DynamicAttribute");

        private static readonly IReadOnlyDictionary<string, Assembly> EmptyHostBindings =
            new ReadOnlyDictionary<string, Assembly>(new Dictionary<string, Assembly>(0, StringComparer.OrdinalIgnoreCase));

        /// <summary>Default strict BCL-only audit policy.</summary>
        public static ValhallaAuditPolicy Default { get; } = new ValhallaAuditPolicy();

        /// <summary>Allowlisted assembly reference simple names (case-insensitive).</summary>
        public ImmutableHashSet<string> AllowedAssemblyReferences { get; }

        /// <summary>Allowlisted root/type namespaces for metadata TypeReferences.</summary>
        public ImmutableHashSet<string> AllowedTypeNamespaces { get; }

        /// <summary>Exact benign compiler/SDK metadata attribute types allowed outside <see cref="AllowedTypeNamespaces"/>.</summary>
        public ImmutableHashSet<string> AllowedExactMetadataTypes { get; }

        /// <summary>Exact forbidden type names inside otherwise-allowed namespaces.</summary>
        public ImmutableHashSet<string> ForbiddenTypesInAllowedNamespaces { get; }

        /// <summary>Forbidden type-name prefixes.</summary>
        public ImmutableHashSet<string> ForbiddenTypePrefixes { get; }

        /// <summary>Safe compiler-emitted members permitted on <c>System.Runtime.CompilerServices.RuntimeHelpers</c>.</summary>
        public ImmutableHashSet<string> AllowedRuntimeHelpersMembers { get; }

        /// <summary>Safe members permitted on <c>System.Type</c>.</summary>
        public ImmutableHashSet<string> AllowedSystemTypeMembers { get; }

        /// <summary>Blocked dynamic-invocation members on <c>System.Delegate</c> and <c>System.MulticastDelegate</c>.</summary>
        public ImmutableHashSet<string> ForbiddenDelegateMembers { get; }

        /// <summary>Blocked custom attribute full type names.</summary>
        public ImmutableHashSet<string> ForbiddenCustomAttributes { get; }

        /// <summary>Explicit host-provided assembly bindings resolved first by <see cref="IsolatedBotLoadContext"/>.</summary>
        public IReadOnlyDictionary<string, Assembly> HostAssemblyBindings { get; }

        /// <summary>
        /// Initializes an immutable <see cref="ValhallaAuditPolicy"/> extending the strict BCL safe defaults
        /// with optional caller-supplied host allowances and restrictions.
        /// </summary>
        public ValhallaAuditPolicy(
            IEnumerable<string>? extraAllowedAssemblies = null,
            IEnumerable<string>? extraAllowedNamespaces = null,
            IEnumerable<string>? extraForbiddenTypes = null,
            IEnumerable<string>? extraForbiddenTypePrefixes = null,
            IReadOnlyDictionary<string, Assembly>? hostAssemblyBindings = null)
        {
            AllowedAssemblyReferences = Merge(DefaultAllowedAssemblies, extraAllowedAssemblies);
            AllowedTypeNamespaces = Merge(DefaultAllowedTypeNamespaces, extraAllowedNamespaces);
            AllowedExactMetadataTypes = DefaultAllowedExactMetadataTypes;
            ForbiddenTypesInAllowedNamespaces = Merge(DefaultForbiddenTypesInAllowedNamespaces, extraForbiddenTypes);
            ForbiddenTypePrefixes = Merge(DefaultForbiddenTypePrefixes, extraForbiddenTypePrefixes);
            AllowedRuntimeHelpersMembers = DefaultAllowedRuntimeHelpersMembers;
            AllowedSystemTypeMembers = DefaultAllowedSystemTypeMembers;
            ForbiddenDelegateMembers = DefaultForbiddenDelegateMembers;
            ForbiddenCustomAttributes = DefaultForbiddenCustomAttributes;

            if (hostAssemblyBindings == null || hostAssemblyBindings.Count == 0)
            {
                HostAssemblyBindings = EmptyHostBindings;
            }
            else
            {
                var copy = new Dictionary<string, Assembly>(hostAssemblyBindings.Count, StringComparer.OrdinalIgnoreCase);
                foreach (KeyValuePair<string, Assembly> pair in hostAssemblyBindings)
                {
                    if (string.IsNullOrWhiteSpace(pair.Key) || pair.Value == null)
                    {
                        throw new ArgumentException("HostAssemblyBindings cannot contain empty names or null assemblies.", nameof(hostAssemblyBindings));
                    }
                    copy[pair.Key] = pair.Value;
                }
                HostAssemblyBindings = new ReadOnlyDictionary<string, Assembly>(copy);
            }
        }

        internal bool IsUnderForbiddenPrefix(string fullName)
        {
            foreach (string prefix in ForbiddenTypePrefixes)
            {
                if (fullName.StartsWith(prefix, StringComparison.Ordinal))
                {
                    return true;
                }
            }
            return false;
        }

        private static ImmutableHashSet<string> Merge(ImmutableHashSet<string> baseSet, IEnumerable<string>? extras)
        {
            if (extras == null)
            {
                return baseSet;
            }

            ImmutableHashSet<string>.Builder builder = baseSet.ToBuilder();
            foreach (string item in extras)
            {
                if (!string.IsNullOrWhiteSpace(item))
                {
                    builder.Add(item);
                }
            }
            return builder.ToImmutable();
        }
    }
}
