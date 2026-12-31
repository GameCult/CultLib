use std::collections::{BTreeMap, BTreeSet};

use crate::ir::{
    ArmDef, ArmPayload, ArmUse, ConstructorMode, Diagnostic, InlineOrigin, NormalizedArm,
    NormalizedDocument, NormalizedIr, NormalizedRecord, NormalizedSlot, NormalizedUnion, Schema,
    SlotDef, TypeRef,
};

fn substitute_type_ref(ty: &TypeRef, params: &BTreeMap<&str, &TypeRef>) -> TypeRef {
    match ty {
        TypeRef::Var(name) => params
            .get(name.as_str())
            .map(|bound| (*bound).clone())
            .unwrap_or_else(|| TypeRef::Var(name.clone())),
        TypeRef::Option(inner) => TypeRef::Option(Box::new(substitute_type_ref(inner, params))),
        TypeRef::List(inner) => TypeRef::List(Box::new(substitute_type_ref(inner, params))),
        TypeRef::ImmutableArray(inner) => {
            TypeRef::ImmutableArray(Box::new(substitute_type_ref(inner, params)))
        }
        other => other.clone(),
    }
}

fn format_type_ref_short(ty: &TypeRef) -> String {
    match ty {
        TypeRef::Bool => "Bool".to_string(),
        TypeRef::I32 => "I32".to_string(),
        TypeRef::I64 => "I64".to_string(),
        TypeRef::I64Bits => "I64Bits".to_string(),
        TypeRef::U64 => "U64".to_string(),
        TypeRef::F64 => "F64".to_string(),
        TypeRef::String => "String".to_string(),
        TypeRef::Bytes => "Bytes".to_string(),
        TypeRef::Option(inner) => format!("Option<{}>", format_type_ref_short(inner)),
        TypeRef::List(inner) => format!("List<{}>", format_type_ref_short(inner)),
        TypeRef::ImmutableArray(inner) => {
            format!("ImmutableArray<{}>", format_type_ref_short(inner))
        }
        TypeRef::Named(name) | TypeRef::Ref(name) | TypeRef::Var(name) => name.clone(),
    }
}

fn normalize_slots(
    slots: &[SlotDef],
    prefix: &str,
    params: Option<&BTreeMap<&str, &TypeRef>>,
) -> Vec<NormalizedSlot> {
    let mut out: Vec<NormalizedSlot> = slots
        .iter()
        .enumerate()
        .map(|(idx, slot)| {
            let ty = match params {
                Some(map) => substitute_type_ref(&slot.ty, map),
                None => slot.ty.clone(),
            };
            NormalizedSlot {
                key: slot.key as u16,
                name: slot.name.clone(),
                ty,
                default: slot.default.clone(),
                convenience_default: slot.convenience_default.clone(),
                type_name: slot.type_name.clone(),
                doc: slot.doc.clone(),
                origin_path: format!("{prefix}.slot[{idx}]"),
                boxed_in_rust: false,
                lazy_in_ts: false,
            }
        })
        .collect();
    out.sort_by_key(|s| s.key);
    out
}

pub fn monomorphize(schema: &Schema) -> Result<NormalizedIr, Vec<Diagnostic>> {
    let mut diagnostics = Vec::new();
    let mut records: Vec<NormalizedRecord> = Vec::new();
    let mut unions: Vec<NormalizedUnion> = Vec::new();
    let mut explicit_arm_cs: BTreeMap<(String, String), Option<String>> = BTreeMap::new();
    let mut claimed_type_names: BTreeMap<String, String> = BTreeMap::new();

    for domain in &schema.domains {
        claimed_type_names.insert(domain.name.clone(), format!("domain.{}", domain.name));
    }
    for rec in &schema.records {
        claimed_type_names.insert(rec.name.clone(), format!("record.{}", rec.name));
    }
    for union in &schema.unions {
        claimed_type_names.insert(union.name.clone(), format!("union.{}", union.name));
    }
    for tpl in &schema.templates {
        claimed_type_names.insert(tpl.name.clone(), format!("template.{}", tpl.name));
    }
    for inst in &schema.instantiations {
        claimed_type_names.insert(inst.name.clone(), format!("instantiation.{}", inst.name));
    }
    for doc in &schema.documents {
        claimed_type_names.insert(doc.name.clone(), format!("document.{}", doc.name));
    }

    for rec in &schema.records {
        let origin_path = format!("record.{}", rec.name);
        let slots = normalize_slots(&rec.slots, &origin_path, None);
        records.push(NormalizedRecord {
            name: rec.name.clone(),
            origin_path,
            slots,
            validate: rec.validate,
            validate_fn: rec.validate_fn.clone(),
            cs_type_name: rec
                .cs_type_name
                .clone()
                .unwrap_or_else(|| rec.name.clone()),
            used_standalone: false,
            used_in_arms: Vec::new(),
            inline_origin: None,
            reserved_slots: rec.reserved_slots.iter().map(|&k| k as u16).collect(),
            breaking_version: rec.breaking_version,
            doc: rec.doc.clone(),
        });
    }

    let mut expand_arm = |union_name: &str,
                          arm_idx: usize,
                          arm: &ArmDef,
                          arm_origin: String,
                          inline_pattern: Option<&str>,
                          inst_name: Option<&str>,
                          cs_override: Option<&String>,
                          params: Option<&BTreeMap<&str, &TypeRef>>| {
        let effective_cs = cs_override.cloned().or_else(|| arm.cs_type_name.clone());
        explicit_arm_cs.insert(
            (union_name.to_string(), arm.variant_name.clone()),
            effective_cs.clone(),
        );

        let payload_record = match &arm.payload {
            None => None,
            Some(ArmPayload::Ref(target)) => {
                if let Some(map) = params
                    && let Some(bound) = map.get(target.as_str())
                {
                    match bound {
                        TypeRef::Named(name) | TypeRef::Ref(name) => Some(name.clone()),
                        other => {
                            diagnostics.push(Diagnostic {
                                path: format!("{arm_origin}.payload"),
                                message: format!(
                                    "template parameter `{target}` bound to `{}` cannot be used as a union arm payload",
                                    format_type_ref_short(other)
                                ),
                            });
                            None
                        }
                    }
                } else {
                    Some(target.clone())
                }
            }
            Some(ArmPayload::InlineStruct { name, slots }) => {
                let rec_name = if let Some(pat) = inline_pattern {
                    pat.replace("{Instantiation}", inst_name.unwrap_or(union_name))
                        .replace("{Variant}", &arm.variant_name)
                } else {
                    name.clone()
                        .unwrap_or_else(|| format!("{union_name}{}", arm.variant_name))
                };

                let norm_slots = normalize_slots(slots, &arm_origin, params);
                let cs_name = effective_cs.clone().unwrap_or_else(|| rec_name.clone());
                if let Some(prev_path) = claimed_type_names.get(&rec_name) {
                    diagnostics.push(Diagnostic {
                        path: arm_origin.clone(),
                        message: format!(
                            "inline arm struct name `{rec_name}` collides with `{prev_path}`"
                        ),
                    });
                } else {
                    claimed_type_names.insert(rec_name.clone(), arm_origin.clone());
                    records.push(NormalizedRecord {
                        name: rec_name.clone(),
                        origin_path: arm_origin.clone(),
                        slots: norm_slots,
                        validate: false,
                        validate_fn: None,
                        cs_type_name: cs_name,
                        used_standalone: false,
                        used_in_arms: Vec::new(),
                        inline_origin: Some(InlineOrigin {
                            union_name: union_name.to_string(),
                            variant_name: arm.variant_name.clone(),
                            template_instantiation: inst_name.map(str::to_string),
                        }),
                        reserved_slots: Vec::new(),
                        breaking_version: false,
                        doc: arm.doc.clone(),
                    });
                }
                Some(rec_name)
            }
        };

        let _ = arm_idx;
        NormalizedArm {
            key: arm.key as i32,
            variant_name: arm.variant_name.clone(),
            origin_path: arm_origin,
            payload_record,
            cs_type_name: effective_cs,
            flattened_slots: Vec::new(),
            lazy_in_ts: false,
            doc: arm.doc.clone(),
        }
    };

    for union in &schema.unions {
        let union_path = format!("union.{}", union.name);
        let mut arms = Vec::with_capacity(union.arms.len());
        for (arm_idx, arm) in union.arms.iter().enumerate() {
            let arm_origin = format!("{union_path}.arm[{arm_idx}]");
            arms.push(expand_arm(
                &union.name,
                arm_idx,
                arm,
                arm_origin,
                None,
                None,
                None,
                None,
            ));
        }
        unions.push(NormalizedUnion {
            name: union.name.clone(),
            origin_path: union_path,
            from_template: None,
            arms,
            reserved_arms: union.reserved_arms.iter().map(|&k| k as i32).collect(),
            breaking_version: union.breaking_version,
            doc: union.doc.clone(),
        });
    }

    let template_map: BTreeMap<&str, &crate::ir::TemplateDef> = schema
        .templates
        .iter()
        .map(|t| (t.name.as_str(), t))
        .collect();

    for inst in &schema.instantiations {
        let Some(template) = template_map.get(inst.template.as_str()) else {
            continue;
        };
        let args_label = inst
            .args
            .iter()
            .map(format_type_ref_short)
            .collect::<Vec<_>>()
            .join(", ");
        let template_path = format!("template.{}<{args_label}>", template.name);
        let param_map: BTreeMap<&str, &TypeRef> = template
            .params
            .iter()
            .zip(inst.args.iter())
            .map(|(p, a)| (p.as_str(), a))
            .collect();
        let pattern = inst
            .cs_type_name_pattern
            .as_deref()
            .or(template.cs_type_name_pattern.as_deref())
            .unwrap_or("{Instantiation}{Variant}");

        let mut arms = Vec::with_capacity(template.arms.len());
        for (arm_idx, arm) in template.arms.iter().enumerate() {
            let arm_origin = format!("{template_path}.arm[{arm_idx}]");
            let cs_override = inst.arm_cs_type_names.get(&arm.variant_name);
            arms.push(expand_arm(
                &inst.name,
                arm_idx,
                arm,
                arm_origin,
                Some(pattern),
                Some(&inst.name),
                cs_override,
                Some(&param_map),
            ));
        }

        unions.push(NormalizedUnion {
            name: inst.name.clone(),
            origin_path: template_path,
            from_template: Some(template.name.clone()),
            arms,
            reserved_arms: inst.reserved_arms.iter().map(|&k| k as i32).collect(),
            breaking_version: inst.breaking_version,
            doc: inst.doc.clone().or_else(|| template.doc.clone()),
        });
    }

    if !diagnostics.is_empty() {
        return Err(diagnostics);
    }

    let documents: Vec<NormalizedDocument> = schema
        .documents
        .iter()
        .map(|doc| {
            let origin_path = format!("document.{}", doc.name);
            let slots = normalize_slots(&doc.slots, &origin_path, None);
            NormalizedDocument {
                name: doc.name.clone(),
                origin_path,
                type_id: doc.type_id.clone(),
                schema: doc.schema.clone(),
                version: doc.version.clone(),
                global: doc.global,
                slots,
                validate: doc.validate,
                validate_fn: doc.validate_fn.clone(),
                constructor: doc.constructor.clone(),
                reserved_slots: doc.reserved_slots.iter().map(|&k| k as u16).collect(),
                breaking_version: doc.breaking_version,
                doc: doc.doc.clone(),
            }
        })
        .collect();

    // Determine standalone record usage vs union arm counts.
    let mut standalone_refs: BTreeSet<String> = BTreeSet::new();
    for rec in &records {
        for slot in &rec.slots {
            collect_type_refs(&slot.ty, &mut standalone_refs);
        }
    }
    for doc in &documents {
        for slot in &doc.slots {
            collect_type_refs(&slot.ty, &mut standalone_refs);
        }
        if let ConstructorMode::FactoryOnly(factory_only) = &doc.constructor {
            for factory in &factory_only.factories {
                for param in &factory.params {
                    collect_type_refs(&param.ty, &mut standalone_refs);
                }
            }
        }
    }

    let mut arm_counts: BTreeMap<String, usize> = BTreeMap::new();
    for union in &unions {
        for arm in &union.arms {
            if let Some(payload_name) = &arm.payload_record {
                *arm_counts.entry(payload_name.clone()).or_insert(0) += 1;
            }
        }
    }

    for rec in &mut records {
        let count = arm_counts.get(&rec.name).copied().unwrap_or(0);
        if rec.inline_origin.is_none() && (standalone_refs.contains(&rec.name) || count == 0) {
            rec.used_standalone = true;
        }
    }

    let mut rec_index: BTreeMap<String, usize> = BTreeMap::new();
    for (idx, rec) in records.iter().enumerate() {
        rec_index.insert(rec.name.clone(), idx);
    }

    for union in &mut unions {
        for arm in &mut union.arms {
            let Some(payload_name) = arm.payload_record.clone() else {
                continue;
            };
            let explicit = explicit_arm_cs
                .get(&(union.name.clone(), arm.variant_name.clone()))
                .and_then(|opt| opt.clone());
            let Some(&idx) = rec_index.get(&payload_name) else {
                continue;
            };
            let rec = &mut records[idx];
            let arm_count = arm_counts.get(&payload_name).copied().unwrap_or(0);
            let resolved_cs = if let Some(explicit_name) = explicit {
                explicit_name
            } else if !rec.used_standalone && arm_count == 1 {
                rec.cs_type_name.clone()
            } else {
                format!("{}{}", union.name, arm.variant_name)
            };
            arm.cs_type_name = Some(resolved_cs.clone());
            arm.flattened_slots = rec.slots.clone();
            rec.used_in_arms.push(ArmUse {
                union_name: union.name.clone(),
                variant_name: arm.variant_name.clone(),
                cs_type_name: resolved_cs,
            });
        }
    }

    Ok(NormalizedIr {
        package: schema.package.clone(),
        cs_namespace: schema.cs_namespace.clone(),
        domain_exception: schema.domain_exception.clone(),
        rust_error_type: schema.rust_error_type.clone(),
        list_mode: schema.list_mode,
        union_tag: schema.union_tag.clone(),
        cs_keys_class: schema.cs_keys_class.clone(),
        doc: schema.doc.clone(),
        domains: schema.domains.clone(),
        records,
        unions,
        documents,
        sccs: Vec::new(),
    })
}

fn collect_type_refs(ty: &TypeRef, out: &mut BTreeSet<String>) {
    match ty {
        TypeRef::Option(inner)
        | TypeRef::List(inner)
        | TypeRef::ImmutableArray(inner) => collect_type_refs(inner, out),
        TypeRef::Named(name) | TypeRef::Ref(name) => {
            out.insert(name.clone());
        }
        _ => {}
    }
}

fn collect_edges_from_type(
    ty: &TypeRef,
    behind_list: bool,
    composite_nodes: &BTreeSet<String>,
    edges: &mut BTreeSet<String>,
    slot_refs: &mut Vec<(String, bool)>,
) {
    match ty {
        TypeRef::Option(inner) => {
            collect_edges_from_type(inner, behind_list, composite_nodes, edges, slot_refs);
        }
        TypeRef::List(inner) | TypeRef::ImmutableArray(inner) => {
            collect_edges_from_type(inner, true, composite_nodes, edges, slot_refs);
        }
        TypeRef::Named(name) | TypeRef::Ref(name) => {
            if composite_nodes.contains(name) {
                edges.insert(name.clone());
                slot_refs.push((name.clone(), behind_list));
            }
        }
        _ => {}
    }
}

pub fn annotate_cycles(ir: &mut NormalizedIr) {
    let mut composite_nodes: BTreeSet<String> = BTreeSet::new();
    for rec in &ir.records {
        composite_nodes.insert(rec.name.clone());
    }
    for union in &ir.unions {
        composite_nodes.insert(union.name.clone());
    }
    for doc in &ir.documents {
        composite_nodes.insert(doc.name.clone());
    }

    let mut adj: BTreeMap<String, BTreeSet<String>> = BTreeMap::new();
    for node in &composite_nodes {
        adj.insert(node.clone(), BTreeSet::new());
    }

    for rec in &ir.records {
        let edges = adj.get_mut(&rec.name).expect("node registered");
        let mut dummy = Vec::new();
        for slot in &rec.slots {
            collect_edges_from_type(&slot.ty, false, &composite_nodes, edges, &mut dummy);
        }
    }
    for union in &ir.unions {
        let edges = adj.get_mut(&union.name).expect("node registered");
        for arm in &union.arms {
            if let Some(payload) = &arm.payload_record
                && composite_nodes.contains(payload)
            {
                edges.insert(payload.clone());
            }
        }
    }
    for doc in &ir.documents {
        let edges = adj.get_mut(&doc.name).expect("node registered");
        let mut dummy = Vec::new();
        for slot in &doc.slots {
            collect_edges_from_type(&slot.ty, false, &composite_nodes, edges, &mut dummy);
        }
    }

    let sccs = tarjan_sccs(&adj);
    let mut cyclic_sccs: Vec<Vec<String>> = Vec::new();
    let mut node_to_scc: BTreeMap<String, usize> = BTreeMap::new();

    for mut scc in sccs {
        let is_cyclic = scc.len() > 1
            || (scc.len() == 1 && adj.get(&scc[0]).is_some_and(|n| n.contains(&scc[0])));
        if is_cyclic {
            scc.sort();
            let scc_id = cyclic_sccs.len();
            for node in &scc {
                node_to_scc.insert(node.clone(), scc_id);
            }
            cyclic_sccs.push(scc);
        }
    }
    cyclic_sccs.sort();
    // Re-index node_to_scc after sorting cyclic_sccs for deterministic IDs.
    node_to_scc.clear();
    for (scc_id, scc) in cyclic_sccs.iter().enumerate() {
        for node in scc {
            node_to_scc.insert(node.clone(), scc_id);
        }
    }
    ir.sccs = cyclic_sccs;

    let annotate_slot = |owner: &str, slot: &mut NormalizedSlot| {
        let Some(&owner_scc) = node_to_scc.get(owner) else {
            return;
        };
        let mut dummy_edges = BTreeSet::new();
        let mut refs = Vec::new();
        collect_edges_from_type(
            &slot.ty,
            false,
            &composite_nodes,
            &mut dummy_edges,
            &mut refs,
        );
        for (target, behind_list) in refs {
            if node_to_scc.get(&target) == Some(&owner_scc) {
                slot.lazy_in_ts = true;
                if !behind_list {
                    slot.boxed_in_rust = true;
                }
            }
        }
    };

    let mut rec_slots_by_name: BTreeMap<String, Vec<NormalizedSlot>> = BTreeMap::new();
    for rec in &mut ir.records {
        for slot in &mut rec.slots {
            annotate_slot(&rec.name, slot);
        }
        rec_slots_by_name.insert(rec.name.clone(), rec.slots.clone());
    }

    for doc in &mut ir.documents {
        for slot in &mut doc.slots {
            annotate_slot(&doc.name, slot);
        }
    }

    for union in &mut ir.unions {
        let union_scc = node_to_scc.get(&union.name).copied();
        for arm in &mut union.arms {
            if let Some(payload) = &arm.payload_record {
                if let Some(u_scc) = union_scc
                    && node_to_scc.get(payload) == Some(&u_scc)
                {
                    arm.lazy_in_ts = true;
                }
                if let Some(updated_slots) = rec_slots_by_name.get(payload) {
                    arm.flattened_slots = updated_slots.clone();
                }
            }
        }
    }
}

fn tarjan_sccs(adj: &BTreeMap<String, BTreeSet<String>>) -> Vec<Vec<String>> {
    struct State<'a> {
        adj: &'a BTreeMap<String, BTreeSet<String>>,
        index: usize,
        indices: BTreeMap<String, usize>,
        lowlink: BTreeMap<String, usize>,
        stack: Vec<String>,
        on_stack: BTreeSet<String>,
        sccs: Vec<Vec<String>>,
    }

    fn strongconnect(v: &str, st: &mut State<'_>) {
        let v_idx = st.index;
        st.index += 1;
        st.indices.insert(v.to_string(), v_idx);
        st.lowlink.insert(v.to_string(), v_idx);
        st.stack.push(v.to_string());
        st.on_stack.insert(v.to_string());

        if let Some(neighbors) = st.adj.get(v) {
            for w in neighbors {
                if !st.indices.contains_key(w) {
                    strongconnect(w, st);
                    let w_low = st.lowlink[w];
                    let v_low = st.lowlink[v];
                    if w_low < v_low {
                        st.lowlink.insert(v.to_string(), w_low);
                    }
                } else if st.on_stack.contains(w) {
                    let w_idx = st.indices[w];
                    let v_low = st.lowlink[v];
                    if w_idx < v_low {
                        st.lowlink.insert(v.to_string(), w_idx);
                    }
                }
            }
        }

        if st.lowlink[v] == v_idx {
            let mut scc = Vec::new();
            while let Some(w) = st.stack.pop() {
                st.on_stack.remove(&w);
                let done = w == v;
                scc.push(w);
                if done {
                    break;
                }
            }
            st.sccs.push(scc);
        }
    }

    let mut st = State {
        adj,
        index: 0,
        indices: BTreeMap::new(),
        lowlink: BTreeMap::new(),
        stack: Vec::new(),
        on_stack: BTreeSet::new(),
        sccs: Vec::new(),
    };

    for node in adj.keys() {
        if !st.indices.contains_key(node) {
            strongconnect(node, &mut st);
        }
    }

    st.sccs
}
