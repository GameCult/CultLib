use serde::{Deserialize, Serialize};
use std::collections::BTreeMap;

fn default_union_tag() -> String {
    "kind".to_string()
}

fn default_rust_error_type() -> String {
    "DomainError".to_string()
}

fn default_list_mode() -> ListMode {
    ListMode::Immutable
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct Diagnostic {
    pub path: String,
    pub message: String,
}

impl std::fmt::Display for Diagnostic {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        write!(f, "{}: {}", self.path, self.message)
    }
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
pub enum ListMode {
    List,
    Immutable,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct Schema {
    pub package: String,
    pub cs_namespace: String,
    pub domain_exception: String,
    #[serde(default = "default_rust_error_type")]
    pub rust_error_type: String,
    #[serde(default = "default_list_mode")]
    pub list_mode: ListMode,
    #[serde(default = "default_union_tag")]
    pub union_tag: String,
    #[serde(default)]
    pub cs_keys_class: Option<String>,
    #[serde(default)]
    pub doc: Option<String>,
    #[serde(default)]
    pub domains: Vec<DomainDef>,
    #[serde(default)]
    pub records: Vec<RecordDef>,
    #[serde(default)]
    pub unions: Vec<UnionDef>,
    #[serde(default)]
    pub templates: Vec<TemplateDef>,
    #[serde(default)]
    pub instantiations: Vec<TemplateInstantiation>,
    #[serde(default)]
    pub documents: Vec<DocumentDef>,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, PartialOrd, Ord, Serialize, Deserialize)]
pub enum DomainBase {
    String,
    I32,
    I64,
    F64,
    U8,
    Channel,
    CharScalar,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub enum DomainRule {
    Present,
    NonEmpty,
    Min(f64),
    Max(f64),
    Range { min: f64, max: f64 },
    Finite,
    AsciiLen { min: usize, max: usize },
    PrintableAsciiLen { min: usize, max: usize },
    NoControl,
    Forbid(String),
    SingleScalar,
    NonNegative,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct DomainDef {
    pub name: String,
    pub base: DomainBase,
    #[serde(default)]
    pub rules: Vec<DomainRule>,
    #[serde(default)]
    pub doc: Option<String>,
}

#[derive(Debug, Clone, PartialEq, Eq, PartialOrd, Ord, Serialize, Deserialize)]
pub enum TypeRef {
    Bool,
    I32,
    I64,
    I64Bits,
    /// Explicitly represented in input AST/IR so the validator rejects bare `u64`
    /// with a structured diagnostic for JS precision safety.
    U64,
    F64,
    String,
    Bytes,
    Option(Box<TypeRef>),
    List(Box<TypeRef>),
    ImmutableArray(Box<TypeRef>),
    Named(String),
    Ref(String),
    Var(String),
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub enum DefaultValue {
    Null,
    Bool(bool),
    Int(i64),
    Float(f64),
    String(String),
    EmptyList,
    EmptyBytes,
    Variant { variant: String },
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct SlotDef {
    pub key: i64,
    pub name: String,
    pub ty: TypeRef,
    #[serde(default)]
    pub default: Option<DefaultValue>,
    #[serde(default)]
    pub convenience_default: Option<DefaultValue>,
    #[serde(default)]
    pub type_name: Option<String>,
    #[serde(default)]
    pub doc: Option<String>,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct RecordDef {
    pub name: String,
    #[serde(default)]
    pub slots: Vec<SlotDef>,
    #[serde(default)]
    pub validate: bool,
    #[serde(default)]
    pub validate_fn: Option<String>,
    #[serde(default)]
    pub cs_type_name: Option<String>,
    #[serde(default)]
    pub reserved_slots: Vec<i64>,
    #[serde(default)]
    pub breaking_version: bool,
    #[serde(default)]
    pub doc: Option<String>,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub enum ArmPayload {
    Ref(String),
    InlineStruct {
        #[serde(default)]
        name: Option<String>,
        #[serde(default)]
        slots: Vec<SlotDef>,
    },
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct ArmDef {
    pub key: i64,
    pub variant_name: String,
    #[serde(default)]
    pub payload: Option<ArmPayload>,
    #[serde(default)]
    pub cs_type_name: Option<String>,
    #[serde(default)]
    pub doc: Option<String>,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct UnionDef {
    pub name: String,
    #[serde(default)]
    pub arms: Vec<ArmDef>,
    #[serde(default)]
    pub reserved_arms: Vec<i64>,
    #[serde(default)]
    pub breaking_version: bool,
    #[serde(default)]
    pub doc: Option<String>,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct TemplateDef {
    pub name: String,
    pub params: Vec<String>,
    #[serde(default)]
    pub arms: Vec<ArmDef>,
    #[serde(default)]
    pub cs_type_name_pattern: Option<String>,
    #[serde(default)]
    pub doc: Option<String>,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct TemplateInstantiation {
    pub name: String,
    pub template: String,
    #[serde(default)]
    pub args: Vec<TypeRef>,
    #[serde(default)]
    pub cs_type_name_pattern: Option<String>,
    #[serde(default)]
    pub arm_cs_type_names: BTreeMap<String, String>,
    #[serde(default)]
    pub reserved_arms: Vec<i64>,
    #[serde(default)]
    pub breaking_version: bool,
    #[serde(default)]
    pub doc: Option<String>,
}

#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
pub enum ConstructorMode {
    #[default]
    Standard,
    FactoryOnly(FactoryOnlyDef),
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct FactoryOnlyDef {
    #[serde(default)]
    pub key_helper: Option<String>,
    #[serde(default)]
    pub cs_keys_class: Option<String>,
    #[serde(default)]
    pub factories: Vec<FactoryDef>,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct FactoryDef {
    pub name: String,
    pub cs_name: String,
    #[serde(default)]
    pub params: Vec<FactoryParamDef>,
    pub arm: FactoryArmDef,
    #[serde(default)]
    pub doc: Option<String>,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct FactoryParamDef {
    pub name: String,
    pub ty: TypeRef,
    #[serde(default)]
    pub copy_to: Vec<FactoryCopyDef>,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct FactoryCopyDef {
    pub slot: i64,
    pub field: String,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct FactoryArmDef {
    pub slot: i64,
    pub union: String,
    pub variant: String,
    #[serde(default)]
    pub args: Vec<String>,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct DocumentDef {
    pub name: String,
    pub type_id: String,
    pub schema: String,
    pub version: String,
    #[serde(default)]
    pub global: bool,
    #[serde(default)]
    pub slots: Vec<SlotDef>,
    #[serde(default)]
    pub validate: bool,
    #[serde(default)]
    pub validate_fn: Option<String>,
    #[serde(default)]
    pub constructor: ConstructorMode,
    #[serde(default)]
    pub reserved_slots: Vec<i64>,
    #[serde(default)]
    pub breaking_version: bool,
    #[serde(default)]
    pub doc: Option<String>,
}

// ============================================================================
// Normalized, monomorphized, cycle-annotated IR (`cultgen ir`)
// ============================================================================

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct NormalizedIr {
    pub package: String,
    pub cs_namespace: String,
    pub domain_exception: String,
    pub rust_error_type: String,
    pub list_mode: ListMode,
    pub union_tag: String,
    #[serde(default)]
    pub cs_keys_class: Option<String>,
    pub doc: Option<String>,
    pub domains: Vec<DomainDef>,
    pub records: Vec<NormalizedRecord>,
    pub unions: Vec<NormalizedUnion>,
    pub documents: Vec<NormalizedDocument>,
    pub sccs: Vec<Vec<String>>,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct InlineOrigin {
    pub union_name: String,
    pub variant_name: String,
    pub template_instantiation: Option<String>,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct ArmUse {
    pub union_name: String,
    pub variant_name: String,
    pub cs_type_name: String,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct NormalizedSlot {
    pub key: u16,
    pub name: String,
    pub ty: TypeRef,
    pub default: Option<DefaultValue>,
    #[serde(default)]
    pub convenience_default: Option<DefaultValue>,
    pub type_name: Option<String>,
    pub doc: Option<String>,
    pub origin_path: String,
    pub boxed_in_rust: bool,
    pub lazy_in_ts: bool,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct NormalizedRecord {
    pub name: String,
    pub origin_path: String,
    pub slots: Vec<NormalizedSlot>,
    pub validate: bool,
    pub validate_fn: Option<String>,
    pub cs_type_name: String,
    pub used_standalone: bool,
    pub used_in_arms: Vec<ArmUse>,
    pub inline_origin: Option<InlineOrigin>,
    pub reserved_slots: Vec<u16>,
    pub breaking_version: bool,
    pub doc: Option<String>,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct NormalizedArm {
    pub key: i32,
    pub variant_name: String,
    pub origin_path: String,
    pub payload_record: Option<String>,
    pub cs_type_name: Option<String>,
    pub flattened_slots: Vec<NormalizedSlot>,
    pub lazy_in_ts: bool,
    pub doc: Option<String>,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct NormalizedUnion {
    pub name: String,
    pub origin_path: String,
    pub from_template: Option<String>,
    pub arms: Vec<NormalizedArm>,
    pub reserved_arms: Vec<i32>,
    pub breaking_version: bool,
    pub doc: Option<String>,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct NormalizedDocument {
    pub name: String,
    pub origin_path: String,
    pub type_id: String,
    pub schema: String,
    pub version: String,
    pub global: bool,
    pub slots: Vec<NormalizedSlot>,
    pub validate: bool,
    pub validate_fn: Option<String>,
    pub constructor: ConstructorMode,
    pub reserved_slots: Vec<u16>,
    pub breaking_version: bool,
    pub doc: Option<String>,
}

pub fn to_pascal_case(input: &str) -> String {
    input
        .split('_')
        .filter(|part| !part.is_empty())
        .map(|part| {
            let mut chars = part.chars();
            match chars.next() {
                Some(first) => first.to_uppercase().chain(chars).collect::<String>(),
                None => String::new(),
            }
        })
        .collect()
}

pub fn to_camel_case(input: &str) -> String {
    let pascal = to_pascal_case(input);
    let mut chars = pascal.chars();
    match chars.next() {
        Some(first) => first.to_lowercase().chain(chars).collect::<String>(),
        None => String::new(),
    }
}
