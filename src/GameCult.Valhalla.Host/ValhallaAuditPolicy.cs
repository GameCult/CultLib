using System;
using System.Collections.Generic;
using System.Reflection;

namespace GameCult.Valhalla.Host
{
    /// <summary>
    /// Closed-world metadata, namespace, member, overload, and bundle-size policy
    /// enforced by <see cref="ValhallaSubmissionAuditor"/> and <see cref="IsolatedBotLoadContext"/>.
    /// </summary>
    public sealed class ValhallaAuditPolicy
    {
        /// <summary>Default maximum size in bytes of any single audited assembly (4 MiB).</summary>
        public const int DefaultMaxAssemblyBytes = 4 * 1024 * 1024;

        /// <summary>Default maximum combined size in bytes across the main assembly and all siblings (16 MiB).</summary>
        public const int DefaultMaxTotalBundleBytes = 16 * 1024 * 1024;

        /// <summary>Default maximum number of sibling assemblies permitted in a submission bundle.</summary>
        public const int DefaultMaxSiblingAssemblies = 32;

        private const string MemoryExtensionsTypeName = "System.MemoryExtensions";
        private const string StringTypeName = "System.String";
        private const string DefaultInterpolatedStringHandlerTypeName = "System.Runtime.CompilerServices.DefaultInterpolatedStringHandler";

        private static readonly string[] s_defaultAllowedAssemblies =
        {
            "System.Runtime",
            "System.Private.CoreLib",
            "netstandard",
            "System.Collections",
            "System.Collections.Immutable",
            "System.Linq",
            "System.Memory",
            "System.Numerics",
            "System.Numerics.Vectors"
        };

        private static readonly string[] s_defaultAllowedTypeNamespaces =
        {
            "System.Collections",
            "System.Collections.Generic",
            "System.Collections.Immutable",
            "System.Linq",
            "System.Numerics"
        };

        private static readonly string[] s_defaultAllowedExactTypes =
        {
            "System.Boolean",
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
            "System.Char",
            "System.Void",
            "System.ValueType",
            "System.Enum",
            "System.ReadOnlySpan`1",
            "System.Span`1",
            "System.ReadOnlyMemory`1",
            "System.Memory`1",
            "System.Range",
            "System.Index",
            "System.Nullable",
            "System.Nullable`1",
            "System.Math",
            "System.MathF",
            "System.IDisposable",
            "System.IEquatable`1",
            "System.IComparable",
            "System.IComparable`1",
            "System.IFormatProvider",
            "System.IFormattable",
            "System.ISpanFormattable",
            "System.StringComparison",
            "System.StringSplitOptions",
            "System.MidpointRounding",
            "System.ValueTuple",
            "System.ValueTuple`1",
            "System.ValueTuple`2",
            "System.ValueTuple`3",
            "System.ValueTuple`4",
            "System.ValueTuple`5",
            "System.ValueTuple`6",
            "System.ValueTuple`7",
            "System.ValueTuple`8",
            "System.Tuple`1",
            "System.Tuple`2",
            "System.Tuple`3",
            "System.Tuple`4",
            "System.Tuple`5",
            "System.Tuple`6",
            "System.Tuple`7",
            "System.Tuple`8",
            "System.Attribute",
            "System.AttributeUsageAttribute",
            "System.AttributeTargets",
            "System.FlagsAttribute",
            "System.ObsoleteAttribute",
            "System.ParamArrayAttribute",
            "System.SerializableAttribute",
            "System.NonSerializedAttribute",
            "System.CLSCompliantAttribute",
            "System.TimeSpan",
            "System.Text.StringBuilder",
            "System.Globalization.NumberStyles",
            "System.Runtime.CompilerServices.ITuple",
            "System.Runtime.CompilerServices.CompilationRelaxationsAttribute",
            "System.Runtime.CompilerServices.RuntimeCompatibilityAttribute",
            "System.Runtime.CompilerServices.CompilerGeneratedAttribute",
            "System.Runtime.CompilerServices.IteratorStateMachineAttribute",
            "System.Runtime.CompilerServices.IsReadOnlyAttribute",
            "System.Runtime.CompilerServices.IsByRefLikeAttribute",
            "System.Runtime.CompilerServices.NullableAttribute",
            "System.Runtime.CompilerServices.NullableContextAttribute",
            "System.Runtime.CompilerServices.TupleElementNamesAttribute",
            "System.Runtime.CompilerServices.ParamCollectionAttribute",
            "System.Runtime.CompilerServices.RefSafetyRulesAttribute",
            "System.Runtime.CompilerServices.ScopedRefAttribute",
            "System.Runtime.CompilerServices.RequiredMemberAttribute",
            "System.Runtime.CompilerServices.CompilerFeatureRequiredAttribute",
            "System.Runtime.CompilerServices.SetsRequiredMembersAttribute",
            "System.Runtime.CompilerServices.ExtensionAttribute",
            "System.Runtime.CompilerServices.DecimalConstantAttribute",
            "System.Runtime.CompilerServices.DateTimeConstantAttribute",
            "System.Runtime.CompilerServices.IsExternalInit",
            "System.Runtime.CompilerServices.CallerMemberNameAttribute",
            "System.Runtime.CompilerServices.CallerFilePathAttribute",
            "System.Runtime.CompilerServices.CallerLineNumberAttribute",
            "System.Runtime.CompilerServices.CallerArgumentExpressionAttribute",
            "System.Runtime.CompilerServices.MethodImplAttribute",
            "System.Runtime.CompilerServices.MethodImplOptions"
        };

        private static readonly string[] s_defaultAllowedExactMetadataTypes =
        {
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
            "System.Diagnostics.ConditionalAttribute",
            "System.Runtime.Versioning.TargetFrameworkAttribute",
            "Microsoft.CodeAnalysis.EmbeddedAttribute",
            "System.Runtime.CompilerServices.RefSafetyRulesAttribute",
            "System.Diagnostics.CodeAnalysis.AllowNullAttribute",
            "System.Diagnostics.CodeAnalysis.DisallowNullAttribute",
            "System.Diagnostics.CodeAnalysis.MaybeNullAttribute",
            "System.Diagnostics.CodeAnalysis.NotNullAttribute",
            "System.Diagnostics.CodeAnalysis.MaybeNullWhenAttribute",
            "System.Diagnostics.CodeAnalysis.NotNullWhenAttribute",
            "System.Diagnostics.CodeAnalysis.NotNullIfNotNullAttribute",
            "System.Diagnostics.CodeAnalysis.MemberNotNullAttribute",
            "System.Diagnostics.CodeAnalysis.MemberNotNullWhenAttribute",
            "System.Diagnostics.CodeAnalysis.DoesNotReturnAttribute",
            "System.Diagnostics.CodeAnalysis.DoesNotReturnIfAttribute",
            "System.Diagnostics.CodeAnalysis.SetsRequiredMembersAttribute"
        };

        private static readonly string[] s_defaultForbiddenTypes =
        {
            "System.Collections.CaseInsensitiveComparer",
            "System.Collections.CaseInsensitiveHashCodeProvider",
            "System.Collections.Hashtable",
            "System.Collections.Comparer",
            "System.Collections.Generic.Comparer`1",
            "System.Collections.Generic.EqualityComparer`1",
            "System.Collections.Generic.ReferenceEqualityComparer",
            "System.Activator",
            "System.AppContext",
            "System.AppDomain",
            "System.DateTime",
            "System.DateTimeOffset",
            "System.Environment",
            "System.GC",
            "System.Guid",
            "System.HashCode",
            "System.MarshalByRefObject",
            "System.OperatingSystem",
            "System.Random",
            "System.TypeLoadException",
            "System.Runtime.CompilerServices.RuntimeWrappedException"
        };

        private static readonly string[] s_defaultForbiddenTypePrefixes =
        {
            "System.IO.",
            "System.Net.",
            "System.Threading.",
            "System.Security.",
            "System.Runtime.Loader.",
            "System.Runtime.Serialization.",
            "System.Runtime.CompilerServices.Unsafe",
            "System.Linq.Expressions.",
            "System.Linq.Parallel.",
            "System.Collections.Concurrent.",
            "System.Text.Json.",
            "System.Text.RegularExpressions."
        };

        private static readonly string[] s_forbiddenNamespaceExactOrPrefixes =
        {
            "Microsoft",
            "System.Runtime",
            "System.IO",
            "System.Net",
            "System.Reflection",
            "System.Threading",
            "System.Diagnostics",
            "System.Security",
            "System.Globalization",
            "System.Buffers",
            "System.Linq.Expressions",
            "System.Linq.Parallel",
            "System.Collections.Concurrent",
            "System.Text.Json",
            "System.Text.RegularExpressions"
        };

        private static readonly string[] s_restrictedExtraTypePrefixes =
        {
            "Microsoft.",
            "System.IO.",
            "System.Net.",
            "System.Reflection.",
            "System.Threading.",
            "System.Diagnostics.",
            "System.Security.",
            "System.Globalization.",
            "System.Buffers.",
            "System.Runtime.CompilerServices.",
            "System.Runtime.InteropServices.",
            "System.Runtime.Loader.",
            "System.Runtime.Versioning.",
            "System.Runtime.Serialization.",
            "System.Linq.Expressions.",
            "System.Linq.Parallel.",
            "System.Collections.Concurrent.",
            "System.Text.Json.",
            "System.Text.RegularExpressions."
        };

        private static readonly string[] s_exceptionTypeNames =
        {
            "System.Exception",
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
            "System.KeyNotFoundException"
        };

        private static readonly string[] s_delegateMembers =
        {
            ".ctor",
            "op_Equality",
            "op_Inequality",
            "Invoke"
        };

        private static readonly string[] s_exceptionMembers =
        {
            ".ctor",
            "get_Message"
        };

        private static readonly HashSet<string> s_memoryExtensionsDeniedMembers = new HashSet<string>(StringComparer.Ordinal)
        {
            "ToLower",
            "ToUpper"
        };

        private static readonly Dictionary<string, HashSet<string>> s_defaultMemberGatedTypes = BuildDefaultMemberGatedTypes();

        private readonly HashSet<string> _allowedAssemblyReferences;
        private readonly HashSet<string> _allowedTypeNamespaces;
        private readonly HashSet<string> _allowedExactTypes;
        private readonly HashSet<string> _allowedExactMetadataTypes;
        private readonly Dictionary<string, HashSet<string>> _allowedTypeMembers;
        private readonly Dictionary<string, IReadOnlySet<string>> _allowedTypeMembersView;
        private readonly HashSet<string> _forbiddenTypes;
        private readonly List<string> _forbiddenTypePrefixes;
        private readonly Dictionary<string, Assembly> _hostAssemblyBindings;

        /// <summary>Default closed-world policy instance.</summary>
        public static ValhallaAuditPolicy Default { get; } = new ValhallaAuditPolicy();

        /// <summary>Allowed external assembly reference simple names (case-insensitive).</summary>
        public IReadOnlySet<string> AllowedAssemblyReferences => _allowedAssemblyReferences;

        /// <summary>Allowed exact CLR type namespaces (ordinal).</summary>
        public IReadOnlySet<string> AllowedTypeNamespaces => _allowedTypeNamespaces;

        /// <summary>Allowed exact CLR type full names (ordinal).</summary>
        public IReadOnlySet<string> AllowedExactTypes => _allowedExactTypes;

        /// <summary>Allowed exact CLR type full names permitted only in metadata/CustomAttribute/modifier contexts.</summary>
        public IReadOnlySet<string> AllowedExactMetadataTypes => _allowedExactMetadataTypes;

        /// <summary>Member-gated CLR types and their allowed member names.</summary>
        public IReadOnlyDictionary<string, IReadOnlySet<string>> AllowedTypeMembers => _allowedTypeMembersView;

        /// <summary>Explicitly forbidden CLR type full names (highest precedence).</summary>
        public IReadOnlySet<string> ForbiddenTypes => _forbiddenTypes;

        /// <summary>Forbidden CLR type full-name prefixes (highest precedence).</summary>
        public IReadOnlyCollection<string> ForbiddenTypePrefixes => _forbiddenTypePrefixes;

        /// <summary>Host-supplied assembly bindings keyed by assembly simple name.</summary>
        public IReadOnlyDictionary<string, Assembly> HostAssemblyBindings => _hostAssemblyBindings;

        /// <summary>Maximum allowed size in bytes of a single assembly in a submission bundle.</summary>
        public int MaxAssemblyBytes { get; }

        /// <summary>Maximum allowed combined size in bytes of a submission bundle.</summary>
        public int MaxTotalBundleBytes { get; }

        /// <summary>Maximum number of sibling assemblies permitted in a submission bundle.</summary>
        public int MaxSiblingAssemblies { get; }

        /// <summary>
        /// Initializes a closed-world <see cref="ValhallaAuditPolicy"/> with optional additive host extensions
        /// and strict non-widening guards on security-critical namespaces, types, and members.
        /// </summary>
        public ValhallaAuditPolicy(
            IEnumerable<string>? extraAllowedAssemblies = null,
            IEnumerable<string>? extraAllowedNamespaces = null,
            IEnumerable<string>? extraAllowedExactTypes = null,
            IEnumerable<string>? extraAllowedExactMetadataTypes = null,
            IReadOnlyDictionary<string, IReadOnlyCollection<string>>? extraAllowedTypeMembers = null,
            IEnumerable<string>? extraForbiddenTypes = null,
            IEnumerable<string>? extraForbiddenTypePrefixes = null,
            IReadOnlyDictionary<string, Assembly>? hostAssemblyBindings = null,
            int maxAssemblyBytes = DefaultMaxAssemblyBytes,
            int maxTotalBundleBytes = DefaultMaxTotalBundleBytes,
            int maxSiblingAssemblies = DefaultMaxSiblingAssemblies)
        {
            if (maxAssemblyBytes <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(maxAssemblyBytes), "MaxAssemblyBytes must be positive.");
            }
            if (maxTotalBundleBytes < maxAssemblyBytes)
            {
                throw new ArgumentOutOfRangeException(nameof(maxTotalBundleBytes), "MaxTotalBundleBytes must be at least MaxAssemblyBytes.");
            }
            if (maxSiblingAssemblies < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(maxSiblingAssemblies), "MaxSiblingAssemblies cannot be negative.");
            }

            MaxAssemblyBytes = maxAssemblyBytes;
            MaxTotalBundleBytes = maxTotalBundleBytes;
            MaxSiblingAssemblies = maxSiblingAssemblies;

            _allowedAssemblyReferences = new HashSet<string>(s_defaultAllowedAssemblies, StringComparer.OrdinalIgnoreCase);
            _allowedTypeNamespaces = new HashSet<string>(s_defaultAllowedTypeNamespaces, StringComparer.Ordinal);
            _allowedExactTypes = new HashSet<string>(s_defaultAllowedExactTypes, StringComparer.Ordinal);
            _allowedExactMetadataTypes = new HashSet<string>(s_defaultAllowedExactMetadataTypes, StringComparer.Ordinal);
            _forbiddenTypes = new HashSet<string>(s_defaultForbiddenTypes, StringComparer.Ordinal);
            _forbiddenTypePrefixes = new List<string>(s_defaultForbiddenTypePrefixes);
            _hostAssemblyBindings = new Dictionary<string, Assembly>(StringComparer.OrdinalIgnoreCase);

            _allowedTypeMembers = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
            foreach (KeyValuePair<string, HashSet<string>> kv in s_defaultMemberGatedTypes)
            {
                _allowedTypeMembers[kv.Key] = new HashSet<string>(kv.Value, StringComparer.Ordinal);
            }

            if (extraForbiddenTypes != null)
            {
                foreach (string typeName in extraForbiddenTypes)
                {
                    if (string.IsNullOrWhiteSpace(typeName))
                    {
                        throw new ArgumentException("extraForbiddenTypes cannot contain null or whitespace entries.", nameof(extraForbiddenTypes));
                    }
                    _forbiddenTypes.Add(typeName);
                }
            }

            if (extraForbiddenTypePrefixes != null)
            {
                foreach (string prefix in extraForbiddenTypePrefixes)
                {
                    if (string.IsNullOrWhiteSpace(prefix))
                    {
                        throw new ArgumentException("extraForbiddenTypePrefixes cannot contain null or whitespace entries.", nameof(extraForbiddenTypePrefixes));
                    }
                    _forbiddenTypePrefixes.Add(prefix);
                }
            }

            if (hostAssemblyBindings != null)
            {
                foreach (KeyValuePair<string, Assembly> kv in hostAssemblyBindings)
                {
                    if (string.IsNullOrWhiteSpace(kv.Key))
                    {
                        throw new ArgumentException("hostAssemblyBindings cannot contain null or whitespace assembly names.", nameof(hostAssemblyBindings));
                    }
                    if (kv.Value == null)
                    {
                        throw new ArgumentException($"hostAssemblyBindings entry '{kv.Key}' cannot have a null Assembly.", nameof(hostAssemblyBindings));
                    }
                    if (_hostAssemblyBindings.ContainsKey(kv.Key))
                    {
                        throw new ArgumentException($"Duplicate case-insensitive host assembly binding '{kv.Key}'.", nameof(hostAssemblyBindings));
                    }
                    _hostAssemblyBindings.Add(kv.Key, kv.Value);
                    _allowedAssemblyReferences.Add(kv.Key);
                }
            }

            if (extraAllowedAssemblies != null)
            {
                foreach (string asm in extraAllowedAssemblies)
                {
                    if (string.IsNullOrWhiteSpace(asm))
                    {
                        throw new ArgumentException("extraAllowedAssemblies cannot contain null or whitespace entries.", nameof(extraAllowedAssemblies));
                    }
                    _allowedAssemblyReferences.Add(asm);
                }
            }

            if (extraAllowedNamespaces != null)
            {
                foreach (string ns in extraAllowedNamespaces)
                {
                    ValidateExtraNamespace(ns);
                    _allowedTypeNamespaces.Add(ns);
                }
            }

            if (extraAllowedExactTypes != null)
            {
                foreach (string typeName in extraAllowedExactTypes)
                {
                    ValidateExtraType(typeName, nameof(extraAllowedExactTypes));
                    _allowedExactTypes.Add(typeName);
                }
            }

            if (extraAllowedExactMetadataTypes != null)
            {
                foreach (string typeName in extraAllowedExactMetadataTypes)
                {
                    ValidateExtraType(typeName, nameof(extraAllowedExactMetadataTypes));
                    _allowedExactMetadataTypes.Add(typeName);
                }
            }

            if (extraAllowedTypeMembers != null)
            {
                foreach (KeyValuePair<string, IReadOnlyCollection<string>> kv in extraAllowedTypeMembers)
                {
                    ValidateExtraType(kv.Key, nameof(extraAllowedTypeMembers));
                    if (kv.Value == null)
                    {
                        throw new ArgumentException($"extraAllowedTypeMembers entry '{kv.Key}' cannot have a null member collection.", nameof(extraAllowedTypeMembers));
                    }
                    if (!_allowedTypeMembers.TryGetValue(kv.Key, out HashSet<string>? members))
                    {
                        members = new HashSet<string>(StringComparer.Ordinal);
                        _allowedTypeMembers[kv.Key] = members;
                    }
                    foreach (string member in kv.Value)
                    {
                        if (string.IsNullOrWhiteSpace(member))
                        {
                            throw new ArgumentException($"extraAllowedTypeMembers entry '{kv.Key}' cannot contain null or whitespace member names.", nameof(extraAllowedTypeMembers));
                        }
                        members.Add(member);
                    }
                }
            }

            _allowedTypeMembersView = new Dictionary<string, IReadOnlySet<string>>(_allowedTypeMembers.Count, StringComparer.Ordinal);
            foreach (KeyValuePair<string, HashSet<string>> kv in _allowedTypeMembers)
            {
                _allowedTypeMembersView[kv.Key] = kv.Value;
            }
        }

        internal bool IsTypeForbidden(string typeFullName)
        {
            if (_forbiddenTypes.Contains(typeFullName))
            {
                return true;
            }
            for (int i = 0; i < _forbiddenTypePrefixes.Count; i++)
            {
                if (typeFullName.StartsWith(_forbiddenTypePrefixes[i], StringComparison.Ordinal))
                {
                    return true;
                }
            }
            return false;
        }

        internal bool IsMemberGatedType(string typeFullName)
        {
            return _allowedTypeMembers.ContainsKey(typeFullName);
        }

        internal bool IsTypeAllowed(string typeFullName, string? outerNamespace, bool allowMetadataOnly, out bool isMetadataOnly)
        {
            isMetadataOnly = false;
            if (IsTypeForbidden(typeFullName))
            {
                return false;
            }

            if (_allowedTypeMembers.ContainsKey(typeFullName))
            {
                return true;
            }

            if (_allowedExactTypes.Contains(typeFullName))
            {
                return true;
            }

            if (_allowedExactMetadataTypes.Contains(typeFullName))
            {
                isMetadataOnly = true;
                return allowMetadataOnly;
            }

            if (!string.IsNullOrEmpty(outerNamespace) && _allowedTypeNamespaces.Contains(outerNamespace!))
            {
                return true;
            }

            return false;
        }

        internal bool IsMemberAllowed(
            string typeFullName,
            string? outerNamespace,
            string memberName,
            string[]? parameterTypes,
            out string? rejectionReason)
        {
            if (IsTypeForbidden(typeFullName))
            {
                rejectionReason = $"Type '{typeFullName}' is explicitly forbidden by audit policy.";
                return false;
            }

            if (_allowedTypeMembers.TryGetValue(typeFullName, out HashSet<string>? allowedMembers))
            {
                if (string.Equals(typeFullName, MemoryExtensionsTypeName, StringComparison.Ordinal))
                {
                    if (s_memoryExtensionsDeniedMembers.Contains(memberName))
                    {
                        rejectionReason = $"Member '{typeFullName}.{memberName}' is denied due to locale dependence.";
                        return false;
                    }
                    rejectionReason = null;
                    return true;
                }

                if (!allowedMembers.Contains(memberName))
                {
                    rejectionReason = $"Member '{typeFullName}.{memberName}' is not in the closed-world member allowlist.";
                    return false;
                }

                if (!CheckMemberOverloadGate(typeFullName, memberName, parameterTypes, out rejectionReason))
                {
                    return false;
                }

                rejectionReason = null;
                return true;
            }

            if (_allowedExactTypes.Contains(typeFullName))
            {
                rejectionReason = null;
                return true;
            }

            if (!string.IsNullOrEmpty(outerNamespace) && _allowedTypeNamespaces.Contains(outerNamespace!))
            {
                rejectionReason = null;
                return true;
            }

            rejectionReason = $"Type '{typeFullName}' is not allowed for member reference '{memberName}'.";
            return false;
        }

        private static bool CheckMemberOverloadGate(
            string typeFullName,
            string memberName,
            string[]? parameterTypes,
            out string? rejectionReason)
        {
            if (string.Equals(typeFullName, DefaultInterpolatedStringHandlerTypeName, StringComparison.Ordinal) &&
                string.Equals(memberName, ".ctor", StringComparison.Ordinal))
            {
                if (parameterTypes == null ||
                    parameterTypes.Length < 3 ||
                    !string.Equals(parameterTypes[2], "System.IFormatProvider", StringComparison.Ordinal))
                {
                    rejectionReason = "DefaultInterpolatedStringHandler..ctor requires a 3rd IFormatProvider parameter (bare CurrentCulture interpolation is forbidden).";
                    return false;
                }
                rejectionReason = null;
                return true;
            }

            if (string.Equals(typeFullName, StringTypeName, StringComparison.Ordinal))
            {
                if (string.Equals(memberName, "Compare", StringComparison.Ordinal))
                {
                    if (parameterTypes == null ||
                        parameterTypes.Length == 0 ||
                        !string.Equals(parameterTypes[parameterTypes.Length - 1], "System.StringComparison", StringComparison.Ordinal))
                    {
                        rejectionReason = "String.Compare requires a trailing System.StringComparison parameter.";
                        return false;
                    }
                }
                else if (string.Equals(memberName, "Format", StringComparison.Ordinal))
                {
                    if (parameterTypes == null ||
                        parameterTypes.Length < 2 ||
                        !string.Equals(parameterTypes[0], "System.IFormatProvider", StringComparison.Ordinal))
                    {
                        rejectionReason = "String.Format requires a leading System.IFormatProvider parameter.";
                        return false;
                    }
                }
                else if (string.Equals(memberName, "Equals", StringComparison.Ordinal) ||
                         string.Equals(memberName, "StartsWith", StringComparison.Ordinal) ||
                         string.Equals(memberName, "EndsWith", StringComparison.Ordinal) ||
                         string.Equals(memberName, "IndexOf", StringComparison.Ordinal) ||
                         string.Equals(memberName, "LastIndexOf", StringComparison.Ordinal))
                {
                    if (HasParameterType(parameterTypes, "System.String"))
                    {
                        if (parameterTypes == null ||
                            parameterTypes.Length == 0 ||
                            !string.Equals(parameterTypes[parameterTypes.Length - 1], "System.StringComparison", StringComparison.Ordinal))
                        {
                            rejectionReason = $"String.{memberName} string overloads require a trailing System.StringComparison parameter.";
                            return false;
                        }
                    }
                }
                else if (string.Equals(memberName, "Replace", StringComparison.Ordinal))
                {
                    if (HasParameterType(parameterTypes, "System.Globalization.CultureInfo"))
                    {
                        rejectionReason = "String.Replace CultureInfo overload is forbidden.";
                        return false;
                    }
                }
            }

            rejectionReason = null;
            return true;
        }

        private static bool HasParameterType(string[]? parameterTypes, string targetType)
        {
            if (parameterTypes == null)
            {
                return false;
            }
            for (int i = 0; i < parameterTypes.Length; i++)
            {
                if (string.Equals(parameterTypes[i], targetType, StringComparison.Ordinal))
                {
                    return true;
                }
            }
            return false;
        }

        private static void ValidateExtraNamespace(string ns)
        {
            if (string.IsNullOrWhiteSpace(ns))
            {
                throw new ArgumentException("extraAllowedNamespaces cannot contain null or whitespace entries.", nameof(ns));
            }
            if (string.Equals(ns, "System", StringComparison.OrdinalIgnoreCase))
            {
                throw new ArgumentException("Cannot widen forbidden root namespace 'System'.", nameof(ns));
            }
            for (int i = 0; i < s_forbiddenNamespaceExactOrPrefixes.Length; i++)
            {
                string blocked = s_forbiddenNamespaceExactOrPrefixes[i];
                if (string.Equals(ns, blocked, StringComparison.OrdinalIgnoreCase) ||
                    (ns.Length > blocked.Length &&
                     ns.StartsWith(blocked, StringComparison.OrdinalIgnoreCase) &&
                     ns[blocked.Length] == '.'))
                {
                    throw new ArgumentException($"Cannot widen forbidden namespace '{ns}'.", nameof(ns));
                }
            }
        }

        private void ValidateExtraType(string typeName, string paramName)
        {
            if (string.IsNullOrWhiteSpace(typeName))
            {
                throw new ArgumentException($"{paramName} cannot contain null or whitespace type names.", paramName);
            }
            if (IsTypeForbidden(typeName))
            {
                throw new ArgumentException($"Cannot widen forbidden type '{typeName}' via {paramName}.", paramName);
            }
            if (s_defaultMemberGatedTypes.ContainsKey(typeName))
            {
                throw new ArgumentException($"Cannot widen default member-gated type '{typeName}' via {paramName}.", paramName);
            }
            for (int i = 0; i < s_restrictedExtraTypePrefixes.Length; i++)
            {
                if (typeName.StartsWith(s_restrictedExtraTypePrefixes[i], StringComparison.OrdinalIgnoreCase))
                {
                    throw new ArgumentException($"Cannot widen restricted framework type '{typeName}' via {paramName}.", paramName);
                }
            }
        }

        private static Dictionary<string, HashSet<string>> BuildDefaultMemberGatedTypes()
        {
            var map = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);

            map["System.Object"] = new HashSet<string>(StringComparer.Ordinal)
            {
                ".ctor",
                "Equals",
                "ReferenceEquals",
                "ToString"
            };

            map["System.Type"] = new HashSet<string>(StringComparer.Ordinal)
            {
                "GetTypeFromHandle",
                "op_Equality",
                "op_Inequality",
                "Equals",
                "get_Name",
                "get_FullName"
            };

            map["System.Delegate"] = new HashSet<string>(s_delegateMembers, StringComparer.Ordinal);
            map["System.MulticastDelegate"] = new HashSet<string>(s_delegateMembers, StringComparer.Ordinal);
            map["System.Action"] = new HashSet<string>(s_delegateMembers, StringComparer.Ordinal);
            for (int i = 1; i <= 16; i++)
            {
                map[$"System.Action`{i}"] = new HashSet<string>(s_delegateMembers, StringComparer.Ordinal);
            }
            for (int i = 1; i <= 17; i++)
            {
                map[$"System.Func`{i}"] = new HashSet<string>(s_delegateMembers, StringComparer.Ordinal);
            }
            map["System.Comparison`1"] = new HashSet<string>(s_delegateMembers, StringComparer.Ordinal);
            map["System.Predicate`1"] = new HashSet<string>(s_delegateMembers, StringComparer.Ordinal);
            map["System.Converter`2"] = new HashSet<string>(s_delegateMembers, StringComparer.Ordinal);

            map["System.Runtime.CompilerServices.RuntimeHelpers"] = new HashSet<string>(StringComparer.Ordinal)
            {
                "InitializeArray",
                "CreateSpan",
                "GetSubArray",
                "IsReferenceOrContainsReferences",
                "EnsureSufficientExecutionStack"
            };

            map["System.Globalization.CultureInfo"] = new HashSet<string>(StringComparer.Ordinal)
            {
                "get_InvariantCulture"
            };

            map["System.Globalization.NumberFormatInfo"] = new HashSet<string>(StringComparer.Ordinal)
            {
                "get_InvariantInfo"
            };

            map["System.Text.Encoding"] = new HashSet<string>(StringComparer.Ordinal)
            {
                "get_UTF8",
                "get_ASCII"
            };

            string[] intPtrMembers =
            {
                "Zero",
                "op_Equality",
                "op_Inequality",
                "Equals",
                "ToInt32",
                "ToInt64",
                "ToUInt32",
                "ToUInt64"
            };
            map["System.IntPtr"] = new HashSet<string>(intPtrMembers, StringComparer.Ordinal);
            map["System.UIntPtr"] = new HashSet<string>(intPtrMembers, StringComparer.Ordinal);

            map["System.RuntimeTypeHandle"] = new HashSet<string>(StringComparer.Ordinal);
            map["System.RuntimeFieldHandle"] = new HashSet<string>(StringComparer.Ordinal);

            map[DefaultInterpolatedStringHandlerTypeName] = new HashSet<string>(StringComparer.Ordinal)
            {
                ".ctor",
                "AppendLiteral",
                "AppendFormatted",
                "ToStringAndClear",
                "Clear"
            };

            map["System.StringComparer"] = new HashSet<string>(StringComparer.Ordinal)
            {
                "get_Ordinal",
                "get_OrdinalIgnoreCase",
                "Compare",
                "Equals"
            };

            map[MemoryExtensionsTypeName] = new HashSet<string>(StringComparer.Ordinal);

            for (int i = 0; i < s_exceptionTypeNames.Length; i++)
            {
                map[s_exceptionTypeNames[i]] = new HashSet<string>(s_exceptionMembers, StringComparer.Ordinal);
            }

            map["System.Array"] = new HashSet<string>(StringComparer.Ordinal)
            {
                "Empty",
                "Copy",
                "Clear",
                "Fill",
                "Sort",
                "BinarySearch",
                "IndexOf",
                "LastIndexOf",
                "Reverse",
                "Resize",
                "Clone",
                "get_Length",
                "get_LongLength",
                "get_Rank",
                "GetLength",
                "GetLowerBound",
                "GetUpperBound"
            };

            map["System.BitConverter"] = new HashSet<string>(StringComparer.Ordinal)
            {
                "SingleToInt32Bits",
                "Int32BitsToSingle",
                "DoubleToInt64Bits",
                "Int64BitsToDouble"
            };

            map[StringTypeName] = new HashSet<string>(StringComparer.Ordinal)
            {
                ".ctor",
                "get_Length",
                "get_Chars",
                "Empty",
                "IsNullOrEmpty",
                "IsNullOrWhiteSpace",
                "op_Equality",
                "op_Inequality",
                "Concat",
                "Join",
                "Split",
                "Substring",
                "AsSpan",
                "ToCharArray",
                "CopyTo",
                "Trim",
                "TrimStart",
                "TrimEnd",
                "PadLeft",
                "PadRight",
                "Remove",
                "Insert",
                "Replace",
                "Contains",
                "StartsWith",
                "EndsWith",
                "IndexOf",
                "LastIndexOf",
                "IndexOfAny",
                "LastIndexOfAny",
                "Equals",
                "CompareOrdinal",
                "Compare",
                "ToLowerInvariant",
                "ToUpperInvariant",
                "Format"
            };

            return map;
        }
    }
}
