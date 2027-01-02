use std::collections::BTreeMap;
use std::path::Path;
use std::process::Command;

use cultgen::ir::{
    ArmDef, ArmPayload, ConstructorMode, DefaultValue, DocumentDef, DomainBase, DomainDef,
    DomainRule, FactoryArmDef, FactoryCopyDef, FactoryDef, FactoryOnlyDef, FactoryParamDef,
    ListMode, RecordDef, Schema, SlotDef, TemplateDef, TemplateInstantiation, TypeRef, UnionDef,
};
use cultgen::loader::load_schema;
use cultgen::lock::{check_and_update_lock, initial_lock};
use cultgen::normalize_schema;

fn base_schema() -> Schema {
    Schema {
        package: "thing.contract".to_string(),
        cs_namespace: "GameCult.Thing.Contract".to_string(),
        domain_exception: "GameCult.Thing.Contract.ThingDomainException".to_string(),
        rust_error_type: "ThingDomainError".to_string(),
        cs_keys_class: None,
        list_mode: ListMode::Immutable,
        union_tag: "kind".to_string(),
        doc: Some("Thing contract schema".to_string()),
        domains: vec![
            DomainDef {
                name: "Seq".to_string(),
                base: DomainBase::I32,
                rules: vec![DomainRule::Min(1.0)],
                doc: Some("Positive command sequence".to_string()),
            },
            DomainDef {
                name: "FiniteF64".to_string(),
                base: DomainBase::F64,
                rules: vec![DomainRule::Finite],
                doc: Some("Finite float".to_string()),
            },
            DomainDef {
                name: "NonEmptyText".to_string(),
                base: DomainBase::String,
                rules: vec![DomainRule::NonEmpty],
                doc: None,
            },
        ],
        records: vec![
            RecordDef {
                name: "Bind".to_string(),
                slots: vec![SlotDef {
                    key: 0,
                    name: "path".to_string(),
                    ty: TypeRef::String,
                    default: None,
                    convenience_default: None,
                    type_name: None,
                    doc: Some("Binding path".to_string()),
                }],
                validate: false,
                validate_fn: None,
                cs_type_name: None,
                reserved_slots: vec![],
                breaking_version: false,
                doc: Some("Shared binding record".to_string()),
            },
            RecordDef {
                name: "SelectNode".to_string(),
                slots: vec![SlotDef {
                    key: 0,
                    name: "bind".to_string(),
                    ty: TypeRef::Ref("Bind".to_string()),
                    default: None,
                    convenience_default: None,
                    type_name: None,
                    doc: None,
                }],
                validate: false,
                validate_fn: None,
                cs_type_name: None,
                reserved_slots: vec![],
                breaking_version: false,
                doc: None,
            },
            RecordDef {
                name: "CommandInvocation".to_string(),
                slots: vec![
                    SlotDef {
                        key: 0,
                        name: "invocation_id".to_string(),
                        ty: TypeRef::String,
                        default: None,
                        convenience_default: None,
                        type_name: None,
                        doc: None,
                    },
                    SlotDef {
                        key: 1,
                        name: "seq".to_string(),
                        ty: TypeRef::Named("Seq".to_string()),
                        default: None,
                        convenience_default: None,
                        type_name: None,
                        doc: None,
                    },
                ],
                validate: false,
                validate_fn: None,
                cs_type_name: None,
                reserved_slots: vec![],
                breaking_version: false,
                doc: None,
            },
            RecordDef {
                name: "SingleArm".to_string(),
                slots: vec![SlotDef {
                    key: 0,
                    name: "label".to_string(),
                    ty: TypeRef::String,
                    default: None,
                    convenience_default: None,
                    type_name: None,
                    doc: None,
                }],
                validate: false,
                validate_fn: None,
                cs_type_name: None,
                reserved_slots: vec![],
                breaking_version: false,
                doc: None,
            },
        ],
        unions: vec![
            UnionDef {
                name: "Outcome".to_string(),
                arms: vec![
                    ArmDef {
                        key: 0,
                        variant_name: "Pending".to_string(),
                        payload: Some(ArmPayload::InlineStruct {
                            name: None,
                            slots: vec![SlotDef {
                                key: 0,
                                name: "message".to_string(),
                                ty: TypeRef::String,
                                default: None,
                                convenience_default: None,
                                type_name: None,
                                doc: None,
                            }],
                        }),
                        cs_type_name: Some("PendingOutcome".to_string()),
                        doc: Some("Pending arm".to_string()),
                    },
                    ArmDef {
                        key: -1,
                        variant_name: "Cancelled".to_string(),
                        payload: None,
                        cs_type_name: None,
                        doc: Some("Cancelled unit arm".to_string()),
                    },
                ],
                reserved_arms: vec![-99],
                breaking_version: false,
                doc: Some("Command outcome".to_string()),
            },
            UnionDef {
                name: "SingleUnion".to_string(),
                arms: vec![ArmDef {
                    key: 0,
                    variant_name: "Only".to_string(),
                    payload: Some(ArmPayload::Ref("SingleArm".to_string())),
                    cs_type_name: None,
                    doc: None,
                }],
                reserved_arms: vec![],
                breaking_version: false,
                doc: None,
            },
        ],
        templates: vec![TemplateDef {
            name: "Val".to_string(),
            params: vec!["T".to_string()],
            arms: vec![
                ArmDef {
                    key: 0,
                    variant_name: "Const".to_string(),
                    payload: Some(ArmPayload::InlineStruct {
                        name: None,
                        slots: vec![SlotDef {
                            key: 0,
                            name: "value".to_string(),
                            ty: TypeRef::Var("T".to_string()),
                            default: None,
                            convenience_default: None,
                            type_name: None,
                            doc: None,
                        }],
                    }),
                    cs_type_name: None,
                    doc: Some("Constant value".to_string()),
                },
                ArmDef {
                    key: 1,
                    variant_name: "Bind".to_string(),
                    payload: Some(ArmPayload::Ref("Bind".to_string())),
                    cs_type_name: None,
                    doc: Some("Bound value".to_string()),
                },
            ],
            cs_type_name_pattern: None,
            doc: Some("Template value union".to_string()),
        }],
        instantiations: vec![
            TemplateInstantiation {
                name: "FloatVal".to_string(),
                template: "Val".to_string(),
                args: vec![TypeRef::Named("FiniteF64".to_string())],
                cs_type_name_pattern: None,
                arm_cs_type_names: BTreeMap::new(),
                reserved_arms: vec![],
                breaking_version: false,
                doc: None,
            },
            TemplateInstantiation {
                name: "TextVal".to_string(),
                template: "Val".to_string(),
                args: vec![TypeRef::String],
                cs_type_name_pattern: None,
                arm_cs_type_names: BTreeMap::new(),
                reserved_arms: vec![],
                breaking_version: false,
                doc: None,
            },
        ],
        documents: vec![
            DocumentDef {
                name: "CommandResult".to_string(),
                type_id: "gamecult.thing.command_result".to_string(),
                schema: "gamecult.thing.command_result.v1".to_string(),
                version: "gamecult.thing.command_result.v1".to_string(),
                global: false,
                slots: vec![
                    SlotDef {
                        key: 0,
                        name: "invocation_id".to_string(),
                        ty: TypeRef::String,
                        default: None,
                        convenience_default: None,
                        type_name: None,
                        doc: None,
                    },
                    SlotDef {
                        key: 1,
                        name: "seq".to_string(),
                        ty: TypeRef::Named("Seq".to_string()),
                        default: None,
                        convenience_default: None,
                        type_name: None,
                        doc: None,
                    },
                    SlotDef {
                        key: 2,
                        name: "outcome".to_string(),
                        ty: TypeRef::Named("Outcome".to_string()),
                        default: None,
                        convenience_default: None,
                        type_name: None,
                        doc: None,
                    },
                ],
                validate: false,
                validate_fn: None,
                constructor: ConstructorMode::FactoryOnly(FactoryOnlyDef {
                    key_helper: Some("result_key".to_string()),
                    cs_keys_class: None,
                    factories: vec![
                        FactoryDef {
                            name: "pending".to_string(),
                            cs_name: "Pending".to_string(),
                            params: vec![
                                FactoryParamDef {
                                    name: "invocation".to_string(),
                                    ty: TypeRef::Ref("CommandInvocation".to_string()),
                                    copy_to: vec![FactoryCopyDef {
                                        slot: 0,
                                        field: "invocation_id".to_string(),
                                    }],
                                },
                                FactoryParamDef {
                                    name: "seq".to_string(),
                                    ty: TypeRef::Named("Seq".to_string()),
                                    copy_to: vec![],
                                },
                                FactoryParamDef {
                                    name: "message".to_string(),
                                    ty: TypeRef::String,
                                    copy_to: vec![],
                                },
                            ],
                            arm: FactoryArmDef {
                                slot: 2,
                                union: "Outcome".to_string(),
                                variant: "Pending".to_string(),
                                args: vec!["message".to_string()],
                            },
                            doc: Some("Pending factory".to_string()),
                        },
                        FactoryDef {
                            name: "cancelled".to_string(),
                            cs_name: "Cancelled".to_string(),
                            params: vec![
                                FactoryParamDef {
                                    name: "invocation".to_string(),
                                    ty: TypeRef::Ref("CommandInvocation".to_string()),
                                    copy_to: vec![FactoryCopyDef {
                                        slot: 0,
                                        field: "invocation_id".to_string(),
                                    }],
                                },
                                FactoryParamDef {
                                    name: "seq".to_string(),
                                    ty: TypeRef::Named("Seq".to_string()),
                                    copy_to: vec![],
                                },
                            ],
                            arm: FactoryArmDef {
                                slot: 2,
                                union: "Outcome".to_string(),
                                variant: "Cancelled".to_string(),
                                args: vec![],
                            },
                            doc: None,
                        },
                    ],
                }),
                reserved_slots: vec![],
                breaking_version: false,
                doc: Some("Command result document".to_string()),
            },
            DocumentDef {
                name: "SurfaceDocument".to_string(),
                type_id: "gamecult.thing.surface".to_string(),
                schema: "gamecult.thing.surface.v3".to_string(),
                version: "gamecult.thing.surface.v3".to_string(),
                global: false,
                slots: vec![
                    SlotDef {
                        key: 0,
                        name: "id".to_string(),
                        ty: TypeRef::String,
                        default: None,
                        convenience_default: None,
                        type_name: Some("System.String".to_string()),
                        doc: None,
                    },
                    SlotDef {
                        key: 1,
                        name: "value".to_string(),
                        ty: TypeRef::Named("FloatVal".to_string()),
                        default: None,
                        convenience_default: None,
                        type_name: None,
                        doc: None,
                    },
                ],
                validate: false,
                validate_fn: None,
                constructor: ConstructorMode::Standard,
                reserved_slots: vec![99],
                breaking_version: false,
                doc: None,
            },
        ],
    }
}

fn assert_fails_with(schema: &Schema, needle: &str) {
    let diags = normalize_schema(schema).expect_err("expected validation failure");
    let joined = diags
        .iter()
        .map(ToString::to_string)
        .collect::<Vec<_>>()
        .join("\n");
    assert!(
        joined.contains(needle),
        "expected diagnostic containing `{needle}`, got:\n{joined}"
    );
}

#[test]
fn base_schema_normalizes_templates_standalone_and_reused_bindings() {
    let ir = normalize_schema(&base_schema()).expect("base schema is valid");
    assert_eq!(ir.rust_error_type, "ThingDomainError");
    assert_eq!(ir.union_tag, "kind");

    // Inline template structs FloatValConst and TextValConst exist.
    let float_const = ir
        .records
        .iter()
        .find(|r| r.name == "FloatValConst")
        .expect("FloatValConst created");
    assert_eq!(float_const.slots[0].ty, TypeRef::Named("FiniteF64".to_string()));
    assert!(!float_const.used_standalone);

    let text_const = ir
        .records
        .iter()
        .find(|r| r.name == "TextValConst")
        .expect("TextValConst created");
    assert_eq!(text_const.slots[0].ty, TypeRef::String);

    // Bind is used standalone (SelectNode) AND across 2 unions (FloatVal, TextVal).
    let bind = ir.records.iter().find(|r| r.name == "Bind").unwrap();
    assert!(bind.used_standalone);
    assert_eq!(bind.used_in_arms.len(), 2);
    assert_eq!(bind.used_in_arms[0].cs_type_name, "FloatValBind");
    assert_eq!(bind.used_in_arms[1].cs_type_name, "TextValBind");

    // SingleArm is used in 1 union and not standalone -> keeps SingleArm C# class name.
    let single = ir.records.iter().find(|r| r.name == "SingleArm").unwrap();
    assert!(!single.used_standalone);
    assert_eq!(single.used_in_arms.len(), 1);
    assert_eq!(single.used_in_arms[0].cs_type_name, "SingleArm");

    // Single-use cs_type_name override on inline arm Outcome::Pending.
    let outcome = ir.unions.iter().find(|u| u.name == "Outcome").unwrap();
    assert_eq!(outcome.arms[0].cs_type_name.as_deref(), Some("PendingOutcome"));
    assert_eq!(outcome.arms[1].key, -1);
    assert_eq!(outcome.arms[1].cs_type_name, None);
}

#[test]
fn tarjan_scc_tags_boxed_in_rust_and_lazy_in_ts_accurately() {
    let mut s = base_schema();
    s.records.push(RecordDef {
        name: "WrapArm".to_string(),
        slots: vec![SlotDef {
            key: 0,
            name: "inner".to_string(),
            ty: TypeRef::Option(Box::new(TypeRef::Ref("Node".to_string()))),
            default: None,
            convenience_default: None,
            type_name: None,
            doc: None,
        }],
        validate: false,
        validate_fn: None,
        cs_type_name: None,
        reserved_slots: vec![],
        breaking_version: false,
        doc: None,
    });
    s.records.push(RecordDef {
        name: "BoxArm".to_string(),
        slots: vec![SlotDef {
            key: 0,
            name: "children".to_string(),
            ty: TypeRef::List(Box::new(TypeRef::Ref("Node".to_string()))),
            default: None,
            convenience_default: None,
            type_name: None,
            doc: None,
        }],
        validate: false,
        validate_fn: None,
        cs_type_name: None,
        reserved_slots: vec![],
        breaking_version: false,
        doc: None,
    });
    s.records.push(RecordDef {
        name: "SelfNode".to_string(),
        slots: vec![SlotDef {
            key: 0,
            name: "next".to_string(),
            ty: TypeRef::Option(Box::new(TypeRef::Ref("SelfNode".to_string()))),
            default: None,
            convenience_default: None,
            type_name: None,
            doc: None,
        }],
        validate: false,
        validate_fn: None,
        cs_type_name: None,
        reserved_slots: vec![],
        breaking_version: false,
        doc: None,
    });
    s.unions.push(UnionDef {
        name: "Node".to_string(),
        arms: vec![
            ArmDef {
                key: 0,
                variant_name: "Box".to_string(),
                payload: Some(ArmPayload::Ref("BoxArm".to_string())),
                cs_type_name: None,
                doc: None,
            },
            ArmDef {
                key: 1,
                variant_name: "Wrap".to_string(),
                payload: Some(ArmPayload::Ref("WrapArm".to_string())),
                cs_type_name: None,
                doc: None,
            },
        ],
        reserved_arms: vec![],
        breaking_version: false,
        doc: None,
    });

    let ir = normalize_schema(&s).expect("cyclic graph is valid");
    assert_eq!(
        ir.sccs,
        vec![
            vec!["BoxArm".to_string(), "Node".to_string(), "WrapArm".to_string()],
            vec!["SelfNode".to_string()],
        ]
    );

    let wrap = ir.records.iter().find(|r| r.name == "WrapArm").unwrap();
    assert!(wrap.slots[0].boxed_in_rust);
    assert!(wrap.slots[0].lazy_in_ts);

    let box_arm = ir.records.iter().find(|r| r.name == "BoxArm").unwrap();
    assert!(!box_arm.slots[0].boxed_in_rust);
    assert!(box_arm.slots[0].lazy_in_ts);

    let self_node = ir.records.iter().find(|r| r.name == "SelfNode").unwrap();
    assert!(self_node.slots[0].boxed_in_rust);
    assert!(self_node.slots[0].lazy_in_ts);

    let bind = ir.records.iter().find(|r| r.name == "Bind").unwrap();
    assert!(!bind.slots[0].boxed_in_rust);
    assert!(!bind.slots[0].lazy_in_ts);
}

#[test]
fn validator_catches_all_key_name_ref_u64_kind_and_cs_collisions() {
    // Bare u64 refusal in document, record, template, and factory param.
    let mut s = base_schema();
    s.documents[1].slots[0].ty = TypeRef::U64;
    assert_fails_with(&s, "document.SurfaceDocument.slot[0]: bare `u64` is forbidden");

    let mut s = base_schema();
    s.templates[0].arms[0].payload = Some(ArmPayload::InlineStruct {
        name: None,
        slots: vec![SlotDef {
            key: 0,
            name: "raw".to_string(),
            ty: TypeRef::U64,
            default: None,
            convenience_default: None,
            type_name: None,
            doc: None,
        }],
    });
    assert_fails_with(&s, "template.Val.arm[0].slot[0]: bare `u64` is forbidden");

    // Duplicate slot key & out of range slot key.
    let mut s = base_schema();
    s.documents[1].slots.push(SlotDef {
        key: 0,
        name: "dup".to_string(),
        ty: TypeRef::Bool,
        default: None,
        convenience_default: None,
        type_name: None,
        doc: None,
    });
    assert_fails_with(&s, "document.SurfaceDocument.slot[2]: duplicate slot key 0");

    let mut s = base_schema();
    s.records[0].slots[0].key = 65536;
    assert_fails_with(&s, "record.Bind.slot[0]: slot key 65536 is outside 0..=65535");

    // Duplicate negative arm key & out of range arm key.
    let mut s = base_schema();
    s.unions[0].arms.push(ArmDef {
        key: -1,
        variant_name: "DupNeg".to_string(),
        payload: None,
        cs_type_name: None,
        doc: None,
    });
    assert_fails_with(&s, "union.Outcome.arm[2]: duplicate arm key -1");

    let mut s = base_schema();
    s.unions[0].arms[1].key = i64::from(i32::MAX) + 1;
    assert_fails_with(&s, "outside Int32");

    // Duplicate variant name & duplicate top-level type name.
    let mut s = base_schema();
    s.unions[0].arms[1].variant_name = "Pending".to_string();
    assert_fails_with(&s, "duplicate variant_name `Pending`");

    let mut s = base_schema();
    s.records.push(RecordDef {
        name: "Outcome".to_string(),
        slots: vec![],
        validate: false,
        validate_fn: None,
        cs_type_name: None,
        reserved_slots: vec![],
        breaking_version: false,
        doc: None,
    });
    assert_fails_with(&s, "duplicate top-level name `Outcome`");

    // Unresolved reference & unknown template / parameter.
    let mut s = base_schema();
    s.documents[1].slots[0].ty = TypeRef::Named("MissingType".to_string());
    assert_fails_with(&s, "unresolved type or domain `MissingType`");

    let mut s = base_schema();
    s.records[0].slots[0].ty = TypeRef::Var("T".to_string());
    assert_fails_with(&s, "only allowed inside a template");

    let mut s = base_schema();
    s.instantiations[0].template = "NoSuchTpl".to_string();
    assert_fails_with(&s, "unknown template `NoSuchTpl`");

    // `kind` collision inside a template arm!
    let mut s = base_schema();
    s.templates[0].arms[0].payload = Some(ArmPayload::InlineStruct {
        name: None,
        slots: vec![SlotDef {
            key: 0,
            name: "kind".to_string(),
            ty: TypeRef::Var("T".to_string()),
            default: None,
            convenience_default: None,
            type_name: None,
            doc: None,
        }],
    });
    assert_fails_with(
        &s,
        "template.Val<FiniteF64>.arm[0].slot[0]: arm `Const` slot `kind` collides with union_tag `kind`",
    );

    // C# exported type collision across cs_namespace.
    let mut s = base_schema();
    s.unions[1].arms[0].cs_type_name = Some("SelectNode".to_string());
    assert_fails_with(&s, "C# exported type `SelectNode` in namespace `GameCult.Thing.Contract` collides");

    // Non-empty rust_error_type / domain_exception / doc checks.
    let mut s = base_schema();
    s.rust_error_type = "   ".to_string();
    assert_fails_with(&s, "schema.rust_error_type: rust_error_type must not be empty");

    let mut s = base_schema();
    s.domain_exception = "".to_string();
    assert_fails_with(&s, "schema.domain_exception: domain_exception must not be empty");

    let mut s = base_schema();
    s.documents[0].doc = Some("   ".to_string());
    assert_fails_with(&s, "document doc must not be blank");
}

#[test]
fn validator_catches_factory_only_misconfigurations() {
    // Missing copy_to source field.
    let mut s = base_schema();
    if let ConstructorMode::FactoryOnly(ref mut fo) = s.documents[0].constructor {
        fo.factories[0].params[0].copy_to[0].field = "missing_field".to_string();
    }
    assert_fails_with(&s, "copy_to source field `missing_field` does not exist on `CommandInvocation`");

    // copy_to type mismatch.
    let mut s = base_schema();
    if let ConstructorMode::FactoryOnly(ref mut fo) = s.documents[0].constructor {
        fo.factories[0].params[0].copy_to[0].field = "seq".to_string();
    }
    assert_fails_with(&s, "does not match target slot 0");

    // Arm args count mismatch.
    let mut s = base_schema();
    if let ConstructorMode::FactoryOnly(ref mut fo) = s.documents[0].constructor {
        fo.factories[0].arm.args.clear();
    }
    assert_fails_with(&s, "variant `Outcome::Pending` expects 1 arg(s), got 0");

    // Uncovered document slot.
    let mut s = base_schema();
    if let ConstructorMode::FactoryOnly(ref mut fo) = s.documents[0].constructor {
        fo.factories[1].params.pop();
    }
    assert_fails_with(&s, "factory `cancelled` does not cover document slot 1 (`seq`)");

    // Unused param.
    let mut s = base_schema();
    if let ConstructorMode::FactoryOnly(ref mut fo) = s.documents[0].constructor {
        fo.factories[1].params.push(FactoryParamDef {
            name: "extra".to_string(),
            ty: TypeRef::Bool,
            copy_to: vec![],
        });
    }
    assert_fails_with(&s, "unused factory param `extra`");

    // Bad key_helper ident.
    let mut s = base_schema();
    if let ConstructorMode::FactoryOnly(ref mut fo) = s.documents[0].constructor {
        fo.key_helper = Some("bad-helper!".to_string());
    }
    assert_fails_with(&s, "must be a valid identifier");
}

#[test]
fn lockfile_evolution_rules_allowed_forbidden_and_breaking_version() {
    let base = base_schema();
    let base_ir = normalize_schema(&base).unwrap();
    let lock = initial_lock(&base_ir);

    // Keys: document by type_id, standalone records/unions by package::Name.
    assert!(lock.families.contains_key("gamecult.thing.surface"));
    assert!(lock.families.contains_key("gamecult.thing.command_result"));
    assert!(lock.families.contains_key("thing.contract::Bind"));
    assert!(lock.families.contains_key("thing.contract::Outcome"));
    assert!(lock.families["thing.contract::Outcome"].reserved_arms.contains(&-99));

    // Allowed: trailing optional slot, trailing defaulted slot, new negative arm, doc update, version bump, domain loosening.
    let mut allowed = base.clone();
    allowed.documents[1].doc = Some("Updated doc".to_string());
    allowed.documents[1].version = "gamecult.thing.surface.v4".to_string();
    allowed.documents[1].slots.push(SlotDef {
        key: 2,
        name: "note".to_string(),
        ty: TypeRef::Option(Box::new(TypeRef::String)),
        default: None,
        convenience_default: None,
        type_name: None,
        doc: None,
    });
    allowed.documents[1].slots.push(SlotDef {
        key: 3,
        name: "tags".to_string(),
        ty: TypeRef::Option(Box::new(TypeRef::ImmutableArray(Box::new(TypeRef::String)))),
        default: Some(DefaultValue::Null),
        convenience_default: None,
        type_name: None,
        doc: None,
    });
    allowed.unions[0].arms.push(ArmDef {
        key: -42,
        variant_name: "TimedOut".to_string(),
        payload: None,
        cs_type_name: None,
        doc: None,
    });
    allowed.domains[0].rules = vec![DomainRule::Min(0.0)]; // loosened from Min(1.0)
    let allowed_ir = normalize_schema(&allowed).unwrap();
    let next_lock = check_and_update_lock(&allowed_ir, &lock).expect("compatible evolution");
    assert_eq!(
        next_lock.families["gamecult.thing.surface"].schema_version.as_deref(),
        Some("gamecult.thing.surface.v4")
    );

    let assert_lock_err = |mutated: Schema, needle: &str| {
        let ir = normalize_schema(&mutated).unwrap();
        let errs = check_and_update_lock(&ir, &next_lock).expect_err("expected lock failure");
        let joined = errs.iter().map(ToString::to_string).collect::<Vec<_>>().join("\n");
        assert!(joined.contains(needle), "expected `{needle}` in:\n{joined}");
    };

    // Forbidden: deleting active slot without breaking_version.
    let mut bad = allowed.clone();
    bad.documents[1].slots.pop();
    assert_lock_err(bad, "cannot be deleted or renumbered without breaking_version = true");

    // Forbidden: deleting active negative arm key (-42).
    let mut bad = allowed.clone();
    bad.unions[0].arms.pop();
    assert_lock_err(bad, "committed union arm -42 (`TimedOut`) cannot be deleted");

    // Forbidden: reusing reserved slot key (99) or reserved negative arm key (-99).
    let mut bad = allowed.clone();
    bad.documents[1].reserved_slots.clear();
    bad.documents[1].slots.push(SlotDef {
        key: 99,
        name: "reused".to_string(),
        ty: TypeRef::Option(Box::new(TypeRef::String)),
        default: Some(DefaultValue::Null),
        convenience_default: None,
        type_name: None,
        doc: None,
    });
    assert_lock_err(bad, "slot key 99 is reserved and can never be reused");

    let mut bad = allowed.clone();
    bad.unions[0].reserved_arms.clear();
    bad.unions[0].arms.push(ArmDef {
        key: -99,
        variant_name: "Ghost".to_string(),
        payload: None,
        cs_type_name: None,
        doc: None,
    });
    assert_lock_err(bad, "arm key -99 is reserved and can never be reused");

    // Forbidden: non-trailing slot insertion (gap key <= prev_max).
    let mut gap_base = base.clone();
    gap_base.records[0].slots[0].key = 2;
    let gap_lock = initial_lock(&normalize_schema(&gap_base).unwrap());
    let mut gap_insert = gap_base.clone();
    gap_insert.records[0].slots.push(SlotDef {
        key: 1,
        name: "before_two".to_string(),
        ty: TypeRef::Option(Box::new(TypeRef::String)),
        default: None,
        convenience_default: None,
        type_name: None,
        doc: None,
    });
    let errs = check_and_update_lock(&normalize_schema(&gap_insert).unwrap(), &gap_lock).unwrap_err();
    assert!(errs[0].message.contains("not trailing"));

    // Forbidden: trailing slot without Option or default.
    let mut bad = allowed.clone();
    bad.records[0].slots.push(SlotDef {
        key: 1,
        name: "required_trailing".to_string(),
        ty: TypeRef::String,
        default: None,
        convenience_default: None,
        type_name: None,
        doc: None,
    });
    assert_lock_err(bad, "must be optional or declare a default");

    // Forbidden: changing wire type, collection kind, nullability, default value, catalog type_name, variant_name, cs_type_name.
    let mut bad = allowed.clone();
    bad.documents[1].slots[0].ty = TypeRef::Bytes;
    assert_lock_err(bad, "wire type changed");

    let mut bad = allowed.clone();
    bad.documents[1].slots[3].ty = TypeRef::Option(Box::new(TypeRef::List(Box::new(TypeRef::String))));
    assert_lock_err(bad, "wire type changed");

    let mut bad = allowed.clone();
    bad.documents[1].slots[2].ty = TypeRef::String;
    assert_lock_err(bad, "nullability changed");

    let mut bad = allowed.clone();
    bad.documents[1].slots[3].default = None;
    assert_lock_err(bad, "default value changed");

    let mut bad = allowed.clone();
    bad.documents[1].slots[0].type_name = Some("Custom.Id".to_string());
    assert_lock_err(bad, "catalog type_name changed");

    let mut bad = allowed.clone();
    bad.unions[1].arms[0].variant_name = "RenamedOnly".to_string();
    assert_lock_err(bad, "variant_name renamed");

    let mut bad = allowed.clone();
    bad.unions[0].arms[0].cs_type_name = Some("OtherOutcome".to_string());
    assert_lock_err(bad, "cs_type_name changed");

    // Forbidden: removing a committed family.
    let mut bad = allowed.clone();
    bad.unions.pop();
    assert_lock_err(bad, "committed schema family `thing.contract::SingleUnion` was removed");

    // Forbidden: tightening domain bounds or enabling validate = true without breaking_version.
    let mut bad = allowed.clone();
    bad.domains[0].rules = vec![DomainRule::Min(2.0)]; // tightened 0 -> 2
    assert_lock_err(bad, "domain minimum bound tightened");

    let mut bad = allowed.clone();
    bad.documents[1].validate = true;
    assert_lock_err(bad, "enabling `validate = true` requires `breaking_version = true`");

    // breaking_version = true permits moving a changed field to a new key, bumping version, and enabling validate = true.
    let mut breaking = allowed.clone();
    breaking.documents[1].breaking_version = true;
    breaking.documents[1].validate = true;
    breaking.documents[1].slots.remove(2); // retire slot 2 (`note`)
    breaking.documents[1].slots.push(SlotDef {
        key: 4,
        name: "note_v5".to_string(),
        ty: TypeRef::I32,
        default: Some(DefaultValue::Int(0)),
        convenience_default: None,
        type_name: None,
        doc: None,
    });
    // Must bump version and schema when breaking_version = true on a document!
    assert_lock_err(breaking.clone(), "requires bumping `version`");

    breaking.documents[1].version = "gamecult.thing.surface.v5".to_string();
    assert_lock_err(breaking.clone(), "requires bumping `schema`");

    breaking.documents[1].schema = "gamecult.thing.surface.v5".to_string();
    breaking.unions[0].breaking_version = true;
    breaking.unions[0].arms.retain(|a| a.key != -42); // retire negative arm -42
    let v5_lock = check_and_update_lock(&normalize_schema(&breaking).unwrap(), &next_lock)
        .expect("breaking_version with version+schema bump succeeds");
    assert!(v5_lock.families["gamecult.thing.surface"].reserved_slots.contains(&2));
    assert!(v5_lock.families["thing.contract::Outcome"].reserved_arms.contains(&-42));

    // STILL forbids reusing slot 2 or negative arm -42 tombstones even with breaking_version = true!
    let mut reuse_tombstone = breaking.clone();
    reuse_tombstone.documents[1].version = "gamecult.thing.surface.v6".to_string();
    reuse_tombstone.documents[1].schema = "gamecult.thing.surface.v6".to_string();
    reuse_tombstone.documents[1].slots.push(SlotDef {
        key: 2,
        name: "resurrected".to_string(),
        ty: TypeRef::String,
        default: None,
        convenience_default: None,
        type_name: None,
        doc: None,
    });
    reuse_tombstone.unions[0].arms.push(ArmDef {
        key: -42,
        variant_name: "ResurrectedArm".to_string(),
        payload: None,
        cs_type_name: None,
        doc: None,
    });
    let errs = check_and_update_lock(&normalize_schema(&reuse_tombstone).unwrap(), &v5_lock).unwrap_err();
    assert!(errs.iter().any(|e| e.message.contains("slot key 2 is reserved")));
    assert!(errs.iter().any(|e| e.message.contains("arm key -42 is reserved")));
}

#[test]
fn soul_cut1_findings_regressions() {
    // 1. Arm payload slot tombstones persist across breaking_version = true and forbid reuse.
    let mut arm_base = base_schema();
    arm_base.unions[1].arms[0].payload = Some(ArmPayload::InlineStruct {
        name: None,
        slots: vec![
            SlotDef {
                key: 0,
                name: "message".to_string(),
                ty: TypeRef::String,
                default: None,
                convenience_default: None,
                type_name: None,
                doc: None,
            },
            SlotDef {
                key: 1,
                name: "detail".to_string(),
                ty: TypeRef::Option(Box::new(TypeRef::String)),
                default: None,
                convenience_default: None,
                type_name: None,
                doc: None,
            },
        ],
    });
    let lock0 = initial_lock(&normalize_schema(&arm_base).unwrap());

    let mut arm_retire = arm_base.clone();
    arm_retire.unions[1].breaking_version = true;
    arm_retire.unions[1].arms[0].payload = Some(ArmPayload::InlineStruct {
        name: None,
        slots: vec![SlotDef {
            key: 0,
            name: "message".to_string(),
            ty: TypeRef::String,
            default: None,
            convenience_default: None,
            type_name: None,
            doc: None,
        }],
    });
    let lock1 = check_and_update_lock(&normalize_schema(&arm_retire).unwrap(), &lock0).unwrap();

    let mut arm_reuse = arm_retire.clone();
    arm_reuse.unions[1].arms[0].payload = Some(ArmPayload::InlineStruct {
        name: None,
        slots: vec![
            SlotDef {
                key: 0,
                name: "message".to_string(),
                ty: TypeRef::String,
                default: None,
                convenience_default: None,
                type_name: None,
                doc: None,
            },
            SlotDef {
                key: 1,
                name: "reused_detail".to_string(),
                ty: TypeRef::Option(Box::new(TypeRef::String)),
                default: None,
                convenience_default: None,
                type_name: None,
                doc: None,
            },
        ],
    });
    let errs = check_and_update_lock(&normalize_schema(&arm_reuse).unwrap(), &lock1).unwrap_err();
    assert!(
        errs.iter().any(|e| e.message.contains("slot key 1 is reserved")),
        "expected arm payload tombstone refusal, got: {errs:?}"
    );

    // 2. Complete slot.default validation.
    let mut bad = base_schema();
    bad.documents[1].slots[0].default = Some(DefaultValue::Null);
    assert_fails_with(&bad, "default Null is only allowed on Option<T> slots");

    let mut bad = base_schema();
    bad.records[2].slots[1].default = Some(DefaultValue::String("oops".to_string()));
    assert_fails_with(&bad, "does not match domain `Seq`");

    let mut bad = base_schema();
    bad.records[2].slots[1].default = Some(DefaultValue::Int(0));
    assert_fails_with(&bad, "violates domain `Seq` Min(1)");

    let mut bad = base_schema();
    bad.documents[1].slots.push(SlotDef {
        key: 2,
        name: "nan_slot".to_string(),
        ty: TypeRef::F64,
        default: Some(DefaultValue::Float(f64::NAN)),
        convenience_default: None,
        type_name: None,
        doc: None,
    });
    assert_fails_with(&bad, "float default value must be finite");

    let mut bad = base_schema();
    bad.documents[1].slots.push(SlotDef {
        key: 2,
        name: "inf_slot".to_string(),
        ty: TypeRef::Option(Box::new(TypeRef::F64)),
        default: Some(DefaultValue::Float(f64::INFINITY)),
        convenience_default: None,
        type_name: None,
        doc: None,
    });
    assert_fails_with(&bad, "float default value must be finite");

    let mut bad = base_schema();
    bad.documents[1].slots.push(SlotDef {
        key: 2,
        name: "bad_variant".to_string(),
        ty: TypeRef::Named("Outcome".to_string()),
        default: None,
        convenience_default: Some(DefaultValue::Variant {
            variant: "Pending".to_string(), // non-unit!
        }),
        type_name: None,
        doc: None,
    });
    assert_fails_with(&bad, "is not a unit arm");

    let mut bad = base_schema();
    bad.documents[1].slots.push(SlotDef {
        key: 2,
        name: "missing_variant".to_string(),
        ty: TypeRef::Named("Outcome".to_string()),
        default: None,
        convenience_default: Some(DefaultValue::Variant {
            variant: "Nope".to_string(),
        }),
        type_name: None,
        doc: None,
    });
    assert_fails_with(&bad, "does not exist on union `Outcome`");

    let mut bad_wire_variant = base_schema();
    bad_wire_variant.documents[1].slots.push(SlotDef {
        key: 2,
        name: "unit_outcome".to_string(),
        ty: TypeRef::Named("Outcome".to_string()),
        default: Some(DefaultValue::Variant {
            variant: "Cancelled".to_string(),
        }),
        convenience_default: None,
        type_name: None,
        doc: None,
    });
    assert_fails_with(&bad_wire_variant, "convenience_default for C# constructor overloads");

    let mut bad_wire_list = base_schema();
    bad_wire_list.documents[1].slots.push(SlotDef {
        key: 2,
        name: "items".to_string(),
        ty: TypeRef::List(Box::new(TypeRef::String)),
        default: Some(DefaultValue::EmptyList),
        convenience_default: None,
        type_name: None,
        doc: None,
    });
    assert_fails_with(&bad_wire_list, "convenience_default for C# constructor overloads");

    let mut bad_wire_bytes = base_schema();
    bad_wire_bytes.documents[1].slots.push(SlotDef {
        key: 2,
        name: "payload".to_string(),
        ty: TypeRef::Bytes,
        default: Some(DefaultValue::EmptyBytes),
        convenience_default: None,
        type_name: None,
        doc: None,
    });
    assert_fails_with(&bad_wire_bytes, "convenience_default for C# constructor overloads");

    let mut bad_opt_non_null = base_schema();
    bad_opt_non_null.documents[1].slots.push(SlotDef {
        key: 2,
        name: "opt_seq".to_string(),
        ty: TypeRef::Option(Box::new(TypeRef::Named("Seq".to_string()))),
        default: Some(DefaultValue::Int(1)),
        convenience_default: None,
        type_name: None,
        doc: None,
    });
    assert_fails_with(&bad_opt_non_null, "only supports Null");

    let mut bad_non_trailing = base_schema();
    bad_non_trailing.documents[1].slots.push(SlotDef {
        key: 2,
        name: "retries".to_string(),
        ty: TypeRef::I32,
        default: Some(DefaultValue::Int(1)),
        convenience_default: None,
        type_name: None,
        doc: None,
    });
    bad_non_trailing.documents[1].slots.push(SlotDef {
        key: 3,
        name: "after_default".to_string(),
        ty: TypeRef::String,
        default: None,
        convenience_default: None,
        type_name: None,
        doc: None,
    });
    assert_fails_with(&bad_non_trailing, "must be trailing");

    let mut bad_factory_only_default = base_schema();
    bad_factory_only_default.documents[0].slots[1].default = Some(DefaultValue::Int(1));
    assert_fails_with(&bad_factory_only_default, "not supported on FactoryOnly document");

    let mut ok_defaults = base_schema();
    ok_defaults.documents[1].slots.push(SlotDef {
        key: 2,
        name: "opt_seq".to_string(),
        ty: TypeRef::Option(Box::new(TypeRef::Named("Seq".to_string()))),
        default: None,
        convenience_default: Some(DefaultValue::Int(1)),
        type_name: None,
        doc: None,
    });
    ok_defaults.documents[1].slots.push(SlotDef {
        key: 3,
        name: "unit_outcome".to_string(),
        ty: TypeRef::Named("Outcome".to_string()),
        default: None,
        convenience_default: Some(DefaultValue::Variant {
            variant: "Cancelled".to_string(),
        }),
        type_name: None,
        doc: None,
    });
    ok_defaults.documents[1].slots.push(SlotDef {
        key: 4,
        name: "opt_null".to_string(),
        ty: TypeRef::Option(Box::new(TypeRef::Named("Seq".to_string()))),
        default: Some(DefaultValue::Null),
        convenience_default: None,
        type_name: None,
        doc: None,
    });
    normalize_schema(&ok_defaults).expect("valid defaults pass");

    // 3, 4, 5. Lock slot name rename, doc.schema change, and standalone record cs_type_name change.
    let base = base_schema();
    let base_lock = initial_lock(&normalize_schema(&base).unwrap());

    let mut renamed_slot = base.clone();
    renamed_slot.documents[1].slots[0].name = "surface_id".to_string();
    let errs = check_and_update_lock(&normalize_schema(&renamed_slot).unwrap(), &base_lock).unwrap_err();
    assert!(errs.iter().any(|e| e.message.contains("slot 0 name changed")));

    let mut changed_doc_schema = base.clone();
    changed_doc_schema.documents[1].schema = "gamecult.thing.surface.v99".to_string();
    let errs = check_and_update_lock(&normalize_schema(&changed_doc_schema).unwrap(), &base_lock).unwrap_err();
    assert!(errs.iter().any(|e| e.message.contains("document schema changed")));

    let mut changed_cs_name = base.clone();
    changed_cs_name.records[0].cs_type_name = Some("BindV2".to_string());
    let errs = check_and_update_lock(&normalize_schema(&changed_cs_name).unwrap(), &base_lock).unwrap_err();
    assert!(errs.iter().any(|e| e.message.contains("cs_type_name changed")));

    // 6. Inline arm struct name collisions across ALL top-level namespaces (even with arm_cs_type_names override).
    let mut inline_collides_doc = base_schema();
    inline_collides_doc.documents.push(DocumentDef {
        name: "FloatValConst".to_string(),
        type_id: "thing.float_val_const".to_string(),
        schema: "thing.float_val_const.v1".to_string(),
        version: "thing.float_val_const.v1".to_string(),
        global: false,
        slots: vec![],
        validate: false,
        validate_fn: None,
        constructor: ConstructorMode::Standard,
        reserved_slots: vec![],
        breaking_version: false,
        doc: None,
    });
    inline_collides_doc.instantiations[0]
        .arm_cs_type_names
        .insert("Const".to_string(), "FloatValConstArm".to_string());
    assert_fails_with(&inline_collides_doc, "collides with `document.FloatValConst`");

    let mut inline_collides_domain = base_schema();
    inline_collides_domain.domains.push(DomainDef {
        name: "FloatValConst".to_string(),
        base: DomainBase::I32,
        rules: vec![],
        doc: None,
    });
    assert_fails_with(&inline_collides_domain, "collides with `domain.FloatValConst`");

    // 7. Invalid cs_type_name_pattern and identifiers.
    let mut bad = base_schema();
    bad.templates[0].cs_type_name_pattern = Some("bad pattern-{Variant}".to_string());
    assert_fails_with(&bad, "must expand to a valid identifier");

    let mut bad = base_schema();
    bad.templates[0].cs_type_name_pattern = Some("{Unknown}{Variant}".to_string());
    assert_fails_with(&bad, "must expand to a valid identifier");

    let mut bad = base_schema();
    bad.records[0].slots[0].name = "bad-slot".to_string();
    assert_fails_with(&bad, "slot name `bad-slot` must be a valid identifier");

    let mut bad = base_schema();
    bad.records[0].cs_type_name = Some("Bad Class".to_string());
    assert_fails_with(&bad, "record cs_type_name `Bad Class` must be a valid identifier");

    // 8. Case-insensitive union_tag collision ("Kind" catches "kind" and "_kind", and "my_tag" catches "myTag").
    let mut bad = base_schema();
    bad.union_tag = "Kind".to_string();
    bad.templates[0].arms[0].payload = Some(ArmPayload::InlineStruct {
        name: None,
        slots: vec![SlotDef {
            key: 0,
            name: "_kind".to_string(),
            ty: TypeRef::Var("T".to_string()),
            default: None,
            convenience_default: None,
            type_name: None,
            doc: None,
        }],
    });
    assert_fails_with(&bad, "collides with union_tag `Kind`");

    let mut bad = base_schema();
    bad.union_tag = "my_tag".to_string();
    bad.templates[0].arms[0].payload = Some(ArmPayload::InlineStruct {
        name: None,
        slots: vec![SlotDef {
            key: 0,
            name: "myTag".to_string(),
            ty: TypeRef::Var("T".to_string()),
            default: None,
            convenience_default: None,
            type_name: None,
            doc: None,
        }],
    });
    assert_fails_with(&bad, "collides with union_tag `my_tag`");

    // 9. UTF-8 BOM stripped in RON loader.
    let dir = tempfile_dir("cultgen_bom_test");
    let bom_ron = dir.join("bom.cult.ron");
    let ron_body = "\u{feff}Schema(\n  package: \"bom.pkg\",\n  cs_namespace: \"GameCult.Bom\",\n  domain_exception: \"GameCult.Bom.BomException\",\n)\n";
    std::fs::write(&bom_ron, ron_body.as_bytes()).unwrap();
    let parsed = load_schema(&bom_ron).expect("UTF-8 BOM parses cleanly");
    assert_eq!(parsed.package, "bom.pkg");
    let _ = std::fs::remove_dir_all(&dir);
}

#[test]
fn ron_loader_reports_file_line_col_and_cli_runs_ir_lock_check() {
    let dir = tempfile_dir("cultgen_cli_test");
    let bad_ron = dir.join("bad.cult.ron");
    std::fs::write(&bad_ron, "Schema(\n  package: \"x\",\n  cs_namespace: 123,\n)").unwrap();
    let err = load_schema(&bad_ron).unwrap_err();
    let loc = err.location();
    assert!(loc.contains("bad.cult.ron:3:"), "expected line:col in `{loc}`");

    let valid_ron = dir.join("valid.cult.ron");
    std::fs::write(
        &valid_ron,
        r#"Schema(
  package: "demo.pkg",
  cs_namespace: "GameCult.Demo",
  domain_exception: "GameCult.Demo.DemoDomainException",
  rust_error_type: "DemoDomainError",
  list_mode: Immutable,
  doc: Some("Demo contract"),
  domains: [
    (name: "Seq", base: I32, rules: [Min(1.0)], doc: Some("Seq >= 1")),
  ],
  records: [
    (name: "Bind", slots: [(key: 0, name: "path", ty: String)], doc: Some("Bind")),
  ],
  unions: [],
  templates: [
    (name: "Val", params: ["T"], arms: [
      (key: 0, variant_name: "Const", payload: Some(InlineStruct(slots: [(key: 0, name: "value", ty: Var("T"))]))),
      (key: 1, variant_name: "Bind", payload: Some(Ref("Bind"))),
      (key: -1, variant_name: "Unset"),
    ]),
  ],
  instantiations: [
    (name: "FloatVal", template: "Val", args: [F64]),
  ],
  documents: [
    (
      name: "Item",
      type_id: "demo.item",
      schema: "demo.item.v1",
      version: "demo.item.v1",
      slots: [
        (key: 0, name: "seq", ty: Named("Seq")),
        (key: 1, name: "val", ty: Named("FloatVal")),
      ],
    ),
  ],
)
"#,
    )
    .unwrap();

    let exe = env!("CARGO_BIN_EXE_cultgen");
    let ir_out = Command::new(exe)
        .args(["ir", valid_ron.to_str().unwrap()])
        .output()
        .unwrap();
    assert!(ir_out.status.success(), "stderr: {}", String::from_utf8_lossy(&ir_out.stderr));
    let ir_json = String::from_utf8(ir_out.stdout).unwrap();
    assert!(ir_json.contains("FloatValConst"));
    assert!(ir_json.contains("\"rust_error_type\": \"DemoDomainError\""));

    let lock_path = dir.join("demo.lock");
    let lock_out = Command::new(exe)
        .args(["lock", valid_ron.to_str().unwrap(), "--lock", lock_path.to_str().unwrap(), "--update"])
        .output()
        .unwrap();
    assert!(lock_out.status.success(), "stderr: {}", String::from_utf8_lossy(&lock_out.stderr));
    assert!(lock_path.exists());

    let check_out = Command::new(exe)
        .args(["check", valid_ron.to_str().unwrap(), "--lock", lock_path.to_str().unwrap()])
        .output()
        .unwrap();
    assert!(check_out.status.success(), "stderr: {}", String::from_utf8_lossy(&check_out.stderr));

    // Drift on RON file fails `cultgen check`.
    let drifted = std::fs::read_to_string(&valid_ron).unwrap().replace("key: 1, name: \"val\"", "key: 2, name: \"val\"");
    std::fs::write(&valid_ron, drifted).unwrap();
    let check_fail = Command::new(exe)
        .args(["check", valid_ron.to_str().unwrap(), "--lock", lock_path.to_str().unwrap()])
        .output()
        .unwrap();
    assert!(!check_fail.status.success());
    let stderr = String::from_utf8_lossy(&check_fail.stderr);
    assert!(stderr.contains("cannot be deleted or renumbered"), "stderr: {stderr}");

    let _ = std::fs::remove_dir_all(&dir);
}

#[test]
fn cli_emit_and_check_detect_one_byte_drift_missing_and_extra_files() {
    let dir = tempfile_dir("cultgen_emit_check_test");
    let schema_ron = dir.join("schema.cult.ron");
    std::fs::write(
        &schema_ron,
        r#"Schema(
  package: "demo.pkg",
  cs_namespace: "GameCult.Demo",
  domain_exception: "GameCult.Demo.DemoDomainException",
  rust_error_type: "DemoDomainError",
  domains: [
    (name: "Seq", base: I32, rules: [Min(1.0)], doc: Some("Seq >= 1")),
  ],
  records: [
    (name: "Bind", slots: [(key: 0, name: "path", ty: String)]),
  ],
  documents: [
    (
      name: "Item",
      type_id: "demo.item",
      schema: "demo.item.v1",
      version: "demo.item.v1",
      slots: [
        (key: 0, name: "seq", ty: Named("Seq")),
        (key: 1, name: "bind", ty: Ref("Bind")),
      ],
    ),
  ],
)
"#,
    )
    .unwrap();

    let lock_path = dir.join("schema.lock");
    let rs_dir = dir.join("rs");
    let cs_dir = dir.join("cs");
    let ts_dir = dir.join("ts");
    let parity_dir = dir.join("parity");
    let exe = env!("CARGO_BIN_EXE_cultgen");

    let out = Command::new(exe)
        .args(["lock", schema_ron.to_str().unwrap(), "--lock", lock_path.to_str().unwrap(), "--update"])
        .output()
        .unwrap();
    assert!(out.status.success(), "{}", String::from_utf8_lossy(&out.stderr));

    let emit_args = [
        "emit",
        schema_ron.to_str().unwrap(),
        "--lock",
        lock_path.to_str().unwrap(),
        "--rs",
        rs_dir.to_str().unwrap(),
        "--cs",
        cs_dir.to_str().unwrap(),
        "--ts",
        ts_dir.to_str().unwrap(),
        "--parity",
        parity_dir.to_str().unwrap(),
        "--ts-cultcache-import",
        "@gamecult/cultcache-ts",
    ];
    let out = Command::new(exe).args(emit_args).output().unwrap();
    assert!(out.status.success(), "{}", String::from_utf8_lossy(&out.stderr));

    let check_args = [
        "check",
        schema_ron.to_str().unwrap(),
        "--lock",
        lock_path.to_str().unwrap(),
        "--rs",
        rs_dir.to_str().unwrap(),
        "--cs",
        cs_dir.to_str().unwrap(),
        "--ts",
        ts_dir.to_str().unwrap(),
        "--parity",
        parity_dir.to_str().unwrap(),
        "--ts-cultcache-import",
        "@gamecult/cultcache-ts",
    ];
    let out = Command::new(exe).args(check_args).output().unwrap();
    assert!(out.status.success(), "{}", String::from_utf8_lossy(&out.stderr));

    // Flip 1 byte in each target output and verify `cultgen check` fails naming that exact file.
    for target_file in [
        rs_dir.join("types.rs"),
        cs_dir.join("Types.g.cs"),
        ts_dir.join("codecs.ts"),
        parity_dir.join("type-names.txt"),
        parity_dir.join("catalog-members.tsv"),
    ] {
        let orig = std::fs::read(&target_file).unwrap();
        let mut flipped = orig.clone();
        flipped[0] ^= 0x01;
        std::fs::write(&target_file, &flipped).unwrap();

        let fail = Command::new(exe).args(check_args).output().unwrap();
        assert!(!fail.status.success(), "expected drift failure for {}", target_file.display());
        let stderr = String::from_utf8_lossy(&fail.stderr);
        assert!(
            stderr.contains(target_file.to_str().unwrap()) && stderr.contains("1-byte drift"),
            "stderr for {}: {stderr}",
            target_file.display()
        );
        std::fs::write(&target_file, &orig).unwrap();
    }

    // Extra file detection
    let extra = ts_dir.join("stale.ts");
    std::fs::write(&extra, "// stale\n").unwrap();
    let fail = Command::new(exe).args(check_args).output().unwrap();
    assert!(!fail.status.success());
    let stderr = String::from_utf8_lossy(&fail.stderr);
    assert!(stderr.contains("stale.ts") && stderr.contains("unexpected extra file"), "stderr: {stderr}");
    std::fs::remove_file(&extra).unwrap();

    // Missing file detection
    let missing = parity_dir.join("type-names.txt");
    let saved = std::fs::read(&missing).unwrap();
    std::fs::remove_file(&missing).unwrap();
    let fail = Command::new(exe).args(check_args).output().unwrap();
    assert!(!fail.status.success());
    let stderr = String::from_utf8_lossy(&fail.stderr);
    assert!(stderr.contains("type-names.txt") && stderr.contains("missing generated"), "stderr: {stderr}");
    std::fs::write(&missing, &saved).unwrap();

    let _ = std::fs::remove_dir_all(&dir);
}

#[test]
fn emitters_handle_wire_defaults_validated_factory_only_list_bytes_and_cs_keys_class() {
    let mut schema = base_schema();
    schema.cs_keys_class = Some("ThingKeys".to_string());
    // CommandResult: make it FactoryOnly + validate = true to verify H2 in Rust & C#.
    schema.documents[0].validate = true;
    // SurfaceDocument: test non-zero scalar wire defaults, convenience_default overload, Option<List<String>>, List<Bytes>.
    schema.records[2].validate = true;
    schema.documents[1].slots.push(SlotDef {
        key: 2,
        name: "opt_tags".to_string(),
        ty: TypeRef::Option(Box::new(TypeRef::List(Box::new(TypeRef::String)))),
        default: None,
        convenience_default: None,
        type_name: None,
        doc: None,
    });
    schema.documents[1].slots.push(SlotDef {
        key: 3,
        name: "chunks".to_string(),
        ty: TypeRef::List(Box::new(TypeRef::Bytes)),
        default: None,
        convenience_default: Some(DefaultValue::EmptyList),
        type_name: None,
        doc: None,
    });
    schema.documents[1].slots.push(SlotDef {
        key: 4,
        name: "retries".to_string(),
        ty: TypeRef::I32,
        default: Some(DefaultValue::Int(42)),
        convenience_default: None,
        type_name: None,
        doc: None,
    });
    schema.documents[1].slots.push(SlotDef {
        key: 5,
        name: "tag_label".to_string(),
        ty: TypeRef::String,
        default: Some(DefaultValue::String("anon".to_string())),
        convenience_default: None,
        type_name: None,
        doc: None,
    });
    schema.documents[1].slots.push(SlotDef {
        key: 6,
        name: "min_seq".to_string(),
        ty: TypeRef::Named("Seq".to_string()),
        default: Some(DefaultValue::Int(7)),
        convenience_default: None,
        type_name: None,
        doc: None,
    });

    let ir = normalize_schema(&schema).expect("normalized");
    let rs_files: BTreeMap<String, String> = cultgen::emit::rs::emit_rs(&ir)
        .into_iter()
        .map(|f| (f.rel_path, f.content))
        .collect();
    let cs_files: BTreeMap<String, String> = cultgen::emit::cs::emit_cs(&ir)
        .into_iter()
        .map(|f| (f.rel_path, f.content))
        .collect();

    let docs_rs = &rs_files["documents.rs"];
    assert!(docs_rs.contains("Vec<::cultcache_rs::BinBytes>"));
    assert!(docs_rs.contains("default = \"__default_surface_document_retries\""));
    assert!(docs_rs.contains("fn __default_surface_document_retries() -> i32 {\n    42\n}"));
    assert!(docs_rs.contains("default = \"__default_surface_document_tag_label\""));
    assert!(docs_rs.contains("default = \"__default_surface_document_min_seq\""));
    assert!(docs_rs.contains("pub fn pending(") && docs_rs.contains("-> ::std::result::Result<Self, super::domain::ThingDomainError>"));
    assert!(docs_rs.contains("Self::validate(Self {"));

    let docs_cs = &cs_files["Documents.g.cs"];
    assert!(docs_cs.contains("public string RecordKey => ThingKeys.ResultKey(InvocationId, Seq);"));
    // H3: Option<List<String>> uses C# 8 pattern binding `{ } __l_...`
    assert!(docs_cs.contains("optTags is { } __l_optTags ?"));
    // H1: [SerializationConstructor] emits compile-time wire defaults only on retries/tagLabel/minSeq, NOT chunks (convenience_default only)
    assert!(docs_cs.contains("List<ReadOnlyMemory<byte>> chunks, int retries = 42, string tagLabel = \"anon\", int minSeq = 7)"));
    assert!(docs_cs.contains("public SurfaceDocument(string id, FloatVal value, List<string>? optTags) : this(id, value, optTags, new List<ReadOnlyMemory<byte>>(), 42, \"anon\", 7) { }"));
    // H2: FactoryOnly + validate = true: private ctor does NOT call Validate(), factory and OnAfterDeserialize do.
    let cmd_section_start = docs_cs.find("public sealed partial class CommandResult").unwrap();
    let cmd_section = &docs_cs[cmd_section_start..];
    assert!(cmd_section.contains("var __result = new CommandResult("));
    assert!(cmd_section.contains("__result.Validate();"));
    let ctor_start = cmd_section.find("[SerializationConstructor]").unwrap();
    let ctor_end = cmd_section[ctor_start..].find("public static CommandResult").unwrap() + ctor_start;
    assert!(!cmd_section[ctor_start..ctor_end].contains("Validate();"), "private FactoryOnly ctor must not call Validate()");
    // M2: validate = true record WITHOUT non-optional bytes must NOT emit empty IMessagePackSerializationCallbackReceiver
    let types_cs = &cs_files["Types.g.cs"];
    let arg_start = types_cs.find("public sealed partial class CommandInvocation").unwrap();
    let arg_end = types_cs[arg_start..].find("public sealed partial class").map(|i| arg_start + i).unwrap_or(types_cs.len());
    assert!(!types_cs[arg_start..arg_end].contains("IMessagePackSerializationCallbackReceiver"));
}

#[test]
fn cut0_gaps_g1_g3_g4_g5_g9_behavior_and_evolution() {
    let mut schema = base_schema();
    schema.domains.push(DomainDef {
        name: "Channel".to_string(),
        base: DomainBase::Channel,
        rules: vec![],
        doc: None,
    });
    schema.domains.push(DomainDef {
        name: "FontAxis".to_string(),
        base: DomainBase::String,
        rules: vec![DomainRule::PrintableAsciiLen { min: 4, max: 4 }],
        doc: None,
    });
    schema.records.push(RecordDef {
        name: "Rgba".to_string(),
        slots: vec![
            SlotDef {
                key: 0,
                name: "r".to_string(),
                ty: TypeRef::Named("Channel".to_string()),
                default: None,
                convenience_default: None,
                type_name: None,
                doc: None,
            },
            SlotDef {
                key: 1,
                name: "a".to_string(),
                ty: TypeRef::Named("Channel".to_string()),
                default: None,
                convenience_default: None,
                type_name: None,
                doc: None,
            },
        ],
        validate: false,
        validate_fn: None,
        cs_type_name: None,
        reserved_slots: vec![],
        breaking_version: false,
        doc: None,
    });
    schema.records.push(RecordDef {
        name: "PointF64".to_string(),
        slots: vec![SlotDef {
            key: 0,
            name: "x".to_string(),
            ty: TypeRef::Named("FiniteF64".to_string()),
            default: None,
            convenience_default: None,
            type_name: None,
            doc: None,
        }],
        validate: false,
        validate_fn: None,
        cs_type_name: None,
        reserved_slots: vec![],
        breaking_version: false,
        doc: None,
    });
    schema.unions.push(UnionDef {
        name: "HitMode".to_string(),
        arms: vec![
            ArmDef {
                key: 0,
                variant_name: "None".to_string(),
                payload: None,
                cs_type_name: None,
                doc: None,
            },
            ArmDef {
                key: 1,
                variant_name: "DropTarget".to_string(),
                payload: None,
                cs_type_name: None,
                doc: None,
            },
        ],
        reserved_arms: vec![],
        breaking_version: false,
        doc: None,
    });
    schema.unions.push(UnionDef {
        name: "FillPaint".to_string(),
        arms: vec![ArmDef {
            key: 0,
            variant_name: "Gradient".to_string(),
            payload: Some(ArmPayload::InlineStruct {
                name: None,
                slots: vec![
                    SlotDef {
                        key: 0,
                        name: "color".to_string(),
                        ty: TypeRef::Named("Rgba".to_string()),
                        default: None,
                        convenience_default: None,
                        type_name: None,
                        doc: None,
                    },
                    SlotDef {
                        key: 1,
                        name: "weight".to_string(),
                        ty: TypeRef::Named("FloatVal".to_string()),
                        default: None,
                        convenience_default: None,
                        type_name: None,
                        doc: None,
                    },
                ],
            }),
            cs_type_name: None,
            doc: None,
        }],
        reserved_arms: vec![],
        breaking_version: false,
        doc: None,
    });
    schema.instantiations.push(TemplateInstantiation {
        name: "RgbaVal".to_string(),
        template: "Val".to_string(),
        args: vec![TypeRef::Named("Rgba".to_string())],
        cs_type_name_pattern: None,
        arm_cs_type_names: BTreeMap::new(),
        reserved_arms: vec![],
        breaking_version: false,
        doc: None,
    });

    let ir = normalize_schema(&schema).expect("cut0 test schema valid");
    let rs_files: BTreeMap<String, String> = cultgen::emit::rs::emit_rs(&ir)
        .into_iter()
        .map(|f| (f.rel_path, f.content))
        .collect();
    let cs_files: BTreeMap<String, String> = cultgen::emit::cs::emit_cs(&ir)
        .into_iter()
        .map(|f| (f.rel_path, f.content))
        .collect();
    let ts_files: BTreeMap<String, String> =
        cultgen::emit::ts::emit_ts(&ir, &cultgen::emit::EmitConfig::default())
            .into_iter()
            .map(|f| (f.rel_path, f.content))
            .collect();

    // G1: Unified TS topological sort puts rgbaCodec & floatValCodec before fillPaintCodec and rgbaValCodec.
    let codecs_ts = &ts_files["codecs.ts"];
    let rgba_pos = codecs_ts.find("export const rgbaCodec:").unwrap();
    let float_val_pos = codecs_ts.find("export const floatValCodec:").unwrap();
    let fill_paint_pos = codecs_ts.find("export const fillPaintCodec:").unwrap();
    let rgba_val_pos = codecs_ts.find("export const rgbaValCodec:").unwrap();
    assert!(rgba_pos < fill_paint_pos);
    assert!(float_val_pos < fill_paint_pos);
    assert!(rgba_pos < rgba_val_pos);

    // G3: C# DocumentType/SchemaName/SchemaVersion & [CultDocument(DocumentType, SchemaVersion)] + TS alignment.
    let docs_cs = &cs_files["Documents.g.cs"];
    assert!(docs_cs.contains("[CultDocument(DocumentType, SchemaVersion)]"));
    assert!(docs_cs.contains("public const string DocumentType = \"gamecult.thing.surface\";"));
    assert!(docs_cs.contains("public const string SchemaName = \"gamecult.thing.surface\";"));
    assert!(docs_cs.contains("public const string SchemaVersion = \"gamecult.thing.surface.v3\";"));
    let docs_ts = &ts_files["documents.ts"];
    assert!(docs_ts.contains("schemaName: \"gamecult.thing.surface\""));
    assert!(docs_ts.contains("schemaVersion: \"gamecult.thing.surface.v3\""));
    assert!(docs_ts.contains("SURFACE_DOCUMENT_DOCUMENT_TYPE = \"gamecult.thing.surface\""));
    assert!(docs_ts.contains("SURFACE_DOCUMENT_SCHEMA_NAME = \"gamecult.thing.surface\""));

    // G4: Rust derives Copy+Eq+Hash on HitMode and Rgba, Copy without Eq+Hash on PointF64.
    let types_rs = &rs_files["types.rs"];
    assert!(types_rs.contains("#[derive(Clone, Copy, Debug, PartialEq, Eq, Hash, ::cultcache_rs::CultSlots)]\n#[cultcache(type_name = \"GameCult.Thing.Contract.Rgba\")]\npub struct Rgba"));
    assert!(types_rs.contains("#[derive(Clone, Copy, Debug, PartialEq, ::cultcache_rs::CultSlots)]\n#[cultcache(type_name = \"GameCult.Thing.Contract.PointF64\")]\npub struct PointF64"));
    assert!(types_rs.contains("#[derive(Clone, Copy, Debug, PartialEq, Eq, Hash, ::cultcache_rs::CultUnion)]\n#[cultcache(type_name = \"GameCult.Thing.Contract.HitMode\")]\npub enum HitMode"));

    // G5: C# unit-arm static singletons, IEquatable<T>, and default(ImmutableArray) guards.
    let types_cs = &cs_files["Types.g.cs"];
    assert!(types_cs.contains("public static readonly HitMode DropTarget = new HitModeDropTarget();"));
    assert!(types_cs.contains("public sealed partial class Rgba : IEquatable<Rgba>"));
    assert!(types_cs.contains("public abstract partial class HitMode : IEquatable<HitMode>"));
    assert!(cs_files["Domain.g.cs"].contains("if (value.IsDefault) throw new global::GameCult.Thing.Contract.ThingDomainException(domain, \"present\");"));

    // G9: PrintableAsciiLen validation, defaults, lock tightening, and emitter checks.
    assert!(rs_files["domain.rs"].contains("(0x20..=0x7e).contains(&b)"));
    assert!(cs_files["Domain.g.cs"].contains("value[i] < 0x20 || value[i] > 0x7e"));
    assert!(ts_files["domain.ts"].contains("^[\\x20-\\x7e]*$"));

    let mut bad_range = schema.clone();
    bad_range.domains.push(DomainDef {
        name: "BadPrint".to_string(),
        base: DomainBase::String,
        rules: vec![DomainRule::PrintableAsciiLen { min: 5, max: 2 }],
        doc: None,
    });
    assert_fails_with(&bad_range, "PrintableAsciiLen min (5) exceeds max (2)");

    let mut bad_base = schema.clone();
    bad_base.domains.push(DomainDef {
        name: "BadBase".to_string(),
        base: DomainBase::I32,
        rules: vec![DomainRule::PrintableAsciiLen { min: 1, max: 4 }],
        doc: None,
    });
    assert_fails_with(&bad_base, "PrintableAsciiLen is only valid for string domains");

    let mut bad_def = schema.clone();
    bad_def.documents[1].slots.push(SlotDef {
        key: 2,
        name: "axis".to_string(),
        ty: TypeRef::Named("FontAxis".to_string()),
        default: Some(DefaultValue::String("\x1fbad".to_string())),
        convenience_default: None,
        type_name: None,
        doc: None,
    });
    assert_fails_with(&bad_def, "PrintableAsciiLen(4..=4)");

    let mut del_def = schema.clone();
    del_def.documents[1].slots.push(SlotDef {
        key: 2,
        name: "axis".to_string(),
        ty: TypeRef::Named("FontAxis".to_string()),
        default: Some(DefaultValue::String("\x7fbad".to_string())),
        convenience_default: None,
        type_name: None,
        doc: None,
    });
    assert_fails_with(&del_def, "PrintableAsciiLen(4..=4)");

    let mut lock_schema = schema.clone();
    lock_schema.documents[1].slots.push(SlotDef {
        key: 2,
        name: "axis".to_string(),
        ty: TypeRef::Named("FontAxis".to_string()),
        default: None,
        convenience_default: None,
        type_name: None,
        doc: None,
    });
    let ok_ir = normalize_schema(&lock_schema).expect("valid PrintableAsciiLen schema passes");
    let ok_lock = initial_lock(&ok_ir);

    // Increasing min or decreasing max fails without breaking_version = true with PrintableAsciiLen wording.
    let mut tighten_min = lock_schema.clone();
    let axis_dom = tighten_min.domains.iter_mut().find(|d| d.name == "FontAxis").unwrap();
    axis_dom.rules = vec![DomainRule::PrintableAsciiLen { min: 5, max: 6 }];
    let errs = check_and_update_lock(&normalize_schema(&tighten_min).unwrap(), &ok_lock).unwrap_err();
    assert!(errs.iter().any(|e| e.message.contains("min PrintableAsciiLen tightened")));

    let mut tighten_max = lock_schema.clone();
    let axis_dom = tighten_max.domains.iter_mut().find(|d| d.name == "FontAxis").unwrap();
    axis_dom.rules = vec![DomainRule::PrintableAsciiLen { min: 1, max: 3 }];
    let errs = check_and_update_lock(&normalize_schema(&tighten_max).unwrap(), &ok_lock).unwrap_err();
    assert!(errs.iter().any(|e| e.message.contains("max PrintableAsciiLen tightened")));

    // Tightening AsciiLen -> PrintableAsciiLen also requires breaking_version = true.
    let mut ascii_base = lock_schema.clone();
    ascii_base.domains.iter_mut().find(|d| d.name == "FontAxis").unwrap().rules =
        vec![DomainRule::AsciiLen { min: 4, max: 4 }];
    let ascii_lock = initial_lock(&normalize_schema(&ascii_base).unwrap());
    let errs = check_and_update_lock(&ok_ir, &ascii_lock).unwrap_err();
    assert!(errs.iter().any(|e| e.message.contains("tightened with PrintableAsciiLen")));

    // Loosening PrintableAsciiLen(4..=4) -> PrintableAsciiLen(1..=8) succeeds without breaking_version.
    let mut loosen = lock_schema;
    loosen.domains.iter_mut().find(|d| d.name == "FontAxis").unwrap().rules =
        vec![DomainRule::PrintableAsciiLen { min: 1, max: 8 }];
    check_and_update_lock(&normalize_schema(&loosen).unwrap(), &ok_lock)
        .expect("loosening PrintableAsciiLen bounds is allowed");

    // Valid PrintableAsciiLen default "wght" passes.
    let mut ok_def = schema;
    ok_def.documents[1].slots.push(SlotDef {
        key: 2,
        name: "axis".to_string(),
        ty: TypeRef::Named("FontAxis".to_string()),
        default: Some(DefaultValue::String("wght".to_string())),
        convenience_default: None,
        type_name: None,
        doc: None,
    });
    normalize_schema(&ok_def).expect("valid PrintableAsciiLen default passes");

    // G1 fallback: if a NormalizedIr has an unannotated edge inside ir.sccs, emit_ts still wraps it in codecs.lazy.
    let mut scc_ir = ir.clone();
    scc_ir.sccs.push(vec!["Bind".to_string(), "SelectNode".to_string()]);
    for r in &mut scc_ir.records {
        if r.name == "SelectNode" {
            r.slots[0].lazy_in_ts = false;
        }
    }
    let scc_ts: BTreeMap<String, String> =
        cultgen::emit::ts::emit_ts(&scc_ir, &cultgen::emit::EmitConfig::default())
            .into_iter()
            .map(|f| (f.rel_path, f.content))
            .collect();
    assert!(scc_ts["codecs.ts"].contains("codecs.lazy(() => bindCodec)"));

    // G3/G5 reserved C# member name guards.
    let mut bad_doc_slot = base_schema();
    bad_doc_slot.documents[1].slots.push(SlotDef {
        key: 2,
        name: "schema_name".to_string(),
        ty: TypeRef::String,
        default: None,
        convenience_default: None,
        type_name: None,
        doc: None,
    });
    assert_fails_with(&bad_doc_slot, "collides with reserved C# document member `SchemaName`");

    let mut bad_record_key = base_schema();
    bad_record_key.documents[0].slots.push(SlotDef {
        key: 3,
        name: "record_key".to_string(),
        ty: TypeRef::String,
        default: None,
        convenience_default: None,
        type_name: None,
        doc: None,
    });
    assert_fails_with(&bad_record_key, "collides with reserved C# document member `RecordKey`");

    let mut bad_unit_self = base_schema();
    bad_unit_self.unions[0].arms.push(ArmDef {
        key: -2,
        variant_name: "Outcome".to_string(),
        payload: None,
        cs_type_name: None,
        doc: None,
    });
    assert_fails_with(&bad_unit_self, "collides with union's own name");

    let mut bad_unit_equals = base_schema();
    bad_unit_equals.unions[0].arms.push(ArmDef {
        key: -2,
        variant_name: "Equals".to_string(),
        payload: None,
        cs_type_name: None,
        doc: None,
    });
    assert_fails_with(&bad_unit_equals, "collides with reserved C# member `Equals`");
}

#[test]
fn no_control_domain_rule_and_ts_integer_assertions() {
    let mut schema = base_schema();
    schema.domains.push(DomainDef {
        name: "NoCtrlText".to_string(),
        base: DomainBase::String,
        rules: vec![DomainRule::Present, DomainRule::NoControl],
        doc: None,
    });
    schema.domains.push(DomainDef {
        name: "Count".to_string(),
        base: DomainBase::I64,
        rules: vec![DomainRule::NonNegative],
        doc: None,
    });
    schema.documents[1].slots.push(SlotDef {
        key: 2,
        name: "clean_text".to_string(),
        ty: TypeRef::Named("NoCtrlText".to_string()),
        default: Some(DefaultValue::String("hello é".to_string())),
        convenience_default: None,
        type_name: None,
        doc: None,
    });

    let ir = normalize_schema(&schema).expect("NoControl schema valid");
    let rs_files: BTreeMap<String, String> = cultgen::emit::rs::emit_rs(&ir)
        .into_iter()
        .map(|f| (f.rel_path, f.content))
        .collect();
    let cs_files: BTreeMap<String, String> = cultgen::emit::cs::emit_cs(&ir)
        .into_iter()
        .map(|f| (f.rel_path, f.content))
        .collect();
    let ts_files: BTreeMap<String, String> =
        cultgen::emit::ts::emit_ts(&ir, &cultgen::emit::EmitConfig::default())
            .into_iter()
            .map(|f| (f.rel_path, f.content))
            .collect();

    assert!(rs_files["domain.rs"].contains("value.chars().any(char::is_control)"));
    assert!(cs_files["Domain.g.cs"].contains("char.IsControl(c)"));
    assert!(ts_files["domain.ts"].contains("[\\u0000-\\u001F\\u007F-\\u009F]"));

    // TS integer checks on I32 (Seq) and I64 (Count).
    let domain_ts = &ts_files["domain.ts"];
    let seq_start = domain_ts.find("export function assertSeq(").unwrap();
    let seq_end = domain_ts[seq_start..].find("export const seqCodec").unwrap() + seq_start;
    assert!(domain_ts[seq_start..seq_end].contains("!Number.isInteger(value)"));

    let count_start = domain_ts.find("export function assertCount(").unwrap();
    let count_end = domain_ts[count_start..].find("export const countCodec").unwrap() + count_start;
    assert!(domain_ts[count_start..count_end].contains("!Number.isSafeInteger(value)"));
    assert!(domain_ts[count_start..count_end].contains("-9223372036854775808n"));
    assert!(domain_ts[count_start..count_end].contains("9223372036854775807n"));

    // Validation rejects NoControl on numeric domain and control chars in default literal (0x1f, 0x7f, 0x85).
    let mut bad_num = schema.clone();
    bad_num.domains.push(DomainDef {
        name: "BadCtrl".to_string(),
        base: DomainBase::I32,
        rules: vec![DomainRule::NoControl],
        doc: None,
    });
    assert_fails_with(&bad_num, "NoControl is only valid for string/char domains");

    for ctrl in ["\u{0000}", "\u{001f}", "\u{007f}", "\u{0085}"] {
        let mut bad_def = schema.clone();
        bad_def.documents[1].slots[2].default = Some(DefaultValue::String(format!("a{ctrl}b")));
        assert_fails_with(&bad_def, "NoControl");
    }

    // Lock evolution: adding NoControl requires breaking_version = true; removing it is allowed.
    let lock_with_ctrl = initial_lock(&ir);
    let mut without_ctrl = schema.clone();
    without_ctrl
        .domains
        .iter_mut()
        .find(|d| d.name == "NoCtrlText")
        .unwrap()
        .rules = vec![DomainRule::Present];
    let ir_without = normalize_schema(&without_ctrl).unwrap();
    let lock_without = check_and_update_lock(&ir_without, &lock_with_ctrl)
        .expect("removing NoControl is widening and allowed");

    let errs = check_and_update_lock(&ir, &lock_without).unwrap_err();
    assert!(errs.iter().any(|e| e.message.contains("tightened with NoControl")));
}

#[test]
fn wave1d_union_arm_validation_bounds_keywords_direct_parse_and_wipe_guard() {
    // 1. Union-arm validation (arm payload record with validate: true, NOT used standalone).
    let mut arm_schema = base_schema();
    arm_schema.records.push(RecordDef {
        name: "CheckedArmPayload".to_string(),
        doc: None,
        cs_type_name: None,
        validate: true,
        validate_fn: None,
        reserved_slots: vec![],
        breaking_version: false,
        slots: vec![SlotDef {
            key: 0,
            name: "amount".to_string(),
            ty: TypeRef::I32,
            default: None,
            convenience_default: None,
            type_name: None,
            doc: None,
        }],
    });
    arm_schema.unions[0].arms.push(ArmDef {
        key: 99,
        variant_name: "Checked".to_string(),
        payload: Some(ArmPayload::Ref("CheckedArmPayload".to_string())),
        cs_type_name: None,
        doc: None,
    });

    let arm_ir = normalize_schema(&arm_schema).expect("union arm validate schema valid");
    let arm_cs = cultgen::emit::cs::emit_cs(&arm_ir)
        .into_iter()
        .map(|f| (f.rel_path, f.content))
        .collect::<BTreeMap<_, _>>();
    let arm_ts = cultgen::emit::ts::emit_ts(&arm_ir, &cultgen::emit::EmitConfig::default())
        .into_iter()
        .map(|f| (f.rel_path, f.content))
        .collect::<BTreeMap<_, _>>();
    let arm_rs = cultgen::emit::rs::emit_rs(&arm_ir)
        .into_iter()
        .map(|f| (f.rel_path, f.content))
        .collect::<BTreeMap<_, _>>();

    let arm_cs_start = arm_cs["Types.g.cs"].find("class CheckedArmPayload").unwrap();
    let arm_cs_slice = &arm_cs["Types.g.cs"][arm_cs_start..];
    assert!(arm_cs_slice.contains("Validate();"), "C# union arm must call Validate()");
    assert!(arm_cs_slice.contains("partial void Validate();"), "C# union arm must declare partial void Validate()");
    assert!(arm_ts["codecs.ts"].contains("validatedArm(codecs.slots("), "TS union arm must wrap with validatedArm");
    assert!(arm_ts["codecs.ts"].contains("validateCheckedArmPayload"), "TS union arm must call validateCheckedArmPayload");
    assert!(arm_rs["types.rs"].contains("validate = \"Self::validate\""), "Rust arm record must emit validate");

    // 2. Direct schema.parse in TS documents.ts (no codec.decode(codec.encode(...)) triple pass).
    let docs_ts = &arm_ts["documents.ts"];
    assert!(!docs_ts.contains("Codec.decode("), "schema.parse must not decode+encode: {docs_ts}");
    assert!(!docs_ts.contains("Codec.encode("), "schema.parse must not encode inside parse: {docs_ts}");

    // 3. F64 Min(1e25) and typeof value !== "number" + I64 precision guard.
    let mut bounds_schema = base_schema();
    bounds_schema.domains.push(DomainDef {
        name: "HugeFloat".to_string(),
        base: DomainBase::F64,
        rules: vec![DomainRule::Min(1e25)],
        doc: None,
    });
    let bounds_ir = normalize_schema(&bounds_schema).expect("F64 Min(1e25) valid");
    let bounds_ts = cultgen::emit::ts::emit_ts(&bounds_ir, &cultgen::emit::EmitConfig::default())
        .into_iter()
        .map(|f| (f.rel_path, f.content))
        .collect::<BTreeMap<_, _>>();
    let domain_ts = &bounds_ts["domain.ts"];
    let hf_start = domain_ts.find("export function assertHugeFloat(").unwrap();
    let hf_end = domain_ts[hf_start..].find("export const hugeFloatCodec").unwrap() + hf_start;
    let hf_body = &domain_ts[hf_start..hf_end];
    assert!(hf_body.contains("typeof value !== \"number\""), "F64 assertion must check typeof number: {hf_body}");
    assert!(hf_body.contains("1e25"), "F64 Min(1e25) must format as 1e25, not i64::MAX: {hf_body}");
    assert!(!hf_body.contains("9223372036854775807"), "F64 Min(1e25) must never saturate to i64::MAX: {hf_body}");

    // I64 Min(1e25) is rejected cleanly by validator without silent f64/i64 corruption.
    let mut bad_i64 = base_schema();
    bad_i64.domains.push(DomainDef {
        name: "BadHugeI64".to_string(),
        base: DomainBase::I64,
        rules: vec![DomainRule::Min(1e25)],
        doc: None,
    });
    assert_fails_with(&bad_i64, "exact 53-bit f64 integer precision");

    // Even if emitters are invoked directly on an unvalidated I64 Min(1e25), they never emit i64::MAX saturation.
    let mut direct_ir = bounds_ir.clone();
    direct_ir.domains.push(DomainDef {
        name: "DirectI64".to_string(),
        base: DomainBase::I64,
        rules: vec![DomainRule::Min(1e25)],
        doc: None,
    });
    let direct_ts = cultgen::emit::ts::emit_ts(&direct_ir, &cultgen::emit::EmitConfig::default())
        .into_iter()
        .map(|f| (f.rel_path, f.content))
        .collect::<BTreeMap<_, _>>();
    assert!(!direct_ts["domain.ts"].contains("v < 9223372036854775807n"));
    assert!(direct_ts["domain.ts"].contains("throw new Error(\"DirectI64: below minimum "));

    // 4. Keyword escaping across C# (@default temp vars __b_default), Rust (r#type, r#match, r#ref, r#move, r#mod),
    //    and TS (_default, _class, _return, _function, _var, _delete).
    let mut kw_schema = base_schema();
    kw_schema.records.push(RecordDef {
        name: "KeywordHolder".to_string(),
        doc: None,
        cs_type_name: None,
        validate: false,
        validate_fn: None,
        reserved_slots: vec![],
        breaking_version: false,
        slots: vec![
            SlotDef {
                key: 0,
                name: "default".to_string(),
                ty: TypeRef::Option(Box::new(TypeRef::Bytes)),
                default: None,
                convenience_default: None,
                type_name: None,
                doc: None,
            },
            SlotDef {
                key: 1,
                name: "type".to_string(),
                ty: TypeRef::Option(Box::new(TypeRef::Named("Seq".to_string()))),
                default: None,
                convenience_default: None,
                type_name: None,
                doc: None,
            },
            SlotDef {
                key: 2,
                name: "match".to_string(),
                ty: TypeRef::Option(Box::new(TypeRef::List(Box::new(TypeRef::String)))),
                default: None,
                convenience_default: None,
                type_name: None,
                doc: None,
            },
            SlotDef {
                key: 3,
                name: "ref".to_string(),
                ty: TypeRef::String,
                default: None,
                convenience_default: None,
                type_name: None,
                doc: None,
            },
            SlotDef {
                key: 4,
                name: "move".to_string(),
                ty: TypeRef::String,
                default: None,
                convenience_default: None,
                type_name: None,
                doc: None,
            },
            SlotDef {
                key: 5,
                name: "mod".to_string(),
                ty: TypeRef::String,
                default: None,
                convenience_default: None,
                type_name: None,
                doc: None,
            },
        ],
    });
    // Also add TS keywords as factory params on CommandResult!
    let kw_doc = DocumentDef {
        name: "KwDoc".to_string(),
        type_id: "gamecult.thing.kw".to_string(),
        schema: "gamecult.thing.kw.v1".to_string(),
        version: "gamecult.thing.kw.v1".to_string(),
        global: false,
        validate: false,
        validate_fn: None,
        reserved_slots: vec![],
        breaking_version: false,
        doc: None,
        constructor: ConstructorMode::FactoryOnly(FactoryOnlyDef {
            key_helper: None,
            cs_keys_class: None,
            factories: vec![FactoryDef {
                name: "make".to_string(),
                cs_name: "Make".to_string(),
                doc: None,
                params: vec![
                    FactoryParamDef { name: "default".to_string(), ty: TypeRef::String, copy_to: vec![] },
                    FactoryParamDef { name: "class".to_string(), ty: TypeRef::String, copy_to: vec![] },
                    FactoryParamDef { name: "return".to_string(), ty: TypeRef::String, copy_to: vec![] },
                    FactoryParamDef { name: "function".to_string(), ty: TypeRef::String, copy_to: vec![] },
                    FactoryParamDef { name: "var".to_string(), ty: TypeRef::String, copy_to: vec![] },
                    FactoryParamDef { name: "delete".to_string(), ty: TypeRef::String, copy_to: vec![] },
                ],
                arm: FactoryArmDef {
                    slot: 6,
                    union: "Outcome".to_string(),
                    variant: "Pending".to_string(),
                    args: vec!["default".to_string()],
                },
            }],
        }),
        slots: vec![
            SlotDef { key: 0, name: "default".to_string(), ty: TypeRef::String, default: None, convenience_default: None, type_name: None, doc: None },
            SlotDef { key: 1, name: "class".to_string(), ty: TypeRef::String, default: None, convenience_default: None, type_name: None, doc: None },
            SlotDef { key: 2, name: "return".to_string(), ty: TypeRef::String, default: None, convenience_default: None, type_name: None, doc: None },
            SlotDef { key: 3, name: "function".to_string(), ty: TypeRef::String, default: None, convenience_default: None, type_name: None, doc: None },
            SlotDef { key: 4, name: "var".to_string(), ty: TypeRef::String, default: None, convenience_default: None, type_name: None, doc: None },
            SlotDef { key: 5, name: "delete".to_string(), ty: TypeRef::String, default: None, convenience_default: None, type_name: None, doc: None },
            SlotDef { key: 6, name: "outcome".to_string(), ty: TypeRef::Named("Outcome".to_string()), default: None, convenience_default: None, type_name: None, doc: None },
        ],
    };
    kw_schema.documents.push(kw_doc);

    let kw_ir = normalize_schema(&kw_schema).expect("keyword schema valid");
    let kw_cs = cultgen::emit::cs::emit_cs(&kw_ir)
        .into_iter()
        .map(|f| (f.rel_path, f.content))
        .collect::<BTreeMap<_, _>>();
    let kw_rs = cultgen::emit::rs::emit_rs(&kw_ir)
        .into_iter()
        .map(|f| (f.rel_path, f.content))
        .collect::<BTreeMap<_, _>>();
    let kw_ts = cultgen::emit::ts::emit_ts(&kw_ir, &cultgen::emit::EmitConfig::default())
        .into_iter()
        .map(|f| (f.rel_path, f.content))
        .collect::<BTreeMap<_, _>>();

    // C# temp vars strip @: __b_default, __v_type, __l_match; never __b_@ or __v_@ or __l_@!
    assert!(!kw_cs["Types.g.cs"].contains("__b_@"), "invalid C# temp var __b_@");
    assert!(!kw_cs["Types.g.cs"].contains("__v_@"), "invalid C# temp var __v_@");
    assert!(!kw_cs["Types.g.cs"].contains("__l_@"), "invalid C# temp var __l_@");
    assert!(kw_cs["Types.g.cs"].contains("__b_default"));
    assert!(kw_cs["Types.g.cs"].contains("__v_type"));
    assert!(kw_cs["Types.g.cs"].contains("__l_match"));

    // Rust raw idents
    assert!(kw_rs["types.rs"].contains("pub r#type:"));
    assert!(kw_rs["types.rs"].contains("pub r#match:"));
    assert!(kw_rs["types.rs"].contains("pub r#ref:"));
    assert!(kw_rs["types.rs"].contains("pub r#move:"));
    assert!(kw_rs["types.rs"].contains("pub r#mod:"));

    // TS factory param escaping
    let kw_doc_ts = &kw_ts["kw_doc.ts"];
    assert!(kw_doc_ts.contains("static make(_default: string, _class: string, _return: string, _function: string, _var: string, _delete: string)"));
    assert!(kw_doc_ts.contains("default: _default"));

    // 5. Output-dir wipe guard: refuses to delete handwritten files AND non-cultgen <auto-generated> files,
    //    while cleaning stale cultgen-generated files.
    let dir = tempfile_dir("cultgen_wipe_guard");
    let handwritten = dir.join("handwritten.rs");
    std::fs::write(&handwritten, "pub fn user_code() {}\n").unwrap();
    let rs_out = cultgen::emit::rs::emit_rs(&kw_ir);
    let err = cultgen::emit::write_generated_dir(&dir, &rs_out).unwrap_err();
    assert!(err.contains("refusing to remove non-generated file"), "unexpected err: {err}");
    assert!(handwritten.exists(), "handwritten file must never be deleted");
    std::fs::remove_file(&handwritten).unwrap();

    // Non-cultgen `// <auto-generated>` (e.g. Roslyn / EF Core / T4) must NOT be deleted either.
    let roslyn_gen = dir.join("Roslyn.g.cs");
    std::fs::write(&roslyn_gen, "// <auto-generated>\n// Generated by Roslyn\n").unwrap();
    let err2 = cultgen::emit::write_generated_dir(&dir, &rs_out).unwrap_err();
    assert!(err2.contains("refusing to remove non-generated file"), "unexpected err2: {err2}");
    assert!(roslyn_gen.exists(), "non-cultgen <auto-generated> file must never be deleted");
    std::fs::remove_file(&roslyn_gen).unwrap();

    // Stale cultgen-generated file IS removed cleanly.
    let stale_gen = dir.join("stale_old.rs");
    std::fs::write(&stale_gen, "// Generated by cultgen. Do not edit manually.\n").unwrap();
    cultgen::emit::write_generated_dir(&dir, &rs_out).expect("stale generated file should be removed");
    assert!(!stale_gen.exists(), "stale generated file should have been cleaned up");

    let _ = std::fs::remove_dir_all(&dir);

    // 6. DomainBase::I64 safe-integer & signed-64 range checks + hasOwnProperty slot checks in generated TS.
    let mut i64_schema = base_schema();
    i64_schema.domains.push(DomainDef {
        name: "BigCount".to_string(),
        base: DomainBase::I64,
        rules: vec![],
        doc: None,
    });
    i64_schema.documents[1].slots.push(SlotDef {
        key: 2,
        name: "count".to_string(),
        ty: TypeRef::Named("BigCount".to_string()),
        default: None,
        convenience_default: None,
        type_name: None,
        doc: None,
    });
    let i64_ir = normalize_schema(&i64_schema).expect("i64 schema valid");
    let i64_ts = cultgen::emit::ts::emit_ts(&i64_ir, &cultgen::emit::EmitConfig::default())
        .into_iter()
        .map(|f| (f.rel_path, f.content))
        .collect::<BTreeMap<_, _>>();
    assert!(i64_ts["codecs.ts"].contains("Object.prototype.hasOwnProperty.call(__r,"));
    assert!(i64_ts["codecs.ts"].contains("Object.prototype.hasOwnProperty.call(__u,"));
    assert!(i64_ts["documents.ts"].contains("Object.prototype.hasOwnProperty.call(__doc,"));

    // Verify generated assertBigCount behavior at runtime using node (if available) or static assertions.
    let big_start = i64_ts["domain.ts"].find("export function assertBigCount(").unwrap();
    let big_end = i64_ts["domain.ts"][big_start..].find("export const bigCountCodec").unwrap() + big_start;
    let big_fn = &i64_ts["domain.ts"][big_start..big_end];
    assert!(big_fn.contains("Number.isSafeInteger(value)"));
    assert!(big_fn.contains("-9223372036854775808n"));
    assert!(big_fn.contains("9223372036854775807n"));
    if let Ok(status) = Command::new("node")
        .arg("-e")
        .arg(format!(
            "const assert = require('node:assert/strict');\n\
             {}\n\
             assert.equal(assertBigCount(-9223372036854775808n), -9223372036854775808n);\n\
             assert.equal(assertBigCount(9223372036854775807n), 9223372036854775807n);\n\
             assert.throws(() => assertBigCount(2 ** 60), RangeError);\n\
             assert.throws(() => assertBigCount(2n ** 100n), RangeError);\n\
             assert.throws(() => assertBigCount(-9223372036854775809n), RangeError);\n",
            big_fn
                .replace("export function assertBigCount(value: unknown): BigCount", "function assertBigCount(value)")
        ))
        .status()
    {
        assert!(status.success(), "node runtime check for assertBigCount failed");
    }

    // 7. Rust non-raw keywords (self, Self, super, crate) are rejected by validate.rs.
    for kw in ["self", "Self", "super", "crate"] {
        let mut bad_kw = base_schema();
        bad_kw.documents[1].slots.push(SlotDef {
            key: 2,
            name: kw.to_string(),
            ty: TypeRef::String,
            default: None,
            convenience_default: None,
            type_name: None,
            doc: None,
        });
        assert_fails_with(&bad_kw, "must be a valid identifier");
    }
}

#[test]
fn bytes_catalog_type_name_parity_ts_present_and_cs_empty_bytes() {
    let mut schema = base_schema();
    schema.documents[1].slots.push(SlotDef {
        key: 2,
        name: "raw".to_string(),
        ty: TypeRef::Bytes,
        default: None,
        convenience_default: None,
        type_name: None,
        doc: None,
    });
    schema.documents[1].slots.push(SlotDef {
        key: 3,
        name: "opt_raw".to_string(),
        ty: TypeRef::Option(Box::new(TypeRef::Bytes)),
        default: None,
        convenience_default: None,
        type_name: None,
        doc: None,
    });
    schema.documents[1].slots.push(SlotDef {
        key: 4,
        name: "chunks".to_string(),
        ty: TypeRef::List(Box::new(TypeRef::Bytes)),
        default: None,
        convenience_default: None,
        type_name: None,
        doc: None,
    });
    schema.documents[1].slots.push(SlotDef {
        key: 5,
        name: "imm_chunks".to_string(),
        ty: TypeRef::ImmutableArray(Box::new(TypeRef::Bytes)),
        default: None,
        convenience_default: None,
        type_name: None,
        doc: None,
    });
    schema.records[2].validate = true;
    schema.unions[0].arms.push(ArmDef {
        key: 99,
        variant_name: "Checked".to_string(),
        payload: Some(ArmPayload::Ref("CommandInvocation".to_string())),
        cs_type_name: None,
        doc: None,
    });

    let ir = normalize_schema(&schema).expect("normalized");
    let lock = cultgen::lock::initial_lock(&ir);
    let doc_family = &lock.families["gamecult.thing.surface"];
    assert_eq!(doc_family.slots[&2].catalog_type_name, "System.ReadOnlyMemory<System.Byte>");
    assert_eq!(doc_family.slots[&3].catalog_type_name, "System.Nullable<System.ReadOnlyMemory<System.Byte>>");

    let rs_files: BTreeMap<String, String> = cultgen::emit::rs::emit_rs(&ir)
        .into_iter()
        .map(|f| (f.rel_path, f.content))
        .collect();
    assert!(rs_files["documents.rs"].contains("type_name = \"System.ReadOnlyMemory<System.Byte>\""));
    assert!(rs_files["documents.rs"].contains("type_name = \"System.Nullable<System.ReadOnlyMemory<System.Byte>>\""));

    let ts_files: BTreeMap<String, String> = cultgen::emit::ts::emit_ts(&ir, &cultgen::emit::EmitConfig::default())
        .into_iter()
        .map(|f| (f.rel_path, f.content))
        .collect();
    assert!(ts_files["domain.ts"].contains("get valueType() { return inner.valueType; }"));
    assert!(ts_files["domain.ts"].contains("typeName: \"System.ReadOnlyMemory<System.Byte>\""));
    assert!(ts_files["documents.ts"].contains("present(bytesCodec)"));
    assert!(ts_files["documents.ts"].contains("codecs.nullable(bytesCodec)"));
    assert!(ts_files["codecs.ts"].contains("const { kind: _armTag, ...__armPayload } = __u;"));
    assert!(ts_files["codecs.ts"].contains("validateCommandInvocation(__armPayload as unknown as CommandInvocation);"));

    let cs_files: BTreeMap<String, String> = cultgen::emit::cs::emit_cs(&ir)
        .into_iter()
        .map(|f| (f.rel_path, f.content))
        .collect();
    for (_, content) in &cs_files {
        assert!(!content.contains("PresentBytes("));
        assert!(!content.contains("NonDefaultBytesItems("));
        assert!(!content.contains("WasDefault"));
        assert!(!content.contains("Equals(default(ReadOnlyMemory<byte>))"));
    }
    assert!(cs_files["Domain.g.cs"].contains("__CultgenStrictBytesFormatter"));
    assert!(cs_files["Domain.g.cs"].contains("__CultgenStrictBytesListFormatter"));
    assert!(cs_files["Domain.g.cs"].contains("__CultgenStrictBytesImmutableArrayFormatter"));
    assert!(cs_files["Documents.g.cs"].contains("[MessagePackFormatter(typeof(__CultgenStrictBytesFormatter))]"));
    assert!(cs_files["Documents.g.cs"].contains("[MessagePackFormatter(typeof(__CultgenStrictBytesListFormatter))]"));
    assert!(cs_files["Documents.g.cs"].contains("[MessagePackFormatter(typeof(__CultgenStrictBytesImmutableArrayFormatter))]"));
    assert!(cs_files["Domain.g.cs"].contains("__CultgenStrictNullableBytesFormatter"));
    assert!(cs_files["Documents.g.cs"].contains("[MessagePackFormatter(typeof(__CultgenStrictNullableBytesFormatter))]"));
}

#[test]
fn r3_cultgen_hardening_checks() {
    // 1. List<Option<Bytes>> and ImmutableArray<Option<Bytes>> wrap strict nullable bytes element formatters.
    let mut schema = base_schema();
    schema.documents[1].slots.push(SlotDef {
        key: 2,
        name: "opt_list".to_string(),
        ty: TypeRef::List(Box::new(TypeRef::Option(Box::new(TypeRef::Bytes)))),
        default: None,
        convenience_default: None,
        type_name: None,
        doc: None,
    });
    schema.documents[1].slots.push(SlotDef {
        key: 3,
        name: "opt_imm".to_string(),
        ty: TypeRef::ImmutableArray(Box::new(TypeRef::Option(Box::new(TypeRef::Bytes)))),
        default: None,
        convenience_default: None,
        type_name: None,
        doc: None,
    });
    schema.documents[1].slots.push(SlotDef {
        key: 4,
        name: "opt_opt_list".to_string(),
        ty: TypeRef::Option(Box::new(TypeRef::List(Box::new(TypeRef::Option(Box::new(TypeRef::Bytes)))))),
        default: None,
        convenience_default: None,
        type_name: None,
        doc: None,
    });
    schema.documents[1].slots.push(SlotDef {
        key: 5,
        name: "opt_opt_imm".to_string(),
        ty: TypeRef::Option(Box::new(TypeRef::ImmutableArray(Box::new(TypeRef::Option(Box::new(TypeRef::Bytes)))))),
        default: None,
        convenience_default: None,
        type_name: None,
        doc: None,
    });
    // 2. C# string escaping for \0, \u{2028}, \u{2029}
    schema.documents[1].slots.push(SlotDef {
        key: 6,
        name: "escaped_def".to_string(),
        ty: TypeRef::String,
        default: Some(DefaultValue::String("a\0b\u{2028}c\u{2029}d".to_string())),
        convenience_default: None,
        type_name: None,
        doc: None,
    });
    let ir = normalize_schema(&schema).expect("normalized");
    let cs_files: BTreeMap<String, String> = cultgen::emit::cs::emit_cs(&ir)
        .into_iter()
        .map(|f| (f.rel_path, f.content))
        .collect();
    assert!(cs_files["Domain.g.cs"].contains("__CultgenStrictNullableBytesElemListFormatter"));
    assert!(cs_files["Domain.g.cs"].contains("__CultgenStrictNullableBytesElemNullableListFormatter"));
    assert!(cs_files["Domain.g.cs"].contains("__CultgenStrictNullableBytesElemImmutableArrayFormatter"));
    assert!(cs_files["Domain.g.cs"].contains("__CultgenStrictNullableBytesElemNullableImmutableArrayFormatter"));
    assert!(cs_files["Documents.g.cs"].contains("[MessagePackFormatter(typeof(__CultgenStrictNullableBytesElemListFormatter))]"));
    assert!(cs_files["Documents.g.cs"].contains("[MessagePackFormatter(typeof(__CultgenStrictNullableBytesElemNullableListFormatter))]"));
    assert!(cs_files["Documents.g.cs"].contains("[MessagePackFormatter(typeof(__CultgenStrictNullableBytesElemImmutableArrayFormatter))]"));
    assert!(cs_files["Documents.g.cs"].contains("[MessagePackFormatter(typeof(__CultgenStrictNullableBytesElemNullableImmutableArrayFormatter))]"));
    assert!(cs_files["Documents.g.cs"].contains("\"a\\0b\\u2028c\\u2029d\""));

    // 3. camelCase / PascalCase slot collisions are refused by validate.rs
    let mut collision = base_schema();
    collision.documents[1].slots.push(SlotDef {
        key: 2,
        name: "foo_bar".to_string(),
        ty: TypeRef::String,
        default: None,
        convenience_default: None,
        type_name: None,
        doc: None,
    });
    collision.documents[1].slots.push(SlotDef {
        key: 3,
        name: "fooBar".to_string(),
        ty: TypeRef::String,
        default: None,
        convenience_default: None,
        type_name: None,
        doc: None,
    });
    assert_fails_with(&collision, "collides with");

    // 4. TS import path backslash escaping & word-boundary import matching (userIdCodec must not import idCodec)
    let mut ts_schema = base_schema();
    ts_schema.domains.push(DomainDef {
        name: "Id".to_string(),
        base: DomainBase::String,
        rules: vec![DomainRule::Present],
        doc: None,
    });
    ts_schema.domains.push(DomainDef {
        name: "UserId".to_string(),
        base: DomainBase::String,
        rules: vec![DomainRule::Present],
        doc: None,
    });
    ts_schema.records[0].slots.push(SlotDef {
        key: 1,
        name: "uid".to_string(),
        ty: TypeRef::Named("UserId".to_string()),
        default: None,
        convenience_default: None,
        type_name: None,
        doc: None,
    });
    let ts_ir = normalize_schema(&ts_schema).expect("normalized");
    let cfg = cultgen::emit::EmitConfig {
        ts_cultcache_import: r"C:\work\cultcache-ts\dist".to_string(),
    };
    let ts_files: BTreeMap<String, String> = cultgen::emit::ts::emit_ts(&ts_ir, &cfg)
        .into_iter()
        .map(|f| (f.rel_path, f.content))
        .collect();
    assert!(ts_files["codecs.ts"].contains(r#"from "C:\\work\\cultcache-ts\\dist";"#));
    assert!(ts_files["codecs.ts"].contains("userIdCodec"));
    assert!(!ts_files["codecs.ts"].contains("\n  idCodec,"));
    assert!(!ts_files["codecs.ts"].contains("  idCodec\n"));
}

#[test]
fn r5_lock_drift_version_nested_cs_bytes_validation_and_ts_uint8array_clone() {
    // 1. lock_version != 1 is refused by read_lock_file and check_and_update_lock.
    let dir = tempfile_dir("cultgen_r5_lock");
    let schema_ron = dir.join("schema.cult.ron");
    std::fs::write(
        &schema_ron,
        r#"Schema(
  package: "r5.pkg",
  cs_namespace: "GameCult.R5",
  domain_exception: "GameCult.R5.R5DomainException",
  rust_error_type: "R5DomainError",
  union_tag: "kind",
  domains: [
    (name: "Seq", base: I32, rules: [Min(1.0)]),
  ],
  records: [
    (
      name: "NestedBox",
      slots: [
        (key: 0, name: "byte_matrix", ty: List(List(Bytes))),
        (key: 1, name: "imm_matrix", ty: ImmutableArray(ImmutableArray(Bytes))),
        (key: 2, name: "mixed_matrix", ty: List(ImmutableArray(Bytes))),
        (key: 3, name: "opt_matrix", ty: Option(List(List(Bytes)))),
        (key: 4, name: "seq_matrix", ty: List(List(Option(Named("Seq"))))),
        (key: 5, name: "str_imm_matrix", ty: List(ImmutableArray(String))),
      ],
    ),
  ],
  documents: [
    (
      name: "Note",
      type_id: "r5.note",
      schema: "r5.note.v1",
      version: "r5.note.v1",
      global: true,
      slots: [
        (key: 0, name: "title", ty: String, convenience_default: Some(String("untitled"))),
        (key: 1, name: "box_val", ty: Ref("NestedBox")),
      ],
    ),
  ],
)
"#,
    )
    .unwrap();

    let exe = env!("CARGO_BIN_EXE_cultgen");
    let lock_path = dir.join("schema.lock");
    let out = Command::new(exe)
        .args(["lock", schema_ron.to_str().unwrap(), "--lock", lock_path.to_str().unwrap(), "--update"])
        .output()
        .unwrap();
    assert!(out.status.success(), "{}", String::from_utf8_lossy(&out.stderr));

    // Verify new metadata fields were written into schema.lock
    let lock_parsed = cultgen::lock::read_lock_file(&lock_path).unwrap();
    let note_fam = &lock_parsed.families["r5.note"];
    assert!(note_fam.global);
    assert_eq!(note_fam.union_tag.as_deref(), Some("kind"));
    assert_eq!(note_fam.cs_namespace.as_deref(), Some("GameCult.R5"));
    assert_eq!(note_fam.domain_exception.as_deref(), Some("GameCult.R5.R5DomainException"));
    assert_eq!(note_fam.rust_error_type.as_deref(), Some("R5DomainError"));
    assert!(note_fam.constructor.is_some());
    assert_eq!(
        note_fam.slots[&0].convenience_default,
        Some(DefaultValue::String("untitled".to_string()))
    );

    // Unrecorded drift (compatible change without --update) must fail both `cultgen lock` and `cultgen check`
    let orig_schema = std::fs::read_to_string(&schema_ron).unwrap();
    let drifted = orig_schema.replace(
        "version: \"r5.note.v1\"",
        "version: \"r5.note.v2\"",
    );
    assert_ne!(orig_schema, drifted);
    std::fs::write(&schema_ron, drifted).unwrap();

    let lock_drift = Command::new(exe)
        .args(["lock", schema_ron.to_str().unwrap(), "--lock", lock_path.to_str().unwrap()])
        .output()
        .unwrap();
    assert!(!lock_drift.status.success());
    let lock_stderr = String::from_utf8_lossy(&lock_drift.stderr);
    assert!(lock_stderr.contains("--update"), "expected --update hint in: {lock_stderr}");

    let check_drift = Command::new(exe)
        .args(["check", schema_ron.to_str().unwrap(), "--lock", lock_path.to_str().unwrap()])
        .output()
        .unwrap();
    assert!(!check_drift.status.success());
    let check_stderr = String::from_utf8_lossy(&check_drift.stderr);
    assert!(check_stderr.contains("--update"), "expected --update hint in: {check_stderr}");

    // Changing any of the 8 locked metadata fields without breaking_version = true must be rejected by check_and_update_lock
    let base_evol = normalize_schema(&base_schema()).unwrap();
    let base_evol_lock = initial_lock(&base_evol);
    let assert_evol_err = |mutated: Schema, needle: &str| {
        let ir = normalize_schema(&mutated).unwrap();
        let errs = check_and_update_lock(&ir, &base_evol_lock)
            .expect_err("expected evolution failure without breaking_version = true");
        let joined = errs.iter().map(ToString::to_string).collect::<Vec<_>>().join("\n");
        assert!(joined.contains(needle), "expected `{needle}` in:\n{joined}");
    };

    let mut ch_global = base_schema();
    ch_global.documents[1].global = true;
    assert_evol_err(ch_global, "global changed");

    let mut ch_ctor = base_schema();
    ch_ctor.documents[0].constructor = ConstructorMode::Standard;
    assert_evol_err(ch_ctor, "constructor changed");

    let mut ch_vfn = base_schema();
    ch_vfn.documents[1].validate_fn = Some("ValidateSurface".to_string());
    assert_evol_err(ch_vfn, "validate_fn changed");

    let mut ch_utag = base_schema();
    ch_utag.union_tag = "type".to_string();
    assert_evol_err(ch_utag, "union_tag changed");

    let mut ch_ns = base_schema();
    ch_ns.cs_namespace = "Other.Namespace".to_string();
    assert_evol_err(ch_ns, "cs_namespace changed");

    let mut ch_dex = base_schema();
    ch_dex.domain_exception = "OtherDomainException".to_string();
    assert_evol_err(ch_dex, "domain_exception changed");

    let mut ch_rerr = base_schema();
    ch_rerr.rust_error_type = "OtherError".to_string();
    assert_evol_err(ch_rerr, "rust_error_type changed");

    let mut ch_conv = base_schema();
    ch_conv.documents[1].slots[0].convenience_default = Some(DefaultValue::String("x".to_string()));
    assert_evol_err(ch_conv, "convenience_default changed");

    // With breaking_version = true (and bumped version/schema on documents), metadata changes succeed.
    let mut allowed_breaking = base_schema();
    allowed_breaking.documents[0].constructor = ConstructorMode::Standard;
    allowed_breaking.documents[0].breaking_version = true;
    allowed_breaking.documents[0].version = format!("{}.breaking", allowed_breaking.documents[0].version);
    allowed_breaking.documents[0].schema = format!("{}.breaking", allowed_breaking.documents[0].schema);
    allowed_breaking.documents[1].global = true;
    allowed_breaking.documents[1].validate_fn = Some("ValidateSurface".to_string());
    allowed_breaking.documents[1].slots[0].convenience_default = Some(DefaultValue::String("x".to_string()));
    allowed_breaking.documents[1].breaking_version = true;
    allowed_breaking.documents[1].version = format!("{}.breaking", allowed_breaking.documents[1].version);
    allowed_breaking.documents[1].schema = format!("{}.breaking", allowed_breaking.documents[1].schema);
    let allowed_ir = normalize_schema(&allowed_breaking).unwrap();
    check_and_update_lock(&allowed_ir, &base_evol_lock)
        .expect("document metadata changes allowed with breaking_version = true");

    // Bad lock_version != 1 must be refused
    let bad_lock_path = dir.join("bad.lock");
    let bad_json = std::fs::read_to_string(&lock_path)
        .unwrap()
        .replace("\"lock_version\": 1", "\"lock_version\": 99");
    std::fs::write(&bad_lock_path, bad_json).unwrap();
    let bad_err = cultgen::lock::read_lock_file(&bad_lock_path).unwrap_err();
    assert!(bad_err.contains("99"), "unexpected error: {bad_err}");

    // 2. Nested C# strict bytes formatters & nested domain/ImmutableArray validation
    let ir = cultgen::load_and_normalize(&schema_ron).unwrap();
    let cs_files: BTreeMap<String, String> = cultgen::emit::cs::emit_cs(&ir)
        .into_iter()
        .map(|f| (f.rel_path, f.content))
        .collect();
    assert!(cs_files["Domain.g.cs"].contains("__CultgenStrict_List_List_Bytes_Formatter"));
    assert!(cs_files["Domain.g.cs"].contains("__CultgenStrict_Imm_Imm_Bytes_Formatter"));
    assert!(cs_files["Domain.g.cs"].contains("__CultgenStrict_List_Imm_Bytes_Formatter"));
    assert!(cs_files["Domain.g.cs"].contains("__CultgenStrict_Opt_List_List_Bytes_Formatter"));
    assert!(cs_files["Types.g.cs"].contains("[MessagePackFormatter(typeof(__CultgenStrict_List_List_Bytes_Formatter))]"));
    assert!(cs_files["Types.g.cs"].contains("[MessagePackFormatter(typeof(__CultgenStrict_Imm_Imm_Bytes_Formatter))]"));
    assert!(cs_files["Types.g.cs"].contains("[MessagePackFormatter(typeof(__CultgenStrict_List_Imm_Bytes_Formatter))]"));
    assert!(cs_files["Types.g.cs"].contains("[MessagePackFormatter(typeof(__CultgenStrict_Opt_List_List_Bytes_Formatter))]"));
    assert!(cs_files["Types.g.cs"].contains("ValidateSeq("));
    assert!(cs_files["Types.g.cs"].contains("PresentImmutableArray(StrImmMatrix["));

    // 3. TS FactoryOnly freezeDeep copies Uint8Array buffers
    let mut ts_schema = base_schema();
    ts_schema.documents[0].slots.push(SlotDef {
        key: 3,
        name: "blob".to_string(),
        ty: TypeRef::Bytes,
        default: None,
        convenience_default: None,
        type_name: None,
        doc: None,
    });
    if let ConstructorMode::FactoryOnly(ref mut fo) = ts_schema.documents[0].constructor {
        for factory in &mut fo.factories {
            factory.params.push(FactoryParamDef {
                name: "blob".to_string(),
                ty: TypeRef::Bytes,
                copy_to: vec![],
            });
        }
    }
    let ts_ir = normalize_schema(&ts_schema).unwrap();
    let ts_files: BTreeMap<String, String> =
        cultgen::emit::ts::emit_ts(&ts_ir, &cultgen::emit::EmitConfig::default())
            .into_iter()
            .map(|f| (f.rel_path, f.content))
            .collect();
    let cmd_ts = &ts_files["command_result.ts"];
    assert!(cmd_ts.contains("if (value instanceof Uint8Array)"), "{cmd_ts}");
    assert!(cmd_ts.contains("return new Uint8Array(value)"), "{cmd_ts}");

    let _ = std::fs::remove_dir_all(&dir);
}

fn tempfile_dir(prefix: &str) -> std::path::PathBuf {
    let nanos = std::time::SystemTime::now()
        .duration_since(std::time::UNIX_EPOCH)
        .unwrap()
        .as_nanos();
    let dir = Path::new(env!("CARGO_TARGET_TMPDIR")).join(format!("{prefix}_{nanos}"));
    std::fs::create_dir_all(&dir).unwrap();
    dir
}
