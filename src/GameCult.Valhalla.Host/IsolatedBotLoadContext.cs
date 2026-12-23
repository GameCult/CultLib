using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.Loader;

namespace GameCult.Valhalla.Host
{
    /// <summary>
    /// Collectible, single-read <see cref="AssemblyLoadContext"/> that resolves host bindings first,
    /// delegates allowlisted BCL references to the default context, and audits any sibling DLL bytes
    /// in-memory before loading via <see cref="AssemblyLoadContext.LoadFromStream(Stream)"/>.
    /// </summary>
    public sealed class IsolatedBotLoadContext : AssemblyLoadContext
    {
        private readonly string? _baseDir;
        private readonly ValhallaAuditPolicy _policy;

        /// <summary>
        /// Initializes a collectible <see cref="IsolatedBotLoadContext"/> scoped to <paramref name="mainAssemblyPath"/>
        /// and governed by <paramref name="policy"/>.
        /// </summary>
        public IsolatedBotLoadContext(string mainAssemblyPath, ValhallaAuditPolicy? policy = null)
            : base(name: $"ValhallaBot_{Guid.NewGuid():N}", isCollectible: true)
        {
            if (string.IsNullOrWhiteSpace(mainAssemblyPath))
            {
                throw new ArgumentException("Main assembly path cannot be null or whitespace.", nameof(mainAssemblyPath));
            }

            string fullPath = Path.GetFullPath(mainAssemblyPath);
            _baseDir = Path.GetDirectoryName(fullPath);
            _policy = policy ?? ValhallaAuditPolicy.Default;
        }

        /// <inheritdoc />
        protected override Assembly? Load(AssemblyName assemblyName)
        {
            string? name = assemblyName.Name;
            if (string.IsNullOrWhiteSpace(name))
            {
                return null;
            }

            if (_policy.HostAssemblyBindings.TryGetValue(name, out Assembly? hostAssembly))
            {
                return hostAssembly;
            }

            if (_policy.AllowedAssemblyReferences.Contains(name))
            {
                return null;
            }

            if (ValhallaSubmissionAuditor.ContainsPathTraversal(name))
            {
                throw new ValhallaAuditViolationException(new[]
                {
                    $"Disallowed assembly reference with invalid path characters: '{name}'."
                });
            }

            if (string.IsNullOrEmpty(_baseDir))
            {
                throw new ValhallaAuditViolationException(new[]
                {
                    $"Disallowed assembly reference outside allowlist: '{name}'."
                });
            }

            string siblingPath = Path.Combine(_baseDir, name + ".dll");
            if (!File.Exists(siblingPath))
            {
                throw new ValhallaAuditViolationException(new[]
                {
                    $"Missing sibling dependency outside allowlist: '{name}'."
                });
            }

            byte[] siblingBytes = File.ReadAllBytes(siblingPath);
            IReadOnlyList<string> violations = ValhallaSubmissionAuditor.InspectAssemblyBytes(
                siblingBytes,
                name + ".dll",
                _policy,
                _baseDir);
            if (violations.Count > 0)
            {
                throw new ValhallaAuditViolationException(violations);
            }

            using (var ms = new MemoryStream(siblingBytes, writable: false))
            {
                return LoadFromStream(ms);
            }
        }
    }
}
