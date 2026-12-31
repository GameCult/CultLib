use std::collections::{BTreeMap, BTreeSet};

use crate::ir::{
    ArmDef, ArmPayload, ConstructorMode, Diagnostic, DomainBase, DomainRule, NormalizedDocument,
    NormalizedIr, NormalizedRecord, NormalizedUnion, Schema, SlotDef, TypeRef, to_camel_case,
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

fn is_valid_ident(s: &str) -> bool {
    let mut chars = s.chars();
    let Some(first) = chars.next() else {
        return false;
    };
    (first.is_ascii_alphabetic() || first == '_')
        && chars.all(|c| c.is_ascii_alphanumeric() || c == '_')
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

        check_non_empty_str(&slot.name, &slot_path, "slot name", out);
        if !slot.name.is_empty() && !seen_names.insert(slot.name.as_str()) {
            out.push(Diagnostic {
                path: slot_path.clone(),
                message: format!("duplicate slot name `{}`", slot.name),
            });
        }
        check_non_blank_opt(&slot.type_name, &slot_path, "slot type_name", out);
        check_non_blank_opt(&slot.doc, &slot_path, "slot doc", out);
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

        check_non_empty_str(&arm.variant_name, &arm_path, "arm variant_name", out);
        if !arm.variant_name.is_empty() && !seen_variants.insert(arm.variant_name.as_str()) {
            out.push(Diagnostic {
                path: arm_path.clone(),
                message: format!("duplicate variant_name `{}`", arm.variant_name),
            });
        }
        check_non_blank_opt(&arm.cs_type_name, &arm_path, "arm cs_type_name", out);
        check_non_blank_opt(&arm.doc, &arm_path, "arm doc", out);

        if let Some(ArmPayload::InlineStruct { name, slots }) = &arm.payload {
            check_non_blank_opt(name, &arm_path, "inline struct name", out);
            validate_slots_pre(slots, &[], &arm_path, template_params, out);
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
    check_non_empty_str(&schema.union_tag, "schema.union_tag", "union_tag", out);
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
                DomainRule::NonEmpty | DomainRule::SingleScalar => {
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
        check_non_blank_opt(&rec.cs_type_name, &path, "record cs_type_name", out);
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
        check_non_blank_opt(
            &tpl.cs_type_name_pattern,
            &path,
            "template cs_type_name_pattern",
            out,
        );
        if tpl.params.is_empty() {
            out.push(Diagnostic {
                path: path.clone(),
                message: "template must declare at least one type parameter".to_string(),
            });
        }
        let mut param_set = BTreeSet::new();
        for p in &tpl.params {
            check_non_empty_str(p, &path, "template parameter", out);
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
        check_non_blank_opt(
            &inst.cs_type_name_pattern,
            &path,
            "instantiation cs_type_name_pattern",
            out,
        );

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
                check_non_empty_str(&factory.name, &fpath, "factory name", out);
                check_non_empty_str(&factory.cs_name, &fpath, "factory cs_name", out);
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
                    check_non_empty_str(&param.name, &ppath, "factory param name", out);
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
    let domains: BTreeSet<&str> = ir.domains.iter().map(|d| d.name.as_str()).collect();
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
            domains: &BTreeSet<&str>,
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
                    if !domains.contains(name.as_str())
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
        for slot in &rec.slots {
            check_type_ref(&slot.ty, &slot.origin_path, out);
        }
    }

    for union in &ir.unions {
        for arm in &union.arms {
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
                if slot.name == ir.union_tag || to_camel_case(&slot.name) == ir.union_tag {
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
        for slot in &doc.slots {
            check_type_ref(&slot.ty, &slot.origin_path, out);
        }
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
            if let Some(cs_name) = &arm.cs_type_name {
                claim_cs_name(cs_name, &arm.origin_path, out);
            }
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
