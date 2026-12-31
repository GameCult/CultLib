pub mod emit;
pub mod ir;
pub mod loader;
pub mod lock;
pub mod monomorph;
pub mod validate;

use std::path::Path;

pub fn load_and_normalize(path: &Path) -> Result<ir::NormalizedIr, Vec<ir::Diagnostic>> {
    let schema = loader::load_schema(path).map_err(|err| {
        vec![ir::Diagnostic {
            path: err.location(),
            message: err.message,
        }]
    })?;
    normalize_schema(&schema)
}

pub fn normalize_schema(schema: &ir::Schema) -> Result<ir::NormalizedIr, Vec<ir::Diagnostic>> {
    let mut diagnostics = Vec::new();
    validate::validate_pre_monomorph(schema, &mut diagnostics);
    if !diagnostics.is_empty() {
        return Err(diagnostics);
    }

    let mut normalized = monomorph::monomorphize(schema).map_err(|mut errs| {
        diagnostics.append(&mut errs);
        diagnostics
    })?;
    let mut errs = Vec::new();
    validate::validate_post_monomorph(&normalized, schema, &mut errs);
    if !errs.is_empty() {
        return Err(errs);
    }
    monomorph::annotate_cycles(&mut normalized);
    Ok(normalized)
}
