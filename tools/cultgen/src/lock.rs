use std::collections::{BTreeMap, BTreeSet};
use std::path::Path;

use serde::{Deserialize, Serialize};

use crate::ir::{
    ConstructorMode, DefaultValue, Diagnostic, DomainBase, DomainDef, DomainRule, NormalizedIr,
    NormalizedSlot, TypeRef,
};

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct LockFile {
    pub lock_version: u32,
    pub package: String,
    pub families: BTreeMap<String, LockedFamily>,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
pub enum FamilyKind {
    Document,
    Record,
    Union,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct DomainSnapshot {
    pub name: String,
    pub base: DomainBase,
    pub rules: Vec<DomainRule>,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct LockedSlot {
    pub name: String,
    pub wire_type: String,
    pub nullable: bool,
    pub default: Option<DefaultValue>,
    #[serde(default)]
    pub convenience_default: Option<DefaultValue>,
    pub catalog_type_name: String,
    pub domain: Option<DomainSnapshot>,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub enum LockedArmPayload {
    Unit,
    Record {
        slots: BTreeMap<u16, LockedSlot>,
        #[serde(default)]
        reserved_slots: BTreeSet<u16>,
    },
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct LockedArm {
    pub variant_name: String,
    pub cs_type_name: Option<String>,
    pub payload: LockedArmPayload,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct LockedFamily {
    pub kind: FamilyKind,
    #[serde(default)]
    pub schema: Option<String>,
    pub schema_version: Option<String>,
    #[serde(default)]
    pub cs_type_name: Option<String>,
    #[serde(default)]
    pub global: bool,
    #[serde(default)]
    pub constructor: Option<ConstructorMode>,
    pub validate: bool,
    #[serde(default)]
    pub validate_fn: Option<String>,
    #[serde(default)]
    pub union_tag: Option<String>,
    #[serde(default)]
    pub cs_namespace: Option<String>,
    #[serde(default)]
    pub domain_exception: Option<String>,
    #[serde(default)]
    pub rust_error_type: Option<String>,
    pub slots: BTreeMap<u16, LockedSlot>,
    pub arms: BTreeMap<i32, LockedArm>,
    pub reserved_slots: BTreeSet<u16>,
    pub reserved_arms: BTreeSet<i32>,
}

struct FamilyCandidate {
    family: LockedFamily,
    breaking_version: bool,
}

fn wire_type_of(ty: &TypeRef, domains: &BTreeMap<&str, &DomainDef>) -> String {
    match ty {
        TypeRef::Bool => "bool".to_string(),
        TypeRef::I32 => "i32".to_string(),
        TypeRef::I64 => "i64".to_string(),
        TypeRef::I64Bits => "i64_bits".to_string(),
        TypeRef::U64 => "u64".to_string(),
        TypeRef::F64 => "f64".to_string(),
        TypeRef::String => "string".to_string(),
        TypeRef::Bytes => "bytes".to_string(),
        TypeRef::Option(inner) => format!("option<{}>", wire_type_of(inner, domains)),
        TypeRef::List(inner) => format!("list<{}>", wire_type_of(inner, domains)),
        TypeRef::ImmutableArray(inner) => {
            format!("immutable_array<{}>", wire_type_of(inner, domains))
        }
        TypeRef::Named(name) => {
            if let Some(domain) = domains.get(name.as_str()) {
                match domain.base {
                    DomainBase::String | DomainBase::CharScalar => "string".to_string(),
                    DomainBase::I32 => "i32".to_string(),
                    DomainBase::I64 => "i64".to_string(),
                    DomainBase::F64 => "f64".to_string(),
                    DomainBase::U8 | DomainBase::Channel => "u8".to_string(),
                }
            } else {
                format!("ref:{name}")
            }
        }
        TypeRef::Ref(name) => format!("ref:{name}"),
        TypeRef::Var(name) => format!("var:{name}"),
    }
}

fn is_value_type(ty: &TypeRef, domains: &BTreeMap<&str, &DomainDef>) -> bool {
    crate::emit::is_value_type_ref(ty, domains)
}

fn default_catalog_type_name(
    ty: &TypeRef,
    ir: &NormalizedIr,
    domains: &BTreeMap<&str, &DomainDef>,
) -> String {
    match ty {
        TypeRef::Bool => "System.Boolean".to_string(),
        TypeRef::I32 => "System.Int32".to_string(),
        TypeRef::I64 | TypeRef::I64Bits => "System.Int64".to_string(),
        TypeRef::U64 => "System.UInt64".to_string(),
        TypeRef::F64 => "System.Double".to_string(),
        TypeRef::String => "System.String".to_string(),
        TypeRef::Bytes => "System.ReadOnlyMemory<System.Byte>".to_string(),
        TypeRef::Option(inner) => {
            let inner_cs = default_catalog_type_name(inner, ir, domains);
            if is_value_type(inner, domains) {
                format!("System.Nullable<{inner_cs}>")
            } else {
                inner_cs
            }
        }
        TypeRef::List(inner) => {
            format!(
                "System.Collections.Generic.List<{}>",
                default_catalog_type_name(inner, ir, domains)
            )
        }
        TypeRef::ImmutableArray(inner) => {
            format!(
                "System.Collections.Immutable.ImmutableArray<{}>",
                default_catalog_type_name(inner, ir, domains)
            )
        }
        TypeRef::Named(name) => {
            if let Some(domain) = domains.get(name.as_str()) {
                match domain.base {
                    DomainBase::String | DomainBase::CharScalar => "System.String".to_string(),
                    DomainBase::I32 => "System.Int32".to_string(),
                    DomainBase::I64 => "System.Int64".to_string(),
                    DomainBase::F64 => "System.Double".to_string(),
                    DomainBase::U8 | DomainBase::Channel => "System.Byte".to_string(),
                }
            } else {
                format!("{}.{}", ir.cs_namespace, name)
            }
        }
        TypeRef::Ref(name) => format!("{}.{}", ir.cs_namespace, name),
        TypeRef::Var(name) => name.clone(),
    }
}

fn domain_snapshot_of(ty: &TypeRef, domains: &BTreeMap<&str, &DomainDef>) -> Option<DomainSnapshot> {
    match ty {
        TypeRef::Option(inner) | TypeRef::List(inner) | TypeRef::ImmutableArray(inner) => {
            domain_snapshot_of(inner, domains)
        }
        TypeRef::Named(name) => domains.get(name.as_str()).map(|d| DomainSnapshot {
            name: d.name.clone(),
            base: d.base,
            rules: d.rules.clone(),
        }),
        _ => None,
    }
}

fn snapshot_slot(
    slot: &NormalizedSlot,
    ir: &NormalizedIr,
    domains: &BTreeMap<&str, &DomainDef>,
) -> LockedSlot {
    LockedSlot {
        name: slot.name.clone(),
        wire_type: wire_type_of(&slot.ty, domains),
        nullable: matches!(slot.ty, TypeRef::Option(_)),
        default: slot.default.clone(),
        convenience_default: slot.convenience_default.clone(),
        catalog_type_name: slot
            .type_name
            .clone()
            .unwrap_or_else(|| default_catalog_type_name(&slot.ty, ir, domains)),
        domain: domain_snapshot_of(&slot.ty, domains),
    }
}

fn build_candidates(ir: &NormalizedIr) -> BTreeMap<String, FamilyCandidate> {
    let domains: BTreeMap<&str, &DomainDef> =
        ir.domains.iter().map(|d| (d.name.as_str(), d)).collect();
    let rec_reserved: BTreeMap<&str, BTreeSet<u16>> = ir
        .records
        .iter()
        .map(|r| (r.name.as_str(), r.reserved_slots.iter().copied().collect()))
        .collect();
    let mut out = BTreeMap::new();

    for rec in &ir.records {
        if rec.inline_origin.is_some() {
            continue;
        }
        let key = format!("{}::{}", ir.package, rec.name);
        let slots = rec
            .slots
            .iter()
            .map(|s| (s.key, snapshot_slot(s, ir, &domains)))
            .collect();
        out.insert(
            key,
            FamilyCandidate {
                family: LockedFamily {
                    kind: FamilyKind::Record,
                    schema: None,
                    schema_version: None,
                    cs_type_name: Some(rec.cs_type_name.clone()),
                    global: false,
                    constructor: None,
                    validate: rec.validate,
                    validate_fn: rec.validate_fn.clone(),
                    union_tag: Some(ir.union_tag.clone()),
                    cs_namespace: Some(ir.cs_namespace.clone()),
                    domain_exception: Some(ir.domain_exception.clone()),
                    rust_error_type: Some(ir.rust_error_type.clone()),
                    slots,
                    arms: BTreeMap::new(),
                    reserved_slots: rec.reserved_slots.iter().copied().collect(),
                    reserved_arms: BTreeSet::new(),
                },
                breaking_version: rec.breaking_version,
            },
        );
    }

    for union in &ir.unions {
        let key = format!("{}::{}", ir.package, union.name);
        let mut arms = BTreeMap::new();
        for arm in &union.arms {
            let payload = if let Some(payload_name) = &arm.payload_record {
                let slots = arm
                    .flattened_slots
                    .iter()
                    .map(|s| (s.key, snapshot_slot(s, ir, &domains)))
                    .collect();
                let reserved_slots = rec_reserved
                    .get(payload_name.as_str())
                    .cloned()
                    .unwrap_or_default();
                LockedArmPayload::Record {
                    slots,
                    reserved_slots,
                }
            } else {
                LockedArmPayload::Unit
            };
            arms.insert(
                arm.key,
                LockedArm {
                    variant_name: arm.variant_name.clone(),
                    cs_type_name: arm.cs_type_name.clone(),
                    payload,
                },
            );
        }
        out.insert(
            key,
            FamilyCandidate {
                family: LockedFamily {
                    kind: FamilyKind::Union,
                    schema: None,
                    schema_version: None,
                    cs_type_name: Some(union.name.clone()),
                    global: false,
                    constructor: None,
                    validate: false,
                    validate_fn: None,
                    union_tag: Some(ir.union_tag.clone()),
                    cs_namespace: Some(ir.cs_namespace.clone()),
                    domain_exception: Some(ir.domain_exception.clone()),
                    rust_error_type: Some(ir.rust_error_type.clone()),
                    slots: BTreeMap::new(),
                    arms,
                    reserved_slots: BTreeSet::new(),
                    reserved_arms: union.reserved_arms.iter().copied().collect(),
                },
                breaking_version: union.breaking_version,
            },
        );
    }

    for doc in &ir.documents {
        let slots = doc
            .slots
            .iter()
            .map(|s| (s.key, snapshot_slot(s, ir, &domains)))
            .collect();
        out.insert(
            doc.type_id.clone(),
            FamilyCandidate {
                family: LockedFamily {
                    kind: FamilyKind::Document,
                    schema: Some(doc.schema.clone()),
                    schema_version: Some(doc.version.clone()),
                    cs_type_name: Some(doc.name.clone()),
                    global: doc.global,
                    constructor: Some(doc.constructor.clone()),
                    validate: doc.validate,
                    validate_fn: doc.validate_fn.clone(),
                    union_tag: Some(ir.union_tag.clone()),
                    cs_namespace: Some(ir.cs_namespace.clone()),
                    domain_exception: Some(ir.domain_exception.clone()),
                    rust_error_type: Some(ir.rust_error_type.clone()),
                    slots,
                    arms: BTreeMap::new(),
                    reserved_slots: doc.reserved_slots.iter().copied().collect(),
                    reserved_arms: BTreeSet::new(),
                },
                breaking_version: doc.breaking_version,
            },
        );
    }

    out
}

pub fn initial_lock(ir: &NormalizedIr) -> LockFile {
    let families = build_candidates(ir)
        .into_iter()
        .map(|(k, v)| (k, v.family))
        .collect();
    LockFile {
        lock_version: 1,
        package: ir.package.clone(),
        families,
    }
}

pub fn read_lock_file(path: &Path) -> Result<LockFile, String> {
    let raw = std::fs::read_to_string(path)
        .map_err(|err| format!("failed to read lockfile {}: {err}", path.display()))?;
    let lock = serde_json::from_str::<LockFile>(&raw)
        .map_err(|err| format!("failed to parse lockfile {}: {err}", path.display()))?;
    if lock.lock_version != 1 {
        return Err(format!(
            "unsupported lockfile version {} in {} (expected 1)",
            lock.lock_version,
            path.display()
        ));
    }
    Ok(lock)
}

pub fn write_lock_file(path: &Path, lock: &LockFile) -> Result<(), String> {
    if let Some(parent) = path.parent()
        && !parent.as_os_str().is_empty()
    {
        std::fs::create_dir_all(parent).map_err(|err| {
            format!(
                "failed to create directory {}: {err}",
                parent.display()
            )
        })?;
    }
    let mut json = serde_json::to_string_pretty(lock)
        .map_err(|err| format!("failed to serialize lockfile: {err}"))?;
    json.push('\n');
    std::fs::write(path, json)
        .map_err(|err| format!("failed to write lockfile {}: {err}", path.display()))
}

struct DomainBounds {
    min_num: Option<f64>,
    max_num: Option<f64>,
    min_len: Option<usize>,
    max_len: Option<usize>,
    printable_ascii: bool,
    no_control: bool,
    non_empty: bool,
    finite: bool,
    single_scalar: bool,
    non_negative: bool,
    forbid: BTreeSet<String>,
}

fn effective_bounds(rules: &[DomainRule]) -> DomainBounds {
    let mut b = DomainBounds {
        min_num: None,
        max_num: None,
        min_len: None,
        max_len: None,
        printable_ascii: false,
        no_control: false,
        non_empty: false,
        finite: false,
        single_scalar: false,
        non_negative: false,
        forbid: BTreeSet::new(),
    };

    for r in rules {
        match r {
            DomainRule::Present => {}
            DomainRule::NonEmpty => b.non_empty = true,
            DomainRule::Min(v) => b.min_num = Some(b.min_num.map_or(*v, |cur| cur.max(*v))),
            DomainRule::Max(v) => b.max_num = Some(b.max_num.map_or(*v, |cur| cur.min(*v))),
            DomainRule::Range { min, max } => {
                b.min_num = Some(b.min_num.map_or(*min, |cur| cur.max(*min)));
                b.max_num = Some(b.max_num.map_or(*max, |cur| cur.min(*max)));
            }
            DomainRule::Finite => b.finite = true,
            DomainRule::AsciiLen { min, max } => {
                b.min_len = Some(b.min_len.map_or(*min, |cur| cur.max(*min)));
                b.max_len = Some(b.max_len.map_or(*max, |cur| cur.min(*max)));
            }
            DomainRule::PrintableAsciiLen { min, max } => {
                b.printable_ascii = true;
                b.min_len = Some(b.min_len.map_or(*min, |cur| cur.max(*min)));
                b.max_len = Some(b.max_len.map_or(*max, |cur| cur.min(*max)));
            }
            DomainRule::NoControl => b.no_control = true,
            DomainRule::Forbid(s) => {
                b.forbid.insert(s.clone());
            }
            DomainRule::SingleScalar => b.single_scalar = true,
            DomainRule::NonNegative => {
                b.non_negative = true;
                b.min_num = Some(b.min_num.map_or(0.0, |cur| cur.max(0.0)));
            }
        }
    }

    b
}

fn check_domain_not_tightened(
    prev: &Option<DomainSnapshot>,
    curr: &Option<DomainSnapshot>,
    path: &str,
    out: &mut Vec<Diagnostic>,
) {
    match (prev, curr) {
        (None, None) => {}
        (Some(_), None) => {
            // Removing a domain constraint is loosening, provided wire_type matched.
        }
        (None, Some(c)) => {
            let has_strict_rule = c.rules.iter().any(|r| !matches!(r, DomainRule::Present));
            if has_strict_rule {
                out.push(Diagnostic {
                    path: path.to_string(),
                    message: format!(
                        "adding domain `{}` rules without breaking_version = true tightens validation",
                        c.name
                    ),
                });
            }
        }
        (Some(p), Some(c)) => {
            if p.base != c.base {
                out.push(Diagnostic {
                    path: path.to_string(),
                    message: format!(
                        "domain base changed from {:?} to {:?} without breaking_version = true",
                        p.base, c.base
                    ),
                });
                return;
            }
            let pb = effective_bounds(&p.rules);
            let cb = effective_bounds(&c.rules);

            if !pb.non_empty && cb.non_empty {
                out.push(Diagnostic {
                    path: path.to_string(),
                    message: "domain tightened with NonEmpty without breaking_version = true".to_string(),
                });
            }
            if !pb.finite && cb.finite {
                out.push(Diagnostic {
                    path: path.to_string(),
                    message: "domain tightened with Finite without breaking_version = true".to_string(),
                });
            }
            if !pb.single_scalar && cb.single_scalar {
                out.push(Diagnostic {
                    path: path.to_string(),
                    message: "domain tightened with SingleScalar without breaking_version = true".to_string(),
                });
            }
            if !pb.printable_ascii && cb.printable_ascii {
                out.push(Diagnostic {
                    path: path.to_string(),
                    message: "domain tightened with PrintableAsciiLen without breaking_version = true".to_string(),
                });
            }
            if !pb.no_control && cb.no_control {
                out.push(Diagnostic {
                    path: path.to_string(),
                    message: "domain tightened with NoControl without breaking_version = true".to_string(),
                });
            }
            if !pb.non_negative && cb.non_negative && pb.min_num.is_none_or(|m| m < 0.0) {
                out.push(Diagnostic {
                    path: path.to_string(),
                    message: "domain tightened with NonNegative without breaking_version = true".to_string(),
                });
            }
            match (pb.min_num, cb.min_num) {
                (None, Some(cm)) => out.push(Diagnostic {
                    path: path.to_string(),
                    message: format!("domain added minimum bound {cm} without breaking_version = true"),
                }),
                (Some(pm), Some(cm)) if cm > pm => out.push(Diagnostic {
                    path: path.to_string(),
                    message: format!("domain minimum bound tightened from {pm} to {cm} without breaking_version = true"),
                }),
                _ => {}
            }
            match (pb.max_num, cb.max_num) {
                (None, Some(cm)) => out.push(Diagnostic {
                    path: path.to_string(),
                    message: format!("domain added maximum bound {cm} without breaking_version = true"),
                }),
                (Some(pm), Some(cm)) if cm < pm => out.push(Diagnostic {
                    path: path.to_string(),
                    message: format!("domain maximum bound tightened from {pm} to {cm} without breaking_version = true"),
                }),
                _ => {}
            }
            let len_rule_name = if pb.printable_ascii || cb.printable_ascii {
                "PrintableAsciiLen"
            } else {
                "AsciiLen"
            };
            match (pb.min_len, cb.min_len) {
                (None, Some(cm)) => out.push(Diagnostic {
                    path: path.to_string(),
                    message: format!("domain added min {len_rule_name} {cm} without breaking_version = true"),
                }),
                (Some(pm), Some(cm)) if cm > pm => out.push(Diagnostic {
                    path: path.to_string(),
                    message: format!("domain min {len_rule_name} tightened from {pm} to {cm} without breaking_version = true"),
                }),
                _ => {}
            }
            match (pb.max_len, cb.max_len) {
                (None, Some(cm)) => out.push(Diagnostic {
                    path: path.to_string(),
                    message: format!("domain added max {len_rule_name} {cm} without breaking_version = true"),
                }),
                (Some(pm), Some(cm)) if cm < pm => out.push(Diagnostic {
                    path: path.to_string(),
                    message: format!("domain max {len_rule_name} tightened from {pm} to {cm} without breaking_version = true"),
                }),
                _ => {}
            }
            for added in cb.forbid.difference(&pb.forbid) {
                out.push(Diagnostic {
                    path: path.to_string(),
                    message: format!(
                        "domain added Forbid({added:?}) without breaking_version = true"
                    ),
                });
            }
        }
    }
}

fn check_slots_evolution(
    prev_slots: &BTreeMap<u16, LockedSlot>,
    curr_slots: &BTreeMap<u16, LockedSlot>,
    reserved_slots: &BTreeSet<u16>,
    breaking_version: bool,
    family_path: &str,
    out: &mut Vec<Diagnostic>,
) {
    for &key in curr_slots.keys() {
        if reserved_slots.contains(&key) {
            out.push(Diagnostic {
                path: format!("{family_path}.slot[{key}]"),
                message: format!("slot key {key} is reserved and can never be reused"),
            });
        }
    }

    let prev_max = prev_slots.keys().next_back().copied();

    for (&key, prev_slot) in prev_slots {
        let slot_path = format!("{family_path}.slot[{key}]");
        let Some(curr_slot) = curr_slots.get(&key) else {
            if !breaking_version {
                out.push(Diagnostic {
                    path: slot_path,
                    message: format!(
                        "committed slot {key} (`{}`) cannot be deleted or renumbered without breaking_version = true",
                        prev_slot.name
                    ),
                });
            }
            continue;
        };

        if !breaking_version && prev_slot.name != curr_slot.name {
            out.push(Diagnostic {
                path: slot_path.clone(),
                message: format!(
                    "slot {key} name changed from `{}` to `{}` without breaking_version = true",
                    prev_slot.name, curr_slot.name
                ),
            });
        }
        if prev_slot.wire_type != curr_slot.wire_type {
            out.push(Diagnostic {
                path: slot_path.clone(),
                message: format!(
                    "slot {key} (`{}`) wire type changed from `{}` to `{}` (move changed field to a new slot key)",
                    curr_slot.name, prev_slot.wire_type, curr_slot.wire_type
                ),
            });
        }
        if prev_slot.nullable != curr_slot.nullable {
            out.push(Diagnostic {
                path: slot_path.clone(),
                message: format!(
                    "slot {key} (`{}`) nullability changed from {} to {}",
                    curr_slot.name, prev_slot.nullable, curr_slot.nullable
                ),
            });
        }
        if prev_slot.default != curr_slot.default {
            out.push(Diagnostic {
                path: slot_path.clone(),
                message: format!(
                    "slot {key} (`{}`) default value changed from {:?} to {:?}",
                    curr_slot.name, prev_slot.default, curr_slot.default
                ),
            });
        }
        if !breaking_version && prev_slot.convenience_default != curr_slot.convenience_default {
            out.push(Diagnostic {
                path: slot_path.clone(),
                message: format!(
                    "slot {key} (`{}`) convenience_default changed from {:?} to {:?} without breaking_version = true",
                    curr_slot.name, prev_slot.convenience_default, curr_slot.convenience_default
                ),
            });
        }
        if prev_slot.catalog_type_name != curr_slot.catalog_type_name {
            out.push(Diagnostic {
                path: slot_path.clone(),
                message: format!(
                    "slot {key} (`{}`) catalog type_name changed from `{}` to `{}`",
                    curr_slot.name, prev_slot.catalog_type_name, curr_slot.catalog_type_name
                ),
            });
        }
        if !breaking_version {
            check_domain_not_tightened(&prev_slot.domain, &curr_slot.domain, &slot_path, out);
        }
    }

    for (&key, curr_slot) in curr_slots {
        if prev_slots.contains_key(&key) {
            continue;
        }
        let slot_path = format!("{family_path}.slot[{key}]");
        if !breaking_version {
            if let Some(max_k) = prev_max
                && key <= max_k
            {
                out.push(Diagnostic {
                    path: slot_path.clone(),
                    message: format!(
                        "new slot {key} (`{}`) is not trailing (must be > previous max {max_k})",
                        curr_slot.name
                    ),
                });
            }
            if !curr_slot.nullable && curr_slot.default.is_none() {
                out.push(Diagnostic {
                    path: slot_path,
                    message: format!(
                        "trailing new slot {key} (`{}`) must be optional or declare a default",
                        curr_slot.name
                    ),
                });
            }
        }
    }
}

pub fn check_and_update_lock(
    ir: &NormalizedIr,
    prev: &LockFile,
) -> Result<LockFile, Vec<Diagnostic>> {
    let mut diagnostics = Vec::new();
    if prev.lock_version != 1 {
        diagnostics.push(Diagnostic {
            path: "lock.lock_version".to_string(),
            message: format!(
                "unsupported lockfile version {} (expected 1)",
                prev.lock_version
            ),
        });
    }
    if prev.package != ir.package {
        diagnostics.push(Diagnostic {
            path: "lock.package".to_string(),
            message: format!(
                "lockfile package `{}` does not match schema package `{}`",
                prev.package, ir.package
            ),
        });
    }

    let candidates = build_candidates(ir);

    for family_key in prev.families.keys() {
        if !candidates.contains_key(family_key) {
            diagnostics.push(Diagnostic {
                path: format!("lock.{family_key}"),
                message: format!("committed schema family `{family_key}` was removed"),
            });
        }
    }

    let mut next_families = BTreeMap::new();

    for (family_key, candidate) in candidates {
        let family_path = format!("lock.{family_key}");
        let curr = candidate.family;
        let breaking = candidate.breaking_version;

        let Some(prev_family) = prev.families.get(&family_key) else {
            next_families.insert(family_key, curr);
            continue;
        };

        if prev_family.kind != curr.kind {
            diagnostics.push(Diagnostic {
                path: family_path,
                message: format!(
                    "family kind changed from {:?} to {:?}",
                    prev_family.kind, curr.kind
                ),
            });
            continue;
        }

        if !breaking && prev_family.cs_type_name != curr.cs_type_name {
            diagnostics.push(Diagnostic {
                path: format!("{family_path}.cs_type_name"),
                message: format!(
                    "cs_type_name changed from {:?} to {:?} without breaking_version = true",
                    prev_family.cs_type_name, curr.cs_type_name
                ),
            });
        }
        if !breaking && prev_family.global != curr.global {
            diagnostics.push(Diagnostic {
                path: format!("{family_path}.global"),
                message: format!(
                    "global changed from {} to {} without breaking_version = true",
                    prev_family.global, curr.global
                ),
            });
        }
        if !breaking && prev_family.constructor != curr.constructor {
            diagnostics.push(Diagnostic {
                path: format!("{family_path}.constructor"),
                message: format!(
                    "constructor changed from {:?} to {:?} without breaking_version = true",
                    prev_family.constructor, curr.constructor
                ),
            });
        }
        if !breaking && prev_family.validate_fn != curr.validate_fn {
            diagnostics.push(Diagnostic {
                path: format!("{family_path}.validate_fn"),
                message: format!(
                    "validate_fn changed from {:?} to {:?} without breaking_version = true",
                    prev_family.validate_fn, curr.validate_fn
                ),
            });
        }
        if !breaking && prev_family.union_tag != curr.union_tag {
            diagnostics.push(Diagnostic {
                path: format!("{family_path}.union_tag"),
                message: format!(
                    "union_tag changed from {:?} to {:?} without breaking_version = true",
                    prev_family.union_tag, curr.union_tag
                ),
            });
        }
        if !breaking && prev_family.cs_namespace != curr.cs_namespace {
            diagnostics.push(Diagnostic {
                path: format!("{family_path}.cs_namespace"),
                message: format!(
                    "cs_namespace changed from {:?} to {:?} without breaking_version = true",
                    prev_family.cs_namespace, curr.cs_namespace
                ),
            });
        }
        if !breaking && prev_family.domain_exception != curr.domain_exception {
            diagnostics.push(Diagnostic {
                path: format!("{family_path}.domain_exception"),
                message: format!(
                    "domain_exception changed from {:?} to {:?} without breaking_version = true",
                    prev_family.domain_exception, curr.domain_exception
                ),
            });
        }
        if !breaking && prev_family.rust_error_type != curr.rust_error_type {
            diagnostics.push(Diagnostic {
                path: format!("{family_path}.rust_error_type"),
                message: format!(
                    "rust_error_type changed from {:?} to {:?} without breaking_version = true",
                    prev_family.rust_error_type, curr.rust_error_type
                ),
            });
        }

        if curr.kind == FamilyKind::Document {
            if breaking {
                if prev_family.schema_version == curr.schema_version {
                    diagnostics.push(Diagnostic {
                        path: format!("{family_path}.version"),
                        message: "breaking_version = true on a document requires bumping `version`"
                            .to_string(),
                    });
                }
                if prev_family.schema == curr.schema {
                    diagnostics.push(Diagnostic {
                        path: format!("{family_path}.schema"),
                        message: "breaking_version = true on a document requires bumping `schema`"
                            .to_string(),
                    });
                }
            } else if prev_family.schema != curr.schema {
                diagnostics.push(Diagnostic {
                    path: format!("{family_path}.schema"),
                    message: format!(
                        "document schema changed from {:?} to {:?} without breaking_version = true",
                        prev_family.schema, curr.schema
                    ),
                });
            }
        }

        // Tombstones are permanent across versions.
        let mut all_reserved_slots: BTreeSet<u16> = prev_family
            .reserved_slots
            .union(&curr.reserved_slots)
            .copied()
            .collect();
        if breaking {
            for &prev_key in prev_family.slots.keys() {
                if !curr.slots.contains_key(&prev_key) {
                    all_reserved_slots.insert(prev_key);
                }
            }
        }

        let mut all_reserved_arms: BTreeSet<i32> = prev_family
            .reserved_arms
            .union(&curr.reserved_arms)
            .copied()
            .collect();
        if breaking {
            for &prev_key in prev_family.arms.keys() {
                if !curr.arms.contains_key(&prev_key) {
                    all_reserved_arms.insert(prev_key);
                }
            }
        }

        if !breaking && !prev_family.validate && curr.validate {
            diagnostics.push(Diagnostic {
                path: format!("{family_path}.validate"),
                message: "enabling `validate = true` requires `breaking_version = true`".to_string(),
            });
        }

        check_slots_evolution(
            &prev_family.slots,
            &curr.slots,
            &all_reserved_slots,
            breaking,
            &family_path,
            &mut diagnostics,
        );

        // Arm checks
        for &arm_key in curr.arms.keys() {
            if all_reserved_arms.contains(&arm_key) {
                diagnostics.push(Diagnostic {
                    path: format!("{family_path}.arm[{arm_key}]"),
                    message: format!("arm key {arm_key} is reserved and can never be reused"),
                });
            }
        }

        let mut updated = curr;
        updated.reserved_slots = all_reserved_slots;
        updated.reserved_arms = all_reserved_arms;

        for (&arm_key, prev_arm) in &prev_family.arms {
            let arm_path = format!("{family_path}.arm[{arm_key}]");
            let Some(curr_arm) = updated.arms.get_mut(&arm_key) else {
                if !breaking {
                    diagnostics.push(Diagnostic {
                        path: arm_path,
                        message: format!(
                            "committed union arm {arm_key} (`{}`) cannot be deleted or renumbered without breaking_version = true",
                            prev_arm.variant_name
                        ),
                    });
                }
                continue;
            };

            if prev_arm.variant_name != curr_arm.variant_name {
                diagnostics.push(Diagnostic {
                    path: arm_path.clone(),
                    message: format!(
                        "arm {arm_key} variant_name renamed from `{}` to `{}`",
                        prev_arm.variant_name, curr_arm.variant_name
                    ),
                });
            }
            if prev_arm.cs_type_name != curr_arm.cs_type_name {
                diagnostics.push(Diagnostic {
                    path: arm_path.clone(),
                    message: format!(
                        "arm {arm_key} (`{}`) cs_type_name changed from {:?} to {:?}",
                        curr_arm.variant_name, prev_arm.cs_type_name, curr_arm.cs_type_name
                    ),
                });
            }
            match (&prev_arm.payload, &mut curr_arm.payload) {
                (LockedArmPayload::Unit, LockedArmPayload::Unit) => {}
                (
                    LockedArmPayload::Record {
                        slots: p_slots,
                        reserved_slots: p_reserved,
                    },
                    LockedArmPayload::Record {
                        slots: c_slots,
                        reserved_slots: c_reserved,
                    },
                ) => {
                    let mut arm_reserved_slots: BTreeSet<u16> =
                        p_reserved.union(c_reserved).copied().collect();
                    if breaking {
                        for &prev_key in p_slots.keys() {
                            if !c_slots.contains_key(&prev_key) {
                                arm_reserved_slots.insert(prev_key);
                            }
                        }
                    }
                    check_slots_evolution(
                        p_slots,
                        c_slots,
                        &arm_reserved_slots,
                        breaking,
                        &arm_path,
                        &mut diagnostics,
                    );
                    *c_reserved = arm_reserved_slots;
                }
                _ => {
                    diagnostics.push(Diagnostic {
                        path: arm_path,
                        message: format!(
                            "arm {arm_key} (`{}`) payload shape changed between unit and record",
                            curr_arm.variant_name
                        ),
                    });
                }
            }
        }

        next_families.insert(family_key, updated);
    }

    if !diagnostics.is_empty() {
        return Err(diagnostics);
    }

    Ok(LockFile {
        lock_version: 1,
        package: ir.package.clone(),
        families: next_families,
    })
}
