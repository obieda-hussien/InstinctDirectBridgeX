//! Pinned peer trust, trust ceilings and capability ACLs.

use serde::{Deserialize, Serialize};

use crate::omnilink::crypto::normalize_fingerprint;
use crate::omnilink::{PeerRole, TRANSPORT_PING, TRANSPORT_PONG};

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "SCREAMING_SNAKE_CASE")]
pub enum TransportTrustLevel {
    Untrusted,
    Paired,
    TrustedPartner,
    FirstParty,
    Core,
}

impl TransportTrustLevel {
    pub fn rank(&self) -> u8 {
        match self {
            TransportTrustLevel::Untrusted => 0,
            TransportTrustLevel::Paired => 1,
            TransportTrustLevel::TrustedPartner => 2,
            TransportTrustLevel::FirstParty => 3,
            TransportTrustLevel::Core => 4,
        }
    }

    fn allows_any_capability(&self, capability: &str) -> bool {
        match self {
            TransportTrustLevel::Untrusted => false,
            TransportTrustLevel::Paired => is_chat_sandbox_capability(capability),
            TransportTrustLevel::TrustedPartner
            | TransportTrustLevel::FirstParty
            | TransportTrustLevel::Core => true,
        }
    }
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PeerTrustRecord {
    pub peer_id: String,
    pub public_key_sha256: String,
    pub trust_level: TransportTrustLevel,
    #[serde(default)]
    pub inbound_capabilities: Vec<String>,
    #[serde(default)]
    pub outbound_capabilities: Vec<String>,
    #[serde(default)]
    pub expected_platform_signer_sha256: Vec<String>,
    #[serde(default)]
    pub expires_at_epoch_ms: Option<i64>,
    #[serde(default)]
    pub notes: Option<String>,
}

impl PeerTrustRecord {
    pub fn is_expired(&self, now_epoch_ms: i64) -> bool {
        match self.expires_at_epoch_ms {
            Some(expires) => now_epoch_ms >= expires,
            None => false,
        }
    }

    pub fn permits_inbound(&self, capability: &str, now_epoch_ms: i64) -> bool {
        if self.is_expired(now_epoch_ms) {
            return false;
        }
        if is_internal_transport_capability(capability) {
            return self.trust_level != TransportTrustLevel::Untrusted;
        }
        self.trust_level.allows_any_capability(capability)
            && matches_capability(&self.inbound_capabilities, capability)
    }

    pub fn permits_outbound(&self, capability: &str, now_epoch_ms: i64) -> bool {
        if self.is_expired(now_epoch_ms) {
            return false;
        }
        if is_internal_transport_capability(capability) {
            return self.trust_level != TransportTrustLevel::Untrusted;
        }
        self.trust_level.allows_any_capability(capability)
            && matches_capability(&self.outbound_capabilities, capability)
    }

    pub fn verify_candidate(&self, candidate: &PeerCandidate, now_epoch_ms: i64) -> bool {
        if self.peer_id != candidate.peer_id {
            return false;
        }
        if normalize_fingerprint(&self.public_key_sha256) != normalize_fingerprint(&candidate.public_key_sha256) {
            return false;
        }
        if !self.expected_platform_signer_sha256.is_empty() {
            let expected: Vec<String> = self
                .expected_platform_signer_sha256
                .iter()
                .map(|s| normalize_fingerprint(s))
                .collect();
            let actual: Vec<String> = candidate
                .platform_signer_sha256
                .iter()
                .map(|s| normalize_fingerprint(s))
                .collect();
            if !expected.iter().all(|e| actual.contains(e)) {
                return false;
            }
        }
        !self.is_expired(now_epoch_ms)
    }
}

#[derive(Debug, Clone)]
pub struct PeerCandidate {
    pub peer_id: String,
    pub role: PeerRole,
    pub public_key_sha256: String,
    pub platform_signer_sha256: Vec<String>,
    pub pairing_code: String,
}

fn is_internal_transport_capability(capability: &str) -> bool {
    capability == TRANSPORT_PING || capability == TRANSPORT_PONG
}

fn is_chat_sandbox_capability(capability: &str) -> bool {
    ["chat.", "search.", "summarize.", "translate.", "extract."]
        .iter()
        .any(|prefix| capability.starts_with(prefix))
}

fn matches_capability(patterns: &[String], capability: &str) -> bool {
    patterns.iter().any(|pattern| {
        if pattern == "*" {
            true
        } else if let Some(prefix) = pattern.strip_suffix(".*") {
            capability.starts_with(prefix)
        } else {
            pattern == capability
        }
    })
}

pub trait PeerTrustStore: Send + Sync {
    fn get(&self, peer_id: &str) -> Option<PeerTrustRecord>;
    fn put(&self, record: PeerTrustRecord);
}

#[derive(Default)]
pub struct InMemoryPeerTrustStore {
    records: std::sync::RwLock<std::collections::HashMap<String, PeerTrustRecord>>,
}

impl InMemoryPeerTrustStore {
    pub fn new(records: Vec<PeerTrustRecord>) -> Self {
        let map = records.into_iter().map(|r| (r.peer_id.clone(), r)).collect();
        Self {
            records: std::sync::RwLock::new(map),
        }
    }
}

impl PeerTrustStore for InMemoryPeerTrustStore {
    fn get(&self, peer_id: &str) -> Option<PeerTrustRecord> {
        self.records.read().unwrap().get(peer_id).cloned()
    }

    fn put(&self, record: PeerTrustRecord) {
        self.records.write().unwrap().insert(record.peer_id.clone(), record);
    }
}

pub fn now_epoch_ms() -> i64 {
    std::time::SystemTime::now()
        .duration_since(std::time::UNIX_EPOCH)
        .map(|d| d.as_millis() as i64)
        .unwrap_or(0)
}
