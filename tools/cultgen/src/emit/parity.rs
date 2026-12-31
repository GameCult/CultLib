use std::collections::BTreeSet;

use crate::emit::{GeneratedFile, csharp_catalog_type_name, domain_map, normalize_lf};
use crate::ir::{NormalizedIr, to_pascal_case};

pub fn emit_parity(ir: &NormalizedIr) -> Vec<GeneratedFile> {
    let domains = domain_map(ir);

    // 1. type-names.txt: sorted public C# exported type names in cs_namespace.
    let mut names = BTreeSet::new();
    if let Some(short) = ir
        .domain_exception
        .strip_prefix(&format!("{}.", ir.cs_namespace))
    {
        names.insert(short.to_string());
    }
    for rec in &ir.records {
        if rec.used_standalone {
            names.insert(rec.cs_type_name.clone());
        }
    }
    for union in &ir.unions {
        names.insert(union.name.clone());
        for arm in &union.arms {
            let cs_name = arm
                .cs_type_name
                .clone()
                .unwrap_or_else(|| format!("{}{}", union.name, arm.variant_name));
            names.insert(cs_name);
        }
    }
    for doc in &ir.documents {
        names.insert(doc.name.clone());
    }

    let mut type_names_buf = String::new();
    for name in names {
        type_names_buf.push_str(&name);
        type_names_buf.push('\n');
    }

    // 2. catalog-members.tsv: deterministic sorted catalog rows for all documents.
    let mut docs: Vec<_> = ir.documents.iter().collect();
    docs.sort_by(|a, b| a.type_id.cmp(&b.type_id));

    let mut tsv_buf = String::from(
        "type_id\tschema\tversion\tslot\tmember_name\ttype_name\tis_reference\tis_many\ttarget_schema_name\tis_name\tindex_alias\n",
    );
    for doc in docs {
        let mut slots: Vec<_> = doc.slots.iter().collect();
        slots.sort_by_key(|s| s.key);
        for slot in slots {
            let member_name = to_pascal_case(&slot.name);
            let type_name = slot
                .type_name
                .clone()
                .unwrap_or_else(|| csharp_catalog_type_name(&slot.ty, ir, &domains));
            tsv_buf.push_str(&format!(
                "{}\t{}\t{}\t{}\t{}\t{}\tfalse\tfalse\t\tfalse\t\n",
                doc.type_id, doc.schema, doc.version, slot.key, member_name, type_name
            ));
        }
    }

    vec![
        GeneratedFile {
            rel_path: "type-names.txt".to_string(),
            content: normalize_lf(type_names_buf),
        },
        GeneratedFile {
            rel_path: "catalog-members.tsv".to_string(),
            content: normalize_lf(tsv_buf),
        },
    ]
}
