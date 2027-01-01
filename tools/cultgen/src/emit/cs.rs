use std::collections::{BTreeMap, BTreeSet};
use std::fmt::Write;

use crate::emit::{GeneratedFile, IntBoundCheck, domain_map, int_max_bound, int_min_bound, normalize_lf};
use crate::ir::{
    ConstructorMode, DefaultValue, DomainBase, DomainDef, DomainRule, NormalizedDocument,
    NormalizedIr, NormalizedSlot, TypeRef, to_camel_case, to_pascal_case,
};

pub fn emit_cs(ir: &NormalizedIr) -> Vec<GeneratedFile> {
    let domains = domain_map(ir);

    let domain_cs = emit_domain_cs(ir);
    let types_cs = emit_types_cs(ir, &domains);
    let documents_cs = emit_documents_cs(ir, &domains);

    vec![
        GeneratedFile {
            rel_path: "Domain.g.cs".to_string(),
            content: domain_cs,
        },
        GeneratedFile {
            rel_path: "Types.g.cs".to_string(),
            content: types_cs,
        },
        GeneratedFile {
            rel_path: "Documents.g.cs".to_string(),
            content: documents_cs,
        },
    ]
}

fn escape_xml(s: &str) -> String {
    s.replace('&', "&amp;")
        .replace('<', "&lt;")
        .replace('>', "&gt;")
}

fn escape_cs_str(s: &str) -> String {
    let mut out = String::with_capacity(s.len());
    for ch in s.chars() {
        match ch {
            '\\' => out.push_str("\\\\"),
            '"' => out.push_str("\\\""),
            '\0' => out.push_str("\\0"),
            '\r' => out.push_str("\\r"),
            '\n' => out.push_str("\\n"),
            '\t' => out.push_str("\\t"),
            '\u{2028}' => out.push_str("\\u2028"),
            '\u{2029}' => out.push_str("\\u2029"),
            _ => out.push(ch),
        }
    }
    out
}

fn push_xml_doc(buf: &mut String, indent: &str, doc: &Option<String>) {
    if let Some(text) = doc {
        let _ = writeln!(buf, "{indent}/// <summary>");
        for line in text.lines() {
            let escaped = escape_xml(line.trim_end());
            if escaped.is_empty() {
                let _ = writeln!(buf, "{indent}///");
            } else {
                let _ = writeln!(buf, "{indent}/// {escaped}");
            }
        }
        let _ = writeln!(buf, "{indent}/// </summary>");
    }
}

fn cs_ident_param(snake_name: &str) -> String {
    let camel = to_camel_case(snake_name);
    match camel.as_str() {
        "abstract" | "as" | "base" | "bool" | "break" | "byte" | "case" | "catch" | "char"
        | "checked" | "class" | "const" | "continue" | "decimal" | "default" | "delegate"
        | "do" | "double" | "else" | "enum" | "event" | "explicit" | "extern" | "false"
        | "finally" | "fixed" | "float" | "for" | "foreach" | "goto" | "if" | "implicit"
        | "in" | "int" | "interface" | "internal" | "is" | "lock" | "long" | "namespace"
        | "new" | "null" | "object" | "operator" | "out" | "override" | "params" | "private"
        | "protected" | "public" | "readonly" | "ref" | "return" | "sbyte" | "sealed"
        | "short" | "sizeof" | "stackalloc" | "static" | "string" | "struct" | "switch"
        | "this" | "throw" | "true" | "try" | "typeof" | "uint" | "ulong" | "unchecked"
        | "unsafe" | "ushort" | "using" | "virtual" | "void" | "volatile" | "while" => {
            format!("@{camel}")
        }
        _ => camel,
    }
}

fn cs_domain_prim(base: DomainBase) -> &'static str {
    match base {
        DomainBase::String | DomainBase::CharScalar => "string",
        DomainBase::I32 => "int",
        DomainBase::I64 => "long",
        DomainBase::F64 => "double",
        DomainBase::U8 | DomainBase::Channel => "byte",
    }
}

fn cs_is_value_type(ty: &TypeRef, domains: &BTreeMap<&str, &DomainDef>) -> bool {
    crate::emit::is_value_type_ref(ty, domains)
}

fn cs_type(ty: &TypeRef, domains: &BTreeMap<&str, &DomainDef>) -> String {
    match ty {
        TypeRef::Bool => "bool".to_string(),
        TypeRef::I32 => "int".to_string(),
        TypeRef::I64 | TypeRef::I64Bits => "long".to_string(),
        TypeRef::U64 => "ulong".to_string(),
        TypeRef::F64 => "double".to_string(),
        TypeRef::String => "string".to_string(),
        TypeRef::Bytes => "ReadOnlyMemory<byte>".to_string(),
        TypeRef::Option(inner) => format!("{}?", cs_type(inner, domains)),
        TypeRef::List(inner) => format!("List<{}>", cs_type(inner, domains)),
        TypeRef::ImmutableArray(inner) => format!("ImmutableArray<{}>", cs_type(inner, domains)),
        TypeRef::Named(name) => {
            if let Some(d) = domains.get(name.as_str()) {
                cs_domain_prim(d.base).to_string()
            } else {
                name.clone()
            }
        }
        TypeRef::Ref(name) => name.clone(),
        TypeRef::Var(name) => name.clone(),
    }
}

fn cs_public_ctor_type(ty: &TypeRef, domains: &BTreeMap<&str, &DomainDef>) -> String {
    match ty {
        TypeRef::Bytes => "byte[]".to_string(),
        _ => cs_type(ty, domains),
    }
}

fn format_cs_double(v: f64) -> String {
    if v.is_finite() && v.fract() == 0.0 && v.abs() <= 9_007_199_254_740_991.0 {
        format!("{v:.1}")
    } else {
        format!("{v:?}")
    }
}

fn emit_domain_cs(ir: &NormalizedIr) -> String {
    let mut buf = String::new();
    buf.push_str("// <auto-generated by cultgen/>\n");
    buf.push_str("#nullable enable\n");
    buf.push_str("using System;\n");
    buf.push_str("using System.Collections.Generic;\n");
    buf.push_str("using System.Collections.Immutable;\n");
    buf.push_str("using System.Linq;\n\n");
    let _ = writeln!(buf, "namespace {}", ir.cs_namespace);
    buf.push_str("{\n");

    let ex = format!("global::{}", ir.domain_exception);

    buf.push_str("    internal static class __CultgenDomain\n");
    buf.push_str("    {\n");
    let _ = writeln!(
        buf,
        "        public static T Present<T>(T? value, string domain) where T : class => value ?? throw new {ex}(domain, \"present\");"
    );
    let _ = writeln!(
        buf,
        "        public static List<T> NonNullItems<T>(List<T> value, string domain) where T : class"
    );
    buf.push_str("        {\n");
    buf.push_str("            for (var i = 0; i < value.Count; i++)\n");
    buf.push_str("            {\n");
    let _ = writeln!(
        buf,
        "                if (value[i] is null) throw new {ex}(domain, \"items\");"
    );
    buf.push_str("            }\n");
    buf.push_str("            return value;\n");
    buf.push_str("        }\n");
    let _ = writeln!(
        buf,
        "        public static ImmutableArray<T> PresentImmutableArray<T>(ImmutableArray<T> value, string domain) => value.IsDefault ? throw new {ex}(domain, \"present\") : value;"
    );
        let _ = writeln!(
        buf,
        "        public static ImmutableArray<T> NonNullItems<T>(ImmutableArray<T> value, string domain) where T : class"
    );
    buf.push_str("        {\n");
    let _ = writeln!(
        buf,
        "            if (value.IsDefault) throw new {ex}(domain, \"present\");"
    );
    buf.push_str("            for (var i = 0; i < value.Length; i++)\n");
    buf.push_str("            {\n");
    let _ = writeln!(
        buf,
        "                if (value[i] is null) throw new {ex}(domain, \"items\");"
    );
    buf.push_str("            }\n");
    buf.push_str("            return value;\n");
    buf.push_str("        }\n");
    buf.push_str(
        "        public static bool BytesEquals(ReadOnlyMemory<byte> left, ReadOnlyMemory<byte> right) => left.Span.SequenceEqual(right.Span);\n\
         \x20       public static bool NullableBytesEquals(ReadOnlyMemory<byte>? left, ReadOnlyMemory<byte>? right) =>\n\
         \x20           (!left.HasValue && !right.HasValue)\n\
         \x20           || (left.HasValue && right.HasValue && left.Value.Span.SequenceEqual(right.Value.Span));\n\
         \x20       public static int BytesHashCode(ReadOnlyMemory<byte> value)\n\
         \x20       {\n\
         \x20           var span = value.Span;\n\
         \x20           var hash = new HashCode();\n\
         \x20           hash.Add(span.Length);\n\
         \x20           for (var i = 0; i < span.Length; i++)\n\
         \x20           {\n\
         \x20               hash.Add(span[i]);\n\
         \x20           }\n\
         \x20           return hash.ToHashCode();\n\
         \x20       }\n\
         \x20       public static int NullableBytesHashCode(ReadOnlyMemory<byte>? value) =>\n\
         \x20           value is { } bytes ? BytesHashCode(bytes) : 0;\n\
         \x20       public sealed class BytesEqualityComparer : IEqualityComparer<ReadOnlyMemory<byte>>\n\
         \x20       {\n\
         \x20           public static readonly BytesEqualityComparer Instance = new BytesEqualityComparer();\n\
         \x20           public bool Equals(ReadOnlyMemory<byte> x, ReadOnlyMemory<byte> y) => BytesEquals(x, y);\n\
         \x20           public int GetHashCode(ReadOnlyMemory<byte> obj) => BytesHashCode(obj);\n\
         \x20       }\n\
         \x20       public sealed class NullableBytesEqualityComparer : IEqualityComparer<ReadOnlyMemory<byte>?>\n\
         \x20       {\n\
         \x20           public static readonly NullableBytesEqualityComparer Instance = new NullableBytesEqualityComparer();\n\
         \x20           public bool Equals(ReadOnlyMemory<byte>? x, ReadOnlyMemory<byte>? y) => NullableBytesEquals(x, y);\n\
         \x20           public int GetHashCode(ReadOnlyMemory<byte>? obj) => NullableBytesHashCode(obj);\n\
         \x20       }\n\
         \x20       public sealed class NullableOrdinalStringEqualityComparer : IEqualityComparer<string?>\n\
         \x20       {\n\
         \x20           public static readonly NullableOrdinalStringEqualityComparer Instance = new NullableOrdinalStringEqualityComparer();\n\
         \x20           public bool Equals(string? x, string? y) => string.Equals(x, y, StringComparison.Ordinal);\n\
         \x20           public int GetHashCode(string? obj) => obj is null ? 0 : StringComparer.Ordinal.GetHashCode(obj);\n\
         \x20       }\n\
         \x20       public static bool ListEquals<T>(IReadOnlyList<T>? left, IReadOnlyList<T>? right, IEqualityComparer<T> comparer)\n\
         \x20       {\n\
         \x20           if (ReferenceEquals(left, right)) return true;\n\
         \x20           if (left is null || right is null || left.Count != right.Count) return false;\n\
         \x20           return left.SequenceEqual(right, comparer);\n\
         \x20       }\n\
         \x20       public static int ListHashCode<T>(IReadOnlyList<T>? list, IEqualityComparer<T> comparer)\n\
         \x20       {\n\
         \x20           if (list is null) return 0;\n\
         \x20           var hash = new HashCode();\n\
         \x20           hash.Add(list.Count);\n\
         \x20           for (var i = 0; i < list.Count; i++)\n\
         \x20           {\n\
         \x20               var item = list[i];\n\
         \x20               hash.Add(item is null ? 0 : comparer.GetHashCode(item));\n\
         \x20           }\n\
         \x20           return hash.ToHashCode();\n\
         \x20       }\n\
         \x20       public static bool ImmutableArrayEquals<T>(ImmutableArray<T> left, ImmutableArray<T> right, IEqualityComparer<T> comparer)\n\
         \x20       {\n\
         \x20           if (left.IsDefault || right.IsDefault) return left.IsDefault == right.IsDefault;\n\
         \x20           if (left.Length != right.Length) return false;\n\
         \x20           return left.SequenceEqual(right, comparer);\n\
         \x20       }\n\
         \x20       public static bool NullableImmutableArrayEquals<T>(ImmutableArray<T>? left, ImmutableArray<T>? right, IEqualityComparer<T> comparer)\n\
         \x20       {\n\
         \x20           if (!left.HasValue && !right.HasValue) return true;\n\
         \x20           if (!left.HasValue || !right.HasValue) return false;\n\
         \x20           return ImmutableArrayEquals(left.Value, right.Value, comparer);\n\
         \x20       }\n\
         \x20       public static int ImmutableArrayHashCode<T>(ImmutableArray<T> array, IEqualityComparer<T> comparer)\n\
         \x20       {\n\
         \x20           if (array.IsDefault) return 0;\n\
         \x20           var hash = new HashCode();\n\
         \x20           hash.Add(array.Length);\n\
         \x20           for (var i = 0; i < array.Length; i++)\n\
         \x20           {\n\
         \x20               var item = array[i];\n\
         \x20               hash.Add(item is null ? 0 : comparer.GetHashCode(item));\n\
         \x20           }\n\
         \x20           return hash.ToHashCode();\n\
         \x20       }\n\
         \x20       public static int NullableImmutableArrayHashCode<T>(ImmutableArray<T>? array, IEqualityComparer<T> comparer) =>\n\
         \x20           array is { } value ? ImmutableArrayHashCode(value, comparer) : 0;\n\
         \x20       public sealed class ListEqualityComparer<T> : IEqualityComparer<List<T>>\n\
         \x20       {\n\
         \x20           private readonly IEqualityComparer<T> _elem;\n\
         \x20           public ListEqualityComparer(IEqualityComparer<T> elem) => _elem = elem;\n\
         \x20           public bool Equals(List<T>? x, List<T>? y) => ListEquals(x, y, _elem);\n\
         \x20           public int GetHashCode(List<T> obj) => ListHashCode(obj, _elem);\n\
         \x20       }\n\
         \x20       public sealed class NullableListEqualityComparer<T> : IEqualityComparer<List<T>?>\n\
         \x20       {\n\
         \x20           private readonly IEqualityComparer<T> _elem;\n\
         \x20           public NullableListEqualityComparer(IEqualityComparer<T> elem) => _elem = elem;\n\
         \x20           public bool Equals(List<T>? x, List<T>? y) => ListEquals(x, y, _elem);\n\
         \x20           public int GetHashCode(List<T>? obj) => ListHashCode(obj, _elem);\n\
         \x20       }\n\
         \x20       public sealed class ImmutableArrayEqualityComparer<T> : IEqualityComparer<ImmutableArray<T>>\n\
         \x20       {\n\
         \x20           private readonly IEqualityComparer<T> _elem;\n\
         \x20           public ImmutableArrayEqualityComparer(IEqualityComparer<T> elem) => _elem = elem;\n\
         \x20           public bool Equals(ImmutableArray<T> x, ImmutableArray<T> y) => ImmutableArrayEquals(x, y, _elem);\n\
         \x20           public int GetHashCode(ImmutableArray<T> obj) => ImmutableArrayHashCode(obj, _elem);\n\
         \x20       }\n\
         \x20       public sealed class NullableImmutableArrayEqualityComparer<T> : IEqualityComparer<ImmutableArray<T>?>\n\
         \x20       {\n\
         \x20           private readonly IEqualityComparer<T> _elem;\n\
         \x20           public NullableImmutableArrayEqualityComparer(IEqualityComparer<T> elem) => _elem = elem;\n\
         \x20           public bool Equals(ImmutableArray<T>? x, ImmutableArray<T>? y) => NullableImmutableArrayEquals(x, y, _elem);\n\
         \x20           public int GetHashCode(ImmutableArray<T>? obj) => NullableImmutableArrayHashCode(obj, _elem);\n\
         \x20       }\n",
    );

    for domain in &ir.domains {
        emit_cs_domain_validator(&mut buf, domain, &ex);
    }

    buf.push_str("    }\n");
    emit_cs_strict_bytes_formatters(&mut buf, ir);
    buf.push_str("}\n");
    normalize_lf(buf)
}

#[derive(Default)]
struct StrictBytesFormatters {
    bytes: bool,
    nullable_bytes: bool,
    bytes_list: bool,
    nullable_bytes_elem_list: bool,
    nullable_bytes_elem_nullable_list: bool,
    bytes_imm_arr: bool,
    nullable_bytes_elem_imm_arr: bool,
    nullable_bytes_elem_nullable_imm_arr: bool,
    nullable_bytes_list: bool,
    nullable_bytes_imm_arr: bool,
}

impl StrictBytesFormatters {
    fn record(&mut self, ty: &TypeRef) {
        match cs_strict_bytes_formatter(ty) {
            Some("__CultgenStrictBytesFormatter") => self.bytes = true,
            Some("__CultgenStrictNullableBytesFormatter") => {
                self.bytes = true;
                self.nullable_bytes = true;
            }
            Some("__CultgenStrictBytesListFormatter") => {
                self.bytes = true;
                self.bytes_list = true;
            }
            Some("__CultgenStrictNullableBytesElemListFormatter") => {
                self.bytes = true;
                self.nullable_bytes = true;
                self.nullable_bytes_elem_list = true;
            }
            Some("__CultgenStrictNullableBytesElemNullableListFormatter") => {
                self.bytes = true;
                self.nullable_bytes = true;
                self.nullable_bytes_elem_list = true;
                self.nullable_bytes_elem_nullable_list = true;
            }
            Some("__CultgenStrictBytesImmutableArrayFormatter") => {
                self.bytes = true;
                self.bytes_imm_arr = true;
            }
            Some("__CultgenStrictNullableBytesElemImmutableArrayFormatter") => {
                self.bytes = true;
                self.nullable_bytes = true;
                self.nullable_bytes_elem_imm_arr = true;
            }
            Some("__CultgenStrictNullableBytesElemNullableImmutableArrayFormatter") => {
                self.bytes = true;
                self.nullable_bytes = true;
                self.nullable_bytes_elem_imm_arr = true;
                self.nullable_bytes_elem_nullable_imm_arr = true;
            }
            Some("__CultgenStrictNullableBytesListFormatter") => {
                self.bytes = true;
                self.bytes_list = true;
                self.nullable_bytes_list = true;
            }
            Some("__CultgenStrictNullableBytesImmutableArrayFormatter") => {
                self.bytes = true;
                self.bytes_imm_arr = true;
                self.nullable_bytes_imm_arr = true;
            }
            _ => {}
        }
    }
}

fn cs_strict_bytes_formatter(ty: &TypeRef) -> Option<&'static str> {
    match ty {
        TypeRef::Bytes => Some("__CultgenStrictBytesFormatter"),
        TypeRef::List(inner) if matches!(inner.as_ref(), TypeRef::Bytes) => {
            Some("__CultgenStrictBytesListFormatter")
        }
        TypeRef::List(inner)
            if matches!(inner.as_ref(), TypeRef::Option(elem) if matches!(elem.as_ref(), TypeRef::Bytes)) =>
        {
            Some("__CultgenStrictNullableBytesElemListFormatter")
        }
        TypeRef::ImmutableArray(inner) if matches!(inner.as_ref(), TypeRef::Bytes) => {
            Some("__CultgenStrictBytesImmutableArrayFormatter")
        }
        TypeRef::ImmutableArray(inner)
            if matches!(inner.as_ref(), TypeRef::Option(elem) if matches!(elem.as_ref(), TypeRef::Bytes)) =>
        {
            Some("__CultgenStrictNullableBytesElemImmutableArrayFormatter")
        }
        TypeRef::Option(inner) => match inner.as_ref() {
            TypeRef::Bytes => Some("__CultgenStrictNullableBytesFormatter"),
            TypeRef::List(elem) if matches!(elem.as_ref(), TypeRef::Bytes) => {
                Some("__CultgenStrictNullableBytesListFormatter")
            }
            TypeRef::List(elem)
                if matches!(elem.as_ref(), TypeRef::Option(b) if matches!(b.as_ref(), TypeRef::Bytes)) =>
            {
                Some("__CultgenStrictNullableBytesElemNullableListFormatter")
            }
            TypeRef::ImmutableArray(elem) if matches!(elem.as_ref(), TypeRef::Bytes) => {
                Some("__CultgenStrictNullableBytesImmutableArrayFormatter")
            }
            TypeRef::ImmutableArray(elem)
                if matches!(elem.as_ref(), TypeRef::Option(b) if matches!(b.as_ref(), TypeRef::Bytes)) =>
            {
                Some("__CultgenStrictNullableBytesElemNullableImmutableArrayFormatter")
            }
            _ => None,
        },
        _ => None,
    }
}

fn emit_cs_strict_bytes_formatters(buf: &mut String, ir: &NormalizedIr) {
    let mut set = StrictBytesFormatters::default();
    for rec in &ir.records {
        if !rec.used_standalone {
            continue;
        }
        for slot in &rec.slots {
            set.record(&slot.ty);
        }
    }
    for union in &ir.unions {
        for arm in &union.arms {
            for slot in &arm.flattened_slots {
                set.record(&slot.ty);
            }
        }
    }
    for doc in &ir.documents {
        for slot in &doc.slots {
            set.record(&slot.ty);
        }
    }

    if !set.bytes {
        return;
    }

    buf.push_str("\n#pragma warning disable MsgPack009\n");

    if set.bytes {
        buf.push_str(
            "\n    internal sealed class __CultgenStrictBytesFormatter : global::MessagePack.Formatters.IMessagePackFormatter<ReadOnlyMemory<byte>>\n\
             \x20   {\n\
             \x20       internal static ReadOnlyMemory<byte> ReadStrict(ref global::MessagePack.MessagePackReader reader)\n\
             \x20       {\n\
             \x20           if (reader.TryReadNil())\n\
             \x20           {\n\
             \x20               throw new global::MessagePack.MessagePackSerializationException(\"Unexpected nil for non-optional Bytes.\");\n\
             \x20           }\n\
             \x20           var seq = reader.ReadBytes();\n\
             \x20           if (!seq.HasValue)\n\
             \x20           {\n\
             \x20               throw new global::MessagePack.MessagePackSerializationException(\"Unexpected nil for non-optional Bytes.\");\n\
             \x20           }\n\
             \x20           if (seq.Value.Length == 0)\n\
             \x20           {\n\
             \x20               return ReadOnlyMemory<byte>.Empty;\n\
             \x20           }\n\
             \x20           return global::System.Buffers.BuffersExtensions.ToArray(seq.Value);\n\
             \x20       }\n\
             \n\
             \x20       public void Serialize(ref global::MessagePack.MessagePackWriter writer, ReadOnlyMemory<byte> value, global::MessagePack.MessagePackSerializerOptions options)\n\
             \x20       {\n\
             \x20           writer.Write(value.Span);\n\
             \x20       }\n\
             \n\
             \x20       public ReadOnlyMemory<byte> Deserialize(ref global::MessagePack.MessagePackReader reader, global::MessagePack.MessagePackSerializerOptions options)\n\
             \x20       {\n\
             \x20           return ReadStrict(ref reader);\n\
             \x20       }\n\
             \x20   }\n",
        );
    }

    if set.bytes_list {
        buf.push_str(
            "\n    internal sealed class __CultgenStrictBytesListFormatter : global::MessagePack.Formatters.IMessagePackFormatter<List<ReadOnlyMemory<byte>>>\n\
             \x20   {\n\
             \x20       internal static List<ReadOnlyMemory<byte>> ReadStrictList(ref global::MessagePack.MessagePackReader reader, global::MessagePack.MessagePackSerializerOptions options)\n\
             \x20       {\n\
             \x20           var count = reader.ReadArrayHeader();\n\
             \x20           options.Security.DepthStep(ref reader);\n\
             \x20           try\n\
             \x20           {\n\
             \x20               var list = new List<ReadOnlyMemory<byte>>(Math.Min(count, 4096));\n\
             \x20               for (var i = 0; i < count; i++)\n\
             \x20               {\n\
             \x20                   list.Add(__CultgenStrictBytesFormatter.ReadStrict(ref reader));\n\
             \x20               }\n\
             \x20               return list;\n\
             \x20           }\n\
             \x20           finally\n\
             \x20           {\n\
             \x20               reader.Depth--;\n\
             \x20           }\n\
             \x20       }\n\
             \n\
             \x20       public void Serialize(ref global::MessagePack.MessagePackWriter writer, List<ReadOnlyMemory<byte>> value, global::MessagePack.MessagePackSerializerOptions options)\n\
             \x20       {\n\
             \x20           if (value is null)\n\
             \x20           {\n\
             \x20               throw new global::MessagePack.MessagePackSerializationException(\"Non-optional List<Bytes> cannot be null.\");\n\
             \x20           }\n\
             \x20           writer.WriteArrayHeader(value.Count);\n\
             \x20           for (var i = 0; i < value.Count; i++)\n\
             \x20           {\n\
             \x20               writer.Write(value[i].Span);\n\
             \x20           }\n\
             \x20       }\n\
             \n\
             \x20       public List<ReadOnlyMemory<byte>> Deserialize(ref global::MessagePack.MessagePackReader reader, global::MessagePack.MessagePackSerializerOptions options)\n\
             \x20       {\n\
             \x20           if (reader.TryReadNil())\n\
             \x20           {\n\
             \x20               throw new global::MessagePack.MessagePackSerializationException(\"Unexpected nil for non-optional List<Bytes>.\");\n\
             \x20           }\n\
             \x20           return ReadStrictList(ref reader, options);\n\
             \x20       }\n\
             \x20   }\n",
        );
    }

    if set.nullable_bytes_list {
        buf.push_str(
            "\n    internal sealed class __CultgenStrictNullableBytesListFormatter : global::MessagePack.Formatters.IMessagePackFormatter<List<ReadOnlyMemory<byte>>?>\n\
             \x20   {\n\
             \x20       public void Serialize(ref global::MessagePack.MessagePackWriter writer, List<ReadOnlyMemory<byte>>? value, global::MessagePack.MessagePackSerializerOptions options)\n\
             \x20       {\n\
             \x20           if (value is null)\n\
             \x20           {\n\
             \x20               writer.WriteNil();\n\
             \x20               return;\n\
             \x20           }\n\
             \x20           writer.WriteArrayHeader(value.Count);\n\
             \x20           for (var i = 0; i < value.Count; i++)\n\
             \x20           {\n\
             \x20               writer.Write(value[i].Span);\n\
             \x20           }\n\
             \x20       }\n\
             \n\
             \x20       public List<ReadOnlyMemory<byte>>? Deserialize(ref global::MessagePack.MessagePackReader reader, global::MessagePack.MessagePackSerializerOptions options)\n\
             \x20       {\n\
             \x20           if (reader.TryReadNil())\n\
             \x20           {\n\
             \x20               return null;\n\
             \x20           }\n\
             \x20           return __CultgenStrictBytesListFormatter.ReadStrictList(ref reader, options);\n\
             \x20       }\n\
             \x20   }\n",
        );
    }

    if set.bytes_imm_arr {
        buf.push_str(
            "\n    internal sealed class __CultgenStrictBytesImmutableArrayFormatter : global::MessagePack.Formatters.IMessagePackFormatter<ImmutableArray<ReadOnlyMemory<byte>>>\n\
             \x20   {\n\
             \x20       internal static ImmutableArray<ReadOnlyMemory<byte>> ReadStrictImmutableArray(ref global::MessagePack.MessagePackReader reader, global::MessagePack.MessagePackSerializerOptions options)\n\
             \x20       {\n\
             \x20           var count = reader.ReadArrayHeader();\n\
             \x20           options.Security.DepthStep(ref reader);\n\
             \x20           try\n\
             \x20           {\n\
             \x20               var builder = ImmutableArray.CreateBuilder<ReadOnlyMemory<byte>>(Math.Min(count, 4096));\n\
             \x20               for (var i = 0; i < count; i++)\n\
             \x20               {\n\
             \x20                   builder.Add(__CultgenStrictBytesFormatter.ReadStrict(ref reader));\n\
             \x20               }\n\
             \x20               return builder.Count == builder.Capacity ? builder.MoveToImmutable() : builder.ToImmutable();\n\
             \x20           }\n\
             \x20           finally\n\
             \x20           {\n\
             \x20               reader.Depth--;\n\
             \x20           }\n\
             \x20       }\n\
             \n\
             \x20       public void Serialize(ref global::MessagePack.MessagePackWriter writer, ImmutableArray<ReadOnlyMemory<byte>> value, global::MessagePack.MessagePackSerializerOptions options)\n\
             \x20       {\n\
             \x20           if (value.IsDefault)\n\
             \x20           {\n\
             \x20               throw new global::MessagePack.MessagePackSerializationException(\"Non-optional ImmutableArray<Bytes> cannot be default.\");\n\
             \x20           }\n\
             \x20           writer.WriteArrayHeader(value.Length);\n\
             \x20           for (var i = 0; i < value.Length; i++)\n\
             \x20           {\n\
             \x20               writer.Write(value[i].Span);\n\
             \x20           }\n\
             \x20       }\n\
             \n\
             \x20       public ImmutableArray<ReadOnlyMemory<byte>> Deserialize(ref global::MessagePack.MessagePackReader reader, global::MessagePack.MessagePackSerializerOptions options)\n\
             \x20       {\n\
             \x20           if (reader.TryReadNil())\n\
             \x20           {\n\
             \x20               throw new global::MessagePack.MessagePackSerializationException(\"Unexpected nil for non-optional ImmutableArray<Bytes>.\");\n\
             \x20           }\n\
             \x20           return ReadStrictImmutableArray(ref reader, options);\n\
             \x20       }\n\
             \x20   }\n",
        );
    }

    if set.nullable_bytes_imm_arr {
        buf.push_str(
            "\n    internal sealed class __CultgenStrictNullableBytesImmutableArrayFormatter : global::MessagePack.Formatters.IMessagePackFormatter<ImmutableArray<ReadOnlyMemory<byte>>?>\n\
             \x20   {\n\
             \x20       public void Serialize(ref global::MessagePack.MessagePackWriter writer, ImmutableArray<ReadOnlyMemory<byte>>? value, global::MessagePack.MessagePackSerializerOptions options)\n\
             \x20       {\n\
             \x20           if (!value.HasValue)\n\
             \x20           {\n\
             \x20               writer.WriteNil();\n\
             \x20               return;\n\
             \x20           }\n\
             \x20           var arr = value.Value;\n\
             \x20           if (arr.IsDefault)\n\
             \x20           {\n\
             \x20               throw new global::MessagePack.MessagePackSerializationException(\"Non-optional ImmutableArray<Bytes> cannot be default.\");\n\
             \x20           }\n\
             \x20           writer.WriteArrayHeader(arr.Length);\n\
             \x20           for (var i = 0; i < arr.Length; i++)\n\
             \x20           {\n\
             \x20               writer.Write(arr[i].Span);\n\
             \x20           }\n\
             \x20       }\n\
             \n\
             \x20       public ImmutableArray<ReadOnlyMemory<byte>>? Deserialize(ref global::MessagePack.MessagePackReader reader, global::MessagePack.MessagePackSerializerOptions options)\n\
             \x20       {\n\
             \x20           if (reader.TryReadNil())\n\
             \x20           {\n\
             \x20               return null;\n\
             \x20           }\n\
             \x20           return __CultgenStrictBytesImmutableArrayFormatter.ReadStrictImmutableArray(ref reader, options);\n\
             \x20       }\n\
             \x20   }\n",
        );
    }

    if set.nullable_bytes {
        buf.push_str(
            "\n    internal sealed class __CultgenStrictNullableBytesFormatter : global::MessagePack.Formatters.IMessagePackFormatter<ReadOnlyMemory<byte>?>\n\
             \x20   {\n\
             \x20       internal static ReadOnlyMemory<byte>? ReadStrictNullable(ref global::MessagePack.MessagePackReader reader)\n\
             \x20       {\n\
             \x20           if (reader.TryReadNil())\n\
             \x20           {\n\
             \x20               return null;\n\
             \x20           }\n\
             \x20           return __CultgenStrictBytesFormatter.ReadStrict(ref reader);\n\
             \x20       }\n\
             \n\
             \x20       public void Serialize(ref global::MessagePack.MessagePackWriter writer, ReadOnlyMemory<byte>? value, global::MessagePack.MessagePackSerializerOptions options)\n\
             \x20       {\n\
             \x20           if (!value.HasValue)\n\
             \x20           {\n\
             \x20               writer.WriteNil();\n\
             \x20               return;\n\
             \x20           }\n\
             \x20           writer.Write(value.Value.Span);\n\
             \x20       }\n\
             \n\
             \x20       public ReadOnlyMemory<byte>? Deserialize(ref global::MessagePack.MessagePackReader reader, global::MessagePack.MessagePackSerializerOptions options)\n\
             \x20       {\n\
             \x20           return ReadStrictNullable(ref reader);\n\
             \x20       }\n\
             \x20   }\n",
        );
    }

    if set.nullable_bytes_elem_list {
        buf.push_str(
            "\n    internal sealed class __CultgenStrictNullableBytesElemListFormatter : global::MessagePack.Formatters.IMessagePackFormatter<List<ReadOnlyMemory<byte>?>>\n\
             \x20   {\n\
             \x20       internal static List<ReadOnlyMemory<byte>?> ReadStrictNullableList(ref global::MessagePack.MessagePackReader reader, global::MessagePack.MessagePackSerializerOptions options)\n\
             \x20       {\n\
             \x20           var count = reader.ReadArrayHeader();\n\
             \x20           options.Security.DepthStep(ref reader);\n\
             \x20           try\n\
             \x20           {\n\
             \x20               var list = new List<ReadOnlyMemory<byte>?>(Math.Min(count, 4096));\n\
             \x20               for (var i = 0; i < count; i++)\n\
             \x20               {\n\
             \x20                   list.Add(__CultgenStrictNullableBytesFormatter.ReadStrictNullable(ref reader));\n\
             \x20               }\n\
             \x20               return list;\n\
             \x20           }\n\
             \x20           finally\n\
             \x20           {\n\
             \x20               reader.Depth--;\n\
             \x20           }\n\
             \x20       }\n\
             \n\
             \x20       public void Serialize(ref global::MessagePack.MessagePackWriter writer, List<ReadOnlyMemory<byte>?> value, global::MessagePack.MessagePackSerializerOptions options)\n\
             \x20       {\n\
             \x20           if (value is null)\n\
             \x20           {\n\
             \x20               throw new global::MessagePack.MessagePackSerializationException(\"Non-optional List<Option<Bytes>> cannot be null.\");\n\
             \x20           }\n\
             \x20           writer.WriteArrayHeader(value.Count);\n\
             \x20           for (var i = 0; i < value.Count; i++)\n\
             \x20           {\n\
             \x20               var item = value[i];\n\
             \x20               if (!item.HasValue) writer.WriteNil(); else writer.Write(item.Value.Span);\n\
             \x20           }\n\
             \x20       }\n\
             \n\
             \x20       public List<ReadOnlyMemory<byte>?> Deserialize(ref global::MessagePack.MessagePackReader reader, global::MessagePack.MessagePackSerializerOptions options)\n\
             \x20       {\n\
             \x20           if (reader.TryReadNil())\n\
             \x20           {\n\
             \x20               throw new global::MessagePack.MessagePackSerializationException(\"Unexpected nil for non-optional List<Option<Bytes>>.\");\n\
             \x20           }\n\
             \x20           return ReadStrictNullableList(ref reader, options);\n\
             \x20       }\n\
             \x20   }\n",
        );
    }

    if set.nullable_bytes_elem_nullable_list {
        buf.push_str(
            "\n    internal sealed class __CultgenStrictNullableBytesElemNullableListFormatter : global::MessagePack.Formatters.IMessagePackFormatter<List<ReadOnlyMemory<byte>?>?>\n\
             \x20   {\n\
             \x20       public void Serialize(ref global::MessagePack.MessagePackWriter writer, List<ReadOnlyMemory<byte>?>? value, global::MessagePack.MessagePackSerializerOptions options)\n\
             \x20       {\n\
             \x20           if (value is null)\n\
             \x20           {\n\
             \x20               writer.WriteNil();\n\
             \x20               return;\n\
             \x20           }\n\
             \x20           writer.WriteArrayHeader(value.Count);\n\
             \x20           for (var i = 0; i < value.Count; i++)\n\
             \x20           {\n\
             \x20               var item = value[i];\n\
             \x20               if (!item.HasValue) writer.WriteNil(); else writer.Write(item.Value.Span);\n\
             \x20           }\n\
             \x20       }\n\
             \n\
             \x20       public List<ReadOnlyMemory<byte>?>? Deserialize(ref global::MessagePack.MessagePackReader reader, global::MessagePack.MessagePackSerializerOptions options)\n\
             \x20       {\n\
             \x20           if (reader.TryReadNil())\n\
             \x20           {\n\
             \x20               return null;\n\
             \x20           }\n\
             \x20           return __CultgenStrictNullableBytesElemListFormatter.ReadStrictNullableList(ref reader, options);\n\
             \x20       }\n\
             \x20   }\n",
        );
    }

    if set.nullable_bytes_elem_imm_arr {
        buf.push_str(
            "\n    internal sealed class __CultgenStrictNullableBytesElemImmutableArrayFormatter : global::MessagePack.Formatters.IMessagePackFormatter<ImmutableArray<ReadOnlyMemory<byte>?>>\n\
             \x20   {\n\
             \x20       internal static ImmutableArray<ReadOnlyMemory<byte>?> ReadStrictNullableImmutableArray(ref global::MessagePack.MessagePackReader reader, global::MessagePack.MessagePackSerializerOptions options)\n\
             \x20       {\n\
             \x20           var count = reader.ReadArrayHeader();\n\
             \x20           options.Security.DepthStep(ref reader);\n\
             \x20           try\n\
             \x20           {\n\
             \x20               var builder = ImmutableArray.CreateBuilder<ReadOnlyMemory<byte>?>(Math.Min(count, 4096));\n\
             \x20               for (var i = 0; i < count; i++)\n\
             \x20               {\n\
             \x20                   builder.Add(__CultgenStrictNullableBytesFormatter.ReadStrictNullable(ref reader));\n\
             \x20               }\n\
             \x20               return builder.Count == builder.Capacity ? builder.MoveToImmutable() : builder.ToImmutable();\n\
             \x20           }\n\
             \x20           finally\n\
             \x20           {\n\
             \x20               reader.Depth--;\n\
             \x20           }\n\
             \x20       }\n\
             \n\
             \x20       public void Serialize(ref global::MessagePack.MessagePackWriter writer, ImmutableArray<ReadOnlyMemory<byte>?> value, global::MessagePack.MessagePackSerializerOptions options)\n\
             \x20       {\n\
             \x20           if (value.IsDefault)\n\
             \x20           {\n\
             \x20               throw new global::MessagePack.MessagePackSerializationException(\"Non-optional ImmutableArray<Option<Bytes>> cannot be default.\");\n\
             \x20           }\n\
             \x20           writer.WriteArrayHeader(value.Length);\n\
             \x20           for (var i = 0; i < value.Length; i++)\n\
             \x20           {\n\
             \x20               var item = value[i];\n\
             \x20               if (!item.HasValue) writer.WriteNil(); else writer.Write(item.Value.Span);\n\
             \x20           }\n\
             \x20       }\n\
             \n\
             \x20       public ImmutableArray<ReadOnlyMemory<byte>?> Deserialize(ref global::MessagePack.MessagePackReader reader, global::MessagePack.MessagePackSerializerOptions options)\n\
             \x20       {\n\
             \x20           if (reader.TryReadNil())\n\
             \x20           {\n\
             \x20               throw new global::MessagePack.MessagePackSerializationException(\"Unexpected nil for non-optional ImmutableArray<Option<Bytes>>.\");\n\
             \x20           }\n\
             \x20           return ReadStrictNullableImmutableArray(ref reader, options);\n\
             \x20       }\n\
             \x20   }\n",
        );
    }

    if set.nullable_bytes_elem_nullable_imm_arr {
        buf.push_str(
            "\n    internal sealed class __CultgenStrictNullableBytesElemNullableImmutableArrayFormatter : global::MessagePack.Formatters.IMessagePackFormatter<ImmutableArray<ReadOnlyMemory<byte>?>?>\n\
             \x20   {\n\
             \x20       public void Serialize(ref global::MessagePack.MessagePackWriter writer, ImmutableArray<ReadOnlyMemory<byte>?>? value, global::MessagePack.MessagePackSerializerOptions options)\n\
             \x20       {\n\
             \x20           if (!value.HasValue)\n\
             \x20           {\n\
             \x20               writer.WriteNil();\n\
             \x20               return;\n\
             \x20           }\n\
             \x20           var arr = value.Value;\n\
             \x20           if (arr.IsDefault)\n\
             \x20           {\n\
             \x20               throw new global::MessagePack.MessagePackSerializationException(\"Non-optional ImmutableArray<Option<Bytes>> cannot be default.\");\n\
             \x20           }\n\
             \x20           writer.WriteArrayHeader(arr.Length);\n\
             \x20           for (var i = 0; i < arr.Length; i++)\n\
             \x20           {\n\
             \x20               var item = arr[i];\n\
             \x20               if (!item.HasValue) writer.WriteNil(); else writer.Write(item.Value.Span);\n\
             \x20           }\n\
             \x20       }\n\
             \n\
             \x20       public ImmutableArray<ReadOnlyMemory<byte>?>? Deserialize(ref global::MessagePack.MessagePackReader reader, global::MessagePack.MessagePackSerializerOptions options)\n\
             \x20       {\n\
             \x20           if (reader.TryReadNil())\n\
             \x20           {\n\
             \x20               return null;\n\
             \x20           }\n\
             \x20           return __CultgenStrictNullableBytesElemImmutableArrayFormatter.ReadStrictNullableImmutableArray(ref reader, options);\n\
             \x20       }\n\
             \x20   }\n",
        );
    }

    buf.push_str("#pragma warning restore MsgPack009\n");
}

fn emit_cs_domain_validator(buf: &mut String, domain: &DomainDef, ex: &str) {
    let name = &domain.name;
    let prim = cs_domain_prim(domain.base);
    let is_string = matches!(domain.base, DomainBase::String | DomainBase::CharScalar);
    let is_byte = matches!(domain.base, DomainBase::U8 | DomainBase::Channel);

    let _ = writeln!(
        buf,
        "        public static {prim} Validate{name}({prim} value)"
    );
    buf.push_str("        {\n");

    if is_string {
        let _ = writeln!(
            buf,
            "            if (value is null) throw new {ex}(\"{name}\", \"present\");"
        );
        if domain.base == DomainBase::CharScalar
            && !domain
                .rules
                .iter()
                .any(|r| matches!(r, DomainRule::SingleScalar))
        {
            emit_cs_single_scalar_check(buf, name, ex);
        }
        for rule in &domain.rules {
            match rule {
                DomainRule::Present => {}
                DomainRule::NonEmpty => {
                    let _ = writeln!(
                        buf,
                        "            if (value.Length == 0) throw new {ex}(\"{name}\", \"non_empty\");"
                    );
                }
                DomainRule::SingleScalar => {
                    emit_cs_single_scalar_check(buf, name, ex);
                }
                DomainRule::AsciiLen { min, max } => {
                    let _ = writeln!(
                        buf,
                        "            if (value.Length < {min} || value.Length > {max}) throw new {ex}(\"{name}\", \"ascii_len\");"
                    );
                    buf.push_str("            for (var i = 0; i < value.Length; i++)\n");
                    buf.push_str("            {\n");
                    let _ = writeln!(
                        buf,
                        "                if (value[i] > 0x7f) throw new {ex}(\"{name}\", \"ascii_len\");"
                    );
                    buf.push_str("            }\n");
                }
                DomainRule::PrintableAsciiLen { min, max } => {
                    let _ = writeln!(
                        buf,
                        "            if (value.Length < {min} || value.Length > {max}) throw new {ex}(\"{name}\", \"printable_ascii_len\");"
                    );
                    buf.push_str("            for (var i = 0; i < value.Length; i++)\n");
                    buf.push_str("            {\n");
                    let _ = writeln!(
                        buf,
                        "                if (value[i] < 0x20 || value[i] > 0x7e) throw new {ex}(\"{name}\", \"printable_ascii_len\");"
                    );
                    buf.push_str("            }\n");
                }
                DomainRule::Forbid(forbidden) => {
                    let esc = escape_cs_str(forbidden);
                    let _ = writeln!(
                        buf,
                        "            if (value.IndexOf(\"{esc}\", StringComparison.Ordinal) >= 0) throw new {ex}(\"{name}\", \"forbid\");"
                    );
                }
                DomainRule::NoControl => {
                    buf.push_str("            foreach (var c in value)\n");
                    buf.push_str("            {\n");
                    let _ = writeln!(
                        buf,
                        "                if (char.IsControl(c)) throw new {ex}(\"{name}\", \"no_control\");"
                    );
                    buf.push_str("            }\n");
                }
                _ => {}
            }
        }
    } else {
        for rule in &domain.rules {
            match rule {
                DomainRule::Finite => {
                    let _ = writeln!(
                        buf,
                        "            if (double.IsNaN(value) || double.IsInfinity(value)) throw new {ex}(\"{name}\", \"finite\");"
                    );
                }
                DomainRule::NonNegative => {
                    if domain.base == DomainBase::F64 {
                        let _ = writeln!(
                            buf,
                            "            if (!(value >= 0.0)) throw new {ex}(\"{name}\", \"non_negative\");"
                        );
                    } else if !is_byte {
                        let _ = writeln!(
                            buf,
                            "            if (value < 0) throw new {ex}(\"{name}\", \"non_negative\");"
                        );
                    }
                }
                DomainRule::Min(m) => {
                    if domain.base == DomainBase::F64 {
                        let lit = format_cs_double(*m);
                        let _ = writeln!(
                            buf,
                            "            if (!(value >= {lit})) throw new {ex}(\"{name}\", \"min\");"
                        );
                    } else {
                        match int_min_bound(*m) {
                            IntBoundCheck::AlwaysPasses => {}
                            IntBoundCheck::AlwaysFails => {
                                let _ = writeln!(buf, "            throw new {ex}(\"{name}\", \"min\");");
                            }
                            IntBoundCheck::Compare(bound) => {
                                if !(is_byte && bound <= 0) {
                                    let _ = writeln!(
                                        buf,
                                        "            if (value < {bound}) throw new {ex}(\"{name}\", \"min\");"
                                    );
                                }
                            }
                        }
                    }
                }
                DomainRule::Max(m) => {
                    if domain.base == DomainBase::F64 {
                        let lit = format_cs_double(*m);
                        let _ = writeln!(
                            buf,
                            "            if (!(value <= {lit})) throw new {ex}(\"{name}\", \"max\");"
                        );
                    } else {
                        match int_max_bound(*m) {
                            IntBoundCheck::AlwaysPasses => {}
                            IntBoundCheck::AlwaysFails => {
                                let _ = writeln!(buf, "            throw new {ex}(\"{name}\", \"max\");");
                            }
                            IntBoundCheck::Compare(bound) => {
                                if !(is_byte && bound >= 255) {
                                    let _ = writeln!(
                                        buf,
                                        "            if (value > {bound}) throw new {ex}(\"{name}\", \"max\");"
                                    );
                                }
                            }
                        }
                    }
                }
                DomainRule::Range { min, max } => {
                    if domain.base == DomainBase::F64 {
                        let lo = format_cs_double(*min);
                        let hi = format_cs_double(*max);
                        let _ = writeln!(
                            buf,
                            "            if (!(value >= {lo} && value <= {hi})) throw new {ex}(\"{name}\", \"range\");"
                        );
                    } else {
                        let lo_check = match int_min_bound(*min) {
                            IntBoundCheck::AlwaysPasses => None,
                            IntBoundCheck::AlwaysFails => Some("true".to_string()),
                            IntBoundCheck::Compare(lo) => {
                                if is_byte && lo <= 0 {
                                    None
                                } else {
                                    Some(format!("value < {lo}"))
                                }
                            }
                        };
                        let hi_check = match int_max_bound(*max) {
                            IntBoundCheck::AlwaysPasses => None,
                            IntBoundCheck::AlwaysFails => Some("true".to_string()),
                            IntBoundCheck::Compare(hi) => {
                                if is_byte && hi >= 255 {
                                    None
                                } else {
                                    Some(format!("value > {hi}"))
                                }
                            }
                        };
                        match (lo_check, hi_check) {
                            (Some(a), Some(b)) => {
                                if a == "true" || b == "true" {
                                    let _ = writeln!(
                                        buf,
                                        "            throw new {ex}(\"{name}\", \"range\");"
                                    );
                                } else {
                                    let _ = writeln!(
                                        buf,
                                        "            if ({a} || {b}) throw new {ex}(\"{name}\", \"range\");"
                                    );
                                }
                            }
                            (Some(a), None) => {
                                if a == "true" {
                                    let _ = writeln!(
                                        buf,
                                        "            throw new {ex}(\"{name}\", \"range\");"
                                    );
                                } else {
                                    let _ = writeln!(
                                        buf,
                                        "            if ({a}) throw new {ex}(\"{name}\", \"range\");"
                                    );
                                }
                            }
                            (None, Some(b)) => {
                                if b == "true" {
                                    let _ = writeln!(
                                        buf,
                                        "            throw new {ex}(\"{name}\", \"range\");"
                                    );
                                } else {
                                    let _ = writeln!(
                                        buf,
                                        "            if ({b}) throw new {ex}(\"{name}\", \"range\");"
                                    );
                                }
                            }
                            (None, None) => {}
                        }
                    }
                }
                _ => {}
            }
        }
    }

    buf.push_str("            return value;\n");
    buf.push_str("        }\n");
}

fn emit_cs_single_scalar_check(buf: &mut String, name: &str, ex: &str) {
    buf.push_str("            if (value.Length == 1)\n");
    buf.push_str("            {\n");
    let _ = writeln!(
        buf,
        "                if (char.IsSurrogate(value[0])) throw new {ex}(\"{name}\", \"single_scalar\");"
    );
    buf.push_str("            }\n");
    buf.push_str("            else if (value.Length == 2)\n");
    buf.push_str("            {\n");
    let _ = writeln!(
        buf,
        "                if (!char.IsSurrogatePair(value[0], value[1])) throw new {ex}(\"{name}\", \"single_scalar\");"
    );
    buf.push_str("            }\n");
    buf.push_str("            else\n");
    buf.push_str("            {\n");
    let _ = writeln!(
        buf,
        "                throw new {ex}(\"{name}\", \"single_scalar\");"
    );
    buf.push_str("            }\n");
}

fn emit_slot_validation_expr(
    var: &str,
    pascal_slot: &str,
    ty: &TypeRef,
    domains: &BTreeMap<&str, &DomainDef>,
) -> String {
    let raw_var = var.strip_prefix('@').unwrap_or(var);
    match ty {
        TypeRef::String | TypeRef::Ref(_) => {
            format!("__CultgenDomain.Present({var}, \"{pascal_slot}\")")
        }
        TypeRef::Named(n) => {
            if let Some(d) = domains.get(n.as_str()) {
                if matches!(d.base, DomainBase::String | DomainBase::CharScalar) {
                    format!(
                        "__CultgenDomain.Validate{n}(__CultgenDomain.Present({var}, \"{pascal_slot}\"))"
                    )
                } else {
                    format!("__CultgenDomain.Validate{n}({var})")
                }
            } else {
                format!("__CultgenDomain.Present({var}, \"{pascal_slot}\")")
            }
        }
        TypeRef::Option(inner) => match inner.as_ref() {
            TypeRef::Bytes => format!("{var} is {{ }} __b_{raw_var} ? __b_{raw_var}.ToArray() : (ReadOnlyMemory<byte>?)null"),
            TypeRef::Named(n) if domains.contains_key(n.as_str()) => {
                let d = domains[n.as_str()];
                if matches!(d.base, DomainBase::String | DomainBase::CharScalar) {
                    format!("{var} is null ? null : __CultgenDomain.Validate{n}({var})")
                } else {
                    format!("{var} is {{ }} __v_{raw_var} ? __CultgenDomain.Validate{n}(__v_{raw_var}) : ({}?)null", cs_domain_prim(d.base))
                }
            }
            TypeRef::List(elem) => {
                let check = emit_list_items_check(
                    &format!("__l_{raw_var}"),
                    pascal_slot,
                    elem,
                    domains,
                    false,
                );
                format!("{var} is {{ }} __l_{raw_var} ? {check} : null")
            }
            TypeRef::ImmutableArray(elem) => {
                let present = format!("__CultgenDomain.PresentImmutableArray(__l_{raw_var}, \"{pascal_slot}\")");
                let check = emit_list_items_check(
                    &present,
                    pascal_slot,
                    elem,
                    domains,
                    true,
                );
                format!("{var} is {{ }} __l_{raw_var} ? {check} : ({}?)null", cs_type(inner, domains))
            }
            _ => var.to_string(),
        },
        TypeRef::List(elem) => {
            let present = format!("__CultgenDomain.Present({var}, \"{pascal_slot}\")");
            emit_list_items_check(&present, pascal_slot, elem, domains, false)
        }
        TypeRef::ImmutableArray(elem) => {
            let present = format!("__CultgenDomain.PresentImmutableArray({var}, \"{pascal_slot}\")");
            emit_list_items_check(&present, pascal_slot, elem, domains, true)
        }
        _ => var.to_string(),
    }
}

fn emit_list_items_check(
    list_expr: &str,
    pascal_slot: &str,
    elem: &TypeRef,
    domains: &BTreeMap<&str, &DomainDef>,
    is_immutable: bool,
) -> String {
    if let TypeRef::Option(_) = elem {
        // Nullable items allowed; if domain inner, check non-null items via helper?
        // For Option<Domain> in list, handle if needed:
        if let TypeRef::Option(inner) = elem
            && let TypeRef::Named(n) = inner.as_ref()
            && domains.contains_key(n.as_str())
        {
            // Keep simple inline validation via helper not needed if loop; wait: expression context!
            return list_expr.to_string();
        }
        return list_expr.to_string();
    }
    if matches!(elem, TypeRef::Bytes) {
        return list_expr.to_string();
    }
    if matches!(elem, TypeRef::Named(n) if domains.contains_key(n.as_str()))
        || !cs_is_value_type(elem, domains)
    {
        if !cs_is_value_type(elem, domains) {
            return format!("__CultgenDomain.NonNullItems({list_expr}, \"{pascal_slot}\")");
        }
    }
    let _ = is_immutable;
    list_expr.to_string()
}

fn emit_list_domain_loop(
    buf: &mut String,
    indent: &str,
    prop_expr: &str,
    ty: &TypeRef,
    domains: &BTreeMap<&str, &DomainDef>,
) {
    let (elem, is_imm, is_opt) = match ty {
        TypeRef::List(e) => (e.as_ref(), false, false),
        TypeRef::ImmutableArray(e) => (e.as_ref(), true, false),
        TypeRef::Option(inner) => match inner.as_ref() {
            TypeRef::List(e) => (e.as_ref(), false, true),
            TypeRef::ImmutableArray(e) => (e.as_ref(), true, true),
            _ => return,
        },
        _ => return,
    };

    let (inner_elem, elem_opt) = match elem {
        TypeRef::Option(e) => (e.as_ref(), true),
        other => (other, false),
    };

    let TypeRef::Named(dname) = inner_elem else {
        return;
    };
    if !domains.contains_key(dname.as_str()) {
        return;
    }

    let len_prop = if is_imm { "Length" } else { "Count" };
    let raw_prop = prop_expr.strip_prefix('@').unwrap_or(prop_expr);
    if is_opt {
        let _ = writeln!(buf, "{indent}if ({prop_expr} is {{ }} __arr_{raw_prop})");
        let _ = writeln!(buf, "{indent}{{");
        let _ = writeln!(buf, "{indent}    for (var i = 0; i < __arr_{raw_prop}.{len_prop}; i++)");
        let _ = writeln!(buf, "{indent}    {{");
        if elem_opt {
            let _ = writeln!(buf, "{indent}        if (__arr_{raw_prop}[i] is {{ }} __item) __CultgenDomain.Validate{dname}(__item);");
        } else {
            let _ = writeln!(buf, "{indent}        __CultgenDomain.Validate{dname}(__arr_{raw_prop}[i]);");
        }
        let _ = writeln!(buf, "{indent}    }}");
        let _ = writeln!(buf, "{indent}}}");
    } else {
        let _ = writeln!(buf, "{indent}for (var i = 0; i < {prop_expr}.{len_prop}; i++)");
        let _ = writeln!(buf, "{indent}{{");
        if elem_opt {
            let _ = writeln!(buf, "{indent}    if ({prop_expr}[i] is {{ }} __item) __CultgenDomain.Validate{dname}(__item);");
        } else {
            let _ = writeln!(buf, "{indent}    __CultgenDomain.Validate{dname}({prop_expr}[i]);");
        }
        let _ = writeln!(buf, "{indent}}}");
    }
}

fn cs_default_expr(
    default: &DefaultValue,
    ty: &TypeRef,
    ir: &NormalizedIr,
    domains: &BTreeMap<&str, &DomainDef>,
) -> String {
    match default {
        DefaultValue::Null => "null".to_string(),
        DefaultValue::Bool(b) => if *b { "true" } else { "false" }.to_string(),
        DefaultValue::Int(i) => {
            if matches!(ty, TypeRef::I64 | TypeRef::I64Bits)
                || matches!(ty, TypeRef::Named(n) if domains.get(n.as_str()).is_some_and(|d| d.base == DomainBase::I64))
            {
                format!("{i}L")
            } else if matches!(ty, TypeRef::Named(n) if domains.get(n.as_str()).is_some_and(|d| matches!(d.base, DomainBase::U8 | DomainBase::Channel))) {
                format!("(byte){i}")
            } else {
                format!("{i}")
            }
        }
        DefaultValue::Float(f) => format_cs_double(*f),
        DefaultValue::String(s) => format!("\"{}\"", escape_cs_str(s)),
        DefaultValue::EmptyBytes => "Array.Empty<byte>()".to_string(),
        DefaultValue::EmptyList => {
            let inner_ty = match ty {
                TypeRef::Option(inner) => inner.as_ref(),
                other => other,
            };
            match inner_ty {
                TypeRef::ImmutableArray(elem) => {
                    format!("ImmutableArray<{}>.Empty", cs_type(elem, domains))
                }
                TypeRef::List(elem) => format!("new List<{}>()", cs_type(elem, domains)),
                _ => "null!".to_string(),
            }
        }
        DefaultValue::Variant { variant } => {
            let inner_ty = match ty {
                TypeRef::Option(inner) => inner.as_ref(),
                other => other,
            };
            let union_name = match inner_ty {
                TypeRef::Named(n) | TypeRef::Ref(n) => n.as_str(),
                _ => "",
            };
            let cs_arm = ir
                .unions
                .iter()
                .find(|u| u.name == union_name)
                .and_then(|u| u.arms.iter().find(|a| a.variant_name == *variant))
                .map(|a| {
                    a.cs_type_name
                        .clone()
                        .unwrap_or_else(|| format!("{union_name}{}", a.variant_name))
                })
                .unwrap_or_else(|| format!("{union_name}{variant}"));
            format!("new {cs_arm}()")
        }
    }
}

struct CsClassSpec<'a> {
    name: &'a str,
    base_class: Option<&'a str>,
    doc: &'a Option<String>,
    slots: &'a [NormalizedSlot],
    validate: bool,
    doc_meta: Option<&'a NormalizedDocument>,
}

fn emit_cs_class(
    buf: &mut String,
    spec: &CsClassSpec<'_>,
    ir: &NormalizedIr,
    domains: &BTreeMap<&str, &DomainDef>,
) {
    let has_bytes = spec.slots.iter().any(|s| matches!(s.ty, TypeRef::Bytes));
    let is_factory_only = spec
        .doc_meta
        .is_some_and(|d| matches!(d.constructor, ConstructorMode::FactoryOnly(_)));

    // Determine contiguous trailing wire-defaulted slots.
    // MessagePack.SourceGenerator initializes ctor locals to default(T) and ignores C# parameter defaults,
    // so wire-defaulted trailing slots use private-settable properties initialized to their wire defaults
    // while [SerializationConstructor] takes only the non-defaulted prefix (0..trailing_wire_default_start).
    let mut trailing_wire_default_start = spec.slots.len();
    for i in (0..spec.slots.len()).rev() {
        if spec.slots[i].default.is_some() {
            trailing_wire_default_start = i;
        } else {
            break;
        }
    }
    let has_wire_defaults = !is_factory_only && trailing_wire_default_start < spec.slots.len();

    // Determine contiguous trailing slots with wire default or convenience_default for convenience overload.
    let mut trailing_conv_start = spec.slots.len();
    for i in (0..spec.slots.len()).rev() {
        let s = &spec.slots[i];
        if s.default.is_some() || s.convenience_default.is_some() {
            trailing_conv_start = i;
        } else {
            break;
        }
    }
    let has_convenience_overload = (!has_wire_defaults || trailing_conv_start < trailing_wire_default_start)
        && (trailing_conv_start..spec.slots.len()).any(|i| spec.slots[i].convenience_default.is_some());

    // Split private [SerializationConstructor] + public byte[] ctor when validate == true AND has_bytes,
    // or FactoryOnly (AllowPrivate = true), or has_wire_defaults (private setters under AllowPrivate = true).
    let allow_private = is_factory_only || (spec.validate && has_bytes) || has_wire_defaults;
    let needs_receiver = spec.validate && (is_factory_only || has_wire_defaults);

    push_xml_doc(buf, "    ", spec.doc);
    if let Some(doc) = spec.doc_meta {
        buf.push_str("    [CultDocument(DocumentType, SchemaVersion)]\n");
        if doc.global {
            buf.push_str("    [CultGlobal]\n");
        }
    }
    if allow_private {
        buf.push_str("    [MessagePackObject(AllowPrivate = true)]\n");
    } else {
        buf.push_str("    [MessagePackObject]\n");
    }

    let mut bases = Vec::new();
    if let Some(b) = spec.base_class {
        bases.push(b.to_string());
    }
    bases.push(format!("IEquatable<{}>", spec.name));
    if needs_receiver {
        bases.push("IMessagePackSerializationCallbackReceiver".to_string());
    }
    let _ = writeln!(
        buf,
        "    public sealed partial class {} : {}",
        spec.name,
        bases.join(", ")
    );
    buf.push_str("    {\n");

    if let Some(doc) = spec.doc_meta {
        let _ = writeln!(
            buf,
            "        public const string DocumentType = \"{}\";",
            escape_cs_str(&doc.type_id)
        );
        let _ = writeln!(
            buf,
            "        public const string SchemaName = \"{}\";",
            escape_cs_str(&doc.type_id)
        );
        let _ = writeln!(
            buf,
            "        public const string SchemaVersion = \"{}\";",
            escape_cs_str(&doc.version)
        );
        buf.push('\n');
    }

    for (idx, slot) in spec.slots.iter().enumerate() {
        push_xml_doc(buf, "        ", &slot.doc);
        let prop = to_pascal_case(&slot.name);
        let camel = to_camel_case(&slot.name);
        let cty = cs_type(&slot.ty, domains);
        if has_wire_defaults && idx >= trailing_wire_default_start {
            let def = slot.default.as_ref().expect("wire default present");
            let def_expr = cs_default_expr(def, &slot.ty, ir, domains);
            buf.push_str("        [IgnoreMember]\n");
            let _ = writeln!(buf, "        private {cty} _{camel} = {def_expr};");
            let _ = writeln!(buf, "        [Key({})]", slot.key);
            if let Some(formatter) = cs_strict_bytes_formatter(&slot.ty) {
                let _ = writeln!(buf, "        [MessagePackFormatter(typeof({formatter}))]");
            }
            let _ = writeln!(buf, "        public {cty} {prop}");
            buf.push_str("        {\n");
            let _ = writeln!(buf, "            get => _{camel};");
            buf.push_str("            private set\n");
            buf.push_str("            {\n");
            let expr = emit_slot_validation_expr("value", &prop, &slot.ty, domains);
            let _ = writeln!(buf, "                _{camel} = {expr};");
            emit_list_domain_loop(buf, "                ", &format!("_{camel}"), &slot.ty, domains);
            buf.push_str("            }\n");
            buf.push_str("        }\n");
        } else {
            let _ = writeln!(buf, "        [Key({})]", slot.key);
            if let Some(formatter) = cs_strict_bytes_formatter(&slot.ty) {
                let _ = writeln!(buf, "        [MessagePackFormatter(typeof({formatter}))]");
            }
            let _ = writeln!(buf, "        public {cty} {prop} {{ get; }}");
        }
    }

    if let Some(doc) = spec.doc_meta
        && let ConstructorMode::FactoryOnly(factory_only) = &doc.constructor
        && let Some(helper) = &factory_only.key_helper
    {
        let keys_class = factory_only
            .cs_keys_class
            .as_deref()
            .or(ir.cs_keys_class.as_deref())
            .map(ToString::to_string)
            .unwrap_or_else(|| {
                let pkg_prefix = ir
                    .package
                    .split('.')
                    .next()
                    .map(to_pascal_case)
                    .unwrap_or_else(|| "Contract".to_string());
                format!("{pkg_prefix}Keys")
            });
        let helper_pascal = to_pascal_case(helper);
        let arm_slots: BTreeSet<u16> = factory_only
            .factories
            .iter()
            .map(|f| f.arm.slot as u16)
            .collect();
        let key_args: Vec<String> = doc
            .slots
            .iter()
            .filter(|s| !arm_slots.contains(&s.key))
            .map(|s| to_pascal_case(&s.name))
            .collect();
        buf.push('\n');
        buf.push_str("        [IgnoreMember]\n");
        let _ = writeln!(
            buf,
            "        public string RecordKey => {keys_class}.{helper_pascal}({});",
            key_args.join(", ")
        );
    }

    if !spec.slots.is_empty() || is_factory_only || !needs_receiver {
        let deser_slot_limit = if has_wire_defaults {
            trailing_wire_default_start
        } else {
            spec.slots.len()
        };
        let deser_params: Vec<String> = spec.slots[..deser_slot_limit]
            .iter()
            .map(|s| format!("{} {}", cs_type(&s.ty, domains), cs_ident_param(&s.name)))
            .collect();

        let deser_vis = if allow_private { "private" } else { "public" };
        buf.push('\n');
        buf.push_str("        [SerializationConstructor]\n");
        let _ = writeln!(
            buf,
            "        {deser_vis} {}({})",
            spec.name,
            deser_params.join(", ")
        );
        buf.push_str("        {\n");
        for slot in &spec.slots[..deser_slot_limit] {
            let pname = cs_ident_param(&slot.name);
            let prop = to_pascal_case(&slot.name);
            if matches!(slot.ty, TypeRef::Bytes) {
                let _ = writeln!(buf, "            {prop} = {pname}.ToArray();");
            } else {
                let expr = emit_slot_validation_expr(&pname, &prop, &slot.ty, domains);
                let _ = writeln!(buf, "            {prop} = {expr};");
                emit_list_domain_loop(buf, "            ", &prop, &slot.ty, domains);
            }
        }
        // Only call Validate() in [SerializationConstructor] when it takes all slots (no wire defaults),
        // and is not FactoryOnly.
        if spec.validate && !is_factory_only && !has_wire_defaults {
            buf.push_str("            Validate();\n");
        }
        buf.push_str("        }\n");

        // Public full constructor when has_wire_defaults (takes all slots with C# defaults on trailing wire-defaulted slots).
        if has_wire_defaults && !(spec.validate && has_bytes) {
            let full_params: Vec<String> = spec
                .slots
                .iter()
                .enumerate()
                .map(|(idx, s)| {
                    let pname = cs_ident_param(&s.name);
                    let cty = cs_type(&s.ty, domains);
                    if idx >= trailing_wire_default_start {
                        let def = s.default.as_ref().expect("wire default present");
                        format!("{cty} {pname} = {}", cs_default_expr(def, &s.ty, ir, domains))
                    } else {
                        format!("{cty} {pname}")
                    }
                })
                .collect();
            buf.push('\n');
            let _ = writeln!(
                buf,
                "        public {}({})",
                spec.name,
                full_params.join(", ")
            );
            buf.push_str("        {\n");
            for (idx, slot) in spec.slots.iter().enumerate() {
                let pname = cs_ident_param(&slot.name);
                let prop = to_pascal_case(&slot.name);
                if idx >= trailing_wire_default_start {
                    let _ = writeln!(buf, "            {prop} = {pname};");
                } else if matches!(slot.ty, TypeRef::Bytes) {
                    let _ = writeln!(buf, "            {prop} = {pname}.ToArray();");
                } else {
                    let expr = emit_slot_validation_expr(&pname, &prop, &slot.ty, domains);
                    let _ = writeln!(buf, "            {prop} = {expr};");
                    emit_list_domain_loop(buf, "            ", &prop, &slot.ty, domains);
                }
            }
            if spec.validate {
                buf.push_str("            Validate();\n");
            }
            buf.push_str("        }\n");
        }

        // When validate == true WITH non-optional bytes, emit public byte[] ctor(s) + Create(...).
        if spec.validate && has_bytes && !is_factory_only {
            let pub_params: Vec<String> = spec
                .slots
                .iter()
                .enumerate()
                .map(|(idx, s)| {
                    let pname = cs_ident_param(&s.name);
                    let cty = cs_public_ctor_type(&s.ty, domains);
                    if idx >= trailing_wire_default_start {
                        let def = s.default.as_ref().expect("wire default present");
                        format!("{cty} {pname} = {}", cs_default_expr(def, &s.ty, ir, domains))
                    } else {
                        format!("{cty} {pname}")
                    }
                })
                .collect();
            buf.push('\n');
            let _ = writeln!(
                buf,
                "        public {}({})",
                spec.name,
                pub_params.join(", ")
            );
            buf.push_str("        {\n");
            for (idx, slot) in spec.slots.iter().enumerate() {
                let pname = cs_ident_param(&slot.name);
                let prop = to_pascal_case(&slot.name);
                if idx >= trailing_wire_default_start {
                    let _ = writeln!(buf, "            {prop} = {pname};");
                } else if matches!(slot.ty, TypeRef::Bytes) {
                    let _ = writeln!(
                        buf,
                        "            {prop} = new ReadOnlyMemory<byte>(new ReadOnlySpan<byte>(__CultgenDomain.Present({pname}, \"{prop}\")).ToArray());"
                    );
                } else {
                    let expr = emit_slot_validation_expr(&pname, &prop, &slot.ty, domains);
                    let _ = writeln!(buf, "            {prop} = {expr};");
                    emit_list_domain_loop(buf, "            ", &prop, &slot.ty, domains);
                }
            }
            buf.push_str("            Validate();\n");
            buf.push_str("        }\n");

            // Also provide Create(...) accepting ReadOnlyMemory<byte> directly.
            let create_params: Vec<String> = spec
                .slots
                .iter()
                .enumerate()
                .map(|(idx, s)| {
                    let pname = cs_ident_param(&s.name);
                    let cty = cs_type(&s.ty, domains);
                    if idx >= trailing_wire_default_start {
                        let def = s.default.as_ref().expect("wire default present");
                        format!("{cty} {pname} = {}", cs_default_expr(def, &s.ty, ir, domains))
                    } else {
                        format!("{cty} {pname}")
                    }
                })
                .collect();
            let create_args: Vec<String> = spec.slots[..deser_slot_limit]
                .iter()
                .map(|s| cs_ident_param(&s.name))
                .collect();
            buf.push('\n');
            let _ = writeln!(
                buf,
                "        public static {} Create({})",
                spec.name,
                create_params.join(", ")
            );
            buf.push_str("        {\n");
            let _ = writeln!(
                buf,
                "            var instance = new {}({});",
                spec.name,
                create_args.join(", ")
            );
            if has_wire_defaults {
                for slot in &spec.slots[trailing_wire_default_start..] {
                    let pname = cs_ident_param(&slot.name);
                    let prop = to_pascal_case(&slot.name);
                    let _ = writeln!(buf, "            instance.{prop} = {pname};");
                }
                buf.push_str("            instance.Validate();\n");
            }
            buf.push_str("            return instance;\n");
            buf.push_str("        }\n");
        }

        // Convenience overload omitting trailing convenience-defaulted / wire-defaulted slots.
        if !is_factory_only && has_convenience_overload {
            let short_params: Vec<String> = spec.slots[..trailing_conv_start]
                .iter()
                .map(|s| {
                    let cty = if spec.validate && has_bytes {
                        cs_public_ctor_type(&s.ty, domains)
                    } else {
                        cs_type(&s.ty, domains)
                    };
                    format!("{cty} {}", cs_ident_param(&s.name))
                })
                .collect();
            let mut forward_args: Vec<String> = spec.slots[..trailing_conv_start]
                .iter()
                .map(|s| cs_ident_param(&s.name))
                .collect();
            for s in &spec.slots[trailing_conv_start..] {
                let def = s
                    .convenience_default
                    .as_ref()
                    .or(s.default.as_ref())
                    .expect("default or convenience_default present");
                forward_args.push(cs_default_expr(def, &s.ty, ir, domains));
            }
            buf.push('\n');
            let _ = writeln!(
                buf,
                "        public {}({}) : this({}) {{ }}",
                spec.name,
                short_params.join(", "),
                forward_args.join(", ")
            );
        }
    }

    // Factory methods for FactoryOnly documents
    if let Some(doc) = spec.doc_meta
        && let ConstructorMode::FactoryOnly(factory_only) = &doc.constructor
    {
        for factory in &factory_only.factories {
            push_xml_doc(buf, "        ", &factory.doc);
            let mut params = Vec::new();
            let mut slot_exprs: BTreeMap<u16, String> = BTreeMap::new();
            let mut param_map = BTreeMap::new();

            for p in &factory.params {
                param_map.insert(p.name.as_str(), p);
                let pname = cs_ident_param(&p.name);
                let pascal_param = to_pascal_case(&p.name);
                let cty = cs_type(&p.ty, domains);
                params.push(format!("{cty} {pname}"));

                if !p.copy_to.is_empty() {
                    for copy in &p.copy_to {
                        let prop = to_pascal_case(&copy.field);
                        slot_exprs.insert(
                            copy.slot as u16,
                            format!("__CultgenDomain.Present({pname}, \"{pascal_param}\").{prop}"),
                        );
                    }
                } else if let Some(target_slot) = doc.slots.iter().find(|s| s.name == p.name) {
                    let expr = emit_factory_param_expr(&pname, &pascal_param, &p.ty, domains);
                    slot_exprs.insert(target_slot.key, expr);
                }
            }

            let union = ir
                .unions
                .iter()
                .find(|u| u.name == factory.arm.union)
                .expect("validated union");
            let arm = union
                .arms
                .iter()
                .find(|a| a.variant_name == factory.arm.variant)
                .expect("validated arm");
            let arm_cs_name = arm
                .cs_type_name
                .clone()
                .unwrap_or_else(|| format!("{}{}", union.name, arm.variant_name));
            let arm_args: Vec<String> = factory
                .arm
                .args
                .iter()
                .map(|arg_name| {
                    let p = param_map[arg_name.as_str()];
                    let pname = cs_ident_param(&p.name);
                    let pascal_param = to_pascal_case(&p.name);
                    emit_factory_param_expr(&pname, &pascal_param, &p.ty, domains)
                })
                .collect();
            slot_exprs.insert(
                factory.arm.slot as u16,
                format!("new {arm_cs_name}({})", arm_args.join(", ")),
            );

            let ctor_args: Vec<String> = doc
                .slots
                .iter()
                .map(|s| slot_exprs[&s.key].clone())
                .collect();

            buf.push('\n');
            let _ = writeln!(
                buf,
                "        public static {} {}({})",
                doc.name,
                factory.cs_name,
                params.join(", ")
            );
            buf.push_str("        {\n");
            if doc.validate {
                let _ = writeln!(
                    buf,
                    "            var __result = new {}({});",
                    doc.name,
                    ctor_args.join(", ")
                );
                buf.push_str("            __result.Validate();\n");
                buf.push_str("            return __result;\n");
            } else {
                let _ = writeln!(
                    buf,
                    "            return new {}({});",
                    doc.name,
                    ctor_args.join(", ")
                );
            }
            buf.push_str("        }\n");
        }
    }

    if needs_receiver {
        buf.push('\n');
        buf.push_str("        void IMessagePackSerializationCallbackReceiver.OnBeforeSerialize() { }\n\n");
        buf.push_str("        void IMessagePackSerializationCallbackReceiver.OnAfterDeserialize()\n");
        buf.push_str("        {\n");
        // Only call Validate() in OnAfterDeserialize() when [SerializationConstructor] did NOT call it.
        if spec.validate && (is_factory_only || has_wire_defaults) {
            buf.push_str("            Validate();\n");
        }
        buf.push_str("        }\n");
    }

    if spec.validate {
        buf.push('\n');
        buf.push_str("        partial void Validate();\n");
    }

    emit_cs_equality_members(buf, spec.name, spec.slots, domains);

    buf.push_str("    }\n\n");
}

fn cs_equality_comparer_expr(ty: &TypeRef, domains: &BTreeMap<&str, &DomainDef>) -> String {
    match ty {
        TypeRef::String => "StringComparer.Ordinal".to_string(),
        TypeRef::Named(n) if domains.contains_key(n.as_str()) => {
            if matches!(domains[n.as_str()].base, DomainBase::String | DomainBase::CharScalar) {
                "StringComparer.Ordinal".to_string()
            } else {
                format!("EqualityComparer<{}>.Default", cs_type(ty, domains))
            }
        }
        TypeRef::Bytes => "__CultgenDomain.BytesEqualityComparer.Instance".to_string(),
        TypeRef::Option(inner) => match inner.as_ref() {
            TypeRef::String => "__CultgenDomain.NullableOrdinalStringEqualityComparer.Instance".to_string(),
            TypeRef::Named(n)
                if domains.get(n.as_str()).is_some_and(|d| matches!(d.base, DomainBase::String | DomainBase::CharScalar)) =>
            {
                "__CultgenDomain.NullableOrdinalStringEqualityComparer.Instance".to_string()
            }
            TypeRef::Bytes => "__CultgenDomain.NullableBytesEqualityComparer.Instance".to_string(),
            TypeRef::List(elem) => {
                let c = cs_equality_comparer_expr(elem, domains);
                let elem_cs = cs_type(elem, domains);
                format!("new __CultgenDomain.NullableListEqualityComparer<{elem_cs}>({c})")
            }
            TypeRef::ImmutableArray(elem) => {
                let c = cs_equality_comparer_expr(elem, domains);
                let elem_cs = cs_type(elem, domains);
                format!("new __CultgenDomain.NullableImmutableArrayEqualityComparer<{elem_cs}>({c})")
            }
            _ => format!("EqualityComparer<{}>.Default", cs_type(ty, domains)),
        },
        TypeRef::List(elem) => {
            let c = cs_equality_comparer_expr(elem, domains);
            let elem_cs = cs_type(elem, domains);
            format!("new __CultgenDomain.ListEqualityComparer<{elem_cs}>({c})")
        }
        TypeRef::ImmutableArray(elem) => {
            let c = cs_equality_comparer_expr(elem, domains);
            let elem_cs = cs_type(elem, domains);
            format!("new __CultgenDomain.ImmutableArrayEqualityComparer<{elem_cs}>({c})")
        }
        _ => format!("EqualityComparer<{}>.Default", cs_type(ty, domains)),
    }
}

fn cs_slot_equals_expr(prop: &str, ty: &TypeRef, domains: &BTreeMap<&str, &DomainDef>) -> String {
    match ty {
        TypeRef::Bool | TypeRef::I32 | TypeRef::I64 | TypeRef::I64Bits | TypeRef::U64 => {
            format!("this.{prop} == other.{prop}")
        }
        TypeRef::F64 => format!("this.{prop}.Equals(other.{prop})"),
        TypeRef::String => {
            format!("string.Equals(this.{prop}, other.{prop}, StringComparison.Ordinal)")
        }
        TypeRef::Bytes => format!("__CultgenDomain.BytesEquals(this.{prop}, other.{prop})"),
        TypeRef::Named(n) if domains.contains_key(n.as_str()) => match domains[n.as_str()].base {
            DomainBase::String | DomainBase::CharScalar => {
                format!("string.Equals(this.{prop}, other.{prop}, StringComparison.Ordinal)")
            }
            DomainBase::F64 => format!("this.{prop}.Equals(other.{prop})"),
            _ => format!("this.{prop} == other.{prop}"),
        },
        TypeRef::Option(inner) => match inner.as_ref() {
            TypeRef::Bool | TypeRef::I32 | TypeRef::I64 | TypeRef::I64Bits | TypeRef::U64 => {
                format!("this.{prop} == other.{prop}")
            }
            TypeRef::F64 => format!("Nullable.Equals(this.{prop}, other.{prop})"),
            TypeRef::String => {
                format!("string.Equals(this.{prop}, other.{prop}, StringComparison.Ordinal)")
            }
            TypeRef::Bytes => {
                format!("__CultgenDomain.NullableBytesEquals(this.{prop}, other.{prop})")
            }
            TypeRef::Named(n) if domains.contains_key(n.as_str()) => {
                match domains[n.as_str()].base {
                    DomainBase::String | DomainBase::CharScalar => {
                        format!("string.Equals(this.{prop}, other.{prop}, StringComparison.Ordinal)")
                    }
                    DomainBase::F64 => format!("Nullable.Equals(this.{prop}, other.{prop})"),
                    _ => format!("this.{prop} == other.{prop}"),
                }
            }
            TypeRef::List(elem) => {
                let cmp = cs_equality_comparer_expr(elem, domains);
                format!("__CultgenDomain.ListEquals(this.{prop}, other.{prop}, {cmp})")
            }
            TypeRef::ImmutableArray(elem) => {
                let cmp = cs_equality_comparer_expr(elem, domains);
                format!("__CultgenDomain.NullableImmutableArrayEquals(this.{prop}, other.{prop}, {cmp})")
            }
            _ => format!("object.Equals(this.{prop}, other.{prop})"),
        },
        TypeRef::List(elem) => {
            let cmp = cs_equality_comparer_expr(elem, domains);
            format!("__CultgenDomain.ListEquals(this.{prop}, other.{prop}, {cmp})")
        }
        TypeRef::ImmutableArray(elem) => {
            let cmp = cs_equality_comparer_expr(elem, domains);
            format!("__CultgenDomain.ImmutableArrayEquals(this.{prop}, other.{prop}, {cmp})")
        }
        _ => format!("object.Equals(this.{prop}, other.{prop})"),
    }
}

fn cs_slot_hash_stmt(prop: &str, ty: &TypeRef, domains: &BTreeMap<&str, &DomainDef>) -> String {
    match ty {
        TypeRef::String => {
            format!("            __hash.Add(this.{prop}, StringComparer.Ordinal);")
        }
        TypeRef::Bytes => {
            format!("            __hash.Add(__CultgenDomain.BytesHashCode(this.{prop}));")
        }
        TypeRef::Named(n)
            if domains
                .get(n.as_str())
                .is_some_and(|d| matches!(d.base, DomainBase::String | DomainBase::CharScalar)) =>
        {
            format!("            __hash.Add(this.{prop}, StringComparer.Ordinal);")
        }
        TypeRef::Option(inner) => match inner.as_ref() {
            TypeRef::String => format!(
                "            __hash.Add(this.{prop} is null ? 0 : StringComparer.Ordinal.GetHashCode(this.{prop}));"
            ),
            TypeRef::Named(n)
                if domains.get(n.as_str()).is_some_and(|d| {
                    matches!(d.base, DomainBase::String | DomainBase::CharScalar)
                }) =>
            {
                format!(
                    "            __hash.Add(this.{prop} is null ? 0 : StringComparer.Ordinal.GetHashCode(this.{prop}));"
                )
            }
            TypeRef::Bytes => {
                format!("            __hash.Add(__CultgenDomain.NullableBytesHashCode(this.{prop}));")
            }
            TypeRef::List(elem) => {
                let cmp = cs_equality_comparer_expr(elem, domains);
                format!("            __hash.Add(__CultgenDomain.ListHashCode(this.{prop}, {cmp}));")
            }
            TypeRef::ImmutableArray(elem) => {
                let cmp = cs_equality_comparer_expr(elem, domains);
                format!(
                    "            __hash.Add(__CultgenDomain.NullableImmutableArrayHashCode(this.{prop}, {cmp}));"
                )
            }
            _ => format!("            __hash.Add(this.{prop});"),
        },
        TypeRef::List(elem) => {
            let cmp = cs_equality_comparer_expr(elem, domains);
            format!("            __hash.Add(__CultgenDomain.ListHashCode(this.{prop}, {cmp}));")
        }
        TypeRef::ImmutableArray(elem) => {
            let cmp = cs_equality_comparer_expr(elem, domains);
            format!(
                "            __hash.Add(__CultgenDomain.ImmutableArrayHashCode(this.{prop}, {cmp}));"
            )
        }
        _ => format!("            __hash.Add(this.{prop});"),
    }
}

fn emit_cs_equality_members(
    buf: &mut String,
    name: &str,
    slots: &[NormalizedSlot],
    domains: &BTreeMap<&str, &DomainDef>,
) {
    buf.push('\n');
    let _ = writeln!(buf, "        public bool Equals({name}? other)");
    buf.push_str("        {\n");
    if slots.is_empty() {
        buf.push_str("            return other is not null;\n");
    } else {
        buf.push_str("            if (other is null) return false;\n");
        buf.push_str("            if (ReferenceEquals(this, other)) return true;\n");
        let checks: Vec<String> = slots
            .iter()
            .map(|s| cs_slot_equals_expr(&to_pascal_case(&s.name), &s.ty, domains))
            .collect();
        let _ = writeln!(buf, "            return {};", checks.join("\n                && "));
    }
    buf.push_str("        }\n\n");

    let _ = writeln!(
        buf,
        "        public override bool Equals(object? obj) => obj is {name} other && Equals(other);\n"
    );

    buf.push_str("        public override int GetHashCode()\n");
    buf.push_str("        {\n");
    if slots.is_empty() {
        let _ = writeln!(buf, "            return typeof({name}).GetHashCode();");
    } else {
        buf.push_str("            var __hash = new HashCode();\n");
        for slot in slots {
            let prop = to_pascal_case(&slot.name);
            let _ = writeln!(buf, "{}", cs_slot_hash_stmt(&prop, &slot.ty, domains));
        }
        buf.push_str("            return __hash.ToHashCode();\n");
    }
    buf.push_str("        }\n\n");

    let _ = writeln!(
        buf,
        "        public static bool operator ==({name}? left, {name}? right) => Equals(left, right);"
    );
    let _ = writeln!(
        buf,
        "        public static bool operator !=({name}? left, {name}? right) => !Equals(left, right);"
    );
}

fn emit_factory_param_expr(
    pname: &str,
    pascal_param: &str,
    ty: &TypeRef,
    domains: &BTreeMap<&str, &DomainDef>,
) -> String {
    match ty {
        TypeRef::Bytes => pname.to_string(),
        _ => emit_slot_validation_expr(pname, pascal_param, ty, domains),
    }
}

fn emit_types_cs(ir: &NormalizedIr, domains: &BTreeMap<&str, &DomainDef>) -> String {
    let rec_map: BTreeMap<&str, &crate::ir::NormalizedRecord> =
        ir.records.iter().map(|r| (r.name.as_str(), r)).collect();
    let mut buf = String::new();
    buf.push_str("// <auto-generated by cultgen/>\n");
    buf.push_str("#nullable enable\n");
    buf.push_str("using System;\n");
    buf.push_str("using System.Collections.Generic;\n");
    buf.push_str("using System.Collections.Immutable;\n");
    buf.push_str("using MessagePack;\n\n");
    let _ = writeln!(buf, "namespace {}", ir.cs_namespace);
    buf.push_str("{\n");

    for rec in &ir.records {
        if !rec.used_standalone {
            continue;
        }
        let spec = CsClassSpec {
            name: &rec.cs_type_name,
            base_class: None,
            doc: &rec.doc,
            slots: &rec.slots,
            validate: rec.validate,
            doc_meta: None,
        };
        emit_cs_class(&mut buf, &spec, ir, domains);
    }

    for union in &ir.unions {
        push_xml_doc(&mut buf, "    ", &union.doc);
        for arm in &union.arms {
            let cs_name = arm
                .cs_type_name
                .clone()
                .unwrap_or_else(|| format!("{}{}", union.name, arm.variant_name));
            let _ = writeln!(buf, "    [Union({}, typeof({cs_name}))]", arm.key);
        }
        let _ = writeln!(
            buf,
            "    public abstract partial class {} : IEquatable<{}>",
            union.name, union.name
        );
        buf.push_str("    {\n");
        let unit_arms: Vec<_> = union
            .arms
            .iter()
            .filter(|arm| arm.payload_record.is_none())
            .collect();
        for arm in &unit_arms {
            let cs_name = arm
                .cs_type_name
                .clone()
                .unwrap_or_else(|| format!("{}{}", union.name, arm.variant_name));
            push_xml_doc(&mut buf, "        ", &arm.doc);
            let _ = writeln!(
                buf,
                "        public static readonly {} {} = new {cs_name}();",
                union.name, arm.variant_name
            );
        }
        if !unit_arms.is_empty() {
            buf.push('\n');
        }
        let _ = writeln!(buf, "        internal {}() {{ }}\n", union.name);
        let _ = writeln!(
            buf,
            "        public bool Equals({}? other) => Equals((object?)other);",
            union.name
        );
        buf.push_str("        public override bool Equals(object? obj) => ReferenceEquals(this, obj);\n");
        buf.push_str("        public override int GetHashCode() => base.GetHashCode();\n");
        let _ = writeln!(
            buf,
            "        public static bool operator ==({}? left, {}? right) => Equals(left, right);",
            union.name, union.name
        );
        let _ = writeln!(
            buf,
            "        public static bool operator !=({}? left, {}? right) => !Equals(left, right);",
            union.name, union.name
        );
        buf.push_str("    }\n\n");

        for arm in &union.arms {
            let cs_name = arm
                .cs_type_name
                .clone()
                .unwrap_or_else(|| format!("{}{}", union.name, arm.variant_name));
            let arm_validate = arm
                .payload_record
                .as_deref()
                .and_then(|name| rec_map.get(name))
                .is_some_and(|rec| rec.validate);
            let spec = CsClassSpec {
                name: &cs_name,
                base_class: Some(&union.name),
                doc: &arm.doc,
                slots: &arm.flattened_slots,
                validate: arm_validate,
                doc_meta: None,
            };
            emit_cs_class(&mut buf, &spec, ir, domains);
        }
    }

    buf.push_str("}\n");
    normalize_lf(buf)
}

fn emit_documents_cs(ir: &NormalizedIr, domains: &BTreeMap<&str, &DomainDef>) -> String {
    let mut buf = String::new();
    buf.push_str("// <auto-generated by cultgen/>\n");
    buf.push_str("#nullable enable\n");
    buf.push_str("using System;\n");
    buf.push_str("using System.Collections.Generic;\n");
    buf.push_str("using System.Collections.Immutable;\n");
    buf.push_str("using GameCult.Caching;\n");
    buf.push_str("using MessagePack;\n\n");
    let _ = writeln!(buf, "namespace {}", ir.cs_namespace);
    buf.push_str("{\n");

    for doc in &ir.documents {
        let spec = CsClassSpec {
            name: &doc.name,
            base_class: None,
            doc: &doc.doc,
            slots: &doc.slots,
            validate: doc.validate,
            doc_meta: Some(doc),
        };
        emit_cs_class(&mut buf, &spec, ir, domains);
    }

    buf.push_str("}\n");
    normalize_lf(buf)
}
