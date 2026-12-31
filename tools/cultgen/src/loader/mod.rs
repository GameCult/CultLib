pub mod ron;

use std::path::{Path, PathBuf};

use crate::ir::Schema;

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct LoaderError {
    pub path: PathBuf,
    pub line: Option<usize>,
    pub col: Option<usize>,
    pub message: String,
}

impl LoaderError {
    pub fn location(&self) -> String {
        match (self.line, self.col) {
            (Some(line), Some(col)) => format!("{}:{}:{}", self.path.display(), line, col),
            _ => self.path.display().to_string(),
        }
    }
}

impl std::fmt::Display for LoaderError {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        write!(f, "{}: {}", self.location(), self.message)
    }
}

impl std::error::Error for LoaderError {}

pub fn load_schema(path: &Path) -> Result<Schema, LoaderError> {
    let source = std::fs::read_to_string(path).map_err(|err| LoaderError {
        path: path.to_path_buf(),
        line: None,
        col: None,
        message: format!("failed to read schema file: {err}"),
    })?;

    let name = path.file_name().and_then(|s| s.to_str()).unwrap_or("");
    if name.ends_with(".ron") {
        ron::parse_ron_schema(path, &source)
    } else {
        Err(LoaderError {
            path: path.to_path_buf(),
            line: None,
            col: None,
            message: "unsupported schema extension (expected *.cult.ron or *.ron)".to_string(),
        })
    }
}
