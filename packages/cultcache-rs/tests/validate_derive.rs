//! Behavioral tests for `#[cultcache(validate = "path::to::fn")]` on `DatabaseEntry` and `CultSlots`.

use std::fmt;

use cultcache_rs::CultCache;
use cultcache_rs::CultSlots;
use cultcache_rs::DatabaseEntry;
use cultcache_rs::decode_payload;

#[derive(Debug)]
struct RangeError {
    message: String,
}

impl fmt::Display for RangeError {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.write_str(&self.message)
    }
}

mod entry_mod {
    use super::*;

    #[derive(Clone, Debug, PartialEq, DatabaseEntry)]
    #[cultcache(type = "tests.validated_entry", schema = "tests.validated_entry.v1", validate = "Self::validate")]
    pub struct ValidatedEntry {
        #[cultcache(key = 0)]
        min: i32,
        #[cultcache(key = 1)]
        max: i32,
        #[cultcache(key = 2, bytes)]
        payload: Vec<u8>,
    }

    impl ValidatedEntry {
        pub fn new(min: i32, max: i32, payload: Vec<u8>) -> Result<Self, RangeError> {
            Self::validate(Self { min, max, payload })
        }

        fn validate(self) -> Result<Self, RangeError> {
            if self.min > self.max {
                return Err(RangeError {
                    message: format!("min ({}) must not exceed max ({})", self.min, self.max),
                });
            }
            if self.payload.is_empty() {
                return Err(RangeError {
                    message: "payload must not be empty".to_string(),
                });
            }
            Ok(self)
        }

        pub fn min(&self) -> i32 {
            self.min
        }

        pub fn max(&self) -> i32 {
            self.max
        }

        pub fn payload(&self) -> &[u8] {
            &self.payload
        }
    }
}

mod slots_mod {
    use super::*;

    #[derive(Clone, Debug, PartialEq, CultSlots)]
    #[cultcache(validate = "Self::validate")]
    pub struct ValidatedRange {
        #[cultcache(key = 0)]
        start: i32,
        #[cultcache(key = 1)]
        end: i32,
    }

    impl ValidatedRange {
        pub fn new(start: i32, end: i32) -> Result<Self, String> {
            Self::validate(Self { start, end })
        }

        fn validate(self) -> Result<Self, String> {
            if self.start >= self.end {
                return Err("slot range start must be strictly less than end".to_string());
            }
            Ok(self)
        }

        pub fn start(&self) -> i32 {
            self.start
        }

        pub fn end(&self) -> i32 {
            self.end
        }
    }
}

#[test]
fn database_entry_validate_accepts_valid_and_refuses_invalid_on_decode() {
    let valid = entry_mod::ValidatedEntry::new(2, 5, vec![1, 2, 3]).unwrap();
    let encoded = rmp_serde::to_vec(&valid).unwrap();

    let decoded: entry_mod::ValidatedEntry = decode_payload(&encoded).unwrap();
    assert_eq!(decoded, valid);
    assert_eq!((decoded.min(), decoded.max(), decoded.payload()), (2, 5, &[1, 2, 3][..]));

    // Roundtrip through CultCache store.
    let mut cache = CultCache::new();
    cache.register_entry_type::<entry_mod::ValidatedEntry>().unwrap();
    cache.put("ok", &valid).unwrap();
    assert_eq!(cache.get::<entry_mod::ValidatedEntry>("ok").unwrap(), Some(valid));

    // Invalid ordering on wire payload triggers validator message via rmp_serde, and is refused by decode_payload.
    let bad_bounds = rmp_serde::to_vec(&(10i32, 3i32, serde_bytes::Bytes::new(&[1u8]))).unwrap();
    let msg = rmp_serde::from_slice::<entry_mod::ValidatedEntry>(&bad_bounds)
        .unwrap_err()
        .to_string();
    assert!(msg.contains("min (10) must not exceed max (3)"), "unexpected error: {msg}");
    assert!(decode_payload::<entry_mod::ValidatedEntry>(&bad_bounds).is_err());

    // Invalid bytes emptiness triggers validator message.
    let bad_bytes = rmp_serde::to_vec(&(1i32, 3i32, serde_bytes::Bytes::new(&[]))).unwrap();
    let err = rmp_serde::from_slice::<entry_mod::ValidatedEntry>(&bad_bytes).unwrap_err();
    let msg = err.to_string();
    assert!(msg.contains("payload must not be empty"), "unexpected error: {msg}");
}

#[test]
fn cult_slots_validate_accepts_valid_and_refuses_invalid_on_decode() {
    let valid = slots_mod::ValidatedRange::new(1, 9).unwrap();
    let encoded = rmp_serde::to_vec(&valid).unwrap();

    let decoded: slots_mod::ValidatedRange = rmp_serde::from_slice(&encoded).unwrap();
    assert_eq!(decoded, valid);
    assert_eq!((decoded.start(), decoded.end()), (1, 9));

    let bad = rmp_serde::to_vec(&(9i32, 9i32)).unwrap();
    let err = rmp_serde::from_slice::<slots_mod::ValidatedRange>(&bad).unwrap_err();
    let msg = err.to_string();
    assert!(msg.contains("slot range start must be strictly less than end"), "unexpected error: {msg}");
}
