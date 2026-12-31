use std::path::Path;

use crate::ir::Schema;
use crate::loader::LoaderError;

pub fn parse_ron_schema(path: &Path, source: &str) -> Result<Schema, LoaderError> {
    let source = source.strip_prefix('\u{feff}').unwrap_or(source);
    ::ron::de::from_str::<Schema>(source).map_err(|err| LoaderError {
        path: path.to_path_buf(),
        line: Some(err.span.start.line),
        col: Some(err.span.start.col),
        message: err.code.to_string(),
    })
}
