//! Self-contained parity crate exercising all `cultgen` slots IR features.
//!
//! `CommandResult` is `FactoryOnly` — direct struct literal (`E0451`) and field reads (`E0616`) fail:
//! ```compile_fail,E0451
//! use cultgen_parity::generated::{CommandResult, Outcome, Seq};
//! let _ = CommandResult {
//!     invocation_id: "inv".into(),
//!     seq: Seq::try_new(1).unwrap(),
//!     outcome: Outcome::Cancelled,
//! };
//! ```
//!
//! ```compile_fail,E0616
//! use cultgen_parity::generated::{CommandInvocation, CommandResult, Seq};
//! let inv = CommandInvocation { invocation_id: "inv".into(), seq: Seq::try_new(1).unwrap() };
//! let res = CommandResult::cancelled(&inv, Seq::try_new(1).unwrap());
//! let _ = res.invocation_id;
//! ```
//!
//! ```compile_fail,E0616
//! use cultgen_parity::generated::{CommandInvocation, CommandResult, Seq};
//! let inv = CommandInvocation { invocation_id: "inv".into(), seq: Seq::try_new(1).unwrap() };
//! let mut res = CommandResult::cancelled(&inv, Seq::try_new(1).unwrap());
//! res.invocation_id = "other".into();
//! ```
//!
//! ```compile_fail,E0277
//! use cultgen_parity::generated::CommandResult;
//! let _ = CommandResult::default();
//! ```
//!
//! ```compile_fail,E0277
//! use cultgen_parity::generated::{CommandResult, Outcome, Seq};
//! let _ = CommandResult::from(("inv".to_string(), Seq::try_new(1).unwrap(), Outcome::Cancelled));
//! ```
//!
//! `ValidatedPayload` and `ValidatedDoc` (`validate = true`) have `pub(crate)` fields, so external
//! callers cannot bypass `new(...)` via struct literal (`E0451`) or mutate fields (`E0616`):
//! ```compile_fail,E0451
//! use cultgen_parity::generated::ValidatedPayload;
//! let _ = ValidatedPayload {
//!     label: "ok".into(),
//!     raw: vec![1],
//!     note: None,
//! };
//! ```
//!
//! ```compile_fail,E0616
//! use cultgen_parity::generated::ValidatedDoc;
//! let doc = ValidatedDoc::new("ok", vec![1], None).unwrap();
//! let _ = doc.title;
//! ```
//!
//! Domain newtypes (`Seq`, `Segment`, etc.) have private fields — only `try_new` constructs them (`E0423`):
//! ```compile_fail,E0423
//! use cultgen_parity::generated::Seq;
//! let _ = Seq(0);
//! ```

pub mod generated;

pub mod keys {
    use crate::generated::Seq;

    pub fn result_key(invocation_id: &str, seq: Seq) -> String {
        format!("{}:{}", invocation_id, seq.get())
    }
}

impl generated::ValidatedPayload {
    pub(crate) fn validate(self) -> Result<Self, generated::ParityDomainError> {
        if self.label == "forbidden" {
            return Err(generated::ParityDomainError::new(
                "ValidatedPayload",
                "label",
                "label must not be 'forbidden'",
            ));
        }
        if self.raw.is_empty() {
            return Err(generated::ParityDomainError::new(
                "ValidatedPayload",
                "raw",
                "raw bytes must not be empty",
            ));
        }
        Ok(self)
    }
}

impl generated::ValidatedDoc {
    pub(crate) fn validate(self) -> Result<Self, generated::ParityDomainError> {
        if self.title == "forbidden" {
            return Err(generated::ParityDomainError::new(
                "ValidatedDoc",
                "title",
                "title must not be 'forbidden'",
            ));
        }
        if self.payload.is_empty() {
            return Err(generated::ParityDomainError::new(
                "ValidatedDoc",
                "payload",
                "payload bytes must not be empty",
            ));
        }
        Ok(self)
    }
}

impl generated::ValidatedResult {
    pub(crate) fn validate(self) -> Result<Self, generated::ParityDomainError> {
        if self.invocation_id() == "forbidden" {
            return Err(generated::ParityDomainError::new(
                "ValidatedResult",
                "invocation_id",
                "invocation_id must not be 'forbidden'",
            ));
        }
        Ok(self)
    }
}
