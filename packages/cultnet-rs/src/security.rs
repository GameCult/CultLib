use aes_gcm::Aes256Gcm;
use aes_gcm::KeyInit;
use aes_gcm::Nonce;
use aes_gcm::aead::Aead;
use aes_gcm::aead::Payload;
use anyhow::Result;
use anyhow::anyhow;
use base64::Engine;
use base64::engine::general_purpose::URL_SAFE_NO_PAD;
use chrono::DateTime;
use chrono::TimeZone;
use chrono::Utc;
use hmac::Hmac;
use hmac::Mac;
use rand::RngCore;
use sha2::Digest;
use sha2::Sha256;
use uuid::Uuid;

const NONCE_LENGTH: usize = 12;
const TAG_LENGTH: usize = 16;
const FIELD_NONCE_SALT: &[u8] = b"cultnet.field-nonce.v1";
type HmacSha256 = Hmac<Sha256>;

#[derive(Clone, PartialEq, Eq)]
pub struct CultNetClientSecurityOptions {
    pub connection_key: String,
    encryption_key: [u8; 32],
}

impl std::fmt::Debug for CultNetClientSecurityOptions {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        f.debug_struct("CultNetClientSecurityOptions")
            .field("connection_key", &"[REDACTED]")
            .field("encryption_key", &"[REDACTED]")
            .finish()
    }
}

impl CultNetClientSecurityOptions {
    pub fn new(connection_key: impl Into<String>) -> Result<Self> {
        let connection_key = connection_key.into();
        if connection_key.trim().is_empty() {
            return Err(anyhow!("Connection key must be provided"));
        }
        let encryption_key = sha256(connection_key.as_bytes());
        Ok(Self {
            connection_key,
            encryption_key,
        })
    }

    pub fn development() -> Self {
        Self::new("gamecult-dev-connection-key").expect("development key is valid")
    }

    pub fn encryption_key(&self) -> [u8; 32] {
        self.encryption_key
    }
}

#[derive(Clone, PartialEq, Eq)]
pub struct CultNetServerSecurityOptions {
    client: CultNetClientSecurityOptions,
    pub session_signing_secret: String,
    session_signing_key: [u8; 32],
    pub is_development: bool,
}

impl std::fmt::Debug for CultNetServerSecurityOptions {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        f.debug_struct("CultNetServerSecurityOptions")
            .field("connection_key", &"[REDACTED]")
            .field("session_signing_secret", &"[REDACTED]")
            .field("session_signing_key", &"[REDACTED]")
            .field("is_development", &self.is_development)
            .finish()
    }
}

impl CultNetServerSecurityOptions {
    pub fn new(
        connection_key: impl Into<String>,
        session_signing_secret: impl Into<String>,
        is_development: bool,
    ) -> Result<Self> {
        let session_signing_secret = session_signing_secret.into();
        if session_signing_secret.trim().is_empty() {
            return Err(anyhow!("Session signing secret must be provided"));
        }
        Ok(Self {
            client: CultNetClientSecurityOptions::new(connection_key)?,
            session_signing_key: sha256(session_signing_secret.as_bytes()),
            session_signing_secret,
            is_development,
        })
    }

    pub fn development() -> Self {
        Self::new(
            "gamecult-dev-connection-key",
            "gamecult-dev-session-signing-secret",
            true,
        )
        .expect("development security config is valid")
    }

    pub fn to_client_options(&self) -> CultNetClientSecurityOptions {
        self.client.clone()
    }

    pub fn encryption_key(&self) -> [u8; 32] {
        self.client.encryption_key()
    }

    pub fn session_signing_key(&self) -> [u8; 32] {
        self.session_signing_key
    }
}

pub trait CultNetEncryptionOptions {
    fn encryption_key(&self) -> [u8; 32];
}

impl CultNetEncryptionOptions for CultNetClientSecurityOptions {
    fn encryption_key(&self) -> [u8; 32] {
        self.encryption_key()
    }
}

impl CultNetEncryptionOptions for CultNetServerSecurityOptions {
    fn encryption_key(&self) -> [u8; 32] {
        self.encryption_key()
    }
}

#[derive(Clone, Debug, PartialEq, Eq)]
pub struct ValidatedCultNetSessionToken {
    pub user_id: String,
    pub expires_at_utc: DateTime<Utc>,
    pub session_version: i64,
}

pub struct CultNetSecret;

impl CultNetSecret {
    pub fn new_nonce() -> [u8; NONCE_LENGTH] {
        let mut nonce = [0_u8; NONCE_LENGTH];
        rand::rng().fill_bytes(&mut nonce);
        nonce
    }

    /// Derives a domain-separated 96-bit AES-GCM field nonce from a 12-byte master nonce
    /// using HMAC-SHA256 (`cultnet.field-nonce.v1`), matching C#/TypeScript/Python.
    pub fn derive_field_nonce(master_nonce: &[u8], domain: &str) -> Result<[u8; NONCE_LENGTH]> {
        let master_nonce = validate_nonce(master_nonce)?;
        if domain.is_empty() {
            return Err(anyhow!("Domain must be provided."));
        }
        let prk = hmac_sha256(FIELD_NONCE_SALT, master_nonce)?;
        let okm = hmac_sha256(&prk, domain.as_bytes())?;
        let mut derived = [0_u8; NONCE_LENGTH];
        derived.copy_from_slice(&okm[..NONCE_LENGTH]);
        Ok(derived)
    }

    pub fn encrypt_string(
        input: Option<&str>,
        nonce: &[u8],
        options: &impl CultNetEncryptionOptions,
    ) -> Result<Option<Vec<u8>>> {
        let Some(input) = input.filter(|value| !value.is_empty()) else {
            return Ok(None);
        };
        Ok(Some(Self::encrypt_bytes(input.as_bytes(), nonce, options)?))
    }

    pub fn decrypt_string(
        encrypted: Option<&[u8]>,
        nonce: Option<&[u8]>,
        options: &impl CultNetEncryptionOptions,
    ) -> Result<Option<String>> {
        let (Some(encrypted), Some(nonce)) = (encrypted, nonce) else {
            return Ok(None);
        };
        let bytes = Self::decrypt_bytes(encrypted, nonce, options)?;
        Ok(Some(String::from_utf8(bytes)?))
    }

    /// Encrypts `input` with AES-256-GCM and serializes `[tag(16) || ciphertext]`
    /// to match C# (`Secret.cs`), TypeScript (`security.ts`), and Python (`security.py`).
    pub fn encrypt_bytes(
        input: &[u8],
        nonce: &[u8],
        options: &impl CultNetEncryptionOptions,
    ) -> Result<Vec<u8>> {
        let nonce = validate_nonce(nonce)?;
        let cipher = Aes256Gcm::new_from_slice(&options.encryption_key())?;
        let encrypted = cipher
            .encrypt(
                Nonce::from_slice(nonce),
                Payload {
                    msg: input,
                    aad: &[],
                },
            )
            .map_err(|_| anyhow!("AES-GCM encryption failed"))?;
        let ct_len = encrypted
            .len()
            .checked_sub(TAG_LENGTH)
            .ok_or_else(|| anyhow!("AES-GCM output missing authentication tag"))?;
        let mut wire = Vec::with_capacity(encrypted.len());
        wire.extend_from_slice(&encrypted[ct_len..]);
        wire.extend_from_slice(&encrypted[..ct_len]);
        Ok(wire)
    }

    /// Decrypts AES-256-GCM payloads serialized as `[tag(16) || ciphertext]`.
    pub fn decrypt_bytes(
        encrypted: &[u8],
        nonce: &[u8],
        options: &impl CultNetEncryptionOptions,
    ) -> Result<Vec<u8>> {
        let nonce = validate_nonce(nonce)?;
        if encrypted.len() < TAG_LENGTH {
            return Err(anyhow!("Invalid encrypted data"));
        }
        let cipher = Aes256Gcm::new_from_slice(&options.encryption_key())?;
        let tag = &encrypted[..TAG_LENGTH];
        let ciphertext = &encrypted[TAG_LENGTH..];
        let mut combined = Vec::with_capacity(encrypted.len());
        combined.extend_from_slice(ciphertext);
        combined.extend_from_slice(tag);
        cipher
            .decrypt(
                Nonce::from_slice(nonce),
                Payload {
                    msg: &combined,
                    aad: &[],
                },
            )
            .map_err(|_| anyhow!("AES-GCM decryption failed"))
    }

    /// Creates a 3-part versioned HMAC-SHA256 session token (`{user_id}|{expires_unix}|{session_version}`)
    /// with default `session_version = 0` matching C# (`Secret.CreateSessionToken`) and Python.
    pub fn create_session_token(
        user_id: &str,
        expires_at_utc: DateTime<Utc>,
        options: &CultNetServerSecurityOptions,
    ) -> Result<String> {
        Self::create_session_token_with_version(user_id, expires_at_utc, 0, options)
    }

    /// Creates a 3-part versioned HMAC-SHA256 session token (`{user_id}|{expires_unix}|{session_version}`).
    /// Valid UUID/GUID user IDs are normalized to 32-character lowercase hex (`N` format) for
    /// cross-runtime parity with C#, TypeScript, and Python.
    pub fn create_session_token_with_version(
        user_id: &str,
        expires_at_utc: DateTime<Utc>,
        session_version: i64,
        options: &CultNetServerSecurityOptions,
    ) -> Result<String> {
        if session_version < 0 {
            return Err(anyhow!("Session version must be non-negative"));
        }
        let trimmed = user_id.trim();
        if trimmed.is_empty() || trimmed.contains('|') {
            return Err(anyhow!("Session token user_id must be non-empty and cannot contain '|'"));
        }
        let normalized_user_id = match Uuid::parse_str(trimmed) {
            Ok(uuid) => uuid.simple().to_string(),
            Err(_) => trimmed.to_string(),
        };
        let payload = format!(
            "{}|{}|{}",
            normalized_user_id,
            expires_at_utc.timestamp(),
            session_version
        );
        let signature = hmac_sha256(&options.session_signing_key(), payload.as_bytes())?;
        Ok(format!(
            "{}.{}",
            URL_SAFE_NO_PAD.encode(payload.as_bytes()),
            URL_SAFE_NO_PAD.encode(signature)
        ))
    }

    /// Validates a 3-part (`user|expires|version`) or legacy 2-part (`user|expires`, `session_version = 0`)
    /// HMAC-SHA256 session token against the current UTC time.
    pub fn try_validate_session_token(
        token: Option<&str>,
        options: &CultNetServerSecurityOptions,
    ) -> Result<Option<ValidatedCultNetSessionToken>> {
        Self::try_validate_session_token_at(token, options, Utc::now())
    }

    /// Validates a 3-part (`user|expires|version`) or legacy 2-part (`user|expires`, `session_version = 0`)
    /// HMAC-SHA256 session token against an explicit UTC timestamp.
    pub fn try_validate_session_token_at(
        token: Option<&str>,
        options: &CultNetServerSecurityOptions,
        now_utc: DateTime<Utc>,
    ) -> Result<Option<ValidatedCultNetSessionToken>> {
        let Some(token) = token.filter(|value| !value.trim().is_empty()) else {
            return Ok(None);
        };
        let mut dot_parts = token.split('.');
        let (Some(payload_part), Some(signature_part), None) =
            (dot_parts.next(), dot_parts.next(), dot_parts.next())
        else {
            return Ok(None);
        };
        let Ok(payload) = URL_SAFE_NO_PAD.decode(payload_part) else {
            return Ok(None);
        };
        let Ok(signature) = URL_SAFE_NO_PAD.decode(signature_part) else {
            return Ok(None);
        };
        let expected = hmac_sha256(&options.session_signing_key(), &payload)?;
        if !constant_time_eq(&signature, &expected) {
            return Ok(None);
        }
        let Ok(payload) = String::from_utf8(payload) else {
            return Ok(None);
        };
        let parts: Vec<&str> = payload.split('|').collect();
        if parts.len() != 2 && parts.len() != 3 {
            return Ok(None);
        }
        let user_id = parts[0];
        if user_id.is_empty() {
            return Ok(None);
        }
        let Some(expires_at_seconds) = parse_strict_nonneg_i64(parts[1]) else {
            return Ok(None);
        };
        let session_version = if parts.len() == 3 {
            let Some(v) = parse_strict_nonneg_i64(parts[2]) else {
                return Ok(None);
            };
            v
        } else {
            0
        };
        let Some(expires_at_utc) = Utc.timestamp_opt(expires_at_seconds, 0).single() else {
            return Ok(None);
        };
        if expires_at_utc <= now_utc {
            return Ok(None);
        }
        Ok(Some(ValidatedCultNetSessionToken {
            user_id: user_id.to_string(),
            expires_at_utc,
            session_version,
        }))
    }

    pub fn to_base64_url(input: &[u8]) -> String {
        URL_SAFE_NO_PAD.encode(input)
    }

    pub fn from_base64_url(input: &str) -> Result<Vec<u8>> {
        Ok(URL_SAFE_NO_PAD.decode(input)?)
    }
}

fn parse_strict_nonneg_i64(raw: &str) -> Option<i64> {
    if raw.is_empty() || !raw.bytes().all(|b| b.is_ascii_digit()) {
        return None;
    }
    raw.parse::<i64>().ok()
}

fn validate_nonce(nonce: &[u8]) -> Result<&[u8]> {
    if nonce.len() != NONCE_LENGTH {
        return Err(anyhow!("Invalid nonce"));
    }
    Ok(nonce)
}

fn sha256(input: &[u8]) -> [u8; 32] {
    Sha256::digest(input).into()
}

fn hmac_sha256(key: &[u8], input: &[u8]) -> Result<Vec<u8>> {
    let mut mac = <HmacSha256 as Mac>::new_from_slice(key)?;
    mac.update(input);
    Ok(mac.finalize().into_bytes().to_vec())
}

pub(crate) fn constant_time_eq(left: &[u8], right: &[u8]) -> bool {
    if left.len() != right.len() {
        return false;
    }
    left.iter()
        .zip(right)
        .fold(0_u8, |acc, (left, right)| acc | (left ^ right))
        == 0
}

#[cfg(test)]
mod tests {
    use super::*;

    fn hex_to_bytes(hex: &str) -> Vec<u8> {
        (0..hex.len())
            .step_by(2)
            .map(|i| u8::from_str_radix(&hex[i..i + 2], 16).unwrap())
            .collect()
    }

    #[test]
    fn aes_gcm_wire_format_matches_cross_runtime_tag_prefix_golden_vector() {
        let server_opts = CultNetServerSecurityOptions::development();
        let nonce = hex_to_bytes("000102030405060708090a0b");
        let plaintext = b"cultnet-golden-aes-gcm-v1";
        let expected_wire = hex_to_bytes(
            "57406e12d637e6610f180d45dbaf2c78fcea7ddf9d5b039a9a0f330ad80d04f30fad7c2237677b2fe8",
        );

        let encrypted = CultNetSecret::encrypt_bytes(plaintext, &nonce, &server_opts).unwrap();
        assert_eq!(encrypted, expected_wire);

        let decrypted = CultNetSecret::decrypt_bytes(&expected_wire, &nonce, &server_opts).unwrap();
        assert_eq!(decrypted, plaintext);

        // Buffers shorter than the 16-byte authentication tag must fail closed.
        assert!(CultNetSecret::decrypt_bytes(&[0_u8; 15], &nonce, &server_opts).is_err());
    }

    #[test]
    fn session_tokens_match_cross_runtime_v3_and_accept_legacy_v2_and_reject_trailing_garbage() {
        let server_opts = CultNetServerSecurityOptions::development();
        let expires = Utc.timestamp_opt(2_000_000_000, 0).single().unwrap();
        let now = Utc.timestamp_opt(1_900_000_000, 0).single().unwrap();

        // Cross-runtime golden 3-part token (hyphenated UUID normalized to N-format, session_version = 3).
        let golden_v3 = "MTEyMjMzNDQ1NTY2Nzc4ODk5YWFiYmNjZGRlZWZmMDB8MjAwMDAwMDAwMHwz.d0uU3-dnmUyg1Ogl6B-h4h4vlT8gN1CYveqfvuvLdpU";
        let emitted_v3 = CultNetSecret::create_session_token_with_version(
            "11223344-5566-7788-99AA-BBCCDDEEFF00",
            expires,
            3,
            &server_opts,
        )
        .unwrap();
        assert_eq!(emitted_v3, golden_v3);

        let validated_v3 =
            CultNetSecret::try_validate_session_token_at(Some(golden_v3), &server_opts, now)
                .unwrap()
                .expect("golden v3 token must validate");
        assert_eq!(validated_v3.user_id, "112233445566778899aabbccddeeff00");
        assert_eq!(validated_v3.expires_at_utc, expires);
        assert_eq!(validated_v3.session_version, 3);

        // Default create_session_token emits 3-part token with session_version = 0 (C#/Python parity).
        let default_token = CultNetSecret::create_session_token(
            "11223344-5566-7788-99aa-bbccddeeff00",
            expires,
            &server_opts,
        )
        .unwrap();
        let validated_default =
            CultNetSecret::try_validate_session_token_at(Some(&default_token), &server_opts, now)
                .unwrap()
                .expect("default v3 token must validate");
        assert_eq!(validated_default.session_version, 0);

        // Legacy 2-part token parses with session_version = 0.
        let golden_v2 = "MTEyMjMzNDQ1NTY2Nzc4ODk5YWFiYmNjZGRlZWZmMDB8MjAwMDAwMDAwMA.SF-OOsrBP8VbfxNosV9qAAe3Hqh500Vzd77NeZjA8cU";
        let validated_v2 =
            CultNetSecret::try_validate_session_token_at(Some(golden_v2), &server_opts, now)
                .unwrap()
                .expect("legacy v2 token must validate");
        assert_eq!(validated_v2.user_id, "112233445566778899aabbccddeeff00");
        assert_eq!(validated_v2.session_version, 0);

        // Expiry boundary (at or past expires_at_utc) must fail.
        assert!(
            CultNetSecret::try_validate_session_token_at(Some(golden_v3), &server_opts, expires)
                .unwrap()
                .is_none()
        );

        // Helper to mint arbitrary signed payloads for strict parser rejection tests.
        let sign_raw = |raw: &str| {
            let sig = hmac_sha256(&server_opts.session_signing_key(), raw.as_bytes()).unwrap();
            format!(
                "{}.{}",
                URL_SAFE_NO_PAD.encode(raw.as_bytes()),
                URL_SAFE_NO_PAD.encode(sig)
            )
        };
        for bad_payload in [
            "112233445566778899aabbccddeeff00|2000000000abc|1",
            "112233445566778899aabbccddeeff00|2000000000|1abc",
            "112233445566778899aabbccddeeff00|+2000000000|1",
            "112233445566778899aabbccddeeff00|-2000000000|1",
            "112233445566778899aabbccddeeff00|2000000000|+1",
            "112233445566778899aabbccddeeff00|2000000000|-1",
            "112233445566778899aabbccddeeff00|2000000000|1|extra",
            "|2000000000|1",
        ] {
            let bad_token = sign_raw(bad_payload);
            assert!(
                CultNetSecret::try_validate_session_token_at(
                    Some(&bad_token),
                    &server_opts,
                    now
                )
                .unwrap()
                .is_none(),
                "malformed payload {bad_payload:?} must be rejected"
            );
        }
    }

    #[test]
    fn derive_field_nonce_matches_cross_runtime_golden_vectors() {
        let master = hex_to_bytes("000102030405060708090a0b");
        assert_eq!(
            CultNetSecret::derive_field_nonce(&master, "login.auth")
                .unwrap()
                .as_slice(),
            hex_to_bytes("0d086261903400f4af7b0cb7").as_slice()
        );
        assert_eq!(
            CultNetSecret::derive_field_nonce(&master, "login.password")
                .unwrap()
                .as_slice(),
            hex_to_bytes("a2a0fd5967143c308988dc07").as_slice()
        );
        assert_eq!(
            CultNetSecret::derive_field_nonce(&master, "register.email")
                .unwrap()
                .as_slice(),
            hex_to_bytes("8c103e760e077ae818ad1120").as_slice()
        );
        assert!(CultNetSecret::derive_field_nonce(&master[..11], "login.auth").is_err());
        assert!(CultNetSecret::derive_field_nonce(&master, "").is_err());
    }
}
