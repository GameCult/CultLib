use std::collections::{BTreeMap, BTreeSet};

use crate::ir::{
    ArmDef, ArmPayload, ConstructorMode, DefaultValue, Diagnostic, DomainBase, DomainDef,
    DomainRule, NormalizedDocument, NormalizedIr, NormalizedRecord, NormalizedSlot,
    NormalizedUnion, Schema, SlotDef, TypeRef, to_camel_case, to_pascal_case,
};

const MAX_SLOT_KEY: i64 = 65535;

fn check_non_blank_opt(opt: &Option<String>, path: &str, label: &str, out: &mut Vec<Diagnostic>) {
    if let Some(val) = opt
        && val.trim().is_empty()
    {
        out.push(Diagnostic {
            path: path.to_string(),
            message: format!("{label} must not be blank when specified"),
        });
    }
}

fn check_non_empty_str(val: &str, path: &str, label: &str, out: &mut Vec<Diagnostic>) {
    if val.trim().is_empty() {
        out.push(Diagnostic {
            path: path.to_string(),
            message: format!("{label} must not be empty"),
        });
    }
}

fn is_rust_unraw_keyword(s: &str) -> bool {
    matches!(s, "self" | "Self" | "super" | "crate")
}

fn is_valid_ident(s: &str) -> bool {
    if is_rust_unraw_keyword(s) {
        return false;
    }
    let mut chars = s.chars();
    let Some(first) = chars.next() else {
        return false;
    };
    (first.is_ascii_alphabetic() || first == '_')
        && chars.all(|c| c.is_ascii_alphanumeric() || c == '_')
}

fn check_valid_ident(val: &str, path: &str, label: &str, out: &mut Vec<Diagnostic>) {
    if val.trim().is_empty() {
        out.push(Diagnostic {
            path: path.to_string(),
            message: format!("{label} must not be empty"),
        });
    } else if !is_valid_ident(val) {
        out.push(Diagnostic {
            path: path.to_string(),
            message: format!("{label} `{val}` must be a valid identifier"),
        });
    }
}

fn check_valid_ident_opt(opt: &Option<String>, path: &str, label: &str, out: &mut Vec<Diagnostic>) {
    if let Some(val) = opt {
        if val.trim().is_empty() {
            out.push(Diagnostic {
                path: path.to_string(),
                message: format!("{label} must not be blank when specified"),
            });
        } else if !is_valid_ident(val) {
            out.push(Diagnostic {
                path: path.to_string(),
                message: format!("{label} `{val}` must be a valid identifier"),
            });
        }
    }
}

fn check_cs_type_name_pattern(opt: &Option<String>, path: &str, out: &mut Vec<Diagnostic>) {
    let Some(pat) = opt else {
        return;
    };
    if pat.trim().is_empty() {
        out.push(Diagnostic {
            path: path.to_string(),
            message: "cs_type_name_pattern must not be blank when specified".to_string(),
        });
        return;
    }
    let expanded = pat
        .replace("{Instantiation}", "Inst")
        .replace("{Variant}", "Var");
    if expanded.contains('{') || expanded.contains('}') || !is_valid_ident(&expanded) {
        out.push(Diagnostic {
            path: path.to_string(),
            message: format!(
                "cs_type_name_pattern `{pat}` must expand to a valid identifier (only `{{Instantiation}}` and `{{Variant}}` placeholders are allowed)"
            ),
        });
    }
}

fn validate_type_ref_pre(
    ty: &TypeRef,
    path: &str,
    template_params: Option<&BTreeSet<&str>>,
    out: &mut Vec<Diagnostic>,
) {
    match ty {
        TypeRef::U64 => out.push(Diagnostic {
            path: path.to_string(),
            message: "bare `u64` is forbidden for JS precision safety; use `i64`, `i64_bits`, or a bounded domain".to_string(),
        }),
        TypeRef::Var(name) => match template_params {
            Some(params) if params.contains(name.as_str()) => {}
            Some(_) => out.push(Diagnostic {
                path: path.to_string(),
                message: format!("unknown template parameter `{name}`"),
            }),
            None => out.push(Diagnostic {
                path: path.to_string(),
                message: format!("template parameter `Var({name})` is only allowed inside a template"),
            }),
        },
        TypeRef::Option(inner) | TypeRef::List(inner) | TypeRef::ImmutableArray(inner) => {
            validate_type_ref_pre(inner, path, template_params, out);
        }
        _ => {}
    }
}

fn validate_slots_pre(
    slots: &[SlotDef],
    reserved: &[i64],
    container_path: &str,
    template_params: Option<&BTreeSet<&str>>,
    out: &mut Vec<Diagnostic>,
) {
    let mut seen_keys = BTreeSet::new();
    let mut seen_names = BTreeSet::new();
    let mut seen_camel: BTreeMap<String, String> = BTreeMap::new();
    let mut seen_pascal: BTreeMap<String, String> = BTreeMap::new();

    for &r in reserved {
        if !(0..=MAX_SLOT_KEY).contains(&r) {
            out.push(Diagnostic {
                path: format!("{container_path}.reserved_slots"),
                message: format!("reserved slot key {r} is outside 0..={MAX_SLOT_KEY}"),
            });
        }
    }
    let reserved_set: BTreeSet<i64> = reserved.iter().copied().collect();

    for (idx, slot) in slots.iter().enumerate() {
        let slot_path = format!("{container_path}.slot[{idx}]");
        if !(0..=MAX_SLOT_KEY).contains(&slot.key) {
            out.push(Diagnostic {
                path: slot_path.clone(),
                message: format!("slot key {} is outside 0..={MAX_SLOT_KEY}", slot.key),
            });
        } else if !seen_keys.insert(slot.key) {
            out.push(Diagnostic {
                path: slot_path.clone(),
                message: format!("duplicate slot key {}", slot.key),
            });
        }
        if reserved_set.contains(&slot.key) {
            out.push(Diagnostic {
                path: slot_path.clone(),
                message: format!("slot key {} is also listed in reserved_slots", slot.key),
            });
        }

        check_valid_ident(&slot.name, &slot_path, "slot name", out);
        if !slot.name.is_empty() && !seen_names.insert(slot.name.as_str()) {
            out.push(Diagnostic {
                path: slot_path.clone(),
                message: format!("duplicate slot name `{}`", slot.name),
            });
        } else if !slot.name.is_empty() {
            let camel = to_camel_case(&slot.name);
            let pascal = to_pascal_case(&slot.name);
            if let Some(prev) = seen_camel.get(&camel) {
                out.push(Diagnostic {
                    path: slot_path.clone(),
                    message: format!(
                        "slot name `{}` collides with `{prev}` in camelCase (`{camel}`)",
                        slot.name
                    ),
                });
            } else if let Some(prev) = seen_pascal.get(&pascal) {
                out.push(Diagnostic {
                    path: slot_path.clone(),
                    message: format!(
                        "slot name `{}` collides with `{prev}` in PascalCase (`{pascal}`)",
                        slot.name
                    ),
                });
            }
            seen_camel.entry(camel).or_insert_with(|| slot.name.clone());
            seen_pascal.entry(pascal).or_insert_with(|| slot.name.clone());
        }
        check_non_blank_opt(&slot.type_name, &slot_path, "slot type_name", out);
        check_non_blank_opt(&slot.doc, &slot_path, "slot doc", out);
        if let Some(DefaultValue::Float(v)) = &slot.default
            && !v.is_finite()
        {
            out.push(Diagnostic {
                path: slot_path.clone(),
                message: "float default value must be finite (NaN/Infinity cannot be serialized)".to_string(),
            });
        }
        if let Some(DefaultValue::Float(v)) = &slot.convenience_default
            && !v.is_finite()
        {
            out.push(Diagnostic {
                path: slot_path.clone(),
                message: "float convenience_default value must be finite (NaN/Infinity cannot be serialized)".to_string(),
            });
        }
        validate_type_ref_pre(&slot.ty, &slot_path, template_params, out);
    }
}

fn validate_arms_pre(
    arms: &[ArmDef],
    reserved: &[i64],
    container_path: &str,
    template_params: Option<&BTreeSet<&str>>,
    out: &mut Vec<Diagnostic>,
) {
    if arms.is_empty() {
        out.push(Diagnostic {
            path: container_path.to_string(),
            message: "union must declare at least one arm".to_string(),
        });
    }

    for &r in reserved {
        if i32::try_from(r).is_err() {
            out.push(Diagnostic {
                path: format!("{container_path}.reserved_arms"),
                message: format!("reserved arm key {r} is outside Int32"),
            });
        }
    }
    let reserved_set: BTreeSet<i64> = reserved.iter().copied().collect();

    let mut seen_keys = BTreeSet::new();
    let mut seen_variants = BTreeSet::new();

    for (idx, arm) in arms.iter().enumerate() {
        let arm_path = format!("{container_path}.arm[{idx}]");
        if i32::try_from(arm.key).is_err() {
            out.push(Diagnostic {
                path: arm_path.clone(),
                message: format!("arm key {} is outside Int32", arm.key),
            });
        } else if !seen_keys.insert(arm.key) {
            out.push(Diagnostic {
                path: arm_path.clone(),
                message: format!("duplicate arm key {}", arm.key),
            });
        }
        if reserved_set.contains(&arm.key) {
            out.push(Diagnostic {
                path: arm_path.clone(),
                message: format!("arm key {} is also listed in reserved_arms", arm.key),
            });
        }

        check_valid_ident(&arm.variant_name, &arm_path, "arm variant_name", out);
        if !arm.variant_name.is_empty() && !seen_variants.insert(arm.variant_name.as_str()) {
            out.push(Diagnostic {
                path: arm_path.clone(),
                message: format!("duplicate variant_name `{}`", arm.variant_name),
            });
        }
        check_valid_ident_opt(&arm.cs_type_name, &arm_path, "arm cs_type_name", out);
        check_non_blank_opt(&arm.doc, &arm_path, "arm doc", out);

        if let Some(ArmPayload::InlineStruct { name, slots }) = &arm.payload {
            check_valid_ident_opt(name, &arm_path, "inline struct name", out);
            validate_slots_pre(slots, &[], &arm_path, template_params, out);
        }
    }
}

fn check_cs_type_ref_opt(opt: &Option<String>, path: &str, label: &str, out: &mut Vec<Diagnostic>) {
    if let Some(val) = opt {
        if val.trim().is_empty() {
            out.push(Diagnostic {
                path: path.to_string(),
                message: format!("{label} must not be blank when specified"),
            });
        } else if !val.split('.').all(is_valid_ident) {
            out.push(Diagnostic {
                path: path.to_string(),
                message: format!("{label} `{val}` must be a valid C# type identifier"),
            });
        }
    }
}

pub fn validate_pre_monomorph(schema: &Schema, out: &mut Vec<Diagnostic>) {
    check_non_empty_str(&schema.package, "schema.package", "package", out);
    check_non_empty_str(&schema.cs_namespace, "schema.cs_namespace", "cs_namespace", out);
    check_non_empty_str(
        &schema.domain_exception,
        "schema.domain_exception",
        "domain_exception",
        out,
    );
    check_non_empty_str(
        &schema.rust_error_type,
        "schema.rust_error_type",
        "rust_error_type",
        out,
    );
    check_valid_ident(&schema.union_tag, "schema.union_tag", "union_tag", out);
    check_cs_type_ref_opt(&schema.cs_keys_class, "schema.cs_keys_class", "cs_keys_class", out);
    check_non_blank_opt(&schema.doc, "schema.doc", "schema doc", out);

    let mut top_names: BTreeMap<String, String> = BTreeMap::new();
    let mut register_name = |name: &str, path: &str, kind: &str, out: &mut Vec<Diagnostic>| {
        if name.trim().is_empty() {
            out.push(Diagnostic {
                path: path.to_string(),
                message: format!("{kind} name must not be empty"),
            });
            return;
        }
        if !is_valid_ident(name) {
            out.push(Diagnostic {
                path: path.to_string(),
                message: format!("{kind} name `{name}` must be a valid identifier"),
            });
        }
        if let Some(prev_path) = top_names.get(name) {
            out.push(Diagnostic {
                path: path.to_string(),
                message: format!("duplicate top-level name `{name}` (already defined at `{prev_path}`)"),
            });
        } else {
            top_names.insert(name.to_string(), path.to_string());
        }
    };

    for (idx, domain) in schema.domains.iter().enumerate() {
        let path = format!("domain.{}", if domain.name.is_empty() { format!("[{idx}]") } else { domain.name.clone() });
        register_name(&domain.name, &path, "domain", out);
        check_non_blank_opt(&domain.doc, &path, "domain doc", out);

        let mut min_val: Option<f64> = None;
        let mut max_val: Option<f64> = None;
        let is_string = matches!(domain.base, DomainBase::String | DomainBase::CharScalar);
        let is_numeric = matches!(
            domain.base,
            DomainBase::I32 | DomainBase::I64 | DomainBase::F64 | DomainBase::U8 | DomainBase::Channel
        );

        for (ridx, rule) in domain.rules.iter().enumerate() {
            let rpath = format!("{path}.rule[{ridx}]");
            match rule {
                DomainRule::Present => {}
                DomainRule::NonEmpty | DomainRule::SingleScalar | DomainRule::NoControl => {
                    if !is_string {
                        out.push(Diagnostic {
                            path: rpath,
                            message: format!("{rule:?} is only valid for string/char domains"),
                        });
                    }
                }
                DomainRule::AsciiLen { min, max } => {
                    if !is_string {
                        out.push(Diagnostic {
                            path: rpath.clone(),
                            message: "AsciiLen is only valid for string domains".to_string(),
                        });
                    }
                    if min > max {
                        out.push(Diagnostic {
                            path: rpath,
                            message: format!("AsciiLen min ({min}) exceeds max ({max})"),
                        });
                    }
                }
                DomainRule::PrintableAsciiLen { min, max } => {
                    if !is_string {
                        out.push(Diagnostic {
                            path: rpath.clone(),
                            message: "PrintableAsciiLen is only valid for string domains".to_string(),
                        });
                    }
                    if min > max {
                        out.push(Diagnostic {
                            path: rpath,
                            message: format!("PrintableAsciiLen min ({min}) exceeds max ({max})"),
                        });
                    }
                }
                DomainRule::Forbid(forbidden) => {
                    if !is_string {
                        out.push(Diagnostic {
                            path: rpath.clone(),
                            message: "Forbid is only valid for string domains".to_string(),
                        });
                    }
                    if forbidden.is_empty() {
                        out.push(Diagnostic {
                            path: rpath,
                            message: "Forbid string must not be empty (use NonEmpty)".to_string(),
                        });
                    }
                }
                DomainRule::Finite => {
                    if domain.base != DomainBase::F64 {
                        out.push(Diagnostic {
                            path: rpath,
                            message: "Finite is only valid for F64 domains".to_string(),
                        });
                    }
                }
                DomainRule::NonNegative => {
                    if !is_numeric {
                        out.push(Diagnostic {
                            path: rpath,
                            message: "NonNegative is only valid for numeric domains".to_string(),
                        });
                    }
                }
                DomainRule::Min(v) => {
                    if !is_numeric {
                        out.push(Diagnostic {
                            path: rpath.clone(),
                            message: "Min is only valid for numeric domains".to_string(),
                        });
                    }
                    if !v.is_finite() {
                        out.push(Diagnostic {
                            path: rpath,
                            message: "Min bound must be finite".to_string(),
                        });
                    } else if domain.base == DomainBase::I64 && v.abs() > 9_007_199_254_740_992.0 {
                        out.push(Diagnostic {
                            path: rpath,
                            message: format!("Min bound ({v}) for I64 domain exceeds exact 53-bit f64 integer precision"),
                        });
                    } else {
                        min_val = Some(min_val.map_or(*v, |cur| cur.max(*v)));
                    }
                }
                DomainRule::Max(v) => {
                    if !is_numeric {
                        out.push(Diagnostic {
                            path: rpath.clone(),
                            message: "Max is only valid for numeric domains".to_string(),
                        });
                    }
                    if !v.is_finite() {
                        out.push(Diagnostic {
                            path: rpath,
                            message: "Max bound must be finite".to_string(),
                        });
                    } else if domain.base == DomainBase::I64 && v.abs() > 9_007_199_254_740_992.0 {
                        out.push(Diagnostic {
                            path: rpath,
                            message: format!("Max bound ({v}) for I64 domain exceeds exact 53-bit f64 integer precision"),
                        });
                    } else {
                        max_val = Some(max_val.map_or(*v, |cur| cur.min(*v)));
                    }
                }
                DomainRule::Range { min, max } => {
                    if !is_numeric {
                        out.push(Diagnostic {
                            path: rpath.clone(),
                            message: "Range is only valid for numeric domains".to_string(),
                        });
                    }
                    if !min.is_finite() || !max.is_finite() {
                        out.push(Diagnostic {
                            path: rpath,
                            message: "Range bounds must be finite".to_string(),
                        });
                    } else if domain.base == DomainBase::I64
                        && (min.abs() > 9_007_199_254_740_992.0 || max.abs() > 9_007_199_254_740_992.0)
                    {
                        out.push(Diagnostic {
                            path: rpath,
                            message: format!("Range bounds ({min}..={max}) for I64 domain exceed exact 53-bit f64 integer precision"),
                        });
                    } else if min > max {
                        out.push(Diagnostic {
                            path: rpath,
                            message: format!("Range min ({min}) exceeds max ({max})"),
                        });
                    } else {
                        min_val = Some(min_val.map_or(*min, |cur| cur.max(*min)));
                        max_val = Some(max_val.map_or(*max, |cur| cur.min(*max)));
                    }
                }
            }
        }
        if let (Some(lo), Some(hi)) = (min_val, max_val)
            && lo > hi
        {
            out.push(Diagnostic {
                path,
                message: format!("combined minimum bound ({lo}) exceeds maximum bound ({hi})"),
            });
        }
    }

    for (idx, rec) in schema.records.iter().enumerate() {
        let path = format!("record.{}", if rec.name.is_empty() { format!("[{idx}]") } else { rec.name.clone() });
        register_name(&rec.name, &path, "record", out);
        check_non_blank_opt(&rec.doc, &path, "record doc", out);
        check_valid_ident_opt(&rec.cs_type_name, &path, "record cs_type_name", out);
        check_non_blank_opt(&rec.validate_fn, &path, "record validate_fn", out);
        validate_slots_pre(&rec.slots, &rec.reserved_slots, &path, None, out);
    }

    for (idx, union) in schema.unions.iter().enumerate() {
        let path = format!("union.{}", if union.name.is_empty() { format!("[{idx}]") } else { union.name.clone() });
        register_name(&union.name, &path, "union", out);
        check_non_blank_opt(&union.doc, &path, "union doc", out);
        validate_arms_pre(&union.arms, &union.reserved_arms, &path, None, out);
    }

    let mut template_map: BTreeMap<&str, &crate::ir::TemplateDef> = BTreeMap::new();
    for (idx, tpl) in schema.templates.iter().enumerate() {
        let path = format!("template.{}", if tpl.name.is_empty() { format!("[{idx}]") } else { tpl.name.clone() });
        register_name(&tpl.name, &path, "template", out);
        check_non_blank_opt(&tpl.doc, &path, "template doc", out);
        check_cs_type_name_pattern(&tpl.cs_type_name_pattern, &path, out);
        if tpl.params.is_empty() {
            out.push(Diagnostic {
                path: path.clone(),
                message: "template must declare at least one type parameter".to_string(),
            });
        }
        let mut param_set = BTreeSet::new();
        for p in &tpl.params {
            check_valid_ident(p, &path, "template parameter", out);
            if !param_set.insert(p.as_str()) {
                out.push(Diagnostic {
                    path: path.clone(),
                    message: format!("duplicate template parameter `{p}`"),
                });
            }
        }
        validate_arms_pre(&tpl.arms, &[], &path, Some(&param_set), out);
        template_map.insert(tpl.name.as_str(), tpl);
    }

    for (idx, inst) in schema.instantiations.iter().enumerate() {
        let path = format!(
            "instantiation.{}",
            if inst.name.is_empty() {
                format!("[{idx}]")
            } else {
                inst.name.clone()
            }
        );
        register_name(&inst.name, &path, "instantiation", out);
        check_non_blank_opt(&inst.doc, &path, "instantiation doc", out);
        check_cs_type_name_pattern(&inst.cs_type_name_pattern, &path, out);

        for (aidx, arg) in inst.args.iter().enumerate() {
            validate_type_ref_pre(arg, &format!("{path}.arg[{aidx}]"), None, out);
        }

        if let Some(tpl) = template_map.get(inst.template.as_str()) {
            if inst.args.len() != tpl.params.len() {
                out.push(Diagnostic {
                    path: path.clone(),
                    message: format!(
                        "template `{}` expects {} type argument(s), got {}",
                        tpl.name,
                        tpl.params.len(),
                        inst.args.len()
                    ),
                });
            }
            let variants: BTreeSet<&str> = tpl.arms.iter().map(|a| a.variant_name.as_str()).collect();
            for (variant, cs_name) in &inst.arm_cs_type_names {
                if !variants.contains(variant.as_str()) {
                    out.push(Diagnostic {
                        path: path.clone(),
                        message: format!(
                            "arm_cs_type_names references unknown variant `{variant}` on template `{}`",
                            tpl.name
                        ),
                    });
                }
                if cs_name.trim().is_empty() {
                    out.push(Diagnostic {
                        path: path.clone(),
                        message: format!("arm_cs_type_names for `{variant}` must not be blank"),
                    });
                } else if !is_valid_ident(cs_name) {
                    out.push(Diagnostic {
                        path: path.clone(),
                        message: format!(
                            "arm_cs_type_names for `{variant}` (`{cs_name}`) must be a valid identifier"
                        ),
                    });
                }
            }
        } else {
            out.push(Diagnostic {
                path: path.clone(),
                message: format!("unknown template `{}`", inst.template),
            });
        }
    }

    for (idx, doc) in schema.documents.iter().enumerate() {
        let path = format!("document.{}", if doc.name.is_empty() { format!("[{idx}]") } else { doc.name.clone() });
        register_name(&doc.name, &path, "document", out);
        check_non_empty_str(&doc.type_id, &path, "document type_id", out);
        check_non_empty_str(&doc.schema, &path, "document schema", out);
        check_non_empty_str(&doc.version, &path, "document version", out);
        check_non_blank_opt(&doc.doc, &path, "document doc", out);
        check_non_blank_opt(&doc.validate_fn, &path, "document validate_fn", out);
        validate_slots_pre(&doc.slots, &doc.reserved_slots, &path, None, out);

        if let ConstructorMode::FactoryOnly(factory_only) = &doc.constructor {
            let ctor_path = format!("{path}.constructor");
            check_cs_type_ref_opt(
                &factory_only.cs_keys_class,
                &format!("{ctor_path}.cs_keys_class"),
                "cs_keys_class",
                out,
            );
            if let Some(helper) = &factory_only.key_helper
                && !is_valid_ident(helper)
            {
                out.push(Diagnostic {
                    path: format!("{ctor_path}.key_helper"),
                    message: format!("key_helper `{helper}` must be a valid identifier"),
                });
            }
            if factory_only.factories.is_empty() {
                out.push(Diagnostic {
                    path: ctor_path.clone(),
                    message: "FactoryOnly constructor must declare at least one factory".to_string(),
                });
            }
            let mut seen_names = BTreeSet::new();
            let mut seen_cs_names = BTreeSet::new();
            for (fidx, factory) in factory_only.factories.iter().enumerate() {
                let fpath = format!("{ctor_path}.factory[{fidx}]");
                check_valid_ident(&factory.name, &fpath, "factory name", out);
                check_valid_ident(&factory.cs_name, &fpath, "factory cs_name", out);
                check_non_blank_opt(&factory.doc, &fpath, "factory doc", out);
                if !factory.name.is_empty() && !seen_names.insert(factory.name.as_str()) {
                    out.push(Diagnostic {
                        path: fpath.clone(),
                        message: format!("duplicate factory name `{}`", factory.name),
                    });
                }
                if !factory.cs_name.is_empty() && !seen_cs_names.insert(factory.cs_name.as_str()) {
                    out.push(Diagnostic {
                        path: fpath.clone(),
                        message: format!("duplicate factory cs_name `{}`", factory.cs_name),
                    });
                }
                let mut seen_params = BTreeSet::new();
                for (pidx, param) in factory.params.iter().enumerate() {
                    let ppath = format!("{fpath}.param[{pidx}]");
                    check_valid_ident(&param.name, &ppath, "factory param name", out);
                    if !param.name.is_empty() && !seen_params.insert(param.name.as_str()) {
                        out.push(Diagnostic {
                            path: ppath.clone(),
                            message: format!("duplicate factory param `{}`", param.name),
                        });
                    }
                    validate_type_ref_pre(&param.ty, &ppath, None, out);
                }
            }
        }
    }
}

pub fn validate_post_monomorph(
    ir: &NormalizedIr,
    _schema: &Schema,
    out: &mut Vec<Diagnostic>,
) {
    let domains: BTreeMap<&str, &DomainDef> =
        ir.domains.iter().map(|d| (d.name.as_str(), d)).collect();
    let records: BTreeMap<&str, &NormalizedRecord> =
        ir.records.iter().map(|r| (r.name.as_str(), r)).collect();
    let unions: BTreeMap<&str, &NormalizedUnion> =
        ir.unions.iter().map(|u| (u.name.as_str(), u)).collect();
    let documents: BTreeMap<&str, &NormalizedDocument> =
        ir.documents.iter().map(|d| (d.name.as_str(), d)).collect();

    let check_type_ref = |ty: &TypeRef, path: &str, out: &mut Vec<Diagnostic>| {
        fn walk(
            ty: &TypeRef,
            path: &str,
            domains: &BTreeMap<&str, &DomainDef>,
            records: &BTreeMap<&str, &NormalizedRecord>,
            unions: &BTreeMap<&str, &NormalizedUnion>,
            documents: &BTreeMap<&str, &NormalizedDocument>,
            out: &mut Vec<Diagnostic>,
        ) {
            match ty {
                TypeRef::Option(inner)
                | TypeRef::List(inner)
                | TypeRef::ImmutableArray(inner) => {
                    walk(inner, path, domains, records, unions, documents, out);
                }
                TypeRef::Named(name) => {
                    if !domains.contains_key(name.as_str())
                        && !records.contains_key(name.as_str())
                        && !unions.contains_key(name.as_str())
                        && !documents.contains_key(name.as_str())
                    {
                        out.push(Diagnostic {
                            path: path.to_string(),
                            message: format!("unresolved type or domain `{name}`"),
                        });
                    }
                }
                TypeRef::Ref(name) => {
                    if !records.contains_key(name.as_str())
                        && !unions.contains_key(name.as_str())
                        && !documents.contains_key(name.as_str())
                    {
                        out.push(Diagnostic {
                            path: path.to_string(),
                            message: format!("unresolved composite type Ref(`{name}`)"),
                        });
                    }
                }
                TypeRef::Var(name) => out.push(Diagnostic {
                    path: path.to_string(),
                    message: format!("unsubstituted template parameter `{name}`"),
                }),
                TypeRef::U64 => out.push(Diagnostic {
                    path: path.to_string(),
                    message: "bare `u64` is forbidden for JS precision safety".to_string(),
                }),
                _ => {}
            }
        }
        walk(ty, path, &domains, &records, &unions, &documents, out);
    };

    for rec in &ir.records {
        check_valid_ident(&rec.name, &rec.origin_path, "record name", out);
        check_valid_ident(&rec.cs_type_name, &rec.origin_path, "record cs_type_name", out);
        for slot in &rec.slots {
            check_type_ref(&slot.ty, &slot.origin_path, out);
            validate_slot_default(slot, &domains, &unions, out);
        }
        validate_wire_default_positions(&rec.name, &rec.slots, false, out);
    }

    let normalized_tag = to_camel_case(&ir.union_tag).to_ascii_lowercase();
    for union in &ir.unions {
        for arm in &union.arms {
            if arm.payload_record.is_none() {
                if arm.variant_name == union.name {
                    out.push(Diagnostic {
                        path: arm.origin_path.clone(),
                        message: format!(
                            "unit arm `{}` on union `{}` collides with union's own name (reserved C# member)",
                            arm.variant_name, union.name
                        ),
                    });
                } else if matches!(arm.variant_name.as_str(), "Equals" | "GetHashCode") {
                    out.push(Diagnostic {
                        path: arm.origin_path.clone(),
                        message: format!(
                            "unit arm `{}` on union `{}` collides with reserved C# member `{}`",
                            arm.variant_name, union.name, arm.variant_name
                        ),
                    });
                }
            }
            if let Some(cs_name) = &arm.cs_type_name {
                check_valid_ident(cs_name, &arm.origin_path, "arm cs_type_name", out);
            }
            if let Some(payload_name) = &arm.payload_record
                && !records.contains_key(payload_name.as_str())
            {
                out.push(Diagnostic {
                    path: format!("{}.payload", arm.origin_path),
                    message: format!(
                        "union arm `{}` payload `{payload_name}` must resolve to a record",
                        arm.variant_name
                    ),
                });
            }
            // Union tag collision check (e.g. "kind") on ANY payload-bearing arm struct,
            // including template-instantiated inline arms and reused structs.
            for slot in &arm.flattened_slots {
                let norm_slot = slot.name.trim_start_matches('_').to_ascii_lowercase();
                let camel_slot = to_camel_case(&slot.name).to_ascii_lowercase();
                if !normalized_tag.is_empty()
                    && (norm_slot == normalized_tag || camel_slot == normalized_tag)
                {
                    out.push(Diagnostic {
                        path: slot.origin_path.clone(),
                        message: format!(
                            "arm `{}` slot `{}` collides with union_tag `{}` on union `{}`",
                            arm.variant_name, slot.name, ir.union_tag, union.name
                        ),
                    });
                }
            }
        }
    }

    for doc in &ir.documents {
        let is_factory_only = matches!(doc.constructor, ConstructorMode::FactoryOnly(_));
        for slot in &doc.slots {
            let cs_prop = to_pascal_case(&slot.name);
            if matches!(
                cs_prop.as_str(),
                "DocumentType" | "SchemaName" | "SchemaVersion"
            ) || (is_factory_only && cs_prop == "RecordKey")
            {
                out.push(Diagnostic {
                    path: slot.origin_path.clone(),
                    message: format!(
                        "document `{}` slot `{}` (`{cs_prop}`) collides with reserved C# document member `{cs_prop}`",
                        doc.name, slot.name
                    ),
                });
            }
            check_type_ref(&slot.ty, &slot.origin_path, out);
            validate_slot_default(slot, &domains, &unions, out);
        }
        validate_wire_default_positions(&doc.name, &doc.slots, is_factory_only, out);
        if let ConstructorMode::FactoryOnly(factory_only) = &doc.constructor {
            validate_factory_only(
                doc,
                factory_only,
                &records,
                &unions,
                &documents,
                &check_type_ref,
                out,
            );
        }
    }

    // C# exported type-name collisions across cs_namespace.
    let mut cs_exports: BTreeMap<String, String> = BTreeMap::new();
    if let Some(short) = ir
        .domain_exception
        .strip_prefix(&format!("{}.", ir.cs_namespace))
    {
        cs_exports.insert(short.to_string(), "schema.domain_exception".to_string());
    }
    let mut claim_cs_name = |name: &str, path: &str, out: &mut Vec<Diagnostic>| {
        if let Some(prev) = cs_exports.get(name) {
            out.push(Diagnostic {
                path: path.to_string(),
                message: format!(
                    "C# exported type `{}` in namespace `{}` collides with `{prev}`",
                    name, ir.cs_namespace
                ),
            });
        } else {
            cs_exports.insert(name.to_string(), path.to_string());
        }
    };

    for rec in &ir.records {
        if rec.used_standalone {
            claim_cs_name(&rec.cs_type_name, &rec.origin_path, out);
        }
    }
    for union in &ir.unions {
        claim_cs_name(&union.name, &union.origin_path, out);
        for arm in &union.arms {
            let cs_name = arm
                .cs_type_name
                .clone()
                .unwrap_or_else(|| format!("{}{}", union.name, arm.variant_name));
            claim_cs_name(&cs_name, &arm.origin_path, out);
        }
    }
    for doc in &ir.documents {
        claim_cs_name(&doc.name, &doc.origin_path, out);
    }
}

fn validate_factory_only(
    doc: &NormalizedDocument,
    factory_only: &crate::ir::FactoryOnlyDef,
    records: &BTreeMap<&str, &NormalizedRecord>,
    unions: &BTreeMap<&str, &NormalizedUnion>,
    documents: &BTreeMap<&str, &NormalizedDocument>,
    check_type_ref: &impl Fn(&TypeRef, &str, &mut Vec<Diagnostic>),
    out: &mut Vec<Diagnostic>,
) {
    let doc_slots_by_key: BTreeMap<u16, &crate::ir::NormalizedSlot> =
        doc.slots.iter().map(|s| (s.key, s)).collect();
    let doc_slots_by_name: BTreeMap<&str, &crate::ir::NormalizedSlot> =
        doc.slots.iter().map(|s| (s.name.as_str(), s)).collect();

    for (fidx, factory) in factory_only.factories.iter().enumerate() {
        let fpath = format!("{}.constructor.factory[{fidx}]", doc.origin_path);
        let mut covered_slots: BTreeMap<u16, String> = BTreeMap::new();
        let mut used_params: BTreeSet<&str> = BTreeSet::new();

        let param_map: BTreeMap<&str, &crate::ir::FactoryParamDef> = factory
            .params
            .iter()
            .map(|p| (p.name.as_str(), p))
            .collect();

        for (pidx, param) in factory.params.iter().enumerate() {
            let ppath = format!("{fpath}.param[{pidx}]");
            check_type_ref(&param.ty, &ppath, out);

            if !param.copy_to.is_empty() {
                used_params.insert(param.name.as_str());
                let source_name = match &param.ty {
                    TypeRef::Named(n) | TypeRef::Ref(n) => Some(n.as_str()),
                    _ => None,
                };
                let source_slots = source_name.and_then(|name| {
                    records
                        .get(name)
                        .map(|r| &r.slots)
                        .or_else(|| documents.get(name).map(|d| &d.slots))
                });

                for copy in &param.copy_to {
                    let Ok(target_key) = u16::try_from(copy.slot) else {
                        out.push(Diagnostic {
                            path: ppath.clone(),
                            message: format!("copy_to slot {} is outside 0..=65535", copy.slot),
                        });
                        continue;
                    };
                    let Some(target_slot) = doc_slots_by_key.get(&target_key) else {
                        out.push(Diagnostic {
                            path: ppath.clone(),
                            message: format!(
                                "copy_to references missing document slot {target_key} on `{}`",
                                doc.name
                            ),
                        });
                        continue;
                    };
                    if let Some(prev) = covered_slots.insert(target_key, format!("param `{}` copy_to", param.name)) {
                        out.push(Diagnostic {
                            path: ppath.clone(),
                            message: format!(
                                "document slot {target_key} is populated multiple times ({prev} and param `{}`)",
                                param.name
                            ),
                        });
                    }
                    let Some(src_slots) = source_slots else {
                        out.push(Diagnostic {
                            path: ppath.clone(),
                            message: format!(
                                "copy_to source param `{}` must have a Record or Document type",
                                param.name
                            ),
                        });
                        continue;
                    };
                    let Some(src_field) = src_slots.iter().find(|s| s.name == copy.field) else {
                        out.push(Diagnostic {
                            path: ppath.clone(),
                            message: format!(
                                "copy_to source field `{}` does not exist on `{}`",
                                copy.field,
                                source_name.unwrap_or("<unknown>")
                            ),
                        });
                        continue;
                    };
                    if src_field.ty != target_slot.ty {
                        out.push(Diagnostic {
                            path: ppath.clone(),
                            message: format!(
                                "copy_to field `{}` type {:?} does not match target slot {} (`{}`) type {:?}",
                                copy.field, src_field.ty, target_key, target_slot.name, target_slot.ty
                            ),
                        });
                    }
                }
            } else if let Some(target_slot) = doc_slots_by_name.get(param.name.as_str()) {
                used_params.insert(param.name.as_str());
                if let Some(prev) = covered_slots.insert(target_slot.key, format!("param `{}`", param.name)) {
                    out.push(Diagnostic {
                        path: ppath.clone(),
                        message: format!(
                            "document slot {} is populated multiple times ({prev} and param `{}`)",
                            target_slot.key, param.name
                        ),
                    });
                }
                if param.ty != target_slot.ty {
                    out.push(Diagnostic {
                        path: ppath.clone(),
                        message: format!(
                            "factory param `{}` type {:?} does not match document slot `{}` type {:?}",
                            param.name, param.ty, target_slot.name, target_slot.ty
                        ),
                    });
                }
            }
        }

        // Validate factory.arm
        let arm_path = format!("{fpath}.arm");
        if let Ok(arm_slot_key) = u16::try_from(factory.arm.slot) {
            if let Some(target_slot) = doc_slots_by_key.get(&arm_slot_key) {
                if let Some(prev) = covered_slots.insert(arm_slot_key, "arm".to_string()) {
                    out.push(Diagnostic {
                        path: arm_path.clone(),
                        message: format!("document slot {arm_slot_key} is populated multiple times ({prev} and arm)"),
                    });
                }
                let expected_union = match &target_slot.ty {
                    TypeRef::Named(u) | TypeRef::Ref(u) => Some(u.as_str()),
                    _ => None,
                };
                if expected_union != Some(factory.arm.union.as_str()) {
                    out.push(Diagnostic {
                        path: arm_path.clone(),
                        message: format!(
                            "arm union `{}` does not match slot {arm_slot_key} (`{}`) type {:?}",
                            factory.arm.union, target_slot.name, target_slot.ty
                        ),
                    });
                }
            } else {
                out.push(Diagnostic {
                    path: arm_path.clone(),
                    message: format!("arm references missing document slot {arm_slot_key}"),
                });
            }
        } else {
            out.push(Diagnostic {
                path: arm_path.clone(),
                message: format!("arm slot {} is outside 0..=65535", factory.arm.slot),
            });
        }

        if let Some(union) = unions.get(factory.arm.union.as_str()) {
            if let Some(arm) = union.arms.iter().find(|a| a.variant_name == factory.arm.variant) {
                if arm.flattened_slots.len() != factory.arm.args.len() {
                    out.push(Diagnostic {
                        path: arm_path.clone(),
                        message: format!(
                            "variant `{}::{}` expects {} arg(s), got {}",
                            union.name,
                            arm.variant_name,
                            arm.flattened_slots.len(),
                            factory.arm.args.len()
                        ),
                    });
                } else {
                    for (arg_name, slot) in factory.arm.args.iter().zip(arm.flattened_slots.iter()) {
                        if let Some(param) = param_map.get(arg_name.as_str()) {
                            used_params.insert(param.name.as_str());
                            if param.ty != slot.ty {
                                out.push(Diagnostic {
                                    path: arm_path.clone(),
                                    message: format!(
                                        "arm arg `{arg_name}` type {:?} does not match variant slot `{}` type {:?}",
                                        param.ty, slot.name, slot.ty
                                    ),
                                });
                            }
                        } else {
                            out.push(Diagnostic {
                                path: arm_path.clone(),
                                message: format!("arm arg `{arg_name}` is not declared in factory params"),
                            });
                        }
                    }
                }
            } else {
                out.push(Diagnostic {
                    path: arm_path.clone(),
                    message: format!(
                        "unknown variant `{}` on union `{}`",
                        factory.arm.variant, union.name
                    ),
                });
            }
        } else {
            out.push(Diagnostic {
                path: arm_path.clone(),
                message: format!("unknown union `{}` in factory arm", factory.arm.union),
            });
        }

        for param in &factory.params {
            if !used_params.contains(param.name.as_str()) {
                out.push(Diagnostic {
                    path: fpath.clone(),
                    message: format!("unused factory param `{}`", param.name),
                });
            }
        }

        for slot in &doc.slots {
            if !covered_slots.contains_key(&slot.key) {
                out.push(Diagnostic {
                    path: fpath.clone(),
                    message: format!(
                        "factory `{}` does not cover document slot {} (`{}`)",
                        factory.name, slot.key, slot.name
                    ),
                });
            }
        }
    }
}

fn validate_numeric_domain_default(
    val: f64,
    rules: &[DomainRule],
    domain_name: &str,
    path: &str,
    out: &mut Vec<Diagnostic>,
) {
    for rule in rules {
        match rule {
            DomainRule::Min(min) if val < *min => out.push(Diagnostic {
                path: path.to_string(),
                message: format!("default value {val} violates domain `{domain_name}` Min({min})"),
            }),
            DomainRule::Max(max) if val > *max => out.push(Diagnostic {
                path: path.to_string(),
                message: format!("default value {val} violates domain `{domain_name}` Max({max})"),
            }),
            DomainRule::Range { min, max } if val < *min || val > *max => out.push(Diagnostic {
                path: path.to_string(),
                message: format!(
                    "default value {val} violates domain `{domain_name}` Range({min}..={max})"
                ),
            }),
            DomainRule::NonNegative if val < 0.0 => out.push(Diagnostic {
                path: path.to_string(),
                message: format!("default value {val} violates domain `{domain_name}` NonNegative"),
            }),
            DomainRule::Finite if !val.is_finite() => out.push(Diagnostic {
                path: path.to_string(),
                message: format!("default value {val} violates domain `{domain_name}` Finite"),
            }),
            _ => {}
        }
    }
}

fn validate_string_domain_default(
    val: &str,
    domain: &DomainDef,
    path: &str,
    out: &mut Vec<Diagnostic>,
) {
    if domain.base == DomainBase::CharScalar && val.chars().count() != 1 {
        out.push(Diagnostic {
            path: path.to_string(),
            message: format!(
                "default value {val:?} violates CharScalar domain `{}` (must be 1 scalar)",
                domain.name
            ),
        });
    }
    for rule in &domain.rules {
        match rule {
            DomainRule::NonEmpty if val.is_empty() => out.push(Diagnostic {
                path: path.to_string(),
                message: format!("default value \"\" violates domain `{}` NonEmpty", domain.name),
            }),
            DomainRule::SingleScalar if val.chars().count() != 1 => out.push(Diagnostic {
                path: path.to_string(),
                message: format!(
                    "default value {val:?} violates domain `{}` SingleScalar",
                    domain.name
                ),
            }),
            DomainRule::AsciiLen { min, max } => {
                if !val.is_ascii() || val.len() < *min || val.len() > *max {
                    out.push(Diagnostic {
                        path: path.to_string(),
                        message: format!(
                            "default value {val:?} violates domain `{}` AsciiLen({min}..={max})",
                            domain.name
                        ),
                    });
                }
            }
            DomainRule::PrintableAsciiLen { min, max } => {
                if val.len() < *min
                    || val.len() > *max
                    || !val.bytes().all(|b| (0x20..=0x7e).contains(&b))
                {
                    out.push(Diagnostic {
                        path: path.to_string(),
                        message: format!(
                            "default value {val:?} violates domain `{}` PrintableAsciiLen({min}..={max})",
                            domain.name
                        ),
                    });
                }
            }
            DomainRule::Forbid(forbidden) if val.contains(forbidden.as_str()) => {
                out.push(Diagnostic {
                    path: path.to_string(),
                    message: format!(
                        "default value {val:?} violates domain `{}` Forbid({forbidden:?})",
                        domain.name
                    ),
                });
            }
            DomainRule::NoControl if val.chars().any(char::is_control) => {
                out.push(Diagnostic {
                    path: path.to_string(),
                    message: format!(
                        "default value {val:?} violates domain `{}` NoControl",
                        domain.name
                    ),
                });
            }
            _ => {}
        }
    }
}

fn validate_wire_default_positions(
    owner_name: &str,
    slots: &[NormalizedSlot],
    is_factory_only: bool,
    out: &mut Vec<Diagnostic>,
) {
    if is_factory_only {
        for slot in slots {
            if slot.default.is_some() {
                out.push(Diagnostic {
                    path: format!("{}.default", slot.origin_path),
                    message: format!(
                        "wire slot.default is not supported on FactoryOnly document `{owner_name}` slot `{}`",
                        slot.name
                    ),
                });
            }
        }
        return;
    }

    let mut first_wire_default: Option<&NormalizedSlot> = None;
    for slot in slots {
        if slot.default.is_some() {
            first_wire_default.get_or_insert(slot);
        } else if let Some(prev) = first_wire_default {
            out.push(Diagnostic {
                path: format!("{}.default", prev.origin_path),
                message: format!(
                    "wire slot.default on `{owner_name}` slot `{}` must be trailing (higher-key slot {} `{}` has no wire default)",
                    prev.name, slot.key, slot.name
                ),
            });
            break;
        }
    }
}

fn validate_slot_default(
    slot: &NormalizedSlot,
    domains: &BTreeMap<&str, &DomainDef>,
    unions: &BTreeMap<&str, &NormalizedUnion>,
    out: &mut Vec<Diagnostic>,
) {
    if let Some(default) = &slot.default {
        validate_one_default(slot, default, false, domains, unions, out);
    }
    if let Some(conv) = &slot.convenience_default {
        validate_one_default(slot, conv, true, domains, unions, out);
    }
}

fn validate_one_default(
    slot: &NormalizedSlot,
    default: &DefaultValue,
    is_convenience: bool,
    domains: &BTreeMap<&str, &DomainDef>,
    unions: &BTreeMap<&str, &NormalizedUnion>,
    out: &mut Vec<Diagnostic>,
) {
    let field_label = if is_convenience {
        "convenience_default"
    } else {
        "default"
    };
    let path = format!("{}.{field_label}", slot.origin_path);

    if !is_convenience
        && matches!(
            default,
            DefaultValue::EmptyList | DefaultValue::EmptyBytes | DefaultValue::Variant { .. }
        )
    {
        out.push(Diagnostic {
            path,
            message: format!(
                "wire slot.default does not support {:?} on `{}` (use Option<T> with Null for wire compatibility, or convenience_default for C# constructor overloads)",
                default, slot.name
            ),
        });
        return;
    }

    let target_ty = match (&slot.ty, default) {
        (TypeRef::Option(_), DefaultValue::Null) => return,
        (TypeRef::Option(_), _) if !is_convenience => {
            out.push(Diagnostic {
                path,
                message: format!(
                    "wire slot.default on Option<T> slot `{}` only supports Null (non-null wire defaults on Option<T> are disallowed; use convenience_default for C# constructor overloads)",
                    slot.name
                ),
            });
            return;
        }
        (_, DefaultValue::Null) => {
            out.push(Diagnostic {
                path,
                message: format!(
                    "default Null is only allowed on Option<T> slots (slot `{}` has type {:?})",
                    slot.name, slot.ty
                ),
            });
            return;
        }
        (TypeRef::Option(inner), _) => inner.as_ref(),
        (ty, _) => ty,
    };

    match (target_ty, default) {
        (TypeRef::Bool, DefaultValue::Bool(_)) => {}
        (TypeRef::I32, DefaultValue::Int(n)) => {
            if i32::try_from(*n).is_err() {
                out.push(Diagnostic {
                    path,
                    message: format!("default Int({n}) is outside I32 range"),
                });
            }
        }
        (TypeRef::I64 | TypeRef::I64Bits, DefaultValue::Int(_)) => {}
        (TypeRef::F64, DefaultValue::Float(v)) => {
            if !v.is_finite() {
                out.push(Diagnostic {
                    path,
                    message: "float default value must be finite".to_string(),
                });
            }
        }
        (TypeRef::String, DefaultValue::String(_)) => {}
        (TypeRef::Bytes, DefaultValue::EmptyBytes) => {}
        (TypeRef::List(_) | TypeRef::ImmutableArray(_), DefaultValue::EmptyList) => {}
        (TypeRef::Named(name), _) if domains.contains_key(name.as_str()) => {
            let domain = domains[name.as_str()];
            match (domain.base, default) {
                (DomainBase::String | DomainBase::CharScalar, DefaultValue::String(s)) => {
                    validate_string_domain_default(s, domain, &path, out);
                }
                (DomainBase::I32, DefaultValue::Int(n)) => {
                    if i32::try_from(*n).is_err() {
                        out.push(Diagnostic {
                            path: path.clone(),
                            message: format!("default Int({n}) is outside I32 range for domain `{name}`"),
                        });
                    } else {
                        validate_numeric_domain_default(*n as f64, &domain.rules, name, &path, out);
                    }
                }
                (DomainBase::I64, DefaultValue::Int(n)) => {
                    validate_numeric_domain_default(*n as f64, &domain.rules, name, &path, out);
                }
                (DomainBase::U8 | DomainBase::Channel, DefaultValue::Int(n)) => {
                    if u8::try_from(*n).is_err() {
                        out.push(Diagnostic {
                            path: path.clone(),
                            message: format!("default Int({n}) is outside U8/Channel range 0..=255 for domain `{name}`"),
                        });
                    } else {
                        validate_numeric_domain_default(*n as f64, &domain.rules, name, &path, out);
                    }
                }
                (DomainBase::F64, DefaultValue::Float(v)) => {
                    if !v.is_finite() {
                        out.push(Diagnostic {
                            path: path.clone(),
                            message: format!("default Float({v}) must be finite for domain `{name}`"),
                        });
                    } else {
                        validate_numeric_domain_default(*v, &domain.rules, name, &path, out);
                    }
                }
                _ => out.push(Diagnostic {
                    path,
                    message: format!(
                        "default {:?} does not match domain `{}` (base {:?})",
                        default, domain.name, domain.base
                    ),
                }),
            }
        }
        (TypeRef::Named(name) | TypeRef::Ref(name), DefaultValue::Variant { variant }) => {
            if let Some(union) = unions.get(name.as_str()) {
                match union.arms.iter().find(|a| a.variant_name == *variant) {
                    Some(arm) if arm.payload_record.is_none() => {}
                    Some(_) => out.push(Diagnostic {
                        path,
                        message: format!(
                            "default Variant `{variant}` on union `{name}` is not a unit arm"
                        ),
                    }),
                    None => out.push(Diagnostic {
                        path,
                        message: format!(
                            "default Variant `{variant}` does not exist on union `{name}`"
                        ),
                    }),
                }
            } else {
                out.push(Diagnostic {
                    path,
                    message: format!(
                        "default Variant `{variant}` is only valid for union types (got `{name}`)"
                    ),
                });
            }
        }
        _ => out.push(Diagnostic {
            path,
            message: format!(
                "default {:?} is incompatible with slot type {:?}",
                default, target_ty
            ),
        }),
    }
}
