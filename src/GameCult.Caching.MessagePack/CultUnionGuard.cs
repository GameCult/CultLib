using System;
using System.Buffers;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using MessagePack;
using MessagePack.Formatters;
using MessagePack.Resolvers;

namespace GameCult.Caching.MessagePack;

/// <summary>
/// The one sensor of an unknown union arm, an unnamed subtype and a slot past the reader's declared slots. A union is an abstract class or interface carrying
/// its own [Union] attributes (never inherited: a union whose arms are also a union has its own key set). MessagePack-CSharp
/// still encodes the [key, armSlots] shape; this wraps its formatter so that a key the union does not declare is refused on
/// read, and a value whose runtime type is not a declared arm is refused on write, where MessagePack alone yields null and nil.
/// </summary>
internal sealed class CultUnionGuard(IFormatterResolver inner) : IFormatterResolver
{
    public IMessagePackFormatter<T>? GetFormatter<T>()
    {
        var arms = typeof(T).GetCustomAttributes<UnionAttribute>(inherit: false).ToArray();
        if (arms.Length == 0)
            return inner.GetFormatter<T>() is { } objectFormatter && TryGetKeyLayout(objectFormatter, out var allowPrivate)
                ? new SlotFormatter<T>(objectFormatter, allowPrivate)
                : null;
        return inner.GetFormatter<T>() is not { } formatter
            ? null
            : formatter is IWrapper ? formatter : new Formatter<T>(formatter, arms);
    }

    // The formatter that writes and reads the bytes: the one a guard wrapper delegates to, else the formatter itself. A check that a
    // generated formatter is the one in use asks this (tests/GameCult.Caching.GeneratorConsumer).
    internal static object Inner(object formatter) => formatter is IWrapper wrapper ? wrapper.Inner : formatter;

    private interface IWrapper
    {
        object Inner { get; }
    }

    // The one decision of whether a type is measured: a concrete non-primitive, non-collection [MessagePackObject] type using
    // integer [Key(int)] slots is guarded ONLY when formatted by StandardResolver, StandardResolverAllowPrivate, or a
    // MessagePack.SourceGenerator-emitted resolver formatter (leaving hand-written custom IFormatterResolvers unguarded so
    // non-standard array layouts such as [count, items...] are not measured against [Key] counts).
    private static bool TryGetKeyLayout<T>(IMessagePackFormatter<T> formatter, out bool allowPrivate)
    {
        allowPrivate = false;
        if (formatter is IWrapper)
            return false;
        var type = typeof(T);
        if (type.IsPrimitive || type.IsEnum || type.IsArray || type.IsAbstract || type.IsInterface)
            return false;
        if (typeof(System.Collections.IEnumerable).IsAssignableFrom(type))
            return false;
        var objectAttr = type.GetCustomAttribute<MessagePackObjectAttribute>(inherit: true);
        if (objectAttr is not { KeyAsPropertyName: false })
            return false;
        if (ReferenceEquals(formatter, Of<T>(AttributeFormatterResolver.Instance)) || ReferenceEquals(formatter, Of<T>(DynamicGenericResolver.Instance)))
            return false;

        var isStandardResolver = ReferenceEquals(formatter, Of<T>(StandardResolver.Instance));
        var isAllowPrivateResolver = ReferenceEquals(formatter, Of<T>(StandardResolverAllowPrivate.Instance));
        var isSourceGenerated = !isStandardResolver && !isAllowPrivateResolver && IsSourceGeneratedFormatter(formatter.GetType());
        if (!isStandardResolver && !isAllowPrivateResolver && !isSourceGenerated)
            return false;

        allowPrivate = isAllowPrivateResolver || objectAttr.AllowPrivate;
        return UsesIntKeySlots(type, allowPrivate);
    }

    private static bool IsSourceGeneratedFormatter(Type formatterType)
    {
        var assemblyAttrs = formatterType.Assembly.GetCustomAttributes<global::MessagePack.Internal.GeneratedAssemblyMessagePackResolverAttribute>();
        foreach (var attr in assemblyAttrs)
        {
            for (var enclosing = formatterType.DeclaringType; enclosing != null; enclosing = enclosing.DeclaringType)
            {
                if (enclosing == attr.ResolverType)
                    return true;
            }
        }
        return false;
    }

    private static bool UsesIntKeySlots(Type rootType, bool allowPrivate)
    {
        var seenPropertySlots = new HashSet<MethodInfo>();
        var seenPrivateNames = allowPrivate ? new HashSet<string>(StringComparer.Ordinal) : null;
        var flags = BindingFlags.DeclaredOnly | BindingFlags.Instance | BindingFlags.Public |
                    (allowPrivate ? BindingFlags.NonPublic : BindingFlags.Default);
        for (var type = rootType; type != null && type != typeof(object); type = type.BaseType)
        {
            foreach (var property in type.GetProperties(flags))
            {
                if (property.GetIndexParameters().Length != 0)
                    continue;
                if (!allowPrivate && property.GetMethod is not { IsPublic: true })
                    continue;
                var accessor = property.GetGetMethod(nonPublic: true) ?? property.GetSetMethod(nonPublic: true);
                var baseDef = accessor?.GetBaseDefinition();
                if (baseDef != null && !seenPropertySlots.Add(baseDef))
                    continue;
                if (seenPrivateNames != null && !seenPrivateNames.Add(property.Name))
                    continue;
                if (property.IsDefined(typeof(IgnoreMemberAttribute), inherit: true))
                    continue;
                if (property.GetCustomAttribute<KeyAttribute>(inherit: true) is { StringKey: not null })
                    return false;
            }
            foreach (var field in type.GetFields(flags))
            {
                if (seenPrivateNames != null && !seenPrivateNames.Add(field.Name))
                    continue;
                if (field.IsDefined(typeof(IgnoreMemberAttribute), inherit: true) || field.IsLiteral)
                    continue;
                if (field.GetCustomAttribute<KeyAttribute>(inherit: true) is { StringKey: not null })
                    return false;
            }
        }
        return true;
    }

    private static IMessagePackFormatter<T>? Of<T>(IFormatterResolver resolver)
    {
        try
        {
            return resolver.GetFormatter<T>();
        }
        catch (Exception)
        {
            return null;
        }
    }

    // Counts a concrete object's array header against its declared slots and notes the excess into the open CultSlotScope, then lets the
    // inner formatter read it unchanged: no byte scan, no second decode. With no scope open it is a depth-free pass-through.
    // Declared slots are what the type's own formatter writes: the array header of one instance written through it, measured on the
    // first read inside a scope (not in GetFormatter, so a self-referential type never recurses into its own resolver cache) and kept.
    private sealed class SlotFormatter<T>(IMessagePackFormatter<T> inner, bool allowPrivate) : IMessagePackFormatter<T>, IWrapper
    {
        object IWrapper.Inner => inner;

        private const int NotMeasured = -1;

        // A type no instance of which can be written is not guarded: no count can exceed this.
        private const int Unguarded = int.MaxValue;

        private int declared = NotMeasured;

        public void Serialize(ref MessagePackWriter writer, T value, MessagePackSerializerOptions options) =>
            inner.Serialize(ref writer, value, options);

        public T Deserialize(ref MessagePackReader reader, MessagePackSerializerOptions options)
        {
            var scope = CultSlotScope.Current;
            if (scope == null) return inner.Deserialize(ref reader, options);
            var peek = reader.CreatePeekReader();
            if (!peek.TryReadNil() && peek.NextMessagePackType == MessagePackType.Array)
            {
                var count = peek.ReadArrayHeader();
                var expectedSlots = Volatile.Read(ref declared);
                if (expectedSlots == NotMeasured)
                {
                    if (Measure(options) is { } measured)
                    {
                        Interlocked.CompareExchange(ref declared, measured, NotMeasured);
                        expectedSlots = Volatile.Read(ref declared);
                    }
                    else
                    {
                        // A single construction failure must not disable slot guarding globally.
                        expectedSlots = Unguarded;
                    }
                }
                if (count > expectedSlots) scope.Note(typeof(T).Name, count, expectedSlots);
            }

            scope.Depth++;
            try
            {
                return inner.Deserialize(ref reader, options);
            }
            finally
            {
                scope.Depth--;
            }
        }

        // Declared slots are max [Key(int)] + 1 across properties and fields visible to the active resolver
        // (deduplicating overridden virtual properties so a base [Key] overridden with [IgnoreMember] is excluded);
        // falls back to writing an instance only when no [Key(int)] attributes exist.
        private int? Measure(MessagePackSerializerOptions options)
        {
            int? maxKey = null;
            var seenPropertySlots = new HashSet<MethodInfo>();
            var flags = BindingFlags.DeclaredOnly | BindingFlags.Instance | BindingFlags.Public |
                        (allowPrivate ? BindingFlags.NonPublic : BindingFlags.Default);
            for (var type = typeof(T); type != null && type != typeof(object); type = type.BaseType)
            {
                foreach (var property in type.GetProperties(flags))
                {
                    if (property.GetIndexParameters().Length != 0)
                        continue;
                    var accessor = property.GetGetMethod(nonPublic: true) ?? property.GetSetMethod(nonPublic: true);
                    var baseDef = accessor?.GetBaseDefinition();
                    if (baseDef != null && seenPropertySlots.Contains(baseDef))
                        continue;
                    if (property.IsDefined(typeof(IgnoreMemberAttribute), inherit: true))
                    {
                        if (baseDef != null)
                            seenPropertySlots.Add(baseDef);
                        continue;
                    }
                    if (property.GetCustomAttribute<KeyAttribute>(inherit: true)?.IntKey is { } key)
                    {
                        if (baseDef != null)
                            seenPropertySlots.Add(baseDef);
                        if (maxKey == null || key > maxKey.Value)
                            maxKey = key;
                    }
                }
                foreach (var field in type.GetFields(flags))
                {
                    if (field.IsDefined(typeof(IgnoreMemberAttribute), inherit: true) || field.IsLiteral)
                        continue;
                    if (field.GetCustomAttribute<KeyAttribute>(inherit: true)?.IntKey is { } key && (maxKey == null || key > maxKey.Value))
                        maxKey = key;
                }
            }
            if (maxKey is { } max && max >= 0)
                return checked(max + 1);

            if (Written(() => (T)RuntimeHelpers.GetUninitializedObject(typeof(T)), options) is { } slots) return slots;
            var constructor = typeof(T).GetConstructor(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, Type.EmptyTypes, null);
            return constructor != null && Written(() => (T)constructor.Invoke(null), options) is { } constructed ? constructed : null;
        }

        private int? Written(Func<T> instance, MessagePackSerializerOptions options)
        {
            try
            {
                var buffer = new ArrayBufferWriter<byte>();
                var writer = new MessagePackWriter(buffer);
                inner.Serialize(ref writer, instance(), options);
                writer.Flush();
                var written = new MessagePackReader(buffer.WrittenMemory);
                return written.NextMessagePackType == MessagePackType.Array ? written.ReadArrayHeader() : null;
            }
            catch (Exception)
            {
                return null;
            }
        }
    }

    private sealed class Formatter<T>(IMessagePackFormatter<T> inner, UnionAttribute[] arms) : IMessagePackFormatter<T>, IWrapper
    {
        object IWrapper.Inner => inner;

        private readonly HashSet<int> keys = arms.Select(arm => arm.Key).ToHashSet();
        private readonly HashSet<Type> types = arms.Select(arm => arm.SubType).ToHashSet();

        public void Serialize(ref MessagePackWriter writer, T value, MessagePackSerializerOptions options)
        {
            if (value != null && !types.Contains(value.GetType()))
                throw new MessagePackSerializationException($"{value.GetType().FullName} is not an arm of union {typeof(T).FullName}; it would be written as nil.");
            inner.Serialize(ref writer, value, options);
        }

        public T Deserialize(ref MessagePackReader reader, MessagePackSerializerOptions options)
        {
            // Peek only the arm's first two tokens; any other shape is the inner formatter's to refuse.
            var peek = reader.CreatePeekReader();
            if (!peek.TryReadNil() && peek.NextMessagePackType == MessagePackType.Array && peek.ReadArrayHeader() == 2)
            {
                var declared = string.Join(", ", keys.OrderBy(k => k));
                if (peek.NextMessagePackType != MessagePackType.Integer)
                    throw new MessagePackSerializationException($"Union {typeof(T).FullName} has a non-integer arm key (slot 0 of the arm); declared keys: {declared}.");
                if (!TryReadKey(ref peek, out var key))
                    throw new MessagePackSerializationException($"Union {typeof(T).FullName} has an arm key outside Int32 (slot 0 of the arm); declared keys: {declared}.");
                if (!keys.Contains(key))
                    throw new MessagePackSerializationException($"Union {typeof(T).FullName} has no arm for key {key} (slot 0 of the arm); declared keys: {declared}.");
                if (peek.TryReadNil())
                    throw new MessagePackSerializationException($"Union {typeof(T).FullName} arm {key} has nil slots (slot 1 of the arm); declared keys: {declared}.");
            }

            return inner.Deserialize(ref reader, options);
        }

        // An arm key is an Int32; a wider or unsigned-64 integer is out of range, never an OverflowException.
        private static bool TryReadKey(ref MessagePackReader reader, out int key)
        {
            key = 0;
            if (reader.NextCode == MessagePackCode.UInt64)
            {
                var wide = reader.ReadUInt64();
                if (wide > int.MaxValue) return false;
                key = (int)wide;
                return true;
            }

            var value = reader.ReadInt64();
            if (value < int.MinValue || value > int.MaxValue) return false;
            key = (int)value;
            return true;
        }
    }
}
