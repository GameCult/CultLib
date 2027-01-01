using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.Loader;
using System.Threading;

namespace GameCult.Valhalla.Host
{
    /// <summary>
    /// Collectible <see cref="AssemblyLoadContext"/> that resolves bot assemblies strictly from
    /// host-bound assemblies, policy-allowed framework references, and pre-audited in-memory sibling buffers,
    /// with zero disk access and unconditional rejection of unmanaged libraries.
    /// </summary>
    public sealed class IsolatedBotLoadContext : AssemblyLoadContext
    {
        private static int s_nextId;

        private readonly object _sync = new object();
        private readonly Dictionary<string, byte[]> _preAuditedSiblings;
        private readonly Dictionary<string, Assembly> _loadedSiblings;
        private readonly ValhallaAuditPolicy _policy;

        /// <summary>
        /// Initializes a new collectible <see cref="IsolatedBotLoadContext"/> with pre-audited sibling assembly bytes.
        /// </summary>
        public IsolatedBotLoadContext(
            IReadOnlyDictionary<string, byte[]> preAuditedSiblings,
            ValhallaAuditPolicy policy)
            : base($"ValhallaBot_{Interlocked.Increment(ref s_nextId)}", isCollectible: true)
        {
            if (preAuditedSiblings == null)
            {
                throw new ArgumentNullException(nameof(preAuditedSiblings));
            }
            _policy = policy ?? throw new ArgumentNullException(nameof(policy));

            _preAuditedSiblings = new Dictionary<string, byte[]>(preAuditedSiblings.Count, StringComparer.OrdinalIgnoreCase);
            foreach (KeyValuePair<string, byte[]> kv in preAuditedSiblings)
            {
                if (string.IsNullOrWhiteSpace(kv.Key))
                {
                    throw new ArgumentException("Sibling assembly name cannot be null or whitespace.", nameof(preAuditedSiblings));
                }
                if (kv.Value == null)
                {
                    throw new ArgumentException($"Sibling assembly '{kv.Key}' cannot have a null buffer.", nameof(preAuditedSiblings));
                }
                _preAuditedSiblings.Add(kv.Key, (byte[])kv.Value.Clone());
            }

            _loadedSiblings = new Dictionary<string, Assembly>(_preAuditedSiblings.Count, StringComparer.OrdinalIgnoreCase);

            Unloading += _ =>
            {
                lock (_sync)
                {
                    _loadedSiblings.Clear();
                }
            };
        }

        /// <inheritdoc />
        protected override Assembly? Load(AssemblyName assemblyName)
        {
            string? name = assemblyName.Name;
            if (string.IsNullOrWhiteSpace(name))
            {
                throw new ValhallaAuditViolationException("Assembly load requested with an empty assembly name.");
            }

            if (_policy.HostAssemblyBindings.TryGetValue(name!, out Assembly? boundAssembly))
            {
                return boundAssembly;
            }

            if (_policy.AllowedAssemblyReferences.Contains(name!))
            {
                return null;
            }

            if (_preAuditedSiblings.TryGetValue(name!, out byte[]? siblingBytes))
            {
                lock (_sync)
                {
                    if (_loadedSiblings.TryGetValue(name!, out Assembly? cached))
                    {
                        return cached;
                    }

                    using var stream = new MemoryStream(siblingBytes, writable: false);
                    try
                    {
                        Assembly loaded = LoadFromStream(stream);
                        _loadedSiblings.Add(name!, loaded);
                        return loaded;
                    }
                    catch (BadImageFormatException ex)
                    {
                        throw new ValhallaAuditViolationException(
                            $"Malformed PE image in sibling assembly '{name}': {ex.Message}", ex);
                    }
                }
            }

            throw new ValhallaAuditViolationException(
                $"Assembly '{name}' is not in AllowedAssemblyReferences, HostAssemblyBindings, or pre-audited siblings.");
        }

        /// <inheritdoc />
        protected override IntPtr LoadUnmanagedDll(string unmanagedDllName)
        {
            throw new ValhallaAuditViolationException(
                $"Unmanaged library loading is forbidden in isolated bot assemblies ('{unmanagedDllName}').");
        }
    }
}
