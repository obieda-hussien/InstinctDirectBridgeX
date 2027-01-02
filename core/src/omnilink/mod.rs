//! Standalone Rust implementation of the SERVER half of OmniLink transport
//! protocol v2.
//!
//! Written from the protocol's observable behaviour: the wire shapes, the
//! handshake order, the transcript layout, the HKDF schedule and the AEAD frame
//! layout documented in the OmniLink SDK's DESKTOP_TRANSPORT.md and required by
//! its `OmniTcpClient`. No Kotlin source was transliterated; see REPORT.md for
//! the places where behaviour had to be inferred rather than read.

pub mod codec;
pub mod crypto;
pub mod handshake;
pub mod identity;
pub mod serve;
pub mod multiplex;
pub mod reliable;
pub mod transfer;
pub mod session;
pub mod trust;

use serde::{Deserialize, Serialize};

pub const PROTOCOL_VERSION: u32 = 2;
pub const DEFAULT_PORT: u16 = 49371;
pub const DEFAULT_CONNECT_TIMEOUT_MS: u64 = 10_000;
pub const DEFAULT_HANDSHAKE_TIMEOUT_MS: u64 = 10_000;
pub const DEFAULT_MAX_CLOCK_SKEW_MS: i64 = 5 * 60 * 1000;
pub const DEFAULT_MAX_ENCRYPTED_FRAME_BYTES: usize = 4 * 1024 * 1024;
pub const MAX_HANDSHAKE_FRAME_BYTES: usize = 64 * 1024;
pub const TRANSPORT_PING: &str = "_transport.ping";
pub const TRANSPORT_PONG: &str = "_transport.pong";
/// A peer asking to be forgotten, and the answer. Transport-level in the SDK since 3.1.0: authorised by trust level
/// rather than by an application ACL, because "forget me" must not depend on the grants it is asking to drop.
pub const TRANSPORT_UNPAIR: &str = "_transport.unpair";
pub const TRANSPORT_UNPAIRED: &str = "_transport.unpaired";
/// The answer to a request this bridge cannot take right now. Transport-level, so a client can tell "busy, retry" from
/// "refused, do not", and so the session survives a burst instead of dying with it.
pub const TRANSPORT_REFUSED: &str = "_transport.refused";

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "SCREAMING_SNAKE_CASE")]
pub enum PeerRole {
    Android,
    Desktop,
    Service,
    Test,
}

pub fn default_supported_features() -> Vec<String> {
    [
        "encrypted_frames",
        "capability_policy",
        "replay_protection",
        "directional_acl",
        "resumable_transfer_v1",
    ]
    .iter()
    .map(|s| s.to_string())
    .collect()
}

fn is_default_protocol_version(v: &u32) -> bool {
    *v == PROTOCOL_VERSION
}

fn is_empty_vec(v: &Vec<String>) -> bool {
    v.is_empty()
}

fn is_default_features(v: &Vec<String>) -> bool {
    *v == default_supported_features()
}

/// Client -> server opening frame.
#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ClientHello {
    #[serde(default = "default_protocol_version_value", skip_serializing_if = "is_default_protocol_version")]
    pub protocol_version: u32,
    pub peer_id: String,
    pub role: PeerRole,
    pub identity_public_key_hex: String,
    pub ephemeral_public_key_hex: String,
    pub nonce_hex: String,
    pub timestamp_epoch_ms: i64,
    #[serde(default, skip_serializing_if = "is_empty_vec")]
    pub platform_signer_sha256: Vec<String>,
    #[serde(default = "default_supported_features", skip_serializing_if = "is_default_features")]
    pub supported_features: Vec<String>,
}

/// Server -> client hello body (the part that is signed).
#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ServerHelloUnsigned {
    #[serde(default = "default_protocol_version_value", skip_serializing_if = "is_default_protocol_version")]
    pub protocol_version: u32,
    pub peer_id: String,
    pub role: PeerRole,
    pub identity_public_key_hex: String,
    pub ephemeral_public_key_hex: String,
    pub nonce_hex: String,
    pub timestamp_epoch_ms: i64,
    #[serde(default, skip_serializing_if = "is_empty_vec")]
    pub platform_signer_sha256: Vec<String>,
    #[serde(default = "default_supported_features", skip_serializing_if = "is_default_features")]
    pub supported_features: Vec<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ServerHandshakeResponse {
    pub accepted: bool,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub hello: Option<ServerHelloUnsigned>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub signature_hex: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub rejection_code: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub rejection_message: Option<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ClientProof {
    pub signature_hex: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct HandshakeFinished {
    pub accepted: bool,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub confirmation_signature_hex: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub rejection_code: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub rejection_message: Option<String>,
}

fn default_protocol_version_value() -> u32 {
    PROTOCOL_VERSION
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "SCREAMING_SNAKE_CASE")]
pub enum TransportMessageType {
    Request,
    Response,
    Event,
    StreamChunk,
    Control,
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct TransportMessage {
    pub msg_type: TransportMessageType,
    pub capability: String,
    pub correlation_id: Option<String>,
    pub metadata: Vec<(String, String)>,
    pub payload: Vec<u8>,
}

impl TransportMessage {
    pub fn request(capability: &str, correlation_id: Option<&str>, payload: Vec<u8>) -> Self {
        Self {
            msg_type: TransportMessageType::Request,
            capability: capability.to_string(),
            correlation_id: correlation_id.map(|s| s.to_string()),
            metadata: Vec::new(),
            payload,
        }
    }

    pub fn response(capability: &str, correlation_id: Option<&str>, payload: Vec<u8>) -> Self {
        Self {
            msg_type: TransportMessageType::Response,
            capability: capability.to_string(),
            correlation_id: correlation_id.map(|s| s.to_string()),
            metadata: Vec::new(),
            payload,
        }
    }
}

#[derive(Debug, Clone)]
pub struct TransportConfig {
    pub connect_timeout_ms: u64,
    pub handshake_timeout_ms: u64,
    pub max_clock_skew_ms: i64,
    pub max_encrypted_frame_bytes: usize,
}

impl Default for TransportConfig {
    fn default() -> Self {
        Self {
            connect_timeout_ms: DEFAULT_CONNECT_TIMEOUT_MS,
            handshake_timeout_ms: DEFAULT_HANDSHAKE_TIMEOUT_MS,
            max_clock_skew_ms: DEFAULT_MAX_CLOCK_SKEW_MS,
            max_encrypted_frame_bytes: DEFAULT_MAX_ENCRYPTED_FRAME_BYTES,
        }
    }
}

#[derive(Debug)]
pub enum TransportError {
    Io(std::io::Error),
    Protocol(String),
    Authentication(String),
    Authorization(String),
    Rejected { code: String, message: String },
    FrameTooLarge(String),
    Replay(String),
}

impl std::fmt::Display for TransportError {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        match self {
            TransportError::Io(e) => write!(f, "io: {e}"),
            TransportError::Protocol(m) => write!(f, "protocol: {m}"),
            TransportError::Authentication(m) => write!(f, "authentication: {m}"),
            TransportError::Authorization(m) => write!(f, "authorization: {m}"),
            TransportError::Rejected { code, message } => write!(f, "rejected {code}: {message}"),
            TransportError::FrameTooLarge(m) => write!(f, "frame too large: {m}"),
            TransportError::Replay(m) => write!(f, "replay: {m}"),
        }
    }
}

impl std::error::Error for TransportError {}

impl From<std::io::Error> for TransportError {
    fn from(e: std::io::Error) -> Self {
        TransportError::Io(e)
    }
}
