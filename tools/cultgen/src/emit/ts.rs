use std::collections::{BTreeMap, BTreeSet};
use std::fmt::Write;

use crate::emit::{EmitConfig, GeneratedFile, IntBoundCheck, domain_map, int_max_bound, int_min_bound, normalize_lf};
use crate::ir::{
    ConstructorMode, DefaultValue, DomainBase, DomainDef, DomainRule, NormalizedDocument,
    NormalizedIr, NormalizedRecord, NormalizedSlot, NormalizedUnion, TypeRef, to_camel_case,
    to_pascal_case,
};

fn contains_ts_ident(haystack: &str, ident: &str) -> bool {
    let is_ident_char = |b: u8| b.is_ascii_alphanumeric() || b == b'_' || b == b'$';
    let bytes = haystack.as_bytes();
    let mut start = 0;
    while let Some(rel) = haystack[start..].find(ident) {
        let idx = start + rel;
        let before_ok = idx == 0 || !is_ident_char(bytes[idx - 1]);
        let after_idx = idx + ident.len();
        let after_ok = after_idx == bytes.len() || !is_ident_char(bytes[after_idx]);
        if before_ok && after_ok {
            return true;
        }
        start = idx + ident.len();
    }
    false
}

fn contains_ts_call(haystack: &str, ident: &str) -> bool {
    let is_ident_char = |b: u8| b.is_ascii_alphanumeric() || b == b'_' || b == b'$';
    let bytes = haystack.as_bytes();
    let mut start = 0;
    while let Some(rel) = haystack[start..].find(ident) {
        let idx = start + rel;
        let before_ok = idx == 0 || !is_ident_char(bytes[idx - 1]);
        let after_idx = idx + ident.len();
        if before_ok && bytes.get(after_idx) == Some(&b'(') {
            return true;
        }
        start = idx + ident.len();
    }
    false
}

pub fn emit_ts(ir: &NormalizedIr, cfg: &EmitConfig) -> Vec<GeneratedFile> {
    let domains = domain_map(ir);
    let rec_map: BTreeMap<&str, &NormalizedRecord> =
        ir.records.iter().map(|r| (r.name.as_str(), r)).collect();
    let union_map: BTreeMap<&str, &NormalizedUnion> =
        ir.unions.iter().map(|u| (u.name.as_str(), u)).collect();
    let doc_map: BTreeMap<&str, &NormalizedDocument> =
        ir.documents.iter().map(|d| (d.name.as_str(), d)).collect();

    let mut files = vec![
        GeneratedFile {
            rel_path: "domain.ts".to_string(),
            content: emit_domain_ts(ir, cfg),
        },
        GeneratedFile {
            rel_path: "types.ts".to_string(),
            content: emit_types_ts(ir, &domains),
        },
        GeneratedFile {
            rel_path: "codecs.ts".to_string(),
            content: emit_codecs_ts_with_cfg(ir, cfg, &domains, &rec_map),
        },
    ];

    let mut factory_modules = Vec::new();
    for doc in &ir.documents {
        if let ConstructorMode::FactoryOnly(_) = &doc.constructor {
            let mod_name = to_snake_case(&doc.name);
            let content = emit_factory_doc_ts(
                doc,
                ir,
                cfg,
                &domains,
                &rec_map,
                &union_map,
                &doc_map,
            );
            files.push(GeneratedFile {
                rel_path: format!("{mod_name}.ts"),
                content,
            });
            factory_modules.push(mod_name);
        }
    }

    files.push(GeneratedFile {
        rel_path: "documents.ts".to_string(),
        content: emit_documents_ts(ir, cfg, &domains, &factory_modules),
    });

    files.push(GeneratedFile {
        rel_path: "index.ts".to_string(),
        content: emit_index_ts(),
    });

    files
}

use super::to_snake_case;

fn push_jsdoc(buf: &mut String, indent: &str, doc: &Option<String>) {
    if let Some(text) = doc {
        let _ = writeln!(buf, "{indent}/**");
        for line in text.lines() {
            let clean = line.trim_end().replace("*/", "* /");
            if clean.is_empty() {
                let _ = writeln!(buf, "{indent} *");
            } else {
                let _ = writeln!(buf, "{indent} * {clean}");
            }
        }
        let _ = writeln!(buf, "{indent} */");
    }
}

fn ts_domain_type(base: DomainBase) -> &'static str {
    match base {
        DomainBase::String | DomainBase::CharScalar => "string",
        DomainBase::I64 => "number | bigint",
        DomainBase::I32 | DomainBase::F64 | DomainBase::U8 | DomainBase::Channel => "number",
    }
}

fn ts_type(ty: &TypeRef, domains: &BTreeMap<&str, &DomainDef>) -> String {
    match ty {
        TypeRef::Bool => "boolean".to_string(),
        TypeRef::I32 | TypeRef::F64 => "number".to_string(),
        TypeRef::I64 | TypeRef::I64Bits => "number | bigint".to_string(),
        TypeRef::U64 => "bigint".to_string(),
        TypeRef::String => "string".to_string(),
        TypeRef::Bytes => "Uint8Array".to_string(),
        TypeRef::Option(inner) => format!("{} | null", ts_type(inner, domains)),
        TypeRef::List(inner) => format!("{}[]", ts_type_paren(inner, domains)),
        TypeRef::ImmutableArray(inner) => format!("readonly {}[]", ts_type_paren(inner, domains)),
        TypeRef::Named(name) | TypeRef::Ref(name) | TypeRef::Var(name) => name.clone(),
    }
}

fn ts_type_paren(ty: &TypeRef, domains: &BTreeMap<&str, &DomainDef>) -> String {
    match ty {
        TypeRef::Option(_) => format!("({})", ts_type(ty, domains)),
        TypeRef::Named(n) if domains.get(n.as_str()).is_some_and(|d| d.base == DomainBase::I64) => {
            format!("({n})")
        }
        _ => ts_type(ty, domains),
    }
}

fn emit_domain_ts(ir: &NormalizedIr, cfg: &EmitConfig) -> String {
    let mut buf = String::new();
    buf.push_str("// Generated by cultgen. Do not edit manually.\n");
    let _ = writeln!(
        buf,
        "import {{ codecs, type Codec }} from {:?};\n",
        cfg.ts_cultcache_import
    );

    buf.push_str(
        "export function present<T>(inner: Codec<T>): Codec<NonNullable<T>> {\n\
           return {\n\
             get typeName() { return inner.typeName; },\n\
             get valueType() { return inner.valueType; },\n\
             nonNull: true,\n\
             encode(value) {\n\
               if (value === null || value === undefined) throw new Error(\"expected a present value, found nil\");\n\
               return inner.encode(value as T);\n\
             },\n\
             decode(raw) {\n\
               if (raw === null || raw === undefined) throw new Error(\"expected a present value, found nil\");\n\
               const decoded = inner.decode(raw);\n\
               if (decoded === null || decoded === undefined) throw new Error(\"expected a present value, found nil\");\n\
               return decoded as NonNullable<T>;\n\
             },\n\
           };\n\
         }\n\n",
    );

    buf.push_str(
        "export function nonNullList<T>(item: Codec<T>): Codec<NonNullable<T>[]> {\n\
           return present(codecs.list(present(item)));\n\
         }\n\n",
    );

    buf.push_str(
        "export function immutableArray<T>(item: Codec<T>): Codec<readonly T[]> {\n\
           return {\n\
             get typeName() {\n\
               return item.typeName === undefined ? undefined : `System.Collections.Immutable.ImmutableArray<${item.typeName}>`;\n\
             },\n\
             valueType: true,\n\
             encode(value) {\n\
               if (!Array.isArray(value)) throw new Error(\"expected an array\");\n\
               return value.map((element, index) => {\n\
                 try {\n\
                   return item.encode(element);\n\
                 } catch (error) {\n\
                   throw new Error(`element ${index}: ${(error as Error).message}`);\n\
                 }\n\
               });\n\
             },\n\
             decode(raw) {\n\
               if (!Array.isArray(raw)) throw new Error(\"expected an array\");\n\
               return raw.map((element, index) => {\n\
                 try {\n\
                   return item.decode(element);\n\
                 } catch (error) {\n\
                   throw new Error(`element ${index}: ${(error as Error).message}`);\n\
                 }\n\
               });\n\
             },\n\
           };\n\
         }\n\n",
    );

    buf.push_str(
        "export function nonNullImmutableArray<T>(item: Codec<T>): Codec<readonly NonNullable<T>[]> {\n\
           return present(immutableArray(present(item)));\n\
         }\n\n",
    );

    buf.push_str(
        "export function withTypeName<T>(inner: Codec<T>, typeName: string): Codec<T> {\n\
           return {\n\
             typeName,\n\
             valueType: inner.valueType,\n\
             nonNull: inner.nonNull,\n\
             encode: (value) => inner.encode(value),\n\
             decode: (raw) => inner.decode(raw),\n\
           };\n\
         }\n\n",
    );

    buf.push_str(
        "export const bytesCodec: Codec<Uint8Array> = {\n\
           typeName: \"System.ReadOnlyMemory<System.Byte>\",\n\
           valueType: true,\n\
           encode(value) {\n\
             if (!(value instanceof Uint8Array)) {\n\
               return codecs.bytes.encode(value);\n\
             }\n\
             return value;\n\
           },\n\
           decode(raw) {\n\
             if (typeof raw === \"string\") {\n\
               throw new Error(\"expected bytes, found string\");\n\
             }\n\
             return codecs.bytes.decode(raw);\n\
           },\n\
         };\n\n",
    );

    buf.push_str(
        "export const uint8: Codec<number> = {\n\
           typeName: \"System.Byte\",\n\
           valueType: true,\n\
           encode(value) {\n\
             if (typeof value !== \"number\" || !Number.isInteger(value) || value < 0 || value > 255) {\n\
               throw new Error(\"expected a byte in 0..=255\");\n\
             }\n\
             return codecs.int32.encode(value);\n\
           },\n\
           decode(raw) {\n\
             const n = codecs.int32.decode(raw);\n\
             if (n < 0 || n > 255) throw new Error(\"expected a byte in 0..=255\");\n\
             return n;\n\
           },\n\
         };\n\n",
    );

    for domain in &ir.domains {
        emit_one_domain_ts(&mut buf, domain);
    }

    normalize_lf(buf)
}

fn ts_ident_param(snake_name: &str) -> String {
    let camel = to_camel_case(snake_name);
    match camel.as_str() {
        "await" | "break" | "case" | "catch" | "class" | "const" | "continue"
        | "debugger" | "default" | "delete" | "do" | "else" | "enum" | "export"
        | "extends" | "false" | "finally" | "for" | "function" | "if" | "implements"
        | "import" | "in" | "instanceof" | "interface" | "let" | "new" | "null"
        | "package" | "private" | "protected" | "public" | "return" | "static"
        | "super" | "switch" | "this" | "throw" | "true" | "try" | "typeof"
        | "var" | "void" | "while" | "with" | "yield" | "arguments" | "eval" => {
            format!("_{camel}")
        }
        _ => camel,
    }
}

fn format_ts_num(v: f64) -> String {
    if v.is_finite() && v.fract() == 0.0 && v.abs() <= 9_007_199_254_740_991.0 {
        format!("{}", v as i64)
    } else {
        format!("{v:?}")
    }
}

fn emit_one_domain_ts(buf: &mut String, domain: &DomainDef) {
    let name = &domain.name;
    let camel = to_camel_case(name);
    let ts_t = ts_domain_type(domain.base);
    let inner_codec = match domain.base {
        DomainBase::String | DomainBase::CharScalar => "codecs.string",
        DomainBase::I32 => "codecs.int32",
        DomainBase::I64 => "codecs.int64",
        DomainBase::F64 => "codecs.float64",
        DomainBase::U8 | DomainBase::Channel => "uint8",
    };

    push_jsdoc(buf, "", &domain.doc);
    let _ = writeln!(buf, "export type {name} = {ts_t};");
    let _ = writeln!(
        buf,
        "export function assert{name}(value: unknown): {name} {{"
    );

    match domain.base {
        DomainBase::String | DomainBase::CharScalar => {
            let _ = writeln!(
                buf,
                "  if (typeof value !== \"string\") throw new Error(\"{name}: expected a string\");"
            );
            if domain.base == DomainBase::CharScalar
                && !domain
                    .rules
                    .iter()
                    .any(|r| matches!(r, DomainRule::SingleScalar))
            {
                emit_ts_single_scalar_check(buf, name);
            }
            for rule in &domain.rules {
                match rule {
                    DomainRule::Present => {}
                    DomainRule::NonEmpty => {
                        let _ = writeln!(
                            buf,
                            "  if (value.length === 0) throw new Error(\"{name}: must not be empty\");"
                        );
                    }
                    DomainRule::SingleScalar => {
                        emit_ts_single_scalar_check(buf, name);
                    }
                    DomainRule::AsciiLen { min, max } => {
                        let _ = writeln!(
                            buf,
                            "  if (!/^[\\x00-\\x7f]*$/.test(value) || value.length < {min} || value.length > {max}) throw new Error(\"{name}: must be ASCII with length {min}..={max}\");"
                        );
                    }
                    DomainRule::PrintableAsciiLen { min, max } => {
                        let _ = writeln!(
                            buf,
                            "  if (!/^[\\x20-\\x7e]*$/.test(value) || value.length < {min} || value.length > {max}) throw new Error(\"{name}: must be printable ASCII (0x20..=0x7e) with length {min}..={max}\");"
                        );
                    }
                    DomainRule::Forbid(forbidden) => {
                        let lit = serde_json::to_string(forbidden).unwrap();
                        let _ = writeln!(
                            buf,
                            "  if (value.includes({lit})) throw new Error(\"{name}: contains forbidden substring\");"
                        );
                    }
                    DomainRule::NoControl => {
                        let _ = writeln!(
                            buf,
                            "  if (/[\\u0000-\\u001F\\u007F-\\u009F]/.test(value)) throw new Error(\"{name}: must not contain control characters\");"
                        );
                    }
                    _ => {}
                }
            }
        }
        DomainBase::I64 => {
            buf.push_str(&format!(
                "  if (typeof value === \"number\") {{\n\
                 \x20   if (!Number.isSafeInteger(value)) throw new RangeError(\"{name}: expected a safe integer\");\n\
                 \x20 }} else if (typeof value === \"bigint\") {{\n\
                 \x20   if (value < -9223372036854775808n || value > 9223372036854775807n) throw new RangeError(\"{name}: int64 out of range\");\n\
                 \x20 }} else {{\n\
                 \x20   throw new TypeError(\"{name}: expected an integer\");\n\
                 \x20 }}\n"
            ));
            buf.push_str("  const v = typeof value === \"bigint\" ? value : BigInt(value);\n");
            for rule in &domain.rules {
                match rule {
                    DomainRule::NonNegative => {
                        let _ = writeln!(
                            buf,
                            "  if (v < 0n) throw new Error(\"{name}: must be non-negative\");"
                        );
                    }
                    DomainRule::Min(m) => match int_min_bound(*m) {
                        IntBoundCheck::AlwaysPasses => {}
                        IntBoundCheck::AlwaysFails => {
                            let _ = writeln!(buf, "  throw new Error(\"{name}: below minimum {m}\");");
                        }
                        IntBoundCheck::Compare(b) => {
                            let _ = writeln!(
                                buf,
                                "  if (v < {b}n) throw new Error(\"{name}: below minimum {m}\");"
                            );
                        }
                    },
                    DomainRule::Max(m) => match int_max_bound(*m) {
                        IntBoundCheck::AlwaysPasses => {}
                        IntBoundCheck::AlwaysFails => {
                            let _ = writeln!(buf, "  throw new Error(\"{name}: exceeds maximum {m}\");");
                        }
                        IntBoundCheck::Compare(b) => {
                            let _ = writeln!(
                                buf,
                                "  if (v > {b}n) throw new Error(\"{name}: exceeds maximum {m}\");"
                            );
                        }
                    },
                    DomainRule::Range { min, max } => {
                        let lo_check = match int_min_bound(*min) {
                            IntBoundCheck::AlwaysPasses => None,
                            IntBoundCheck::AlwaysFails => Some("true".to_string()),
                            IntBoundCheck::Compare(lo) => Some(format!("v < {lo}n")),
                        };
                        let hi_check = match int_max_bound(*max) {
                            IntBoundCheck::AlwaysPasses => None,
                            IntBoundCheck::AlwaysFails => Some("true".to_string()),
                            IntBoundCheck::Compare(hi) => Some(format!("v > {hi}n")),
                        };
                        match (lo_check, hi_check) {
                            (Some(a), Some(b)) if a == "true" || b == "true" => {
                                let _ = writeln!(buf, "  throw new Error(\"{name}: outside range {min}..={max}\");");
                            }
                            (Some(a), None) if a == "true" => {
                                let _ = writeln!(buf, "  throw new Error(\"{name}: outside range {min}..={max}\");");
                            }
                            (None, Some(b)) if b == "true" => {
                                let _ = writeln!(buf, "  throw new Error(\"{name}: outside range {min}..={max}\");");
                            }
                            (Some(a), Some(b)) => {
                                let _ = writeln!(buf, "  if ({a} || {b}) throw new Error(\"{name}: outside range {min}..={max}\");");
                            }
                            (Some(a), None) => {
                                let _ = writeln!(buf, "  if ({a}) throw new Error(\"{name}: outside range {min}..={max}\");");
                            }
                            (None, Some(b)) => {
                                let _ = writeln!(buf, "  if ({b}) throw new Error(\"{name}: outside range {min}..={max}\");");
                            }
                            (None, None) => {}
                        }
                    }
                    _ => {}
                }
            }
        }
        DomainBase::F64 | DomainBase::I32 | DomainBase::U8 | DomainBase::Channel => {
            if matches!(domain.base, DomainBase::U8 | DomainBase::Channel) {
                let _ = writeln!(
                    buf,
                    "  if (typeof value !== \"number\" || !Number.isInteger(value) || value < 0 || value > 255) throw new Error(\"{name}: expected a byte in 0..=255\");"
                );
            } else if domain.base == DomainBase::I32 {
                let _ = writeln!(
                    buf,
                    "  if (typeof value !== \"number\" || !Number.isInteger(value) || value < -2147483648 || value > 2147483647) throw new Error(\"{name}: expected an int32\");"
                );
            } else if domain.base == DomainBase::F64 {
                let _ = writeln!(
                    buf,
                    "  if (typeof value !== \"number\") throw new Error(\"{name}: expected a number\");"
                );
            }
            for rule in &domain.rules {
                match rule {
                    DomainRule::Finite => {
                        let _ = writeln!(
                            buf,
                            "  if (!Number.isFinite(value)) throw new Error(\"{name}: must be finite\");"
                        );
                    }
                    DomainRule::NonNegative => {
                        let _ = writeln!(
                            buf,
                            "  if (!(value >= 0)) throw new Error(\"{name}: must be non-negative\");"
                        );
                    }
                    DomainRule::Min(m) => {
                        let lit = format_ts_num(*m);
                        let _ = writeln!(
                            buf,
                            "  if (!(value >= {lit})) throw new Error(\"{name}: below minimum {m}\");"
                        );
                    }
                    DomainRule::Max(m) => {
                        let lit = format_ts_num(*m);
                        let _ = writeln!(
                            buf,
                            "  if (!(value <= {lit})) throw new Error(\"{name}: exceeds maximum {m}\");"
                        );
                    }
                    DomainRule::Range { min, max } => {
                        let lo = format_ts_num(*min);
                        let hi = format_ts_num(*max);
                        let _ = writeln!(
                            buf,
                            "  if (!(value >= {lo} && value <= {hi})) throw new Error(\"{name}: outside range {min}..={max}\");"
                        );
                    }
                    _ => {}
                }
            }
        }
    }

    buf.push_str("  return value;\n");
    buf.push_str("}\n\n");

    let _ = writeln!(buf, "export const {camel}Codec: Codec<{name}> = {{");
    let _ = writeln!(buf, "  typeName: {inner_codec}.typeName,");
    let _ = writeln!(buf, "  valueType: {inner_codec}.valueType,");
    let _ = writeln!(buf, "  encode(value) {{");
    let _ = writeln!(
        buf,
        "    return {inner_codec}.encode(assert{name}(value));"
    );
    let _ = writeln!(buf, "  }},");
    let _ = writeln!(buf, "  decode(raw) {{");
    let _ = writeln!(
        buf,
        "    return assert{name}({inner_codec}.decode(raw));"
    );
    let _ = writeln!(buf, "  }},");
    let _ = writeln!(buf, "}};\n");
}

fn emit_ts_single_scalar_check(buf: &mut String, name: &str) {
    buf.push_str("  const cps = [...value];\n");
    let _ = writeln!(
        buf,
        "  if (cps.length !== 1) throw new Error(\"{name}: must be a single Unicode scalar\");"
    );
    buf.push_str("  const cp = cps[0].codePointAt(0)!;\n");
    let _ = writeln!(
        buf,
        "  if (cp >= 0xd800 && cp <= 0xdfff) throw new Error(\"{name}: lone surrogate is not a Unicode scalar\");"
    );
}

fn emit_types_ts(ir: &NormalizedIr, domains: &BTreeMap<&str, &DomainDef>) -> String {
    let mut buf = String::new();
    buf.push_str("// Generated by cultgen. Do not edit manually.\n");
    if !ir.domains.is_empty() {
        let imports: Vec<String> = ir.domains.iter().map(|d| d.name.clone()).collect();
        let _ = writeln!(buf, "import type {{ {} }} from \"./domain\";\n", imports.join(", "));
    }

    let tag = to_camel_case(&ir.union_tag);

    for rec in &ir.records {
        push_jsdoc(&mut buf, "", &rec.doc);
        let _ = writeln!(buf, "export interface {} {{", rec.name);
        for slot in &rec.slots {
            push_jsdoc(&mut buf, "  ", &slot.doc);
            let fname = to_camel_case(&slot.name);
            let fty = ts_type(&slot.ty, domains);
            let _ = writeln!(buf, "  readonly {fname}: {fty};");
        }
        let _ = writeln!(buf, "}}\n");
    }

    for union in &ir.unions {
        push_jsdoc(&mut buf, "", &union.doc);
        let mut arm_types = Vec::new();
        for arm in &union.arms {
            if arm.flattened_slots.is_empty() {
                arm_types.push(format!("{{ readonly {tag}: {:?} }}", arm.variant_name));
            } else {
                let mut fields = vec![format!("readonly {tag}: {:?}", arm.variant_name)];
                for slot in &arm.flattened_slots {
                    let fname = to_camel_case(&slot.name);
                    let fty = ts_type(&slot.ty, domains);
                    fields.push(format!("readonly {fname}: {fty}"));
                }
                arm_types.push(format!("{{ {} }}", fields.join("; ")));
            }
        }
        let _ = writeln!(buf, "export type {} =", union.name);
        for (idx, arm_t) in arm_types.iter().enumerate() {
            let sep = if idx + 1 == arm_types.len() { ";" } else { "" };
            let _ = writeln!(buf, "  | {arm_t}{sep}");
        }
        buf.push('\n');
    }

    for doc in &ir.documents {
        if matches!(doc.constructor, ConstructorMode::FactoryOnly(_)) {
            continue;
        }
        push_jsdoc(&mut buf, "", &doc.doc);
        let _ = writeln!(buf, "export interface {} {{", doc.name);
        for slot in &doc.slots {
            push_jsdoc(&mut buf, "  ", &slot.doc);
            let fname = to_camel_case(&slot.name);
            let fty = ts_type(&slot.ty, domains);
            let _ = writeln!(buf, "  readonly {fname}: {fty};");
        }
        let _ = writeln!(buf, "}}\n");
    }

    normalize_lf(buf)
}

fn ts_base_codec_expr(
    ty: &TypeRef,
    lazy: bool,
    domains: &BTreeMap<&str, &DomainDef>,
) -> String {
    match ty {
        TypeRef::Bool => "codecs.boolean".to_string(),
        TypeRef::I32 => "codecs.int32".to_string(),
        TypeRef::I64 | TypeRef::I64Bits => "codecs.int64".to_string(),
        TypeRef::U64 => "codecs.int64".to_string(),
        TypeRef::F64 => "codecs.float64".to_string(),
        TypeRef::String => "codecs.string".to_string(),
        TypeRef::Bytes => "bytesCodec".to_string(),
        TypeRef::Option(inner) => {
            format!("codecs.nullable({})", ts_base_codec_expr(inner, lazy, domains))
        }
        TypeRef::List(inner) => match inner.as_ref() {
            TypeRef::Option(_) => format!("codecs.list({})", ts_slot_codec_expr(inner, lazy, domains)),
            _ => format!("codecs.list(present({}))", ts_base_codec_expr(inner, lazy, domains)),
        },
        TypeRef::ImmutableArray(inner) => match inner.as_ref() {
            TypeRef::Option(_) => format!("immutableArray({})", ts_slot_codec_expr(inner, lazy, domains)),
            _ => format!("immutableArray(present({}))", ts_base_codec_expr(inner, lazy, domains)),
        },
        TypeRef::Named(name) | TypeRef::Ref(name) => {
            let cname = format!("{}Codec", to_camel_case(name));
            if lazy {
                format!("codecs.lazy(() => {cname})")
            } else {
                cname
            }
        }
        TypeRef::Var(name) => name.clone(),
    }
}

fn ts_slot_codec_expr(
    ty: &TypeRef,
    lazy: bool,
    domains: &BTreeMap<&str, &DomainDef>,
) -> String {
    match ty {
        TypeRef::Option(inner) => {
            format!("codecs.nullable({})", ts_base_codec_expr(inner, lazy, domains))
        }
        TypeRef::List(inner) => match inner.as_ref() {
            TypeRef::Option(_) => {
                format!("present(codecs.list({}))", ts_slot_codec_expr(inner, lazy, domains))
            }
            _ => format!("nonNullList({})", ts_base_codec_expr(inner, lazy, domains)),
        },
        TypeRef::ImmutableArray(inner) => match inner.as_ref() {
            TypeRef::Option(_) => {
                format!("present(immutableArray({}))", ts_slot_codec_expr(inner, lazy, domains))
            }
            _ => format!("nonNullImmutableArray({})", ts_base_codec_expr(inner, lazy, domains)),
        },
        _ => format!("present({})", ts_base_codec_expr(ty, lazy, domains)),
    }
}

fn ts_default_expr(default: &DefaultValue, union_tag: &str) -> String {
    match default {
        DefaultValue::Null => "null".to_string(),
        DefaultValue::Bool(b) => if *b { "true" } else { "false" }.to_string(),
        DefaultValue::Int(i) => {
            if *i < -9_007_199_254_740_991 || *i > 9_007_199_254_740_991 {
                format!("{i}n")
            } else {
                format!("{i}")
            }
        }
        DefaultValue::Float(f) => format!("{f}"),
        DefaultValue::String(s) => serde_json::to_string(s).unwrap(),
        DefaultValue::EmptyList => "() => []".to_string(),
        DefaultValue::EmptyBytes => "() => new Uint8Array(0)".to_string(),
        DefaultValue::Variant { variant } => {
            format!("() => ({{ {union_tag}: {:?} }})", variant)
        }
    }
}

fn ts_slots_spec_entries(
    slots: &[NormalizedSlot],
    domains: &BTreeMap<&str, &DomainDef>,
    union_tag: &str,
) -> Vec<String> {
    ts_slots_spec_entries_in_scc(slots, domains, union_tag, None, &BTreeMap::new())
}

fn type_refs_scc(
    ty: &TypeRef,
    owner_scc: usize,
    node_to_scc: &BTreeMap<&str, usize>,
    domains: &BTreeMap<&str, &DomainDef>,
) -> bool {
    match ty {
        TypeRef::Option(i) | TypeRef::List(i) | TypeRef::ImmutableArray(i) => {
            type_refs_scc(i, owner_scc, node_to_scc, domains)
        }
        TypeRef::Named(n) | TypeRef::Ref(n) if !domains.contains_key(n.as_str()) => {
            node_to_scc.get(n.as_str()).copied() == Some(owner_scc)
        }
        _ => false,
    }
}

fn ts_slots_spec_entries_in_scc(
    slots: &[NormalizedSlot],
    domains: &BTreeMap<&str, &DomainDef>,
    union_tag: &str,
    owner_scc: Option<usize>,
    node_to_scc: &BTreeMap<&str, usize>,
) -> Vec<String> {
    slots
        .iter()
        .map(|s| {
            let fname = to_camel_case(&s.name);
            let lazy = s.lazy_in_ts
                || owner_scc
                    .is_some_and(|scc| type_refs_scc(&s.ty, scc, node_to_scc, domains));
            let mut codec_expr = ts_slot_codec_expr(&s.ty, lazy, domains);
            if let Some(tn) = &s.type_name {
                codec_expr = format!("withTypeName({codec_expr}, {tn:?})");
            }
            if let Some(def) = &s.default {
                format!(
                    "{}: [{:?}, {}, {}]",
                    s.key,
                    fname,
                    codec_expr,
                    ts_default_expr(def, union_tag)
                )
            } else {
                format!("{}: [{:?}, {}]", s.key, fname, codec_expr)
            }
        })
        .collect()
}

fn collect_composite_deps_ordered(
    ty: &TypeRef,
    domains: &BTreeMap<&str, &DomainDef>,
    seen: &mut BTreeSet<String>,
    out: &mut Vec<String>,
) {
    match ty {
        TypeRef::Option(i) | TypeRef::List(i) | TypeRef::ImmutableArray(i) => {
            collect_composite_deps_ordered(i, domains, seen, out);
        }
        TypeRef::Named(n) | TypeRef::Ref(n) if !domains.contains_key(n.as_str()) => {
            if seen.insert(n.clone()) {
                out.push(n.clone());
            }
        }
        _ => {}
    }
}

fn emit_ts_value_check(
    buf: &mut String,
    indent: &str,
    expr: &str,
    ctx: &str,
    ty: &TypeRef,
    domains: &BTreeMap<&str, &DomainDef>,
    seq: &mut usize,
) {
    match ty {
        TypeRef::Bool => {
            let _ = writeln!(
                buf,
                "{indent}if (typeof {expr} !== \"boolean\") throw new Error({:?});",
                format!("{ctx}: expected a boolean")
            );
        }
        TypeRef::I32 => {
            let id = *seq;
            *seq += 1;
            let val = format!("__val_{id}");
            let _ = writeln!(buf, "{indent}const {val} = {expr};");
            let _ = writeln!(
                buf,
                "{indent}if (typeof {val} !== \"number\" || !Number.isInteger({val}) || {val} < -2147483648 || {val} > 2147483647) throw new Error({:?});",
                format!("{ctx}: expected an int32")
            );
        }
        TypeRef::I64 | TypeRef::I64Bits | TypeRef::U64 => {
            let id = *seq;
            *seq += 1;
            let val = format!("__val_{id}");
            let _ = writeln!(buf, "{indent}const {val} = {expr};");
            let _ = writeln!(
                buf,
                "{indent}if (typeof {val} !== \"bigint\" && (typeof {val} !== \"number\" || !Number.isSafeInteger({val}))) throw new Error({:?});",
                format!("{ctx}: expected an int64")
            );
            let _ = writeln!(
                buf,
                "{indent}if (typeof {val} === \"bigint\" && ({val} < -9223372036854775808n || {val} > 9223372036854775807n)) throw new Error({:?});",
                format!("{ctx}: int64 out of range")
            );
        }
        TypeRef::F64 => {
            let _ = writeln!(
                buf,
                "{indent}if (typeof {expr} !== \"number\") throw new Error({:?});",
                format!("{ctx}: expected a float64")
            );
        }
        TypeRef::String => {
            let _ = writeln!(
                buf,
                "{indent}if (typeof {expr} !== \"string\") throw new Error({:?});",
                format!("{ctx}: expected a string")
            );
        }
        TypeRef::Bytes => {
            let _ = writeln!(
                buf,
                "{indent}if (!({expr} instanceof Uint8Array)) throw new Error({:?});",
                format!("{ctx}: expected bytes")
            );
        }
        TypeRef::Option(inner) => {
            let _ = writeln!(buf, "{indent}if ({expr} !== null) {{");
            emit_ts_value_check(
                buf,
                &format!("{indent}  "),
                expr,
                ctx,
                inner,
                domains,
                seq,
            );
            let _ = writeln!(buf, "{indent}}}");
        }
        TypeRef::List(inner) | TypeRef::ImmutableArray(inner) => {
            let id = *seq;
            *seq += 1;
            let arr = format!("__arr_{id}");
            let _ = writeln!(buf, "{indent}const {arr} = {expr};");
            let _ = writeln!(
                buf,
                "{indent}if (!Array.isArray({arr})) throw new Error({:?});",
                format!("{ctx}: expected an array")
            );
            let item = format!("__item_{id}");
            let _ = writeln!(buf, "{indent}for (const {item} of {arr}) {{");
            emit_ts_value_check(
                buf,
                &format!("{indent}  "),
                &item,
                ctx,
                inner,
                domains,
                seq,
            );
            let _ = writeln!(buf, "{indent}}}");
        }
        TypeRef::Named(name) | TypeRef::Ref(name) => {
            let _ = writeln!(buf, "{indent}assert{name}({expr});");
        }
        TypeRef::Var(_) => {}
    }
}

fn emit_codecs_ts(
    ir: &NormalizedIr,
    domains: &BTreeMap<&str, &DomainDef>,
    rec_map: &BTreeMap<&str, &NormalizedRecord>,
) -> String {
    let tag = to_camel_case(&ir.union_tag);
    let mut body = String::new();

    let mut node_to_scc: BTreeMap<&str, usize> = BTreeMap::new();
    for (scc_id, scc) in ir.sccs.iter().enumerate() {
        for node in scc {
            node_to_scc.insert(node.as_str(), scc_id);
        }
    }

    // Unified topological sort across BOTH ir.unions and ir.records (skipping lazy/same-SCC edges),
    // with deterministic declaration-order tie-breaking so unions referencing records or later-declared
    // unions never hit a runtime TDZ ReferenceError on import.
    #[derive(Clone, Copy)]
    enum CodecItem<'a> {
        Union(&'a NormalizedUnion),
        Record(&'a NormalizedRecord),
    }

    let mut items: BTreeMap<&str, CodecItem<'_>> = BTreeMap::new();
    let mut decl_order: Vec<&str> = Vec::with_capacity(ir.unions.len() + ir.records.len());
    for union in &ir.unions {
        items.insert(union.name.as_str(), CodecItem::Union(union));
        decl_order.push(union.name.as_str());
    }
    for rec in &ir.records {
        items.insert(rec.name.as_str(), CodecItem::Record(rec));
        decl_order.push(rec.name.as_str());
    }

    let mut emitted = BTreeSet::new();
    let mut visiting = BTreeSet::new();
    let mut ordered_items: Vec<CodecItem<'_>> = Vec::with_capacity(decl_order.len());

    fn visit_item<'a>(
        name: &str,
        items: &BTreeMap<&str, CodecItem<'a>>,
        rec_map: &BTreeMap<&str, &'a NormalizedRecord>,
        domains: &BTreeMap<&str, &DomainDef>,
        node_to_scc: &BTreeMap<&str, usize>,
        visiting: &mut BTreeSet<String>,
        emitted: &mut BTreeSet<String>,
        out: &mut Vec<CodecItem<'a>>,
    ) {
        if emitted.contains(name) || visiting.contains(name) {
            return;
        }
        let Some(&item) = items.get(name) else {
            return;
        };
        visiting.insert(name.to_string());
        let owner_scc = node_to_scc.get(name).copied();
        let mut seen_deps = BTreeSet::new();
        let mut deps = Vec::new();
        match item {
            CodecItem::Union(union) => {
                for arm in &union.arms {
                    if let Some(payload_name) = &arm.payload_record
                        && let Some(&rec) = rec_map.get(payload_name.as_str())
                    {
                        for s in &rec.slots {
                            let lazy = s.lazy_in_ts
                                || owner_scc.is_some_and(|scc| {
                                    type_refs_scc(&s.ty, scc, node_to_scc, domains)
                                });
                            if !lazy {
                                collect_composite_deps_ordered(
                                    &s.ty,
                                    domains,
                                    &mut seen_deps,
                                    &mut deps,
                                );
                            }
                        }
                    }
                }
            }
            CodecItem::Record(rec) => {
                for s in &rec.slots {
                    let lazy = s.lazy_in_ts
                        || owner_scc
                            .is_some_and(|scc| type_refs_scc(&s.ty, scc, node_to_scc, domains));
                    if !lazy {
                        collect_composite_deps_ordered(&s.ty, domains, &mut seen_deps, &mut deps);
                    }
                }
            }
        }
        for dep in deps {
            if items.contains_key(dep.as_str()) {
                visit_item(
                    &dep,
                    items,
                    rec_map,
                    domains,
                    node_to_scc,
                    visiting,
                    emitted,
                    out,
                );
            }
        }
        visiting.remove(name);
        emitted.insert(name.to_string());
        out.push(item);
    }

    for name in decl_order {
        visit_item(
            name,
            &items,
            rec_map,
            domains,
            &node_to_scc,
            &mut visiting,
            &mut emitted,
            &mut ordered_items,
        );
    }

    let has_validated_arm = ir.unions.iter().any(|u| {
        u.arms.iter().any(|a| {
            a.payload_record
                .as_deref()
                .and_then(|n| rec_map.get(n))
                .is_some_and(|r| r.validate)
        })
    });
    if has_validated_arm {
        body.push_str(
            "function validatedArm<T extends object>(raw: SlotsCodec<T>, validate: (value: T) => void): SlotsCodec<T> {\n\
             \x20 return {\n\
             \x20   get members() { return raw.members; },\n\
             \x20   get names() { return raw.names; },\n\
             \x20   typeName: raw.typeName,\n\
             \x20   encode(value) {\n\
             \x20     validate(value);\n\
             \x20     return raw.encode(value);\n\
             \x20   },\n\
             \x20   decode(bytes) {\n\
             \x20     const value = raw.decode(bytes);\n\
             \x20     validate(value);\n\
             \x20     return value;\n\
             \x20   },\n\
             \x20 };\n\
             }\n\n",
        );
    }

    for item in ordered_items {
        match item {
            CodecItem::Union(union) => {
                let camel = to_camel_case(&union.name);
                let full_cs = format!("{}.{}", ir.cs_namespace, union.name);
                let owner_scc = node_to_scc.get(union.name.as_str()).copied();
                let mut arm_entries = Vec::new();
                for arm in &union.arms {
                    if let Some(payload_name) = &arm.payload_record {
                        let rec = rec_map[payload_name.as_str()];
                        let arm_cs = arm
                            .cs_type_name
                            .clone()
                            .unwrap_or_else(|| format!("{}{}", union.name, arm.variant_name));
                        let full_arm_cs = format!("{}.{}", ir.cs_namespace, arm_cs);
                        let entries = ts_slots_spec_entries_in_scc(
                            &rec.slots,
                            domains,
                            &tag,
                            owner_scc,
                            &node_to_scc,
                        );
                        let raw_arm_codec = format!(
                            "codecs.slots({{\n    {}\n  }}, {:?})",
                            entries.join(",\n    "),
                            full_arm_cs
                        );
                        let arm_codec = if rec.validate {
                            format!("validatedArm({raw_arm_codec}, validate{})", rec.name)
                        } else {
                            raw_arm_codec
                        };
                        arm_entries.push(format!(
                            "[{}]: [{:?}, {arm_codec}]",
                            arm.key, arm.variant_name
                        ));
                    } else {
                        arm_entries.push(format!(
                            "[{}]: [{:?}, codecs.unit]",
                            arm.key, arm.variant_name
                        ));
                    }
                }
                let _ = writeln!(
                    body,
                    "export const {camel}Codec: Codec<{} | null> = codecs.union<{}>({:?}, {{\n  {}\n}}, {:?});\n",
                    union.name,
                    union.name,
                    union.name,
                    arm_entries.join(",\n  "),
                    full_cs
                );
                let _ = writeln!(
                    body,
                    "export function assert{}(value: unknown): {} {{\n\
                     \x20 if (value === null || typeof value !== \"object\" || Array.isArray(value)) throw new Error(\"expected a {} union value\");\n\
                     \x20 const __u = value as Record<string, unknown>;\n\
                     \x20 if (!Object.prototype.hasOwnProperty.call(__u, {tag:?})) throw new Error(\"Union {}: missing arm tag\");\n\
                     \x20 switch (__u[{tag:?}]) {{",
                    union.name, union.name, union.name, union.name
                );
                for arm in &union.arms {
                    let _ = writeln!(body, "    case {:?}: {{", arm.variant_name);
                    let mut check_seq = 0usize;
                    for slot in &arm.flattened_slots {
                        let fname = to_camel_case(&slot.name);
                        let ctx = format!("{}.{}.{}", union.name, arm.variant_name, fname);
                        let _ = writeln!(
                            body,
                            "      if (!Object.prototype.hasOwnProperty.call(__u, {fname:?})) throw new Error({:?});",
                            format!("{ctx}: missing required property")
                        );
                        emit_ts_value_check(
                            &mut body,
                            "      ",
                            &format!("__u[{fname:?}]"),
                            &ctx,
                            &slot.ty,
                            domains,
                            &mut check_seq,
                        );
                    }
                    if let Some(payload_name) = &arm.payload_record
                        && rec_map[payload_name.as_str()].validate
                    {
                        let _ = writeln!(
                            body,
                            "      const {{ {tag}: _armTag, ...__armPayload }} = __u;\n\
                             \x20     validate{payload_name}(__armPayload as unknown as {payload_name});"
                        );
                    }
                    body.push_str("      break;\n    }\n");
                }
                let _ = writeln!(
                    body,
                    "    default:\n\
                     \x20     throw new Error(\"Union {}: unknown arm kind\");\n\
                     \x20 }}\n\
                     \x20 return value as {};\n\
                     }}\n",
                    union.name, union.name
                );
            }
            CodecItem::Record(rec) => {
                let owner_scc = node_to_scc.get(rec.name.as_str()).copied();
                let entries = ts_slots_spec_entries_in_scc(
                    &rec.slots,
                    domains,
                    &tag,
                    owner_scc,
                    &node_to_scc,
                );
                let camel = to_camel_case(&rec.name);
                let full_cs = format!("{}.{}", ir.cs_namespace, rec.cs_type_name);
                if rec.validate {
                    let _ = writeln!(
                        body,
                        "const {camel}RawCodec: SlotsCodec<{}> = codecs.slots<{}>({{\n  {}\n}}, {:?});",
                        rec.name,
                        rec.name,
                        entries.join(",\n  "),
                        full_cs
                    );
                    let _ = writeln!(
                        body,
                        "export const {camel}Codec: SlotsCodec<{}> = {{\n\
                         \x20 get members() {{ return {camel}RawCodec.members; }},\n\
                         \x20 get names() {{ return {camel}RawCodec.names; }},\n\
                         \x20 typeName: {camel}RawCodec.typeName,\n\
                         \x20 encode(value) {{\n\
                         \x20   validate{}(value);\n\
                         \x20   return {camel}RawCodec.encode(value);\n\
                         \x20 }},\n\
                         \x20 decode(raw) {{\n\
                         \x20   const value = {camel}RawCodec.decode(raw);\n\
                         \x20   validate{}(value);\n\
                         \x20   return value;\n\
                         \x20 }},\n\
                         }};\n",
                        rec.name, rec.name, rec.name
                    );
                } else {
                    let _ = writeln!(
                        body,
                        "export const {camel}Codec: SlotsCodec<{}> = codecs.slots<{}>({{\n  {}\n}}, {:?});\n",
                        rec.name,
                        rec.name,
                        entries.join(",\n  "),
                        full_cs
                    );
                }
                let _ = writeln!(
                    body,
                    "export function assert{}(value: unknown): {} {{\n\
                     \x20 if (value === null || typeof value !== \"object\" || Array.isArray(value)) throw new Error(\"expected a {} object\");\n\
                     \x20 const __r = value as Record<string, unknown>;",
                    rec.name, rec.name, rec.name
                );
                let mut check_seq = 0usize;
                for slot in &rec.slots {
                    let fname = to_camel_case(&slot.name);
                    let ctx = format!("{}.{fname}", rec.name);
                    let _ = writeln!(
                        body,
                        "  if (!Object.prototype.hasOwnProperty.call(__r, {fname:?})) throw new Error({:?});",
                        format!("{ctx}: missing required property")
                    );
                    emit_ts_value_check(
                        &mut body,
                        "  ",
                        &format!("__r[{fname:?}]"),
                        &ctx,
                        &slot.ty,
                        domains,
                        &mut check_seq,
                    );
                }
                if rec.validate {
                    let _ = writeln!(body, "  validate{}(value as {});", rec.name, rec.name);
                }
                let _ = writeln!(body, "  return value as {};\n}}\n", rec.name);
            }
        }
    }

    let mut header = String::new();
    header.push_str("// Generated by cultgen. Do not edit manually.\n");
    if body.contains(": Codec<") {
        let _ = writeln!(
            header,
            "import {{ codecs, type Codec, type SlotsCodec }} from {:?};",
            cfg_import_placeholder()
        );
    } else {
        let _ = writeln!(
            header,
            "import {{ codecs, type SlotsCodec }} from {:?};",
            cfg_import_placeholder()
        );
    }

    let mut domain_imports = BTreeSet::new();
    for helper in [
        "immutableArray",
        "nonNullImmutableArray",
        "nonNullList",
        "present",
        "withTypeName",
    ] {
        if contains_ts_call(&body, helper) {
            domain_imports.insert(helper.to_string());
        }
    }
    if contains_ts_ident(&body, "bytesCodec") {
        domain_imports.insert("bytesCodec".to_string());
    }
    for d in &ir.domains {
        let cname = format!("{}Codec", to_camel_case(&d.name));
        if contains_ts_ident(&body, &cname) {
            domain_imports.insert(cname);
        }
        let aname = format!("assert{}", d.name);
        if contains_ts_call(&body, &aname) {
            domain_imports.insert(aname);
        }
    }
    if !domain_imports.is_empty() {
        let _ = writeln!(
            header,
            "import {{\n  {},\n}} from \"./domain\";",
            domain_imports.into_iter().collect::<Vec<_>>().join(",\n  ")
        );
    }

    let mut type_imports = Vec::new();
    for rec in &ir.records {
        type_imports.push(rec.name.clone());
    }
    for union in &ir.unions {
        type_imports.push(union.name.clone());
    }
    if !type_imports.is_empty() {
        let _ = writeln!(
            header,
            "import type {{ {} }} from \"./types\";",
            type_imports.join(", ")
        );
    }

    let validated_recs: Vec<&NormalizedRecord> =
        ir.records.iter().filter(|r| r.validate).collect();
    if !validated_recs.is_empty() {
        let vnames: Vec<String> = validated_recs
            .iter()
            .map(|r| format!("validate{}", r.name))
            .collect();
        let _ = writeln!(
            header,
            "import {{ {} }} from \"../validators\";",
            vnames.join(", ")
        );
    }
    header.push('\n');
    header.push_str(&body);
    normalize_lf(header)
}

fn cfg_import_placeholder() -> &'static str {
    "__CULTGEN_TS_IMPORT__"
}

fn emit_codecs_ts_with_cfg(
    ir: &NormalizedIr,
    cfg: &EmitConfig,
    domains: &BTreeMap<&str, &DomainDef>,
    rec_map: &BTreeMap<&str, &NormalizedRecord>,
) -> String {
    emit_codecs_ts(ir, domains, rec_map).replace(
        &format!("{:?}", cfg_import_placeholder()),
        &format!("{:?}", cfg.ts_cultcache_import),
    )
}

fn ts_codec_imports_for_slots(
    slots: &[NormalizedSlot],
    domains: &BTreeMap<&str, &DomainDef>,
    domain_imports: &mut BTreeSet<String>,
    codec_imports: &mut BTreeSet<String>,
    type_imports: &mut BTreeSet<String>,
) {
    fn walk(
        ty: &TypeRef,
        domains: &BTreeMap<&str, &DomainDef>,
        domain_imports: &mut BTreeSet<String>,
        codec_imports: &mut BTreeSet<String>,
        type_imports: &mut BTreeSet<String>,
    ) {
        match ty {
            TypeRef::Option(i) | TypeRef::List(i) | TypeRef::ImmutableArray(i) => {
                walk(i, domains, domain_imports, codec_imports, type_imports);
            }
            TypeRef::Bytes => {
                domain_imports.insert("bytesCodec".to_string());
            }
            TypeRef::Named(n) | TypeRef::Ref(n) => {
                if domains.contains_key(n.as_str()) {
                    domain_imports.insert(format!("{}Codec", to_camel_case(n)));
                    type_imports.insert(n.clone());
                } else {
                    codec_imports.insert(format!("{}Codec", to_camel_case(n)));
                    type_imports.insert(n.clone());
                }
            }
            _ => {}
        }
    }
    for s in slots {
        walk(&s.ty, domains, domain_imports, codec_imports, type_imports);
    }
}

fn emit_factory_doc_ts(
    doc: &NormalizedDocument,
    ir: &NormalizedIr,
    cfg: &EmitConfig,
    domains: &BTreeMap<&str, &DomainDef>,
    _rec_map: &BTreeMap<&str, &NormalizedRecord>,
    union_map: &BTreeMap<&str, &NormalizedUnion>,
    _doc_map: &BTreeMap<&str, &NormalizedDocument>,
) -> String {
    let mut buf = String::new();
    buf.push_str("// Generated by cultgen. Do not edit manually.\n");
    let _ = writeln!(
        buf,
        "import {{ codecs, defineDocumentType, type SlotsCodec }} from {:?};",
        cfg.ts_cultcache_import
    );

    let mut domain_imports: BTreeSet<String> = BTreeSet::new();
    for s in &doc.slots {
        if s.type_name.is_some() {
            domain_imports.insert("withTypeName".to_string());
        }
        match &s.ty {
            TypeRef::List(inner) if !matches!(inner.as_ref(), TypeRef::Option(_)) => {
                domain_imports.insert("nonNullList".to_string());
            }
            TypeRef::ImmutableArray(inner) => {
                if matches!(inner.as_ref(), TypeRef::Option(_)) {
                    domain_imports.insert("immutableArray".to_string());
                    domain_imports.insert("present".to_string());
                } else {
                    domain_imports.insert("nonNullImmutableArray".to_string());
                }
            }
            TypeRef::Option(_) => {}
            _ => {
                domain_imports.insert("present".to_string());
            }
        }
    }
    let mut codec_imports = BTreeSet::new();
    let mut type_imports = BTreeSet::new();

    ts_codec_imports_for_slots(
        &doc.slots,
        domains,
        &mut domain_imports,
        &mut codec_imports,
        &mut type_imports,
    );

    let ConstructorMode::FactoryOnly(factory_only) = &doc.constructor else {
        unreachable!();
    };
    for f in &factory_only.factories {
        for p in &f.params {
            fn collect_param(
                ty: &TypeRef,
                domains: &BTreeMap<&str, &DomainDef>,
                domain_imports: &mut BTreeSet<String>,
                type_imports: &mut BTreeSet<String>,
            ) {
                match ty {
                    TypeRef::Option(i) | TypeRef::List(i) | TypeRef::ImmutableArray(i) => {
                        collect_param(i, domains, domain_imports, type_imports);
                    }
                    TypeRef::Named(n) | TypeRef::Ref(n) => {
                        type_imports.insert(n.clone());
                        if domains.contains_key(n.as_str()) {
                            domain_imports.insert(format!("assert{n}"));
                        }
                    }
                    _ => {}
                }
            }
            collect_param(&p.ty, domains, &mut domain_imports, &mut type_imports);
        }
    }

    let mut domain_type_imports = BTreeSet::new();
    let mut composite_type_imports = BTreeSet::new();
    for t in &type_imports {
        if domains.contains_key(t.as_str()) {
            domain_type_imports.insert(t.clone());
        } else {
            composite_type_imports.insert(t.clone());
        }
    }

    let doc_name = &doc.name;
    let camel_doc = to_camel_case(doc_name);
    let tag = to_camel_case(&ir.union_tag);
    let full_cs = format!("{}.{}", ir.cs_namespace, doc_name);

    let mut body = String::new();
    let mut fields_iface = Vec::new();
    for slot in &doc.slots {
        fields_iface.push(format!(
            "readonly {}: {};",
            to_camel_case(&slot.name),
            ts_type(&slot.ty, domains)
        ));
    }
    let _ = writeln!(body, "interface {doc_name}Fields {{\n  {}\n}}\n", fields_iface.join("\n  "));

    let slot_entries = ts_slots_spec_entries(&doc.slots, domains, &tag);
    let _ = writeln!(
        body,
        "const {camel_doc}Slots: SlotsCodec<{doc_name}Fields> = codecs.slots<{doc_name}Fields>({{\n  {}\n}}, {:?});\n",
        slot_entries.join(",\n  "),
        full_cs
    );

    let _ = writeln!(body, "const door: unique symbol = Symbol(\"{doc_name}.door\");");
    let _ = writeln!(
        body,
        "let makeInstance: (fields: {doc_name}Fields) => {doc_name};\n"
    );
    body.push_str(
        "function freezeDeep<T>(value: T): T {\n\
           if (value instanceof Uint8Array) {\n\
             return new Uint8Array(value) as unknown as T;\n\
           }\n\
           if (value === null || typeof value !== \"object\" || ArrayBuffer.isView(value)) {\n\
             return value;\n\
           }\n\
           if (Array.isArray(value)) {\n\
             for (let i = 0; i < value.length; i++) {\n\
               value[i] = freezeDeep(value[i]);\n\
             }\n\
             return Object.freeze(value);\n\
           }\n\
           for (const key of Object.keys(value)) {\n\
             (value as Record<string, unknown>)[key] = freezeDeep((value as Record<string, unknown>)[key]);\n\
           }\n\
           return Object.freeze(value);\n\
         }\n\n",
    );

    let _ = writeln!(
        body,
        "function mint(raw: {doc_name}Fields): {doc_name} {{\n\
           const checked = {camel_doc}Slots.decode({camel_doc}Slots.encode(raw));\n\
           const instance = makeInstance(freezeDeep(checked));"
    );
    if doc.validate {
        let _ = writeln!(body, "  validate{doc_name}(instance);");
    }
    body.push_str("  return instance;\n}\n\n");

    push_jsdoc(&mut body, "", &doc.doc);
    let _ = writeln!(body, "export class {doc_name} {{");
    let _ = writeln!(body, "  static readonly DOCUMENT_TYPE = {:?};", doc.type_id);
    let _ = writeln!(body, "  static readonly SCHEMA_NAME = {:?};", doc.type_id);
    let _ = writeln!(body, "  static readonly SCHEMA_VERSION = {:?};", doc.version);
    body.push_str("  #brand = true;\n");
    for slot in &doc.slots {
        push_jsdoc(&mut body, "  ", &slot.doc);
        let fname = to_camel_case(&slot.name);
        let fty = ts_type(&slot.ty, domains);
        let _ = writeln!(body, "  readonly {fname}: {fty};");
    }
    body.push('\n');
    let _ = writeln!(
        body,
        "  private constructor(guard: typeof door, fields: {doc_name}Fields) {{"
    );
    let _ = writeln!(
        body,
        "    if (guard !== door) throw new Error(\"a {doc_name} is built by its factories\");"
    );
    for slot in &doc.slots {
        let fname = to_camel_case(&slot.name);
        let _ = writeln!(body, "    this.{fname} = fields.{fname};");
    }
    body.push_str("    Object.freeze(this);\n");
    body.push_str("  }\n\n");
    let _ = writeln!(
        body,
        "  static {{\n    makeInstance = (fields: {doc_name}Fields) => new {doc_name}(door, fields);\n  }}\n"
    );

    let _ = writeln!(
        body,
        "  static is{doc_name}(value: unknown): value is {doc_name} {{\n\
             return typeof value === \"object\" && value !== null && value instanceof {doc_name} && #brand in value;\n\
           }}\n"
    );

    for factory in &factory_only.factories {
        push_jsdoc(&mut body, "  ", &factory.doc);
        let method_name = to_camel_case(&factory.name);
        let mut ts_params = Vec::new();
        let mut slot_exprs: BTreeMap<u16, String> = BTreeMap::new();
        let mut param_map = BTreeMap::new();

        for p in &factory.params {
            param_map.insert(p.name.as_str(), p);
            let pname = ts_ident_param(&p.name);
            let pty = ts_type(&p.ty, domains);
            ts_params.push(format!("{pname}: {pty}"));
            if !p.copy_to.is_empty() {
                for copy in &p.copy_to {
                    let cfield = to_camel_case(&copy.field);
                    slot_exprs.insert(copy.slot as u16, format!("{pname}.{cfield}"));
                }
            } else if let Some(s) = doc.slots.iter().find(|sl| sl.name == p.name) {
                slot_exprs.insert(s.key, pname);
            }
        }

        let union = union_map[factory.arm.union.as_str()];
        let arm = union
            .arms
            .iter()
            .find(|a| a.variant_name == factory.arm.variant)
            .unwrap();
        let arm_expr = if arm.flattened_slots.is_empty() {
            format!("{{ {tag}: {:?} }}", arm.variant_name)
        } else {
            let mut kvs = vec![format!("{tag}: {:?}", arm.variant_name)];
            for (arg_name, arm_slot) in factory.arm.args.iter().zip(arm.flattened_slots.iter()) {
                kvs.push(format!(
                    "{}: {}",
                    to_camel_case(&arm_slot.name),
                    ts_ident_param(arg_name)
                ));
            }
            format!("{{ {} }}", kvs.join(", "))
        };
        slot_exprs.insert(factory.arm.slot as u16, arm_expr);

        let _ = writeln!(
            body,
            "  static {method_name}({}): {doc_name} {{",
            ts_params.join(", ")
        );
        for p in &factory.params {
            if !p.copy_to.is_empty() {
                let pname = ts_ident_param(&p.name);
                let pascal_param = to_pascal_case(&p.name);
                let _ = writeln!(
                    body,
                    "    if ({pname} === null || {pname} === undefined || typeof {pname} !== \"object\") throw new Error(\"{pascal_param}: expected a present value\");"
                );
            }
        }
        let obj_fields: Vec<String> = doc
            .slots
            .iter()
            .map(|s| format!("{}: {}", to_camel_case(&s.name), slot_exprs[&s.key]))
            .collect();
        let _ = writeln!(body, "    return mint({{ {} }});", obj_fields.join(", "));
        body.push_str("  }\n\n");
    }
    body.push_str("}\n\n");

    let _ = writeln!(
        body,
        "export const {camel_doc}Codec: SlotsCodec<{doc_name}> = {{\n\
           get members() {{ return {camel_doc}Slots.members; }},\n\
           get names() {{ return {camel_doc}Slots.names; }},\n\
           typeName: {camel_doc}Slots.typeName,\n\
           encode(value) {{\n\
             if (!{doc_name}.is{doc_name}(value)) throw new Error(\"a {doc_name} is built by its factories\");\n\
             return {camel_doc}Slots.encode(value);\n\
           }},\n\
           decode(raw) {{\n\
             const checked = {camel_doc}Slots.decode(raw);\n\
             const instance = makeInstance(freezeDeep(checked));"
    );
    if doc.validate {
        let _ = writeln!(body, "    validate{doc_name}(instance);");
    }
    let _ = writeln!(
        body,
        "    return instance;\n\
           }},\n\
         }};\n"
    );

    let _ = writeln!(
        body,
        "export const {camel_doc}Document = defineDocumentType({{\n\
           type: {:?},\n\
           schemaId: {:?},\n\
           schemaName: {:?},\n\
           schemaVersion: {:?},\n\
           global: {},\n\
           schema: {{\n\
             parse(input: unknown): {doc_name} {{\n\
               if (!{doc_name}.is{doc_name}(input)) throw new Error(\"a {doc_name} is built by its factories\");\n\
               return input;\n\
             }},\n\
           }},\n\
           codec: {camel_doc}Codec,\n\
         }});\n",
        doc.type_id, doc.schema, doc.type_id, doc.version, doc.global
    );

    let filtered_domain: Vec<String> = domain_imports
        .into_iter()
        .filter(|sym| contains_ts_ident(&body, sym))
        .collect();
    let filtered_domain_types: Vec<String> = domain_type_imports
        .into_iter()
        .filter(|sym| contains_ts_ident(&body, sym))
        .collect();
    let filtered_composite_types: Vec<String> = composite_type_imports
        .into_iter()
        .filter(|sym| contains_ts_ident(&body, sym))
        .collect();
    let filtered_codecs: Vec<String> = codec_imports
        .into_iter()
        .filter(|sym| contains_ts_ident(&body, sym))
        .collect();

    buf.clear();
    buf.push_str("// Generated by cultgen. Do not edit manually.\n");
    let _ = writeln!(
        buf,
        "import {{ codecs, defineDocumentType, type SlotsCodec }} from {:?};",
        cfg.ts_cultcache_import
    );
    if !filtered_domain.is_empty() {
        let _ = writeln!(
            buf,
            "import {{ {} }} from \"./domain\";",
            filtered_domain.join(", ")
        );
    }
    if !filtered_domain_types.is_empty() {
        let _ = writeln!(
            buf,
            "import type {{ {} }} from \"./domain\";",
            filtered_domain_types.join(", ")
        );
    }
    if !filtered_composite_types.is_empty() {
        let _ = writeln!(
            buf,
            "import type {{ {} }} from \"./types\";",
            filtered_composite_types.join(", ")
        );
    }
    if !filtered_codecs.is_empty() {
        let _ = writeln!(
            buf,
            "import {{ {} }} from \"./codecs\";",
            filtered_codecs.join(", ")
        );
    }
    if doc.validate {
        let _ = writeln!(
            buf,
            "import {{ validate{} }} from \"../validators\";",
            doc.name
        );
    }
    buf.push('\n');
    buf.push_str(&body);

    normalize_lf(buf)
}

fn emit_documents_ts(
    ir: &NormalizedIr,
    cfg: &EmitConfig,
    domains: &BTreeMap<&str, &DomainDef>,
    factory_modules: &[String],
) -> String {
    let std_docs: Vec<&NormalizedDocument> = ir
        .documents
        .iter()
        .filter(|d| !matches!(d.constructor, ConstructorMode::FactoryOnly(_)))
        .collect();

    let tag = to_camel_case(&ir.union_tag);
    let mut body = String::new();

    for doc in &std_docs {
        let doc_name = &doc.name;
        let camel = to_camel_case(doc_name);
        let full_cs = format!("{}.{}", ir.cs_namespace, doc_name);
        let entries = ts_slots_spec_entries(&doc.slots, domains, &tag);

        if doc.validate {
            let _ = writeln!(
                body,
                "const {camel}RawCodec: SlotsCodec<{doc_name}> = codecs.slots<{doc_name}>({{\n  {}\n}}, {:?});",
                entries.join(",\n  "),
                full_cs
            );
            let _ = writeln!(
                body,
                "export const {camel}Codec: SlotsCodec<{doc_name}> = {{\n\
                 \x20 get members() {{ return {camel}RawCodec.members; }},\n\
                 \x20 get names() {{ return {camel}RawCodec.names; }},\n\
                 \x20 typeName: {camel}RawCodec.typeName,\n\
                 \x20 encode(value) {{\n\
                 \x20   validate{doc_name}(value);\n\
                 \x20   return {camel}RawCodec.encode(value);\n\
                 \x20 }},\n\
                 \x20 decode(raw) {{\n\
                 \x20   const value = {camel}RawCodec.decode(raw);\n\
                 \x20   validate{doc_name}(value);\n\
                 \x20   return value;\n\
                 \x20 }},\n\
                 }};\n"
            );
        } else {
            let _ = writeln!(
                body,
                "export const {camel}Codec: SlotsCodec<{doc_name}> = codecs.slots<{doc_name}>({{\n  {}\n}}, {:?});\n",
                entries.join(",\n  "),
                full_cs
            );
        }

        let upper = to_snake_case(doc_name).to_ascii_uppercase();
        let _ = writeln!(body, "export const {upper}_DOCUMENT_TYPE = {:?};", doc.type_id);
        let _ = writeln!(body, "export const {upper}_SCHEMA_NAME = {:?};", doc.type_id);
        let _ = writeln!(body, "export const {upper}_SCHEMA_VERSION = {:?};\n", doc.version);

        let mut parse_checks = String::new();
        let mut check_seq = 0usize;
        for slot in &doc.slots {
            let fname = to_camel_case(&slot.name);
            let ctx = format!("{doc_name}.{fname}");
            let _ = writeln!(
                parse_checks,
                "        if (!Object.prototype.hasOwnProperty.call(__doc, {fname:?})) throw new Error({:?});",
                format!("{ctx}: missing required property")
            );
            emit_ts_value_check(
                &mut parse_checks,
                "        ",
                &format!("(__doc as unknown as Record<string, unknown>)[{fname:?}]"),
                &ctx,
                &slot.ty,
                domains,
                &mut check_seq,
            );
        }
        if doc.validate {
            let _ = writeln!(parse_checks, "        validate{doc_name}(__doc);");
        }

        let _ = writeln!(
            body,
            "export const {camel}Document = defineDocumentType({{\n\
             \x20 type: {:?},\n\
             \x20 schemaId: {:?},\n\
             \x20 schemaName: {:?},\n\
             \x20 schemaVersion: {:?},\n\
             \x20 global: {},\n\
             \x20 schema: {{\n\
             \x20   parse(input: unknown): {doc_name} {{\n\
             \x20     if (input === null || typeof input !== \"object\" || Array.isArray(input)) throw new Error(\"expected a {doc_name} object\");\n\
             \x20     const __doc = input as {doc_name};\n\
             {parse_checks}\
             \x20     return __doc;\n\
             \x20   }},\n\
             \x20 }},\n\
             \x20 codec: {camel}Codec,\n\
             }});\n",
            doc.type_id, doc.schema, doc.type_id, doc.version, doc.global
        );
    }

    for fmod in factory_modules {
        let _ = writeln!(body, "export * from \"./{fmod}\";");
    }

    let mut header = String::new();
    header.push_str("// Generated by cultgen. Do not edit manually.\n");
    if !std_docs.is_empty() {
        let _ = writeln!(
            header,
            "import {{ codecs, defineDocumentType, type SlotsCodec }} from {:?};",
            cfg.ts_cultcache_import
        );
        let mut dom_imp = BTreeSet::new();
        for helper in [
            "immutableArray",
            "nonNullImmutableArray",
            "nonNullList",
            "present",
            "withTypeName",
        ] {
            if contains_ts_call(&body, helper) {
                dom_imp.insert(helper.to_string());
            }
        }
        if contains_ts_ident(&body, "bytesCodec") {
            dom_imp.insert("bytesCodec".to_string());
        }
        for d in &ir.domains {
            let cname = format!("{}Codec", to_camel_case(&d.name));
            if contains_ts_ident(&body, &cname) {
                dom_imp.insert(cname);
            }
            let aname = format!("assert{}", d.name);
            if contains_ts_call(&body, &aname) {
                dom_imp.insert(aname);
            }
        }
        if !dom_imp.is_empty() {
            let _ = writeln!(
                header,
                "import {{\n  {},\n}} from \"./domain\";",
                dom_imp.into_iter().collect::<Vec<_>>().join(",\n  ")
            );
        }

        let mut codec_imports = BTreeSet::new();
        let mut type_imports = BTreeSet::new();
        let mut dummy_domain = BTreeSet::new();
        for doc in &std_docs {
            ts_codec_imports_for_slots(
                &doc.slots,
                domains,
                &mut dummy_domain,
                &mut codec_imports,
                &mut type_imports,
            );
        }

        let used_comp_types: Vec<String> = std_docs.iter().map(|d| d.name.clone()).collect();
        let mut all_codec_syms = BTreeSet::new();
        for c in codec_imports {
            if contains_ts_ident(&body, &c) {
                all_codec_syms.insert(c);
            }
        }
        for rec in &ir.records {
            let aname = format!("assert{}", rec.name);
            if contains_ts_call(&body, &aname) {
                all_codec_syms.insert(aname);
            }
        }
        for union in &ir.unions {
            let aname = format!("assert{}", union.name);
            if contains_ts_call(&body, &aname) {
                all_codec_syms.insert(aname);
            }
        }
        let used_codecs: Vec<String> = all_codec_syms.into_iter().collect();

        if !used_comp_types.is_empty() {
            let _ = writeln!(
                header,
                "import type {{ {} }} from \"./types\";",
                used_comp_types.join(", ")
            );
        }
        if !used_codecs.is_empty() {
            let _ = writeln!(
                header,
                "import {{ {} }} from \"./codecs\";",
                used_codecs.join(", ")
            );
        }

        let validated_docs: Vec<&NormalizedDocument> =
            std_docs.iter().copied().filter(|d| d.validate).collect();
        if !validated_docs.is_empty() {
            let vnames: Vec<String> = validated_docs
                .iter()
                .map(|d| format!("validate{}", d.name))
                .collect();
            let _ = writeln!(
                header,
                "import {{ {} }} from \"../validators\";",
                vnames.join(", ")
            );
        }
    }
    header.push('\n');
    header.push_str(&body);
    normalize_lf(header)
}

fn emit_index_ts() -> String {
    normalize_lf(
        "// Generated by cultgen. Do not edit manually.\n\
         export * from \"./domain\";\n\
         export * from \"./types\";\n\
         export * from \"./codecs\";\n\
         export * from \"./documents\";\n"
            .to_string(),
    )
}
