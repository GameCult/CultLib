pub mod cs;
pub mod parity;
pub mod rs;
pub mod ts;

use std::collections::BTreeMap;
use std::path::Path;

use crate::ir::{DomainBase, DomainDef, NormalizedIr, TypeRef};

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct GeneratedFile {
    pub rel_path: String,
    pub content: String,
}

#[derive(Debug, Clone)]
pub struct EmitConfig {
    pub ts_cultcache_import: String,
}

impl Default for EmitConfig {
    fn default() -> Self {
        Self {
            ts_cultcache_import: "@gamecult/cultcache-ts".to_string(),
        }
    }
}

pub fn normalize_lf(s: String) -> String {
    if s.contains("\r\n") {
        s.replace("\r\n", "\n")
    } else {
        s
    }
}

pub(super) fn to_snake_case(input: &str) -> String {
    let mut out = String::new();
    for (i, ch) in input.chars().enumerate() {
        if ch.is_uppercase() {
            if i > 0 {
                out.push('_');
            }
            out.extend(ch.to_lowercase());
        } else {
            out.push(ch);
        }
    }
    out
}

pub fn write_generated_dir(dir: &Path, files: &[GeneratedFile]) -> Result<(), String> {
    std::fs::create_dir_all(dir)
        .map_err(|err| format!("failed to create directory {}: {err}", dir.display()))?;

    let expected: BTreeMap<&str, &str> = files
        .iter()
        .map(|f| (f.rel_path.as_str(), f.content.as_str()))
        .collect();

    // Remove stale files in the owned generated directory so `emit` + `check` stay 1:1.
    let mut existing = Vec::new();
    collect_files_rel(dir, dir, &mut existing)?;
    for rel in existing {
        if !expected.contains_key(rel.as_str()) {
            let full = dir.join(&rel);
            std::fs::remove_file(&full).map_err(|err| {
                format!("failed to remove stale generated file {}: {err}", full.display())
            })?;
        }
    }

    for file in files {
        let full = dir.join(&file.rel_path);
        if let Some(parent) = full.parent()
            && !parent.as_os_str().is_empty()
        {
            std::fs::create_dir_all(parent).map_err(|err| {
                format!("failed to create directory {}: {err}", parent.display())
            })?;
        }
        std::fs::write(&full, file.content.as_bytes()).map_err(|err| {
            format!("failed to write generated file {}: {err}", full.display())
        })?;
    }
    Ok(())
}

pub fn check_generated_dir(
    dir: &Path,
    files: &[GeneratedFile],
    label: &str,
) -> Result<(), Vec<String>> {
    let mut errors = Vec::new();
    if !dir.exists() {
        errors.push(format!(
            "generated {label} directory {} does not exist",
            dir.display()
        ));
        return Err(errors);
    }

    let mut existing = Vec::new();
    if let Err(err) = collect_files_rel(dir, dir, &mut existing) {
        errors.push(err);
        return Err(errors);
    }

    let expected: BTreeMap<&str, &str> = files
        .iter()
        .map(|f| (f.rel_path.as_str(), f.content.as_str()))
        .collect();

    for file in files {
        let full = dir.join(&file.rel_path);
        match std::fs::read(&full) {
            Ok(actual) => {
                let want = file.content.as_bytes();
                if actual != want {
                    let offset = actual
                        .iter()
                        .zip(want.iter())
                        .position(|(a, b)| a != b)
                        .unwrap_or_else(|| actual.len().min(want.len()));
                    errors.push(format!(
                        "{}: 1-byte drift detected at byte offset {offset} (expected {} bytes, found {} bytes)",
                        full.display(),
                        want.len(),
                        actual.len()
                    ));
                }
            }
            Err(err) => {
                errors.push(format!(
                    "{}: missing generated {label} file ({err})",
                    full.display()
                ));
            }
        }
    }

    for rel in existing {
        if !expected.contains_key(rel.as_str()) {
            let full = dir.join(&rel);
            errors.push(format!(
                "{}: unexpected extra file in generated {label} directory",
                full.display()
            ));
        }
    }

    if errors.is_empty() {
        Ok(())
    } else {
        Err(errors)
    }
}

fn collect_files_rel(base: &Path, cur: &Path, out: &mut Vec<String>) -> Result<(), String> {
    let entries = std::fs::read_dir(cur)
        .map_err(|err| format!("failed to read directory {}: {err}", cur.display()))?;
    let mut paths: Vec<_> = entries
        .collect::<Result<Vec<_>, _>>()
        .map_err(|err| format!("failed to list directory {}: {err}", cur.display()))?;
    paths.sort_by_key(|e| e.file_name());
    for entry in paths {
        let path = entry.path();
        if path.is_dir() {
            collect_files_rel(base, &path, out)?;
        } else {
            let rel = path
                .strip_prefix(base)
                .map_err(|err| format!("path strip error: {err}"))?
                .to_string_lossy()
                .replace('\\', "/");
            out.push(rel);
        }
    }
    Ok(())
}

pub fn domain_map(ir: &NormalizedIr) -> BTreeMap<&str, &DomainDef> {
    ir.domains.iter().map(|d| (d.name.as_str(), d)).collect()
}

pub fn is_value_type_ref(ty: &TypeRef, domains: &BTreeMap<&str, &DomainDef>) -> bool {
    match ty {
        TypeRef::Bool
        | TypeRef::I32
        | TypeRef::I64
        | TypeRef::I64Bits
        | TypeRef::U64
        | TypeRef::F64
        | TypeRef::Bytes
        | TypeRef::ImmutableArray(_) => true,
        TypeRef::Named(name) => domains.get(name.as_str()).is_some_and(|d| {
            matches!(
                d.base,
                DomainBase::I32
                    | DomainBase::I64
                    | DomainBase::F64
                    | DomainBase::U8
                    | DomainBase::Channel
            )
        }),
        _ => false,
    }
}

pub fn csharp_catalog_type_name(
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
        TypeRef::Bytes => "System.Byte[]".to_string(),
        TypeRef::Option(inner) => {
            let inner_cs = csharp_catalog_type_name(inner, ir, domains);
            if is_value_type_ref(inner, domains) {
                format!("System.Nullable<{inner_cs}>")
            } else {
                inner_cs
            }
        }
        TypeRef::List(inner) => format!(
            "System.Collections.Generic.List<{}>",
            csharp_catalog_type_name(inner, ir, domains)
        ),
        TypeRef::ImmutableArray(inner) => format!(
            "System.Collections.Immutable.ImmutableArray<{}>",
            csharp_catalog_type_name(inner, ir, domains)
        ),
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
