using System;
using System.Collections.Generic;
using GameCult.Einherjar.BuiltinBrains;
using GameCult.Einherjar.Policy;

namespace GameCult.Einherjar
{
    /// <summary>
    /// Architecture family classification for a registered <see cref="IEinherjarBrain"/>.
    /// </summary>
    public enum EinherjarBrainArchitecture : byte
    {
        /// <summary>Goal-Oriented Action Planning (GOAP) brain.</summary>
        Goap = 0,

        /// <summary>IAUS response-curve utility AI brain.</summary>
        Utility = 1,

        /// <summary>Compositional behavior-tree brain.</summary>
        BehaviorTree = 2,

        /// <summary>Custom game-specific brain implementation.</summary>
        Custom = 3,

        /// <summary>Reactive priority-branch policy brain (<see cref="EinherjarPolicyBrain"/>).</summary>
        Policy = 4
    }

    /// <summary>
    /// Typed identity key for a registered <see cref="IEinherjarBrain"/> implementation.
    /// </summary>
    public readonly struct BrainKey : IEquatable<BrainKey>
    {
        private readonly string? _wireName;

        /// <summary>Canonical wire identifier used at serialization boundaries (e.g., <c>einherjar.goap</c>).</summary>
        public string WireName => _wireName ?? string.Empty;

        /// <summary>Architecture family of the brain.</summary>
        public readonly EinherjarBrainArchitecture Architecture;

        /// <summary>Concrete CLR brain type.</summary>
        public readonly Type? BrainType;

        /// <summary>True when this key carries a valid wire name and CLR type.</summary>
        public bool IsValid => !string.IsNullOrEmpty(_wireName) && BrainType != null;

        internal BrainKey(string wireName, EinherjarBrainArchitecture architecture, Type brainType)
        {
            _wireName = wireName;
            Architecture = architecture;
            BrainType = brainType;
        }

        /// <inheritdoc />
        public bool Equals(BrainKey other)
        {
            return string.Equals(WireName, other.WireName, StringComparison.Ordinal)
                && Architecture == other.Architecture
                && BrainType == other.BrainType;
        }

        /// <inheritdoc />
        public override bool Equals(object? obj) => obj is BrainKey other && Equals(other);

        /// <inheritdoc />
        public override int GetHashCode() => HashCode.Combine(WireName, Architecture, BrainType);

        /// <inheritdoc />
        public override string ToString() => WireName;

        /// <summary>Equality operator.</summary>
        public static bool operator ==(BrainKey left, BrainKey right) => left.Equals(right);

        /// <summary>Inequality operator.</summary>
        public static bool operator !=(BrainKey left, BrainKey right) => !left.Equals(right);
    }

    /// <summary>
    /// Strongly typed identity key for <typeparamref name="TBrain"/>.
    /// </summary>
    public readonly struct BrainKey<TBrain> : IEquatable<BrainKey<TBrain>> where TBrain : class, IEinherjarBrain
    {
        private readonly string? _wireName;

        /// <summary>Canonical wire identifier used at serialization boundaries.</summary>
        public string WireName => _wireName ?? string.Empty;

        /// <summary>Architecture family of <typeparamref name="TBrain"/>.</summary>
        public readonly EinherjarBrainArchitecture Architecture;

        /// <summary>Concrete CLR type <typeparamref name="TBrain"/>.</summary>
        public Type BrainType => typeof(TBrain);

        /// <summary>True when this key is initialized.</summary>
        public bool IsValid => !string.IsNullOrEmpty(_wireName);

        internal BrainKey(string wireName, EinherjarBrainArchitecture architecture)
        {
            _wireName = wireName;
            Architecture = architecture;
        }

        /// <summary>Converts to an untyped <see cref="BrainKey"/>.</summary>
        public BrainKey ToKey() => new BrainKey(WireName, Architecture, typeof(TBrain));

        /// <summary>Implicitly converts to an untyped <see cref="BrainKey"/>.</summary>
        public static implicit operator BrainKey(BrainKey<TBrain> typed) => typed.ToKey();

        /// <inheritdoc />
        public bool Equals(BrainKey<TBrain> other)
        {
            return string.Equals(WireName, other.WireName, StringComparison.Ordinal)
                && Architecture == other.Architecture;
        }

        /// <inheritdoc />
        public override bool Equals(object? obj) => obj is BrainKey<TBrain> other && Equals(other);

        /// <inheritdoc />
        public override int GetHashCode() => HashCode.Combine(WireName, Architecture, typeof(TBrain));

        /// <inheritdoc />
        public override string ToString() => WireName;

        /// <summary>Equality operator.</summary>
        public static bool operator ==(BrainKey<TBrain> left, BrainKey<TBrain> right) => left.Equals(right);

        /// <summary>Inequality operator.</summary>
        public static bool operator !=(BrainKey<TBrain> left, BrainKey<TBrain> right) => !left.Equals(right);
    }

    /// <summary>
    /// Built-in typed keys for Einherjar's standard brains.
    /// </summary>
    public static class EinherjarBrains
    {
        /// <summary>Typed key for <see cref="GoapEinherjarBrain"/> (<c>einherjar.goap</c>).</summary>
        public static readonly BrainKey<GoapEinherjarBrain> Goap =
            new BrainKey<GoapEinherjarBrain>("einherjar.goap", EinherjarBrainArchitecture.Goap);

        /// <summary>Typed key for <see cref="UtilityEinherjarBrain"/> (<c>einherjar.utility</c>).</summary>
        public static readonly BrainKey<UtilityEinherjarBrain> Utility =
            new BrainKey<UtilityEinherjarBrain>("einherjar.utility", EinherjarBrainArchitecture.Utility);

        /// <summary>Typed key for <see cref="BehaviorTreeEinherjarBrain"/> (<c>einherjar.behaviortree</c>).</summary>
        public static readonly BrainKey<BehaviorTreeEinherjarBrain> BehaviorTree =
            new BrainKey<BehaviorTreeEinherjarBrain>("einherjar.behaviortree", EinherjarBrainArchitecture.BehaviorTree);

        /// <summary>Typed key for <see cref="EinherjarPolicyBrain"/> (<c>einherjar.policy</c>).</summary>
        public static readonly BrainKey<EinherjarPolicyBrain> Policy =
            new BrainKey<EinherjarPolicyBrain>("einherjar.policy", EinherjarBrainArchitecture.Policy);
    }

    /// <summary>
    /// Brain contract consuming zero-allocation <see cref="EinheriObservation"/> snapshots
    /// and emitting deterministic <see cref="TacticalIntent"/> commands.
    /// </summary>
    public interface IEinherjarBrain
    {
        /// <summary>Typed registry key identifying this brain implementation.</summary>
        BrainKey Key { get; }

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
        /// <summary>Typed key identifying this registered brain.</summary>
        public BrainKey Key { get; }

        /// <summary>Canonical wire identifier (<see cref="BrainKey.WireName"/>).</summary>
        public string WireName => Key.WireName;

        /// <summary>Architecture family (<see cref="BrainKey.Architecture"/>).</summary>
        public EinherjarBrainArchitecture Architecture => Key.Architecture;

        /// <summary>Concrete CLR brain type (<see cref="BrainKey.BrainType"/>).</summary>
        public Type? BrainType => Key.BrainType;

        /// <summary>Human-readable summary of the brain's behavior.</summary>
        public string Description { get; }

        /// <summary>Factory constructing a fresh brain instance.</summary>
        public Func<IEinherjarBrain> Factory { get; }

        internal EinherjarBrainDescriptor(
            BrainKey key,
            string description,
            Func<IEinherjarBrain> factory)
        {
            Key = key;
            Description = description ?? string.Empty;
            Factory = factory ?? throw new ArgumentNullException(nameof(factory));
        }
    }

    /// <summary>
    /// Thread-safe typed registry mapping <see cref="BrainKey"/> keys to <see cref="IEinherjarBrain"/> factories.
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
            registry.Register(
                () => new GoapEinherjarBrain(),
                EinherjarBrainArchitecture.Goap,
                EinherjarBrains.Goap.WireName,
                "Bounded A* GOAP tactical brain using EinherjarSpatialTactics.");
            registry.Register(
                () => new UtilityEinherjarBrain(),
                EinherjarBrainArchitecture.Utility,
                EinherjarBrains.Utility.WireName,
                "Response-curve utility scoring brain using EinherjarSpatialTactics.");
            registry.Register(
                () => new BehaviorTreeEinherjarBrain(),
                EinherjarBrainArchitecture.BehaviorTree,
                EinherjarBrains.BehaviorTree.WireName,
                "Compositional behavior-tree tactical brain using EinherjarSpatialTactics.");
            return registry;
        }

        /// <summary>
        /// Registers a strongly typed brain factory and returns its <see cref="BrainKey{TBrain}"/>.
        /// If <paramref name="wireName"/> is omitted, derives deterministic <c>snake_case</c> from <typeparamref name="TBrain"/>.
        /// </summary>
        public BrainKey<TBrain> Register<TBrain>(
            Func<TBrain> factory,
            EinherjarBrainArchitecture architecture = EinherjarBrainArchitecture.Custom,
            string? wireName = null,
            string? description = null) where TBrain : class, IEinherjarBrain
        {
            if (factory == null)
            {
                throw new ArgumentNullException(nameof(factory));
            }

            string resolvedWireName = string.IsNullOrWhiteSpace(wireName)
                ? EinheriAffordanceId.ToSnakeCase(typeof(TBrain).Name)
                : wireName!.Trim();
            if (string.IsNullOrEmpty(resolvedWireName))
            {
                throw new ArgumentException("Resolved brain wire name cannot be empty.", nameof(wireName));
            }

            var typedKey = new BrainKey<TBrain>(resolvedWireName, architecture);
            var descriptor = new EinherjarBrainDescriptor(
                typedKey.ToKey(),
                description ?? string.Empty,
                () => factory());

            lock (_gate)
            {
                if (_entries.TryGetValue(resolvedWireName, out EinherjarBrainDescriptor? existing) &&
                    existing.BrainType != typeof(TBrain))
                {
                    throw new ArgumentException(
                        "A different brain type is already registered under that wire name.",
                        nameof(wireName));
                }
                _entries[resolvedWireName] = descriptor;
            }

            return typedKey;
        }

        /// <summary>
        /// Creates a new strongly typed brain instance for <paramref name="key"/>, throwing if unknown.
        /// </summary>
        public TBrain Create<TBrain>(BrainKey<TBrain> key) where TBrain : class, IEinherjarBrain
        {
            if (!key.IsValid)
            {
                throw new KeyNotFoundException("Brain key is invalid.");
            }

            EinherjarBrainDescriptor? desc;
            lock (_gate)
            {
                _entries.TryGetValue(key.WireName, out desc);
            }

            if (desc == null || desc.Key != key.ToKey())
            {
                if (string.Equals(key.WireName, EinherjarBrains.Policy.WireName, StringComparison.Ordinal))
                {
                    throw new InvalidOperationException(
                        $"Brain '{EinherjarBrains.Policy.WireName}' requires a CompiledPolicy; construct EinherjarPolicyBrain(compiledPolicy) directly or use HamrMode.Policy.");
                }
                throw new KeyNotFoundException($"No Einherjar brain is registered for key '{key.WireName}'.");
            }

            return (TBrain)desc.Factory();
        }

        /// <summary>
        /// Creates a new brain instance for <paramref name="key"/>, throwing if unknown.
        /// </summary>
        public IEinherjarBrain Create(BrainKey key)
        {
            if (!key.IsValid)
            {
                throw new KeyNotFoundException("Brain key is invalid.");
            }

            EinherjarBrainDescriptor? desc;
            lock (_gate)
            {
                _entries.TryGetValue(key.WireName, out desc);
            }

            if (desc == null || desc.Key != key)
            {
                if (string.Equals(key.WireName, EinherjarBrains.Policy.WireName, StringComparison.Ordinal))
                {
                    throw new InvalidOperationException(
                        $"Brain '{EinherjarBrains.Policy.WireName}' requires a CompiledPolicy; construct EinherjarPolicyBrain(compiledPolicy) directly or use HamrMode.Policy.");
                }
                throw new KeyNotFoundException($"No Einherjar brain is registered for key '{key.WireName}'.");
            }

            return desc.Factory();
        }

        /// <summary>
        /// Attempts to look up a descriptor by typed <see cref="BrainKey"/>.
        /// </summary>
        public bool TryGetDescriptor(BrainKey key, out EinherjarBrainDescriptor? descriptor)
        {
            if (!key.IsValid)
            {
                descriptor = null;
                return false;
            }
            lock (_gate)
            {
                if (_entries.TryGetValue(key.WireName, out EinherjarBrainDescriptor? found) && found.Key == key)
                {
                    descriptor = found;
                    return true;
                }
            }
            descriptor = null;
            return false;
        }

        /// <summary>
        /// Resolves a wire name (exact <see cref="BrainKey.WireName"/>, <c>einherjar.&lt;raw&gt;</c>,
        /// or unique architecture name <c>goap</c>/<c>utility</c>/<c>behaviortree</c>) for wire boundaries such as Hamr.
        /// </summary>
        public bool TryResolveWireName(string? wireName, out EinherjarBrainDescriptor? descriptor)
        {
            if (string.IsNullOrWhiteSpace(wireName))
            {
                descriptor = null;
                return false;
            }

            string trimmed = wireName!.Trim();
            lock (_gate)
            {
                if (_entries.TryGetValue(trimmed, out descriptor))
                {
                    return true;
                }

                foreach (EinherjarBrainDescriptor entry in _entries.Values)
                {
                    if (string.Equals(entry.WireName, trimmed, StringComparison.OrdinalIgnoreCase))
                    {
                        descriptor = entry;
                        return true;
                    }
                }

                string prefixed = "einherjar." + trimmed;
                foreach (EinherjarBrainDescriptor entry in _entries.Values)
                {
                    if (string.Equals(entry.WireName, prefixed, StringComparison.OrdinalIgnoreCase))
                    {
                        descriptor = entry;
                        return true;
                    }
                }

                if (TryParseBuiltinArchitecture(trimmed, out EinherjarBrainArchitecture arch))
                {
                    EinherjarBrainDescriptor? match = null;
                    int count = 0;
                    foreach (EinherjarBrainDescriptor entry in _entries.Values)
                    {
                        if (entry.Architecture == arch)
                        {
                            match = entry;
                            count++;
                        }
                    }
                    if (count == 1 && match != null)
                    {
                        descriptor = match;
                        return true;
                    }
                }
            }

            descriptor = null;
            return false;
        }

        /// <summary>
        /// Returns a snapshot of all currently registered brain descriptors sorted by <see cref="EinherjarBrainDescriptor.WireName"/>.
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
                list.Sort((a, b) => string.Compare(a.WireName, b.WireName, StringComparison.Ordinal));
                return list;
            }
        }

        private static bool TryParseBuiltinArchitecture(string raw, out EinherjarBrainArchitecture architecture)
        {
            if (string.Equals(raw, "goap", StringComparison.OrdinalIgnoreCase))
            {
                architecture = EinherjarBrainArchitecture.Goap;
                return true;
            }
            if (string.Equals(raw, "utility", StringComparison.OrdinalIgnoreCase))
            {
                architecture = EinherjarBrainArchitecture.Utility;
                return true;
            }
            if (string.Equals(raw, "behaviortree", StringComparison.OrdinalIgnoreCase))
            {
                architecture = EinherjarBrainArchitecture.BehaviorTree;
                return true;
            }
            architecture = default;
            return false;
        }
    }
}
