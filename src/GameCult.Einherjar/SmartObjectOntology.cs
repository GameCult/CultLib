using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace GameCult.Einherjar
{
    /// <summary>
    /// Canonical Aetherlight/Ghostlight-compatible affordance identifier
    /// (<c>^[a-z][a-z0-9_]{0,47}$</c>) paired with its deterministic FNV-1a 32-bit hash.
    /// </summary>
    public readonly struct EinheriAffordanceId : IEquatable<EinheriAffordanceId>
    {
        /// <summary>Maximum allowed length of a canonical affordance verb identifier.</summary>
        public const int MaxVerbLength = 48;

        /// <summary>Maximum allowed length of a canonical role identifier.</summary>
        public const int MaxRoleLength = 32;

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
        /// Initializes an <see cref="EinheriAffordanceId"/>, validating <see cref="IsCanonical"/>
        /// without echoing invalid input in exception messages.
        /// </summary>
        public EinheriAffordanceId(string name)
        {
            if (!IsCanonical(name))
            {
                throw new ArgumentException(
                    "Affordance identifier must match ^[a-z][a-z0-9_]{0,47}$.",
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
        /// verb grammar <c>^[a-z][a-z0-9_]{0,47}$</c>.
        /// </summary>
        public static bool IsCanonical(string? name) => IsAsciiIdentifier(name, MaxVerbLength);

        /// <summary>
        /// Returns true when <paramref name="name"/> matches <c>^[a-z][a-z0-9_]{0,31}$</c>
        /// and is not the reserved <c>"actor"</c> role name.
        /// </summary>
        public static bool IsValidRoleName(string? name)
        {
            return IsAsciiIdentifier(name, MaxRoleLength)
                && !string.Equals(name, "actor", StringComparison.Ordinal);
        }

        /// <summary>
        /// Converts a <c>PascalCase</c> or <c>camelCase</c> identifier into <c>snake_case</c>.
        /// </summary>
        public static string ToSnakeCase(string? name)
        {
            if (string.IsNullOrEmpty(name))
            {
                return string.Empty;
            }

            string value = name!;
            var sb = new StringBuilder(value.Length + 4);
            for (int i = 0; i < value.Length; i++)
            {
                char c = value[i];
                if (char.IsUpper(c))
                {
                    if (i > 0 && value[i - 1] != '_' &&
                        (char.IsLower(value[i - 1]) ||
                         char.IsDigit(value[i - 1]) ||
                         (i + 1 < value.Length && char.IsLower(value[i + 1]))))
                    {
                        sb.Append('_');
                    }
                    sb.Append(char.ToLowerInvariant(c));
                }
                else
                {
                    sb.Append(c);
                }
            }
            return sb.ToString();
        }

        /// <summary>Computes deterministic 32-bit FNV-1a over ASCII characters.</summary>
        public static uint ComputeFnv1a(string? name)
        {
            if (string.IsNullOrEmpty(name))
            {
                return 0u;
            }

            string value = name!;
            unchecked
            {
                uint hash = 2166136261u;
                for (int i = 0; i < value.Length; i++)
                {
                    hash ^= (byte)value[i];
                    hash *= 16777619u;
                }
                return hash;
            }
        }

        private static bool IsAsciiIdentifier(string? name, int maxLength)
        {
            if (string.IsNullOrEmpty(name) || name!.Length > maxLength)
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
    /// Actor tag bitmask for smart-object affordance gating (e.g., keycard, engineer role, faction clearance).
    /// </summary>
    public readonly struct EinheriActorTags : IEquatable<EinheriActorTags>
    {
        /// <summary>Raw 32-bit actor tag mask.</summary>
        public readonly uint Bits;

        /// <summary>Empty tag set.</summary>
        public static EinheriActorTags None => default;

        /// <summary>True when no actor tag bits are set.</summary>
        public bool IsEmpty => Bits == 0u;

        /// <summary>Initializes an <see cref="EinheriActorTags"/> mask from raw bits.</summary>
        public EinheriActorTags(uint bits)
        {
            Bits = bits;
        }

        /// <summary>Returns true when all bits in <paramref name="required"/> are present.</summary>
        public bool HasAll(EinheriActorTags required) => (Bits & required.Bits) == required.Bits;

        /// <summary>Returns true when any bit in <paramref name="mask"/> is present.</summary>
        public bool HasAny(EinheriActorTags mask) => (Bits & mask.Bits) != 0u;

        /// <summary>Combines two actor tag masks.</summary>
        public static EinheriActorTags operator |(EinheriActorTags left, EinheriActorTags right)
            => new EinheriActorTags(left.Bits | right.Bits);

        /// <summary>Intersects two actor tag masks.</summary>
        public static EinheriActorTags operator &(EinheriActorTags left, EinheriActorTags right)
            => new EinheriActorTags(left.Bits & right.Bits);

        /// <inheritdoc />
        public bool Equals(EinheriActorTags other) => Bits == other.Bits;

        /// <inheritdoc />
        public override bool Equals(object? obj) => obj is EinheriActorTags other && Equals(other);

        /// <inheritdoc />
        public override int GetHashCode() => (int)Bits;

        /// <inheritdoc />
        public override string ToString() => $"0x{Bits:X8}";

        /// <summary>Equality operator.</summary>
        public static bool operator ==(EinheriActorTags left, EinheriActorTags right) => left.Bits == right.Bits;

        /// <summary>Inequality operator.</summary>
        public static bool operator !=(EinheriActorTags left, EinheriActorTags right) => left.Bits != right.Bits;
    }

    /// <summary>
    /// World-effect flags implied by a smart object's current SAS+ state.
    /// </summary>
    [Flags]
    public enum SmartObjectWorldEffects : uint
    {
        /// <summary>No world effect.</summary>
        None = 0,

        /// <summary>Blocks actor traversal or navigation paths.</summary>
        BlocksNavigation = 1u << 0,

        /// <summary>Blocks sensor and weapon line of sight.</summary>
        BlocksLineOfSight = 1u << 1,

        /// <summary>Intercepts or blocks projectiles.</summary>
        BlocksProjectiles = 1u << 2,

        /// <summary>Provides tactical cover.</summary>
        ProvidesCover = 1u << 3,

        /// <summary>Exposes nearby actors to environmental or damage hazards.</summary>
        Hazardous = 1u << 4
    }

    /// <summary>
    /// Multi-actor participant role definition attached to a smart-object affordance.
    /// </summary>
    public readonly struct SmartObjectRoleDef : IEquatable<SmartObjectRoleDef>
    {
        private readonly string? _name;

        /// <summary>Deterministic 32-bit FNV-1a hash of <see cref="Name"/>.</summary>
        public readonly uint NameHash;

        /// <summary>Capabilities required of an actor filling this role.</summary>
        public readonly EinheriCapabilities RequiredCapabilities;

        /// <summary>Actor tags required of an actor filling this role.</summary>
        public readonly EinheriActorTags RequiredActorTags;

        /// <summary>Canonical role name (empty for uninitialized default).</summary>
        public string Name => _name ?? string.Empty;

        /// <summary>True when initialized with a valid role name.</summary>
        public bool IsValid => !string.IsNullOrEmpty(_name);

        /// <summary>
        /// Initializes a <see cref="SmartObjectRoleDef"/>, validating <paramref name="name"/>
        /// via <see cref="EinheriAffordanceId.IsValidRoleName"/> without echoing invalid input.
        /// </summary>
        public SmartObjectRoleDef(
            string name,
            EinheriCapabilities requiredCapabilities = EinheriCapabilities.None,
            EinheriActorTags requiredActorTags = default)
        {
            if (!EinheriAffordanceId.IsValidRoleName(name))
            {
                throw new ArgumentException(
                    "Role name must match ^[a-z][a-z0-9_]{0,31}$ and must not be 'actor'.",
                    nameof(name));
            }
            _name = name;
            NameHash = EinheriAffordanceId.ComputeFnv1a(name);
            RequiredCapabilities = requiredCapabilities;
            RequiredActorTags = requiredActorTags;
        }

        /// <inheritdoc />
        public bool Equals(SmartObjectRoleDef other)
        {
            return NameHash == other.NameHash
                && string.Equals(Name, other.Name, StringComparison.Ordinal)
                && RequiredCapabilities == other.RequiredCapabilities
                && RequiredActorTags.Equals(other.RequiredActorTags);
        }

        /// <inheritdoc />
        public override bool Equals(object? obj) => obj is SmartObjectRoleDef other && Equals(other);

        /// <inheritdoc />
        public override int GetHashCode() => HashCode.Combine(NameHash, RequiredCapabilities, RequiredActorTags);

        /// <inheritdoc />
        public override string ToString() => Name;

        /// <summary>Equality operator.</summary>
        public static bool operator ==(SmartObjectRoleDef left, SmartObjectRoleDef right) => left.Equals(right);

        /// <summary>Inequality operator.</summary>
        public static bool operator !=(SmartObjectRoleDef left, SmartObjectRoleDef right) => !left.Equals(right);
    }

    /// <summary>
    /// Compiled bitmask precondition over packed SAS+ state variables of a single archetype.
    /// </summary>
    public readonly struct StatePredicate : IEquatable<StatePredicate>
    {
        /// <summary>Owning ontology identifier.</summary>
        public readonly uint OntologyId;

        /// <summary>Owning archetype identifier within the ontology.</summary>
        public readonly ushort ArchetypeId;

        /// <summary>Bitmask of constrained state-variable fields.</summary>
        public readonly uint Mask;

        /// <summary>Expected packed bit values under <see cref="Mask"/>.</summary>
        public readonly uint Expected;

        /// <summary>True when this predicate imposes no state constraints.</summary>
        public bool IsEmpty => Mask == 0u;

        /// <summary>Unconstrained empty predicate.</summary>
        public static StatePredicate Empty => default;

        internal StatePredicate(uint ontologyId, ushort archetypeId, uint mask, uint expected)
        {
            OntologyId = ontologyId;
            ArchetypeId = archetypeId;
            Mask = mask;
            Expected = expected;
        }

        /// <summary>Returns true when <paramref name="snapshot"/> satisfies this predicate.</summary>
        public bool Matches(SmartObjectSnapshot snapshot)
        {
            if (IsEmpty)
            {
                return true;
            }
            return snapshot.OntologyId == OntologyId
                && snapshot.ArchetypeId == ArchetypeId
                && (snapshot.StateBits & Mask) == Expected;
        }

        /// <summary>
        /// Conjoins two <see cref="StatePredicate"/> constraints, rejecting mismatched ontology/archetype
        /// pairs or conflicting expectations on the same state variable while allowing idempotent <c>a &amp; a</c>.
        /// </summary>
        public static StatePredicate operator &(StatePredicate left, StatePredicate right)
        {
            if (left.IsEmpty)
            {
                return right;
            }
            if (right.IsEmpty)
            {
                return left;
            }
            if (left.OntologyId != right.OntologyId || left.ArchetypeId != right.ArchetypeId)
            {
                throw new ArgumentException("Cannot combine StatePredicates from different ontologies or archetypes.");
            }
            uint overlap = left.Mask & right.Mask;
            if ((left.Expected & overlap) != (right.Expected & overlap))
            {
                throw new ArgumentException("Conflicting StatePredicate expectations on the same state variable.");
            }
            return new StatePredicate(
                left.OntologyId,
                left.ArchetypeId,
                left.Mask | right.Mask,
                left.Expected | right.Expected);
        }

        /// <inheritdoc />
        public bool Equals(StatePredicate other)
            => OntologyId == other.OntologyId && ArchetypeId == other.ArchetypeId && Mask == other.Mask && Expected == other.Expected;

        /// <inheritdoc />
        public override bool Equals(object? obj) => obj is StatePredicate other && Equals(other);

        /// <inheritdoc />
        public override int GetHashCode() => HashCode.Combine(OntologyId, ArchetypeId, Mask, Expected);

        /// <summary>Equality operator.</summary>
        public static bool operator ==(StatePredicate left, StatePredicate right) => left.Equals(right);

        /// <summary>Inequality operator.</summary>
        public static bool operator !=(StatePredicate left, StatePredicate right) => !left.Equals(right);
    }

    /// <summary>
    /// Compiled bitmask state mutation over packed SAS+ state variables of a single archetype.
    /// </summary>
    public readonly struct StateAssignment : IEquatable<StateAssignment>
    {
        /// <summary>Owning ontology identifier.</summary>
        public readonly uint OntologyId;

        /// <summary>Owning archetype identifier within the ontology.</summary>
        public readonly ushort ArchetypeId;

        /// <summary>Bitmask of state-variable fields cleared before applying <see cref="SetValue"/>.</summary>
        public readonly uint ClearMask;

        /// <summary>Packed bits written into the cleared fields.</summary>
        public readonly uint SetValue;

        /// <summary>True when this assignment performs no state changes.</summary>
        public bool IsEmpty => ClearMask == 0u;

        /// <summary>No-op empty assignment.</summary>
        public static StateAssignment Empty => default;

        internal StateAssignment(uint ontologyId, ushort archetypeId, uint clearMask, uint setValue)
        {
            OntologyId = ontologyId;
            ArchetypeId = archetypeId;
            ClearMask = clearMask;
            SetValue = setValue;
        }

        /// <summary>
        /// Combines two <see cref="StateAssignment"/> effects, rejecting mismatched ontology/archetype
        /// pairs or conflicting assignments to the same state variable while allowing idempotent <c>a | a</c>.
        /// </summary>
        public static StateAssignment operator |(StateAssignment left, StateAssignment right)
        {
            if (left.IsEmpty)
            {
                return right;
            }
            if (right.IsEmpty)
            {
                return left;
            }
            if (left.OntologyId != right.OntologyId || left.ArchetypeId != right.ArchetypeId)
            {
                throw new ArgumentException("Cannot combine StateAssignments from different ontologies or archetypes.");
            }
            uint overlap = left.ClearMask & right.ClearMask;
            if ((left.SetValue & overlap) != (right.SetValue & overlap))
            {
                throw new ArgumentException("Conflicting StateAssignment values on the same state variable.");
            }
            return new StateAssignment(
                left.OntologyId,
                left.ArchetypeId,
                left.ClearMask | right.ClearMask,
                left.SetValue | right.SetValue);
        }

        /// <inheritdoc />
        public bool Equals(StateAssignment other)
            => OntologyId == other.OntologyId && ArchetypeId == other.ArchetypeId && ClearMask == other.ClearMask && SetValue == other.SetValue;

        /// <inheritdoc />
        public override bool Equals(object? obj) => obj is StateAssignment other && Equals(other);

        /// <inheritdoc />
        public override int GetHashCode() => HashCode.Combine(OntologyId, ArchetypeId, ClearMask, SetValue);

        /// <summary>Equality operator.</summary>
        public static bool operator ==(StateAssignment left, StateAssignment right) => left.Equals(right);

        /// <summary>Inequality operator.</summary>
        public static bool operator !=(StateAssignment left, StateAssignment right) => !left.Equals(right);
    }

    /// <summary>
    /// Compact 12-byte packed SAS+ state snapshot of a smart-object contact.
    /// </summary>
    public readonly struct SmartObjectSnapshot : IEquatable<SmartObjectSnapshot>
    {
        /// <summary>Owning <see cref="SmartObjectOntology.OntologyId"/>.</summary>
        public readonly uint OntologyId;

        /// <summary>Owning archetype identifier within the ontology, or 0 if none.</summary>
        public readonly ushort ArchetypeId;

        /// <summary>Packed SAS+ ordinal state bits.</summary>
        public readonly uint StateBits;

        /// <summary>True when this snapshot references an archetype.</summary>
        public bool HasArchetype => ArchetypeId != 0;

        /// <summary>Empty snapshot with no archetype.</summary>
        public static SmartObjectSnapshot Empty => default;

        internal SmartObjectSnapshot(uint ontologyId, ushort archetypeId, uint stateBits)
        {
            OntologyId = ontologyId;
            ArchetypeId = archetypeId;
            StateBits = stateBits;
        }

        /// <summary>
        /// Returns an updated snapshot with <paramref name="delta"/> applied without heap allocation.
        /// </summary>
        public SmartObjectSnapshot With(StateAssignment delta)
        {
            if (delta.IsEmpty)
            {
                return this;
            }
            if (!HasArchetype || delta.OntologyId != OntologyId || delta.ArchetypeId != ArchetypeId)
            {
                throw new ArgumentException("StateAssignment does not match this snapshot's ontology or archetype.", nameof(delta));
            }
            return new SmartObjectSnapshot(OntologyId, ArchetypeId, (StateBits & ~delta.ClearMask) | delta.SetValue);
        }

        /// <inheritdoc />
        public bool Equals(SmartObjectSnapshot other)
            => OntologyId == other.OntologyId && ArchetypeId == other.ArchetypeId && StateBits == other.StateBits;

        /// <inheritdoc />
        public override bool Equals(object? obj) => obj is SmartObjectSnapshot other && Equals(other);

        /// <inheritdoc />
        public override int GetHashCode() => HashCode.Combine(OntologyId, ArchetypeId, StateBits);

        /// <summary>Equality operator.</summary>
        public static bool operator ==(SmartObjectSnapshot left, SmartObjectSnapshot right) => left.Equals(right);

        /// <summary>Inequality operator.</summary>
        public static bool operator !=(SmartObjectSnapshot left, SmartObjectSnapshot right) => !left.Equals(right);
    }

    /// <summary>
    /// Typed handle referencing a registered affordance within a <see cref="SmartObjectOntology"/>.
    /// </summary>
    public readonly struct AffordanceHandle : IEquatable<AffordanceHandle>
    {
        /// <summary>Owning <see cref="SmartObjectOntology.OntologyId"/>.</summary>
        public readonly uint OntologyId;

        /// <summary>Owning archetype identifier within the ontology.</summary>
        public readonly ushort ArchetypeId;

        /// <summary>1-based global affordance index within the ontology (0 is invalid).</summary>
        public readonly ushort AffordanceIndex;

        /// <summary>True when this handle points to a valid ontology affordance.</summary>
        public bool IsValid => OntologyId != 0u && AffordanceIndex > 0;

        /// <summary>Invalid default handle.</summary>
        public static AffordanceHandle Invalid => default;

        internal AffordanceHandle(uint ontologyId, ushort archetypeId, ushort affordanceIndex)
        {
            OntologyId = ontologyId;
            ArchetypeId = archetypeId;
            AffordanceIndex = affordanceIndex;
        }

        /// <inheritdoc />
        public bool Equals(AffordanceHandle other)
            => OntologyId == other.OntologyId && ArchetypeId == other.ArchetypeId && AffordanceIndex == other.AffordanceIndex;

        /// <inheritdoc />
        public override bool Equals(object? obj) => obj is AffordanceHandle other && Equals(other);

        /// <inheritdoc />
        public override int GetHashCode() => HashCode.Combine(OntologyId, ArchetypeId, AffordanceIndex);

        /// <summary>Equality operator.</summary>
        public static bool operator ==(AffordanceHandle left, AffordanceHandle right) => left.Equals(right);

        /// <summary>Inequality operator.</summary>
        public static bool operator !=(AffordanceHandle left, AffordanceHandle right) => !left.Equals(right);
    }

    /// <summary>
    /// Strongly typed handle referencing a <typeparamref name="TVerb"/> affordance within a <see cref="SmartObjectOntology"/>.
    /// </summary>
    public readonly struct AffordanceHandle<TVerb> : IEquatable<AffordanceHandle<TVerb>> where TVerb : struct, Enum
    {
        /// <summary>Owning <see cref="SmartObjectOntology.OntologyId"/>.</summary>
        public readonly uint OntologyId;

        /// <summary>Owning archetype identifier within the ontology.</summary>
        public readonly ushort ArchetypeId;

        /// <summary>1-based global affordance index within the ontology (0 is invalid).</summary>
        public readonly ushort AffordanceIndex;

        /// <summary>Strongly typed enum verb represented by this handle.</summary>
        public readonly TVerb Verb;

        /// <summary>True when this handle points to a valid ontology affordance.</summary>
        public bool IsValid => OntologyId != 0u && AffordanceIndex > 0;

        internal AffordanceHandle(uint ontologyId, ushort archetypeId, ushort affordanceIndex, TVerb verb)
        {
            OntologyId = ontologyId;
            ArchetypeId = archetypeId;
            AffordanceIndex = affordanceIndex;
            Verb = verb;
        }

        /// <summary>Converts to an untyped <see cref="AffordanceHandle"/>.</summary>
        public AffordanceHandle ToHandle() => new AffordanceHandle(OntologyId, ArchetypeId, AffordanceIndex);

        /// <summary>Implicitly converts to an untyped <see cref="AffordanceHandle"/>.</summary>
        public static implicit operator AffordanceHandle(AffordanceHandle<TVerb> typed) => typed.ToHandle();

        /// <inheritdoc />
        public bool Equals(AffordanceHandle<TVerb> other)
        {
            return OntologyId == other.OntologyId
                && ArchetypeId == other.ArchetypeId
                && AffordanceIndex == other.AffordanceIndex
                && EqualityComparer<TVerb>.Default.Equals(Verb, other.Verb);
        }

        /// <inheritdoc />
        public override bool Equals(object? obj) => obj is AffordanceHandle<TVerb> other && Equals(other);

        /// <inheritdoc />
        public override int GetHashCode() => HashCode.Combine(OntologyId, ArchetypeId, AffordanceIndex, Verb);

        /// <summary>Equality operator.</summary>
        public static bool operator ==(AffordanceHandle<TVerb> left, AffordanceHandle<TVerb> right) => left.Equals(right);

        /// <summary>Inequality operator.</summary>
        public static bool operator !=(AffordanceHandle<TVerb> left, AffordanceHandle<TVerb> right) => !left.Equals(right);
    }

    /// <summary>
    /// SAS+ multi-valued state variable packed by ordinal index (<c>0..N-1</c>) into an archetype's 32-bit state word.
    /// </summary>
    public sealed class StateVar<TEnum> where TEnum : struct, Enum
    {
        private readonly ulong[] _rawValues;
        private readonly TEnum[] _enumValues;

        /// <summary>Owning ontology identifier.</summary>
        public uint OntologyId { get; }

        /// <summary>Owning archetype identifier.</summary>
        public ushort ArchetypeId { get; }

        /// <summary>Starting bit offset within the archetype's 32-bit state word.</summary>
        public int BitOffset { get; }

        /// <summary>Number of packed bits (<c>ceil(log2(N))</c>).</summary>
        public int BitWidth { get; }

        /// <summary>Bitmask covering this variable's bits in the 32-bit state word.</summary>
        public uint FieldMask { get; }

        /// <summary>Number of distinct enum values in this variable.</summary>
        public int ValueCount => _rawValues.Length;

        internal StateVar(
            uint ontologyId,
            ushort archetypeId,
            int bitOffset,
            int bitWidth,
            uint fieldMask,
            ulong[] rawValues,
            TEnum[] enumValues)
        {
            OntologyId = ontologyId;
            ArchetypeId = archetypeId;
            BitOffset = bitOffset;
            BitWidth = bitWidth;
            FieldMask = fieldMask;
            _rawValues = rawValues;
            _enumValues = enumValues;
        }

        /// <summary>Builds a <see cref="StatePredicate"/> requiring this variable to equal <paramref name="value"/>.</summary>
        public StatePredicate Is(TEnum value)
        {
            int ordinal = ResolveOrdinal(value);
            return new StatePredicate(OntologyId, ArchetypeId, FieldMask, (uint)ordinal << BitOffset);
        }

        /// <summary>Builds a <see cref="StateAssignment"/> setting this variable to <paramref name="value"/>.</summary>
        public StateAssignment Set(TEnum value)
        {
            int ordinal = ResolveOrdinal(value);
            return new StateAssignment(OntologyId, ArchetypeId, FieldMask, (uint)ordinal << BitOffset);
        }

        /// <summary>Reads the current enum value of this variable from <paramref name="snapshot"/>.</summary>
        public TEnum Read(SmartObjectSnapshot snapshot)
        {
            if (!snapshot.HasArchetype || snapshot.OntologyId != OntologyId || snapshot.ArchetypeId != ArchetypeId)
            {
                throw new ArgumentException("Snapshot does not match this state variable's ontology or archetype.", nameof(snapshot));
            }
            uint ordinal = (snapshot.StateBits & FieldMask) >> BitOffset;
            if (ordinal >= (uint)_enumValues.Length)
            {
                throw new ArgumentOutOfRangeException(nameof(snapshot), "Snapshot carries an out-of-range ordinal for this state variable.");
            }
            return _enumValues[ordinal];
        }

        private int ResolveOrdinal(TEnum value)
        {
            ulong raw = ToRawBits(value);
            for (int i = 0; i < _rawValues.Length; i++)
            {
                if (_rawValues[i] == raw)
                {
                    return i;
                }
            }
            throw new ArgumentException("Value is not a defined member of the state variable enum.", nameof(value));
        }

        internal static ulong ToRawBits(TEnum value)
        {
            Type underlying = Enum.GetUnderlyingType(typeof(TEnum));
            if (underlying == typeof(ulong))
            {
                return Convert.ToUInt64(value, CultureInfo.InvariantCulture);
            }
            return unchecked((ulong)Convert.ToInt64(value, CultureInfo.InvariantCulture));
        }
    }

    /// <summary>
    /// Builder handle for a smart-object archetype with typed affordance verbs <typeparamref name="TVerb"/>.
    /// </summary>
    public sealed class SmartObjectArchetype<TVerb> where TVerb : struct, Enum
    {
        private readonly SmartObjectOntologyBuilder _builder;
        private readonly SmartObjectOntologyBuilder.ArchetypeDraft _draft;

        /// <summary>Owning ontology identifier.</summary>
        public uint OntologyId => _builder.OntologyId;

        /// <summary>Archetype identifier within the ontology.</summary>
        public ushort ArchetypeId => _draft.ArchetypeId;

        /// <summary>Nominal interaction range in world units.</summary>
        public float InteractionRange => _draft.InteractionRange;

        internal SmartObjectArchetype(
            SmartObjectOntologyBuilder builder,
            SmartObjectOntologyBuilder.ArchetypeDraft draft)
        {
            _builder = builder;
            _draft = draft;
        }

        /// <summary>
        /// Adds a SAS+ multi-valued state variable enum to this archetype, packed by ordinal index.
        /// </summary>
        public StateVar<TEnum> AddStateVar<TEnum>() where TEnum : struct, Enum
        {
            _builder.EnsureNotBuilt();

            Type enumType = typeof(TEnum);
            if (enumType.IsDefined(typeof(FlagsAttribute), false))
            {
                throw new ArgumentException("Flags enums are not supported as SAS+ state variables.", nameof(TEnum));
            }

            Array rawArray = Enum.GetValues(enumType);
            int count = rawArray.Length;
            if (count < 2)
            {
                throw new ArgumentException("SAS+ state variable enum must define at least 2 values.", nameof(TEnum));
            }

            var enumValues = new TEnum[count];
            var rawValues = new ulong[count];
            var valueNames = new string[count];
            for (int i = 0; i < count; i++)
            {
                TEnum member = (TEnum)rawArray.GetValue(i)!;
                ulong bits = StateVar<TEnum>.ToRawBits(member);
                for (int j = 0; j < i; j++)
                {
                    if (rawValues[j] == bits)
                    {
                        throw new ArgumentException("SAS+ state variable enum must not contain duplicate underlying values.", nameof(TEnum));
                    }
                }
                enumValues[i] = member;
                rawValues[i] = bits;
                valueNames[i] = EinheriAffordanceId.ToSnakeCase(member.ToString());
            }

            int width = 0;
            int maxOrdinal = count - 1;
            while (maxOrdinal > 0)
            {
                width++;
                maxOrdinal >>= 1;
            }

            if (_draft.BitOffset + width > 32)
            {
                throw new InvalidOperationException("Archetype packed state variables exceed 32-bit capacity.");
            }

            int offset = _draft.BitOffset;
            uint fieldMask = ((1u << width) - 1u) << offset;
            _draft.BitOffset += width;

            string varSnake = EinheriAffordanceId.ToSnakeCase(enumType.Name);
            _draft.StateVars.Add(new SmartObjectOntology.StateVarDef(varSnake, offset, fieldMask, valueNames));

            return new StateVar<TEnum>(
                _builder.OntologyId,
                _draft.ArchetypeId,
                offset,
                width,
                fieldMask,
                rawValues,
                enumValues);
        }

        /// <summary>
        /// Registers a world-effect implication rule whenever <paramref name="predicate"/> matches this archetype's state.
        /// </summary>
        public SmartObjectArchetype<TVerb> When(StatePredicate predicate, SmartObjectWorldEffects implies)
        {
            _builder.EnsureNotBuilt();
            if (!predicate.IsEmpty && (predicate.OntologyId != OntologyId || predicate.ArchetypeId != ArchetypeId))
            {
                throw new ArgumentException("StatePredicate does not belong to this ontology or archetype.", nameof(predicate));
            }
            _draft.EffectRules.Add(new SmartObjectOntology.EffectRule(predicate.Mask, predicate.Expected, implies));
            return this;
        }

        /// <summary>
        /// Registers an affordance verb on this archetype, auto-deriving its canonical <c>snake_case</c> wire name.
        /// </summary>
        public AffordanceHandle<TVerb> AddAffordance(
            TVerb verb,
            StatePredicate when = default,
            StateAssignment then = default,
            EinheriCapabilities requiredCapabilities = EinheriCapabilities.InteractObjective,
            EinheriActorTags requiredActorTags = default,
            float cost = 1.0f,
            SmartObjectRoleDef[]? roles = null)
        {
            _builder.EnsureNotBuilt();

            if (!when.IsEmpty && (when.OntologyId != OntologyId || when.ArchetypeId != ArchetypeId))
            {
                throw new ArgumentException("Precondition StatePredicate does not belong to this ontology or archetype.", nameof(when));
            }
            if (!then.IsEmpty && (then.OntologyId != OntologyId || then.ArchetypeId != ArchetypeId))
            {
                throw new ArgumentException("Effect StateAssignment does not belong to this ontology or archetype.", nameof(then));
            }
            if (float.IsNaN(cost) || float.IsInfinity(cost) || cost < 0f)
            {
                throw new ArgumentOutOfRangeException(nameof(cost), "Affordance cost must be finite and non-negative.");
            }

            string wireName = EinheriAffordanceId.ToSnakeCase(verb.ToString());
            var id = new EinheriAffordanceId(wireName);

            SmartObjectRoleDef[] copiedRoles;
            if (roles == null || roles.Length == 0)
            {
                copiedRoles = Array.Empty<SmartObjectRoleDef>();
            }
            else
            {
                copiedRoles = new SmartObjectRoleDef[roles.Length];
                for (int i = 0; i < roles.Length; i++)
                {
                    if (!roles[i].IsValid)
                    {
                        throw new ArgumentException("Affordance role definition must be initialized with a valid role name.", nameof(roles));
                    }
                    for (int j = 0; j < i; j++)
                    {
                        if (string.Equals(roles[j].Name, roles[i].Name, StringComparison.Ordinal))
                        {
                            throw new ArgumentException("Duplicate role name within the same affordance.", nameof(roles));
                        }
                    }
                    copiedRoles[i] = roles[i];
                }
            }

            ushort affordanceIndex = _builder.AddGlobalAffordance(
                _draft,
                id,
                when.Mask,
                when.Expected,
                then.ClearMask,
                then.SetValue,
                requiredCapabilities,
                requiredActorTags,
                cost,
                copiedRoles);

            return new AffordanceHandle<TVerb>(OntologyId, ArchetypeId, affordanceIndex, verb);
        }

        /// <summary>
        /// Materializes an initial <see cref="SmartObjectSnapshot"/> after <see cref="SmartObjectOntologyBuilder.Build"/>.
        /// Omitted state variables default to ordinal <c>0</c>.
        /// </summary>
        public SmartObjectSnapshot Snapshot(StateAssignment initial = default)
        {
            if (!_builder.IsBuilt)
            {
                throw new InvalidOperationException("Cannot create a SmartObjectSnapshot before SmartObjectOntologyBuilder.Build() is called.");
            }
            if (!initial.IsEmpty && (initial.OntologyId != OntologyId || initial.ArchetypeId != ArchetypeId))
            {
                throw new ArgumentException("Initial StateAssignment does not belong to this ontology or archetype.", nameof(initial));
            }
            uint bits = initial.IsEmpty ? 0u : (initial.SetValue & initial.ClearMask);
            return new SmartObjectSnapshot(OntologyId, ArchetypeId, bits);
        }
    }

    /// <summary>
    /// Mutable builder used during cold-path setup to define SAS+ smart-object archetypes,
    /// world-effect rules, and affordances before freezing an immutable <see cref="SmartObjectOntology"/>.
    /// </summary>
    public sealed class SmartObjectOntologyBuilder
    {
        /// <summary>Maximum number of global affordances supported per ontology.</summary>
        public const int MaxGlobalAffordances = 64;

        private static int _nextOntologyId;

        private readonly List<ArchetypeDraft> _archetypes = new List<ArchetypeDraft>();
        private readonly List<SmartObjectOntology.AffordanceDef> _affordances = new List<SmartObjectOntology.AffordanceDef>();
        private bool _isBuilt;

        /// <summary>Unique non-zero ontology identifier minted for this builder.</summary>
        public uint OntologyId { get; }

        internal bool IsBuilt => _isBuilt;

        /// <summary>
        /// Initializes a new <see cref="SmartObjectOntologyBuilder"/> and mints a unique non-zero <see cref="OntologyId"/>.
        /// </summary>
        public SmartObjectOntologyBuilder()
        {
            uint id;
            do
            {
                id = unchecked((uint)Interlocked.Increment(ref _nextOntologyId));
            } while (id == 0u);
            OntologyId = id;
        }

        internal void EnsureNotBuilt()
        {
            if (_isBuilt)
            {
                throw new InvalidOperationException("SmartObjectOntologyBuilder has already been built and is frozen.");
            }
        }

        /// <summary>
        /// Defines a new smart-object archetype keyed by affordance verb enum <typeparamref name="TVerb"/>.
        /// </summary>
        public SmartObjectArchetype<TVerb> DefineArchetype<TVerb>(float interactionRange = 0f) where TVerb : struct, Enum
        {
            EnsureNotBuilt();
            if (float.IsNaN(interactionRange) || float.IsInfinity(interactionRange) || interactionRange < 0f)
            {
                throw new ArgumentOutOfRangeException(nameof(interactionRange), "Interaction range must be finite and non-negative.");
            }
            if (_archetypes.Count >= ushort.MaxValue)
            {
                throw new InvalidOperationException("Maximum number of archetypes per ontology exceeded.");
            }

            ushort archetypeId = (ushort)(_archetypes.Count + 1);
            var draft = new ArchetypeDraft(archetypeId, typeof(TVerb).Name, interactionRange);
            _archetypes.Add(draft);
            return new SmartObjectArchetype<TVerb>(this, draft);
        }

        internal ushort AddGlobalAffordance(
            ArchetypeDraft draft,
            EinheriAffordanceId id,
            uint whenMask,
            uint whenExpected,
            uint thenClearMask,
            uint thenSetValue,
            EinheriCapabilities requiredCapabilities,
            EinheriActorTags requiredActorTags,
            float cost,
            SmartObjectRoleDef[] roles)
        {
            if (_affordances.Count >= MaxGlobalAffordances)
            {
                throw new InvalidOperationException($"Global affordance limit ({MaxGlobalAffordances}) exceeded.");
            }

            ushort index = (ushort)(_affordances.Count + 1);
            var handle = new AffordanceHandle(OntologyId, draft.ArchetypeId, index);
            var def = new SmartObjectOntology.AffordanceDef(
                handle,
                id,
                whenMask,
                whenExpected,
                thenClearMask,
                thenSetValue,
                requiredCapabilities,
                requiredActorTags,
                cost,
                roles);

            _affordances.Add(def);
            draft.AffordanceIndices.Add(index - 1);
            return index;
        }

        /// <summary>
        /// Freezes this builder and produces an immutable <see cref="SmartObjectOntology"/>,
        /// validating global affordance wire-name uniqueness across all archetypes.
        /// </summary>
        public SmartObjectOntology Build()
        {
            EnsureNotBuilt();

            if (_affordances.Count > MaxGlobalAffordances)
            {
                throw new InvalidOperationException($"Global affordance limit ({MaxGlobalAffordances}) exceeded.");
            }

            var wireNameToHandle = new Dictionary<string, AffordanceHandle>(_affordances.Count, StringComparer.Ordinal);
            for (int i = 0; i < _affordances.Count; i++)
            {
                SmartObjectOntology.AffordanceDef aff = _affordances[i];
                if (wireNameToHandle.ContainsKey(aff.Id.Name))
                {
                    throw new InvalidOperationException("Duplicate affordance wire name across ontology archetypes.");
                }
                wireNameToHandle.Add(aff.Id.Name, aff.Handle);
            }

            var compiledArchetypes = new SmartObjectOntology.ArchetypeDef[_archetypes.Count];
            for (int i = 0; i < _archetypes.Count; i++)
            {
                ArchetypeDraft d = _archetypes[i];
                compiledArchetypes[i] = new SmartObjectOntology.ArchetypeDef(
                    d.ArchetypeId,
                    d.Name,
                    d.InteractionRange,
                    d.StateVars.ToArray(),
                    d.EffectRules.ToArray(),
                    d.AffordanceIndices.ToArray());
            }

            _isBuilt = true;
            return new SmartObjectOntology(
                OntologyId,
                compiledArchetypes,
                _affordances.ToArray(),
                wireNameToHandle);
        }

        internal sealed class ArchetypeDraft
        {
            public readonly ushort ArchetypeId;
            public readonly string Name;
            public readonly float InteractionRange;
            public readonly List<SmartObjectOntology.StateVarDef> StateVars = new List<SmartObjectOntology.StateVarDef>();
            public readonly List<SmartObjectOntology.EffectRule> EffectRules = new List<SmartObjectOntology.EffectRule>();
            public readonly List<int> AffordanceIndices = new List<int>();
            public int BitOffset;

            public ArchetypeDraft(ushort archetypeId, string name, float interactionRange)
            {
                ArchetypeId = archetypeId;
                Name = name;
                InteractionRange = interactionRange;
            }
        }
    }

    /// <summary>
    /// Immutable compiled SAS+ smart-object ontology providing zero-allocation world-effect queries,
    /// affordance precondition gating, and bounded stack-allocated causal planning.
    /// </summary>
    public sealed class SmartObjectOntology
    {
        private const int MaxPlanNodes = 64;
        private const int MaxPlanDepth = 16;

        private readonly ArchetypeDef[] _archetypes;
        private readonly AffordanceDef[] _affordances;
        private readonly Dictionary<string, AffordanceHandle> _wireNameToHandle;

        /// <summary>Unique non-zero identifier of this ontology.</summary>
        public uint OntologyId { get; }

        /// <summary>Number of archetypes registered in this ontology.</summary>
        public int ArchetypeCount => _archetypes.Length;

        /// <summary>Number of global affordances registered in this ontology.</summary>
        public int AffordanceCount => _affordances.Length;

        internal SmartObjectOntology(
            uint ontologyId,
            ArchetypeDef[] archetypes,
            AffordanceDef[] affordances,
            Dictionary<string, AffordanceHandle> wireNameToHandle)
        {
            OntologyId = ontologyId;
            _archetypes = archetypes;
            _affordances = affordances;
            _wireNameToHandle = wireNameToHandle;
        }

        /// <summary>
        /// Computes the bitwise OR of all world-effect rules matching <paramref name="snap"/>.
        /// Returns <see cref="SmartObjectWorldEffects.None"/> when <paramref name="snap"/> has no archetype.
        /// </summary>
        public SmartObjectWorldEffects GetWorldEffects(SmartObjectSnapshot snap)
        {
            if (!snap.HasArchetype)
            {
                return SmartObjectWorldEffects.None;
            }
            ArchetypeDef arch = ValidateSnapshotArchetype(snap);
            return EvaluateWorldEffects(arch, snap.StateBits);
        }

        /// <summary>
        /// Evaluates whether an actor with <paramref name="caps"/> and <paramref name="tags"/>
        /// can currently execute <paramref name="handle"/> on <paramref name="snap"/>.
        /// </summary>
        public bool CanExecute(
            SmartObjectSnapshot snap,
            AffordanceHandle handle,
            EinheriCapabilities caps,
            EinheriActorTags tags,
            out EinheriFailureReason reason)
        {
            if (!snap.HasArchetype ||
                !handle.IsValid ||
                snap.OntologyId != OntologyId ||
                handle.OntologyId != OntologyId ||
                snap.ArchetypeId != handle.ArchetypeId ||
                snap.ArchetypeId > _archetypes.Length ||
                handle.AffordanceIndex > _affordances.Length)
            {
                reason = EinheriFailureReason.InvalidTarget;
                return false;
            }

            ref readonly AffordanceDef aff = ref _affordances[handle.AffordanceIndex - 1];
            if ((caps & aff.RequiredCapabilities) != aff.RequiredCapabilities)
            {
                reason = EinheriFailureReason.UnsupportedCapability;
                return false;
            }
            if (!tags.HasAll(aff.RequiredActorTags))
            {
                reason = EinheriFailureReason.PreconditionNotMet;
                return false;
            }
            if ((snap.StateBits & aff.WhenMask) != aff.WhenExpected)
            {
                reason = EinheriFailureReason.PreconditionNotMet;
                return false;
            }

            reason = EinheriFailureReason.None;
            return true;
        }

        /// <summary>Returns the interaction range configured for <paramref name="snap"/>'s archetype.</summary>
        public float GetInteractionRange(SmartObjectSnapshot snap)
        {
            if (!snap.HasArchetype)
            {
                return 0f;
            }
            return ValidateSnapshotArchetype(snap).InteractionRange;
        }

        /// <summary>Returns the archetype name for <paramref name="archetypeId"/>.</summary>
        public string GetArchetypeName(ushort archetypeId)
        {
            if (archetypeId == 0 || archetypeId > _archetypes.Length)
            {
                throw new ArgumentOutOfRangeException(nameof(archetypeId), "Unknown archetype identifier.");
            }
            return _archetypes[archetypeId - 1].Name;
        }

        /// <summary>Resolves a canonical <c>snake_case</c> affordance wire name to its <see cref="AffordanceHandle"/>.</summary>
        public bool TryResolveAffordanceWireName(string? wireName, out AffordanceHandle handle)
        {
            if (string.IsNullOrEmpty(wireName))
            {
                handle = default;
                return false;
            }
            return _wireNameToHandle.TryGetValue(wireName!, out handle);
        }

        /// <summary>Resolves an <see cref="AffordanceHandle"/> back to its canonical <c>snake_case</c> wire name.</summary>
        public bool TryGetAffordanceWireName(AffordanceHandle handle, out string wireName)
        {
            if (!handle.IsValid || handle.OntologyId != OntologyId || handle.AffordanceIndex > _affordances.Length)
            {
                wireName = string.Empty;
                return false;
            }
            wireName = _affordances[handle.AffordanceIndex - 1].Id.Name;
            return true;
        }

        internal bool ContainsAffordance(AffordanceHandle handle)
        {
            if (!handle.IsValid ||
                handle.OntologyId != OntologyId ||
                handle.AffordanceIndex > _affordances.Length)
            {
                return false;
            }
            return _affordances[handle.AffordanceIndex - 1].Handle == handle;
        }

        /// <summary>Returns the role definitions attached to <paramref name="handle"/>.</summary>
        public bool TryGetAffordanceRoles(AffordanceHandle handle, out ReadOnlySpan<SmartObjectRoleDef> roles)
        {
            if (!handle.IsValid || handle.OntologyId != OntologyId || handle.AffordanceIndex > _affordances.Length)
            {
                roles = ReadOnlySpan<SmartObjectRoleDef>.Empty;
                return false;
            }
            roles = _affordances[handle.AffordanceIndex - 1].Roles;
            return true;
        }

        /// <summary>
        /// Computes a canonical 64-character lowercase SHA-256 hex digest over the immutable SAS+ schema
        /// (archetypes, state variables, effect rules, affordances, and roles), excluding process-local
        /// <see cref="OntologyId"/>.
        /// </summary>
        public string ComputeCanonicalDigest()
        {
            using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            hasher.AppendData(Encoding.ASCII.GetBytes("einherjar.ontology.v1\0"));

            WriteUInt32(hasher, (uint)_archetypes.Length);
            for (int i = 0; i < _archetypes.Length; i++)
            {
                ArchetypeDef arch = _archetypes[i];
                WriteUInt16(hasher, arch.ArchetypeId);
                WriteString(hasher, arch.Name);
                WriteInt32(hasher, BitConverter.SingleToInt32Bits(arch.InteractionRange == 0f ? 0f : arch.InteractionRange));

                WriteUInt32(hasher, (uint)arch.StateVars.Length);
                for (int j = 0; j < arch.StateVars.Length; j++)
                {
                    ref readonly StateVarDef sv = ref arch.StateVars[j];
                    WriteString(hasher, sv.VarName);
                    WriteInt32(hasher, sv.BitOffset);
                    WriteUInt32(hasher, sv.Mask);
                    WriteUInt32(hasher, (uint)sv.ValueNames.Length);
                    for (int k = 0; k < sv.ValueNames.Length; k++)
                    {
                        WriteString(hasher, sv.ValueNames[k]);
                    }
                }

                WriteUInt32(hasher, (uint)arch.EffectRules.Length);
                for (int j = 0; j < arch.EffectRules.Length; j++)
                {
                    ref readonly EffectRule er = ref arch.EffectRules[j];
                    WriteUInt32(hasher, er.Mask);
                    WriteUInt32(hasher, er.Expected);
                    WriteUInt32(hasher, (uint)er.Implies);
                }

                WriteUInt32(hasher, (uint)arch.AffordanceIndices.Length);
                for (int j = 0; j < arch.AffordanceIndices.Length; j++)
                {
                    WriteInt32(hasher, arch.AffordanceIndices[j]);
                }
            }

            WriteUInt32(hasher, (uint)_affordances.Length);
            for (int i = 0; i < _affordances.Length; i++)
            {
                ref readonly AffordanceDef aff = ref _affordances[i];
                WriteUInt16(hasher, aff.Handle.ArchetypeId);
                WriteUInt16(hasher, aff.Handle.AffordanceIndex);
                WriteString(hasher, aff.Id.Name);
                WriteUInt32(hasher, aff.WhenMask);
                WriteUInt32(hasher, aff.WhenExpected);
                WriteUInt32(hasher, aff.ThenClearMask);
                WriteUInt32(hasher, aff.ThenSetValue);
                WriteUInt32(hasher, (uint)aff.RequiredCapabilities);
                WriteUInt32(hasher, aff.RequiredActorTags.Bits);
                WriteInt32(hasher, BitConverter.SingleToInt32Bits(aff.Cost == 0f ? 0f : aff.Cost));

                WriteUInt32(hasher, (uint)aff.Roles.Length);
                for (int j = 0; j < aff.Roles.Length; j++)
                {
                    ref readonly SmartObjectRoleDef role = ref aff.Roles[j];
                    WriteString(hasher, role.Name);
                    WriteUInt32(hasher, (uint)role.RequiredCapabilities);
                    WriteUInt32(hasher, role.RequiredActorTags.Bits);
                }
            }

            byte[] hash = hasher.GetHashAndReset();
            var sb = new StringBuilder(64);
            for (int i = 0; i < hash.Length; i++)
            {
                sb.Append(hash[i].ToString("x2", CultureInfo.InvariantCulture));
            }
            return sb.ToString();
        }

        private static void WriteUInt16(IncrementalHash hasher, ushort value)
        {
            Span<byte> buf = stackalloc byte[2];
            BinaryPrimitives.WriteUInt16LittleEndian(buf, value);
            hasher.AppendData(buf);
        }

        private static void WriteUInt32(IncrementalHash hasher, uint value)
        {
            Span<byte> buf = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32LittleEndian(buf, value);
            hasher.AppendData(buf);
        }

        private static void WriteInt32(IncrementalHash hasher, int value)
        {
            Span<byte> buf = stackalloc byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(buf, value);
            hasher.AppendData(buf);
        }

        private static void WriteString(IncrementalHash hasher, string value)
        {
            byte[] utf8 = Encoding.UTF8.GetBytes(value ?? string.Empty);
            WriteUInt32(hasher, (uint)utf8.Length);
            if (utf8.Length > 0)
            {
                hasher.AppendData(utf8);
            }
        }

        /// <summary>Appends all active <c>var=state</c> labels for <paramref name="snap"/> into <paramref name="destination"/>.</summary>
        public void GetActiveStateNames(SmartObjectSnapshot snap, List<string> destination)
        {
            if (destination == null)
            {
                throw new ArgumentNullException(nameof(destination));
            }
            if (!snap.HasArchetype)
            {
                return;
            }

            ArchetypeDef arch = ValidateSnapshotArchetype(snap);
            for (int i = 0; i < arch.StateVars.Length; i++)
            {
                ref readonly StateVarDef sv = ref arch.StateVars[i];
                uint ordinal = (snap.StateBits & sv.Mask) >> sv.BitOffset;
                if (ordinal < (uint)sv.ValueNames.Length)
                {
                    destination.Add(sv.VarName + "=" + sv.ValueNames[ordinal]);
                }
            }
        }

        /// <summary>
        /// Appends all affordance wire names currently executable on <paramref name="snap"/>
        /// for <paramref name="caps"/> and <paramref name="tags"/> into <paramref name="destination"/>.
        /// </summary>
        public void GetAvailableAffordanceNames(
            SmartObjectSnapshot snap,
            EinheriCapabilities caps,
            EinheriActorTags tags,
            List<string> destination)
        {
            if (destination == null)
            {
                throw new ArgumentNullException(nameof(destination));
            }
            if (!snap.HasArchetype)
            {
                return;
            }

            ArchetypeDef arch = ValidateSnapshotArchetype(snap);
            for (int i = 0; i < arch.AffordanceIndices.Length; i++)
            {
                ref readonly AffordanceDef aff = ref _affordances[arch.AffordanceIndices[i]];
                if ((caps & aff.RequiredCapabilities) == aff.RequiredCapabilities &&
                    tags.HasAll(aff.RequiredActorTags) &&
                    (snap.StateBits & aff.WhenMask) == aff.WhenExpected)
                {
                    destination.Add(aff.Id.Name);
                }
            }
        }

        /// <summary>Appends all global affordance wire names registered in this ontology into <paramref name="destination"/>.</summary>
        public void GetAllAffordanceWireNames(List<string> destination)
        {
            if (destination == null)
            {
                throw new ArgumentNullException(nameof(destination));
            }
            for (int i = 0; i < _affordances.Length; i++)
            {
                destination.Add(_affordances[i].Id.Name);
            }
        }

        /// <summary>
        /// Appends plain C# schema descriptors for every archetype registered in this ontology into
        /// <paramref name="archetypesOut"/>.
        /// </summary>
        public void Describe(List<SmartObjectArchetypeSchema> archetypesOut)
        {
            if (archetypesOut == null)
            {
                throw new ArgumentNullException(nameof(archetypesOut));
            }

            for (int i = 0; i < _archetypes.Length; i++)
            {
                ArchetypeDef arch = _archetypes[i];
                var stateVars = new SmartObjectStateVarSchema[arch.StateVars.Length];
                for (int v = 0; v < arch.StateVars.Length; v++)
                {
                    StateVarDef sv = arch.StateVars[v];
                    var valuesCopy = new string[sv.ValueNames.Length];
                    Array.Copy(sv.ValueNames, valuesCopy, sv.ValueNames.Length);
                    stateVars[v] = new SmartObjectStateVarSchema(sv.VarName, valuesCopy);
                }

                var affordances = new SmartObjectAffordanceSchema[arch.AffordanceIndices.Length];
                for (int a = 0; a < arch.AffordanceIndices.Length; a++)
                {
                    ref readonly AffordanceDef aff = ref _affordances[arch.AffordanceIndices[a]];
                    affordances[a] = new SmartObjectAffordanceSchema(aff.Id.Name, aff.RequiredCapabilities);
                }

                archetypesOut.Add(new SmartObjectArchetypeSchema(
                    arch.Name,
                    arch.InteractionRange,
                    stateVars,
                    affordances));
            }
        }

        /// <summary>
        /// Finds the first currently executable affordance handle on <paramref name="snap"/>
        /// for <paramref name="caps"/> and <paramref name="tags"/>.
        /// </summary>
        public bool TryGetFirstExecutableAffordance(
            SmartObjectSnapshot snap,
            EinheriCapabilities caps,
            EinheriActorTags tags,
            out AffordanceHandle handle)
        {
            if (!snap.HasArchetype || snap.OntologyId != OntologyId || snap.ArchetypeId > _archetypes.Length)
            {
                handle = default;
                return false;
            }

            ArchetypeDef arch = _archetypes[snap.ArchetypeId - 1];
            for (int i = 0; i < arch.AffordanceIndices.Length; i++)
            {
                ref readonly AffordanceDef aff = ref _affordances[arch.AffordanceIndices[i]];
                if ((caps & aff.RequiredCapabilities) == aff.RequiredCapabilities &&
                    tags.HasAll(aff.RequiredActorTags) &&
                    (snap.StateBits & aff.WhenMask) == aff.WhenExpected)
                {
                    handle = aff.Handle;
                    return true;
                }
            }

            handle = default;
            return false;
        }

        /// <summary>
        /// Runs a zero-allocation bounded 64-node stack-allocated A* search over <paramref name="initial"/>'s
        /// archetype to find the minimum-cost sequence of affordances clearing <paramref name="effectToClear"/>.
        /// </summary>
        public bool TryPlanClearEffect(
            SmartObjectSnapshot initial,
            SmartObjectWorldEffects effectToClear,
            EinheriCapabilities caps,
            EinheriActorTags tags,
            Span<AffordanceHandle> outPlan,
            out int planLength)
        {
            planLength = 0;
            if (!initial.HasArchetype ||
                initial.OntologyId != OntologyId ||
                initial.ArchetypeId > _archetypes.Length ||
                effectToClear == SmartObjectWorldEffects.None)
            {
                return false;
            }

            ArchetypeDef arch = _archetypes[initial.ArchetypeId - 1];
            if ((EvaluateWorldEffects(arch, initial.StateBits) & effectToClear) == 0)
            {
                return true;
            }

            int maxDepth = Math.Min(outPlan.Length, MaxPlanDepth);
            if (maxDepth <= 0 || arch.AffordanceIndices.Length == 0)
            {
                return false;
            }

            float minEligibleCost = float.PositiveInfinity;
            for (int i = 0; i < arch.AffordanceIndices.Length; i++)
            {
                ref readonly AffordanceDef aff = ref _affordances[arch.AffordanceIndices[i]];
                if ((caps & aff.RequiredCapabilities) == aff.RequiredCapabilities &&
                    tags.HasAll(aff.RequiredActorTags) &&
                    aff.Cost < minEligibleCost)
                {
                    minEligibleCost = aff.Cost;
                }
            }
            if (!float.IsFinite(minEligibleCost))
            {
                return false;
            }

            Span<PlanNode> nodes = stackalloc PlanNode[MaxPlanNodes];
            int count = 1;
            nodes[0] = new PlanNode
            {
                StateBits = initial.StateBits,
                G = 0f,
                F = minEligibleCost,
                ParentIndex = -1,
                AffordanceIndex = 0,
                Depth = 0,
                Closed = false
            };

            int goalIndex = -1;
            while (true)
            {
                int curIdx = -1;
                float bestF = float.PositiveInfinity;
                float bestG = float.PositiveInfinity;
                for (int i = 0; i < count; i++)
                {
                    if (!nodes[i].Closed &&
                        (nodes[i].F < bestF || (nodes[i].F == bestF && nodes[i].G < bestG)))
                    {
                        bestF = nodes[i].F;
                        bestG = nodes[i].G;
                        curIdx = i;
                    }
                }

                if (curIdx < 0)
                {
                    break;
                }

                nodes[curIdx].Closed = true;
                PlanNode cur = nodes[curIdx];

                if ((EvaluateWorldEffects(arch, cur.StateBits) & effectToClear) == 0)
                {
                    goalIndex = curIdx;
                    break;
                }

                if (cur.Depth >= maxDepth)
                {
                    continue;
                }

                for (int i = 0; i < arch.AffordanceIndices.Length; i++)
                {
                    ref readonly AffordanceDef aff = ref _affordances[arch.AffordanceIndices[i]];
                    if ((caps & aff.RequiredCapabilities) != aff.RequiredCapabilities)
                    {
                        continue;
                    }
                    if (!tags.HasAll(aff.RequiredActorTags))
                    {
                        continue;
                    }
                    if ((cur.StateBits & aff.WhenMask) != aff.WhenExpected)
                    {
                        continue;
                    }

                    uint nextBits = (cur.StateBits & ~aff.ThenClearMask) | aff.ThenSetValue;
                    if (nextBits == cur.StateBits)
                    {
                        continue;
                    }

                    float nextG = cur.G + aff.Cost;
                    bool goalReached = (EvaluateWorldEffects(arch, nextBits) & effectToClear) == 0;
                    float nextF = nextG + (goalReached ? 0f : minEligibleCost);

                    byte nextDepth = (byte)(cur.Depth + 1);
                    bool dominated = false;
                    int existingIdx = -1;
                    for (int n = 0; n < count; n++)
                    {
                        if (nodes[n].StateBits == nextBits)
                        {
                            if (nodes[n].Depth == nextDepth)
                            {
                                existingIdx = n;
                                break;
                            }
                            if (nodes[n].Depth < nextDepth && nodes[n].G <= nextG)
                            {
                                dominated = true;
                                break;
                            }
                        }
                    }

                    if (dominated)
                    {
                        continue;
                    }

                    if (existingIdx >= 0)
                    {
                        if (nodes[existingIdx].G <= nextG)
                        {
                            continue;
                        }
                        nodes[existingIdx].G = nextG;
                        nodes[existingIdx].F = nextF;
                        nodes[existingIdx].ParentIndex = curIdx;
                        nodes[existingIdx].AffordanceIndex = aff.Handle.AffordanceIndex;
                        nodes[existingIdx].Closed = false;
                    }
                    else if (count < MaxPlanNodes)
                    {
                        nodes[count++] = new PlanNode
                        {
                            StateBits = nextBits,
                            G = nextG,
                            F = nextF,
                            ParentIndex = curIdx,
                            AffordanceIndex = aff.Handle.AffordanceIndex,
                            Depth = nextDepth,
                            Closed = false
                        };
                    }
                }
            }

            if (goalIndex <= 0)
            {
                return false;
            }

            Span<ushort> reversed = stackalloc ushort[MaxPlanDepth];
            int len = 0;
            int trace = goalIndex;
            while (trace > 0 && len < reversed.Length)
            {
                reversed[len++] = nodes[trace].AffordanceIndex;
                trace = nodes[trace].ParentIndex;
            }

            if (trace != 0 || len == 0 || len > outPlan.Length)
            {
                return false;
            }

            for (int i = 0; i < len; i++)
            {
                outPlan[i] = new AffordanceHandle(OntologyId, initial.ArchetypeId, reversed[len - 1 - i]);
            }
            planLength = len;
            return true;
        }

        private ArchetypeDef ValidateSnapshotArchetype(SmartObjectSnapshot snap)
        {
            if (snap.OntologyId != OntologyId)
            {
                throw new ArgumentException("SmartObjectSnapshot belongs to a different SmartObjectOntology.", nameof(snap));
            }
            if (snap.ArchetypeId == 0 || snap.ArchetypeId > _archetypes.Length)
            {
                throw new ArgumentOutOfRangeException(nameof(snap), "SmartObjectSnapshot references an unknown archetype.");
            }
            return _archetypes[snap.ArchetypeId - 1];
        }

        private static SmartObjectWorldEffects EvaluateWorldEffects(ArchetypeDef arch, uint stateBits)
        {
            SmartObjectWorldEffects effects = SmartObjectWorldEffects.None;
            EffectRule[] rules = arch.EffectRules;
            for (int i = 0; i < rules.Length; i++)
            {
                if ((stateBits & rules[i].Mask) == rules[i].Expected)
                {
                    effects |= rules[i].Implies;
                }
            }
            return effects;
        }

        private struct PlanNode
        {
            public uint StateBits;
            public float G;
            public float F;
            public int ParentIndex;
            public ushort AffordanceIndex;
            public byte Depth;
            public bool Closed;
        }

        internal readonly struct StateVarDef
        {
            public readonly string VarName;
            public readonly int BitOffset;
            public readonly uint Mask;
            public readonly string[] ValueNames;

            public StateVarDef(string varName, int bitOffset, uint mask, string[] valueNames)
            {
                VarName = varName;
                BitOffset = bitOffset;
                Mask = mask;
                ValueNames = valueNames;
            }
        }

        internal readonly struct EffectRule
        {
            public readonly uint Mask;
            public readonly uint Expected;
            public readonly SmartObjectWorldEffects Implies;

            public EffectRule(uint mask, uint expected, SmartObjectWorldEffects implies)
            {
                Mask = mask;
                Expected = expected;
                Implies = implies;
            }
        }

        internal readonly struct AffordanceDef
        {
            public readonly AffordanceHandle Handle;
            public readonly EinheriAffordanceId Id;
            public readonly uint WhenMask;
            public readonly uint WhenExpected;
            public readonly uint ThenClearMask;
            public readonly uint ThenSetValue;
            public readonly EinheriCapabilities RequiredCapabilities;
            public readonly EinheriActorTags RequiredActorTags;
            public readonly float Cost;
            public readonly SmartObjectRoleDef[] Roles;

            public AffordanceDef(
                AffordanceHandle handle,
                EinheriAffordanceId id,
                uint whenMask,
                uint whenExpected,
                uint thenClearMask,
                uint thenSetValue,
                EinheriCapabilities requiredCapabilities,
                EinheriActorTags requiredActorTags,
                float cost,
                SmartObjectRoleDef[] roles)
            {
                Handle = handle;
                Id = id;
                WhenMask = whenMask;
                WhenExpected = whenExpected;
                ThenClearMask = thenClearMask;
                ThenSetValue = thenSetValue;
                RequiredCapabilities = requiredCapabilities;
                RequiredActorTags = requiredActorTags;
                Cost = cost;
                Roles = roles;
            }
        }

        internal sealed class ArchetypeDef
        {
            public readonly ushort ArchetypeId;
            public readonly string Name;
            public readonly float InteractionRange;
            public readonly StateVarDef[] StateVars;
            public readonly EffectRule[] EffectRules;
            public readonly int[] AffordanceIndices;

            public ArchetypeDef(
                ushort archetypeId,
                string name,
                float interactionRange,
                StateVarDef[] stateVars,
                EffectRule[] effectRules,
                int[] affordanceIndices)
            {
                ArchetypeId = archetypeId;
                Name = name;
                InteractionRange = interactionRange;
                StateVars = stateVars;
                EffectRules = effectRules;
                AffordanceIndices = affordanceIndices;
            }
        }
    }

    /// <summary>
    /// Plain C# schema descriptor for a single SAS+ state variable on a smart-object archetype.
    /// </summary>
    public sealed class SmartObjectStateVarSchema
    {
        /// <summary>State variable wire name.</summary>
        public string Name { get; }

        /// <summary>Allowed state value wire names in declaration order.</summary>
        public IReadOnlyList<string> Values { get; }

        /// <summary>Initializes a <see cref="SmartObjectStateVarSchema"/>.</summary>
        public SmartObjectStateVarSchema(string name, IReadOnlyList<string> values)
        {
            Name = name ?? throw new ArgumentNullException(nameof(name));
            Values = values ?? throw new ArgumentNullException(nameof(values));
        }
    }

    /// <summary>
    /// Plain C# schema descriptor for a single affordance on a smart-object archetype.
    /// </summary>
    public sealed class SmartObjectAffordanceSchema
    {
        /// <summary>Canonical snake_case affordance wire name.</summary>
        public string Name { get; }

        /// <summary>Actor capabilities required to execute this affordance.</summary>
        public EinheriCapabilities RequiredCapabilities { get; }

        /// <summary>Initializes a <see cref="SmartObjectAffordanceSchema"/>.</summary>
        public SmartObjectAffordanceSchema(string name, EinheriCapabilities requiredCapabilities)
        {
            Name = name ?? throw new ArgumentNullException(nameof(name));
            RequiredCapabilities = requiredCapabilities;
        }
    }

    /// <summary>
    /// Plain C# schema descriptor for a smart-object archetype in a <see cref="SmartObjectOntology"/>.
    /// </summary>
    public sealed class SmartObjectArchetypeSchema
    {
        /// <summary>Archetype wire name.</summary>
        public string Name { get; }

        /// <summary>Nominal interaction range in meters.</summary>
        public float InteractionRange { get; }

        /// <summary>State variables defined on this archetype.</summary>
        public IReadOnlyList<SmartObjectStateVarSchema> StateVars { get; }

        /// <summary>Affordances defined on this archetype.</summary>
        public IReadOnlyList<SmartObjectAffordanceSchema> Affordances { get; }

        /// <summary>Initializes a <see cref="SmartObjectArchetypeSchema"/>.</summary>
        public SmartObjectArchetypeSchema(
            string name,
            float interactionRange,
            IReadOnlyList<SmartObjectStateVarSchema> stateVars,
            IReadOnlyList<SmartObjectAffordanceSchema> affordances)
        {
            Name = name ?? throw new ArgumentNullException(nameof(name));
            InteractionRange = interactionRange;
            StateVars = stateVars ?? throw new ArgumentNullException(nameof(stateVars));
            Affordances = affordances ?? throw new ArgumentNullException(nameof(affordances));
        }
    }
}
