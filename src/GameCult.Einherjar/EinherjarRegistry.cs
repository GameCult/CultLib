using System;
using System.Collections.Generic;
using GameCult.Einherjar.BuiltinBrains;

namespace GameCult.Einherjar
{
    /// <summary>
    /// Brain contract consuming zero-allocation <see cref="EinheriObservation"/> snapshots
    /// and emitting deterministic <see cref="TacticalIntent"/> commands.
    /// </summary>
    public interface IEinherjarBrain
    {
        /// <summary>Stable identifier of this brain instance or preset.</summary>
        string Id { get; }

        /// <summary>
        /// Resets all internal brain state for a new simulation run or actor assignment.
        /// </summary>
        void Reset(int matchSeed, uint actorId, uint teamId);

        /// <summary>
        /// Produces the tactical intent for the current simulation tick.
        /// </summary>
        TacticalIntent Decide(in EinheriObservation obs);
    }

    /// <summary>
    /// Metadata and factory descriptor for a registered <see cref="IEinherjarBrain"/>.
    /// </summary>
    public sealed class EinherjarBrainDescriptor
    {
        /// <summary>Unique registry identifier for the brain.</summary>
        public string Id { get; }

        /// <summary>Architecture family name (e.g., <c>goap</c>, <c>utility</c>, <c>behaviortree</c>).</summary>
        public string Architecture { get; }

        /// <summary>Human-readable summary of the brain's behavior.</summary>
        public string Description { get; }

        /// <summary>Factory constructing a fresh brain instance.</summary>
        public Func<IEinherjarBrain> Factory { get; }

        /// <summary>
        /// Initializes an <see cref="EinherjarBrainDescriptor"/>.
        /// </summary>
        public EinherjarBrainDescriptor(
            string id,
            string architecture,
            string description,
            Func<IEinherjarBrain> factory)
        {
            if (string.IsNullOrWhiteSpace(id))
            {
                throw new ArgumentException("Brain ID cannot be empty.", nameof(id));
            }
            if (string.IsNullOrWhiteSpace(architecture))
            {
                throw new ArgumentException("Architecture cannot be empty.", nameof(architecture));
            }
            Id = id;
            Architecture = architecture;
            Description = description ?? string.Empty;
            Factory = factory ?? throw new ArgumentNullException(nameof(factory));
        }
    }

    /// <summary>
    /// Thread-safe registry mapping brain IDs to <see cref="IEinherjarBrain"/> factories.
    /// </summary>
    public sealed class EinherjarRegistry
    {
        private readonly object _gate = new object();
        private readonly Dictionary<string, EinherjarBrainDescriptor> _entries =
            new Dictionary<string, EinherjarBrainDescriptor>(StringComparer.Ordinal);

        /// <summary>
        /// Shared default registry pre-populated with Einherjar's built-in brains.
        /// </summary>
        public static EinherjarRegistry Default { get; } = CreateDefault();

        /// <summary>
        /// Creates a new registry pre-populated with the built-in GOAP, Utility, and Behavior Tree brains.
        /// </summary>
        public static EinherjarRegistry CreateDefault()
        {
            var registry = new EinherjarRegistry();
            registry.Register(new EinherjarBrainDescriptor(
                GoapEinherjarBrain.DefaultId,
                "goap",
                "Bounded A* GOAP tactical brain using EinherjarSpatialTactics.",
                () => new GoapEinherjarBrain()));
            registry.Register(new EinherjarBrainDescriptor(
                UtilityEinherjarBrain.DefaultId,
                "utility",
                "Response-curve utility scoring brain using EinherjarSpatialTactics.",
                () => new UtilityEinherjarBrain()));
            registry.Register(new EinherjarBrainDescriptor(
                BehaviorTreeEinherjarBrain.DefaultId,
                "behaviortree",
                "Compositional behavior-tree tactical brain using EinherjarSpatialTactics.",
                () => new BehaviorTreeEinherjarBrain()));
            return registry;
        }

        /// <summary>
        /// Registers or replaces a brain descriptor by its <see cref="EinherjarBrainDescriptor.Id"/>.
        /// </summary>
        public void Register(EinherjarBrainDescriptor descriptor)
        {
            if (descriptor == null)
            {
                throw new ArgumentNullException(nameof(descriptor));
            }
            lock (_gate)
            {
                _entries[descriptor.Id] = descriptor;
            }
        }

        /// <summary>
        /// Attempts to look up a descriptor by <paramref name="id"/>.
        /// </summary>
        public bool TryGetDescriptor(string id, out EinherjarBrainDescriptor? descriptor)
        {
            if (string.IsNullOrWhiteSpace(id))
            {
                descriptor = null;
                return false;
            }
            lock (_gate)
            {
                return _entries.TryGetValue(id, out descriptor);
            }
        }

        /// <summary>
        /// Attempts to resolve a factory delegate for <paramref name="id"/>.
        /// </summary>
        public bool TryResolve(string id, out Func<IEinherjarBrain>? factory)
        {
            if (TryGetDescriptor(id, out EinherjarBrainDescriptor? desc) && desc != null)
            {
                factory = desc.Factory;
                return true;
            }
            factory = null;
            return false;
        }

        /// <summary>
        /// Creates a new brain instance for <paramref name="id"/>, throwing if unknown.
        /// </summary>
        public IEinherjarBrain Create(string id)
        {
            if (!TryResolve(id, out Func<IEinherjarBrain>? factory) || factory == null)
            {
                throw new KeyNotFoundException($"No Einherjar brain is registered under ID '{id}'.");
            }
            return factory();
        }

        /// <summary>
        /// Returns a snapshot of all currently registered brain descriptors.
        /// </summary>
        public IReadOnlyList<EinherjarBrainDescriptor> GetDescriptors()
        {
            lock (_gate)
            {
                var list = new List<EinherjarBrainDescriptor>(_entries.Count);
                foreach (EinherjarBrainDescriptor entry in _entries.Values)
                {
                    list.Add(entry);
                }
                list.Sort((a, b) => string.Compare(a.Id, b.Id, StringComparison.Ordinal));
                return list;
            }
        }
    }
}
