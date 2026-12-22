using System;
using System.Collections.Generic;

namespace GameCult.Einherjar
{
    /// <summary>
    /// Canonical Aetherlight/Ghostlight-compatible affordance identifier
    /// (<c>^[a-z][a-z0-9_]{0,47}$</c>) paired with its deterministic FNV-1a 32-bit hash.
    /// </summary>
    public readonly struct EinheriAffordanceId : IEquatable<EinheriAffordanceId>
    {
        /// <summary>Maximum allowed length of a canonical affordance identifier.</summary>
        public const int MaxLength = 48;

        private readonly string? _name;

        /// <summary>Deterministic 32-bit FNV-1a hash of <see cref="Name"/> (0 when empty).</summary>
        public readonly uint Hash;

        /// <summary>Canonical snake_case affordance name (empty string for default).</summary>
        public string Name => _name ?? string.Empty;

        /// <summary>True when no affordance name is set.</summary>
        public bool IsEmpty => string.IsNullOrEmpty(_name);

        /// <summary>Empty default affordance identifier.</summary>
        public static EinheriAffordanceId Empty => default;

        /// <summary>
        /// Initializes an <see cref="EinheriAffordanceId"/>, validating <see cref="IsCanonical"/>.
        /// </summary>
        public EinheriAffordanceId(string name)
        {
            if (!IsCanonical(name))
            {
                throw new ArgumentException(
                    $"Affordance identifier '{name}' must match ^[a-z][a-z0-9_]{{0,47}}$.",
                    nameof(name));
            }
            _name = name;
            Hash = ComputeFnv1a(name);
        }

        /// <summary>
        /// Attempts to construct an <see cref="EinheriAffordanceId"/> without throwing.
        /// </summary>
        public static bool TryCreate(string? name, out EinheriAffordanceId id)
        {
            if (!IsCanonical(name))
            {
                id = default;
                return false;
            }
            id = new EinheriAffordanceId(name!);
            return true;
        }

        /// <summary>
        /// Returns true when <paramref name="name"/> matches the canonical Aetherlight/Ghostlight
        /// grammar <c>^[a-z][a-z0-9_]{0,47}$</c>.
        /// </summary>
        public static bool IsCanonical(string? name)
        {
            if (string.IsNullOrEmpty(name) || name.Length > MaxLength)
            {
                return false;
            }

            char first = name[0];
            if (first < 'a' || first > 'z')
            {
                return false;
            }

            for (int i = 1; i < name.Length; i++)
            {
                char c = name[i];
                bool valid = (c >= 'a' && c <= 'z')
                    || (c >= '0' && c <= '9')
                    || c == '_';
                if (!valid)
                {
                    return false;
                }
            }
            return true;
        }

        /// <summary>
        /// Returns true when <paramref name="name"/> is canonical and is not the reserved <c>"actor"</c> role name.
        /// </summary>
        public static bool IsValidRoleName(string? name)
        {
            return IsCanonical(name) && !string.Equals(name, "actor", StringComparison.Ordinal);
        }

        /// <summary>Computes deterministic 32-bit FNV-1a over ASCII characters.</summary>
        public static uint ComputeFnv1a(string name)
        {
            if (string.IsNullOrEmpty(name))
            {
                return 0u;
            }
            unchecked
            {
                uint hash = 2166136261u;
                for (int i = 0; i < name.Length; i++)
                {
                    hash ^= (byte)name[i];
                    hash *= 16777619u;
                }
                return hash;
            }
        }

        /// <inheritdoc />
        public bool Equals(EinheriAffordanceId other)
            => Hash == other.Hash && string.Equals(Name, other.Name, StringComparison.Ordinal);

        /// <inheritdoc />
        public override bool Equals(object? obj) => obj is EinheriAffordanceId other && Equals(other);

        /// <inheritdoc />
        public override int GetHashCode() => (int)Hash;

        /// <inheritdoc />
        public override string ToString() => Name;

        /// <summary>Equality operator.</summary>
        public static bool operator ==(EinheriAffordanceId left, EinheriAffordanceId right) => left.Equals(right);

        /// <summary>Inequality operator.</summary>
        public static bool operator !=(EinheriAffordanceId left, EinheriAffordanceId right) => !left.Equals(right);
    }

    /// <summary>
    /// Deterministic catalog mapping up to 64 canonical <see cref="EinheriAffordanceId"/> values
    /// into <see cref="ulong"/> bitmask slots (<c>1UL &lt;&lt; slot</c>) for zero-allocation hot-loop checks.
    /// </summary>
    public sealed class EinheriAffordanceCatalog
    {
        /// <summary>Maximum number of slots supported in a 64-bit affordance mask.</summary>
        public const int MaxSlots = 64;

        private readonly object _gate = new object();
        private readonly Dictionary<string, int> _nameToSlot = new Dictionary<string, int>(StringComparer.Ordinal);
        private readonly EinheriAffordanceId[] _slots = new EinheriAffordanceId[MaxSlots];
        private int _count;

        /// <summary>Number of affordances currently registered in this catalog.</summary>
        public int Count
        {
            get
            {
                lock (_gate)
                {
                    return _count;
                }
            }
        }

        /// <summary>
        /// Registers a canonical affordance name and returns its deterministic slot index in [0, 63].
        /// Idempotent for names already registered in this catalog.
        /// </summary>
        public int Register(string name) => Register(new EinheriAffordanceId(name));

        /// <summary>
        /// Registers an <see cref="EinheriAffordanceId"/> and returns its slot index in [0, 63].
        /// </summary>
        public int Register(EinheriAffordanceId id)
        {
            if (id.IsEmpty)
            {
                throw new ArgumentException("Affordance ID cannot be empty.", nameof(id));
            }

            lock (_gate)
            {
                if (_nameToSlot.TryGetValue(id.Name, out int existing))
                {
                    return existing;
                }
                if (_count >= MaxSlots)
                {
                    throw new InvalidOperationException($"Affordance catalog capacity ({MaxSlots}) exceeded.");
                }

                int slot = _count++;
                _slots[slot] = id;
                _nameToSlot[id.Name] = slot;
                return slot;
            }
        }

        /// <summary>Attempts to resolve the slot index for <paramref name="name"/>.</summary>
        public bool TryGetSlot(string? name, out int slot)
        {
            if (string.IsNullOrEmpty(name))
            {
                slot = -1;
                return false;
            }
            lock (_gate)
            {
                return _nameToSlot.TryGetValue(name!, out slot);
            }
        }

        /// <summary>Attempts to resolve the 64-bit mask bit (<c>1UL &lt;&lt; slot</c>) for <paramref name="name"/>.</summary>
        public bool TryGetBit(string? name, out ulong mask)
        {
            if (TryGetSlot(name, out int slot))
            {
                mask = 1UL << slot;
                return true;
            }
            mask = 0UL;
            return false;
        }

        /// <summary>Attempts to look up the canonical name at <paramref name="slot"/>.</summary>
        public bool TryGetName(int slot, out string name)
        {
            lock (_gate)
            {
                if (slot < 0 || slot >= _count)
                {
                    name = string.Empty;
                    return false;
                }
                name = _slots[slot].Name;
                return true;
            }
        }

        /// <summary>Attempts to look up the <see cref="EinheriAffordanceId"/> at <paramref name="slot"/>.</summary>
        public bool TryGetId(int slot, out EinheriAffordanceId id)
        {
            lock (_gate)
            {
                if (slot < 0 || slot >= _count)
                {
                    id = default;
                    return false;
                }
                id = _slots[slot];
                return true;
            }
        }

        /// <summary>Returns true if <paramref name="name"/> is registered in this catalog.</summary>
        public bool Contains(string? name) => TryGetSlot(name, out _);
    }
}
