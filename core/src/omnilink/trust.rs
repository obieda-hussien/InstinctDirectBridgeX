//! Pinned peer trust, trust ceilings and capability ACLs.

use serde::{Deserialize, Serialize};

use crate::omnilink::crypto::normalize_fingerprint;
use crate::omnilink::{PeerRole, TRANSPORT_PING, TRANSPORT_PONG, TRANSPORT_UNPAIR, TRANSPORT_UNPAIRED};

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
    capability == TRANSPORT_PING
        || capability == TRANSPORT_PONG
        || capability == TRANSPORT_UNPAIR
        || capability == TRANSPORT_UNPAIRED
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

    /// Removes a peer's record, for a store that can forget. The default says it cannot, so a read-only store keeps
    /// working and the caller reports that the record was not removed rather than pretending it was.
    fn forget(&self, _peer_id: &str) -> bool {
        false
    }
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

    fn forget(&self, peer_id: &str) -> bool {
        self.records.write().map(|mut records| records.remove(peer_id).is_some()).unwrap_or(false)
    }
}

pub fn now_epoch_ms() -> i64 {
    std::time::SystemTime::now()
        .duration_since(std::time::UNIX_EPOCH)
        .map(|d| d.as_millis() as i64)
        .unwrap_or(0)
}

#[cfg(test)]
mod tests {
    use super::*;

    fn record(level: TransportTrustLevel, inbound: Vec<&str>) -> PeerTrustRecord {
        PeerTrustRecord {
            peer_id: "omnidev-android".to_string(),
            public_key_sha256: "0".repeat(64),
            trust_level: level,
            inbound_capabilities: inbound.into_iter().map(str::to_string).collect(),
            outbound_capabilities: Vec::new(),
            expected_platform_signer_sha256: Vec::new(),
            expires_at_epoch_ms: None,
            notes: None,
        }
    }

    #[test]
    fn unpair_is_allowed_by_trust_level_and_not_by_the_acl() {
        // The rule the SDK states for 3.1.0: "forget me" must not depend on the grants it is asking to drop. A peer
        // whose ACL names no capabilities at all can still ask, and an untrusted one cannot.
        let paired = record(TransportTrustLevel::FirstParty, vec![]);
        assert!(paired.permits_inbound(TRANSPORT_UNPAIR, 0));
        assert!(paired.permits_inbound(TRANSPORT_UNPAIRED, 0));
        let untrusted = record(TransportTrustLevel::Untrusted, vec![]);
        assert!(!untrusted.permits_inbound(TRANSPORT_UNPAIR, 0));
    }

    #[test]
    fn forgetting_removes_only_that_peer() {
        let store = InMemoryPeerTrustStore::new(vec![
            record(TransportTrustLevel::FirstParty, vec!["chat.*"]),
            PeerTrustRecord { peer_id: "other-peer".to_string(), ..record(TransportTrustLevel::FirstParty, vec!["desktop.*"]) },
        ]);
        assert!(store.forget("omnidev-android"));
        assert!(store.get("omnidev-android").is_none());
        assert!(store.get("other-peer").is_some(), "forgetting one peer must not touch another");
        assert!(!store.forget("omnidev-android"), "forgetting twice is not a second removal");
    }

    #[test]
    fn a_store_that_cannot_forget_says_so() {
        struct ReadOnly(PeerTrustRecord);
        impl PeerTrustStore for ReadOnly {
            fn get(&self, peer_id: &str) -> Option<PeerTrustRecord> {
                (self.0.peer_id == peer_id).then(|| self.0.clone())
            }
            fn put(&self, _record: PeerTrustRecord) {}
        }
        let store = ReadOnly(record(TransportTrustLevel::FirstParty, vec![]));
        assert!(!store.forget("omnidev-android"));
    }
}
