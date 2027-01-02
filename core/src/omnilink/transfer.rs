//! Receiving a file from the peer, and the confirmation gate in front of it.
//!
//! The owner's rule for anything that arrives from the phone is that nothing lands without a confirmation on this
//! machine and a record of what happened. So this receiver is split in two: the phone can put bytes into a partial file
//! and prove they are the bytes it promised, and it cannot make a file appear. A transfer that has arrived intact sits
//! as `.verified` until this machine confirms it locally, and only then is it renamed into the destination.
//!
//! The wire shapes are the SDK's `TransferProtocol.kt`: `_transfer.open`, `_transfer.chunk`, `_transfer.commit`,
//! `_transfer.cancel`, with replies carrying `accepted`, `nextOffset`, `code` and `message`. The SDK's own sender is what
//! drives it in the proof, so a field name that does not match is a test that fails rather than a file that half-lands.

use std::collections::HashMap;
use std::fs::{self, OpenOptions};
use std::io::Write;
use std::path::{Path, PathBuf};
use std::sync::Mutex;
use std::time::{SystemTime, UNIX_EPOCH};

use serde::{Deserialize, Serialize};

use crate::omnilink::crypto::sha256_hex;
use crate::omnilink::TransportMessage;

pub const OPEN: &str = "_transfer.open";
pub const CHUNK: &str = "_transfer.chunk";
pub const COMMIT: &str = "_transfer.commit";
pub const CANCEL: &str = "_transfer.cancel";

/// The SDK's `TransferPolicy` defaults: sixteen gigabytes at most, one megabyte at a time.
#[derive(Debug, Clone, Copy)]
pub struct TransferPolicy {
    pub max_file_bytes: u64,
    pub max_chunk_bytes: u64,
}

impl Default for TransferPolicy {
    fn default() -> Self {
        Self { max_file_bytes: 16 * 1024 * 1024 * 1024, max_chunk_bytes: 1024 * 1024 }
    }
}

#[derive(Debug, Clone, Serialize, Deserialize, PartialEq)]
#[serde(rename_all = "camelCase")]
pub struct TransferManifest {
    pub transfer_id: String,
    pub file_name: String,
    #[serde(default = "default_mime_type")]
    pub mime_type: String,
    pub total_bytes: u64,
    pub sha256: String,
    #[serde(default = "default_chunk_bytes")]
    pub chunk_bytes: u64,
}

fn default_mime_type() -> String {
    "application/octet-stream".to_string()
}

fn default_chunk_bytes() -> u64 {
    1024 * 1024
}

#[derive(Debug, Serialize)]
struct OpenReply {
    accepted: bool,
    #[serde(rename = "nextOffset")]
    next_offset: u64,
    #[serde(skip_serializing_if = "Option::is_none")]
    code: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    message: Option<String>,
}

#[derive(Debug, Serialize)]
struct ChunkReply {
    accepted: bool,
    #[serde(rename = "nextOffset")]
    next_offset: u64,
    #[serde(skip_serializing_if = "Option::is_none")]
    code: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    message: Option<String>,
}

#[derive(Debug, Serialize)]
struct CommitReply {
    accepted: bool,
    #[serde(rename = "storedPath", skip_serializing_if = "Option::is_none")]
    stored_path: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    code: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    message: Option<String>,
}

fn refused_open(code: &str) -> Vec<u8> {
    json(&OpenReply { accepted: false, next_offset: 0, code: Some(code.to_string()), message: None })
}

fn refused_chunk(code: &str, next_offset: u64) -> Vec<u8> {
    json(&ChunkReply { accepted: false, next_offset, code: Some(code.to_string()), message: None })
}

fn refused_commit(code: &str) -> Vec<u8> {
    json(&CommitReply { accepted: false, stored_path: None, code: Some(code.to_string()), message: None })
}

fn json<T: Serialize>(value: &T) -> Vec<u8> {
    serde_json::to_vec(value).unwrap_or_else(|_| b"{\"accepted\":false,\"code\":\"reply_failed\"}".to_vec())
}

struct Active {
    owner: String,
    manifest: TransferManifest,
}

/// The receiver. One of these per process; the lock is held only for the bookkeeping, never across a write to disk that
/// could block the session's reader.
pub struct TransferReceiver {
    root: PathBuf,
    audit: PathBuf,
    policy: TransferPolicy,
    active: Mutex<HashMap<String, Active>>,
}

impl TransferReceiver {
    pub fn new(root: impl AsRef<Path>, audit: impl AsRef<Path>, policy: TransferPolicy) -> std::io::Result<Self> {
        fs::create_dir_all(root.as_ref())?;
        if let Some(parent) = audit.as_ref().parent() {
            fs::create_dir_all(parent)?;
        }
        Ok(Self {
            root: root.as_ref().to_path_buf(),
            audit: audit.as_ref().to_path_buf(),
            policy,
            active: Mutex::new(HashMap::new()),
        })
    }

    /// Answers one transfer request, or returns None when the capability is not one of ours.
    pub fn handle(&self, owner: &str, request: &TransportMessage) -> Option<Vec<u8>> {
        match request.capability.as_str() {
            OPEN => Some(self.open(owner, &request.payload)),
            CHUNK => Some(self.chunk(owner, request)),
            COMMIT => Some(self.commit(owner, String::from_utf8_lossy(&request.payload).to_string())),
            CANCEL => {
                let id = String::from_utf8_lossy(&request.payload).to_string();
                let cancelled = self.cancel(owner, &id);
                Some(format!("{{\"accepted\":{}}}", cancelled).into_bytes())
            }
            _ => None,
        }
    }

    fn open(&self, owner: &str, payload: &[u8]) -> Vec<u8> {
        let manifest: TransferManifest = match serde_json::from_slice(payload) {
            Ok(manifest) => manifest,
            Err(error) => {
                self.record(owner, "-", "open", 0, "refused", Some("invalid_manifest"));
                return json(&OpenReply {
                    accepted: false,
                    next_offset: 0,
                    code: Some("invalid_manifest".to_string()),
                    message: Some(error.to_string()),
                });
            }
        };
        if !valid_id(&manifest.transfer_id) {
            self.record(owner, &manifest.transfer_id, "open", 0, "refused", Some("invalid_transfer_id"));
            return refused_open("invalid_transfer_id");
        }
        if manifest.total_bytes > self.policy.max_file_bytes {
            self.record(owner, &manifest.transfer_id, "open", 0, "refused", Some("size_rejected"));
            return refused_open("size_rejected");
        }
        if manifest.chunk_bytes == 0 || manifest.chunk_bytes > self.policy.max_chunk_bytes {
            self.record(owner, &manifest.transfer_id, "open", 0, "refused", Some("chunk_size_rejected"));
            return refused_open("chunk_size_rejected");
        }
        if !is_sha256(&manifest.sha256) {
            self.record(owner, &manifest.transfer_id, "open", 0, "refused", Some("invalid_sha256"));
            return refused_open("invalid_sha256");
        }

        let key = transfer_key(owner, &manifest.transfer_id);
        let partial = self.partial(&key);
        let recorded = self.manifest_path(&key);

        {
            let active = match self.active.lock() {
                Ok(active) => active,
                Err(_) => return refused_open("receiver_unavailable"),
            };
            if let Some(existing) = active.get(&manifest.transfer_id) {
                if existing.owner != owner {
                    return refused_open("transfer_owned_by_other_peer");
                }
                if existing.manifest != manifest {
                    return refused_open("manifest_conflict");
                }
            }
        }
        if recorded.exists() {
            match fs::read_to_string(&recorded) {
                Ok(text) if text == serde_json::to_string(&manifest).unwrap_or_default() => {}
                _ => {
                    self.record(owner, &manifest.transfer_id, "open", 0, "refused", Some("manifest_conflict"));
                    return refused_open("manifest_conflict");
                }
            }
        }
        if partial.exists() && !recorded.exists() {
            // A partial nobody can account for is not resumed: the manifest is what makes the bytes meaningful.
            self.record(owner, &manifest.transfer_id, "open", 0, "refused", Some("unrecognized_partial"));
            return refused_open("unrecognized_partial");
        }
        if !recorded.exists() {
            if let Err(error) = fs::write(&recorded, serde_json::to_string(&manifest).unwrap_or_default()) {
                self.record(owner, &manifest.transfer_id, "open", 0, "refused", Some("manifest_not_written"));
                return json(&OpenReply {
                    accepted: false,
                    next_offset: 0,
                    code: Some("manifest_not_written".to_string()),
                    message: Some(error.to_string()),
                });
            }
        }

        let existing = if partial.exists() { fs::metadata(&partial).map(|m| m.len()).unwrap_or(0) } else { 0 };
        if existing > manifest.total_bytes {
            // More bytes than the manifest promised cannot be a prefix of the file; start again rather than guess.
            let _ = fs::remove_file(&partial);
            self.record(owner, &manifest.transfer_id, "open", 0, "restarted", Some("partial_too_long"));
            if let Ok(mut active) = self.active.lock() {
                active.insert(manifest.transfer_id.clone(), Active { owner: owner.to_string(), manifest });
            }
            return json(&OpenReply { accepted: true, next_offset: 0, code: None, message: None });
        }

        let id = manifest.transfer_id.clone();
        if let Ok(mut active) = self.active.lock() {
            active.insert(id.clone(), Active { owner: owner.to_string(), manifest });
        }
        self.record(owner, &id, "open", existing, "accepted", None);
        json(&OpenReply { accepted: true, next_offset: existing, code: None, message: None })
    }

    fn chunk(&self, owner: &str, request: &TransportMessage) -> Vec<u8> {
        let id = meta(request, "transferId").unwrap_or_default().to_string();
        if !valid_id(&id) {
            return refused_chunk("invalid_transfer_id", 0);
        }
        let manifest = {
            let active = match self.active.lock() {
                Ok(active) => active,
                Err(_) => return refused_chunk("receiver_unavailable", 0),
            };
            match active.get(&id) {
                Some(entry) if entry.owner == owner => entry.manifest.clone(),
                Some(_) => return refused_chunk("transfer_owned_by_other_peer", 0),
                None => return refused_chunk("unknown_transfer", 0),
            }
        };
        let offset = match meta(request, "offset").and_then(|value| value.parse::<u64>().ok()) {
            Some(offset) => offset,
            None => return refused_chunk("invalid_offset", 0),
        };
        if request.payload.len() as u64 > self.policy.max_chunk_bytes {
            return refused_chunk("chunk_too_large", offset);
        }
        let expected = meta(request, "chunkSha256").unwrap_or_default().to_lowercase();
        if !is_sha256(&expected) || sha256_hex(&request.payload) != expected {
            self.record(owner, &id, "chunk", request.payload.len() as u64, "refused", Some("chunk_hash_mismatch"));
            return refused_chunk("chunk_hash_mismatch", offset);
        }

        let key = transfer_key(owner, &id);
        let partial = self.partial(&key);
        let current = if partial.exists() { fs::metadata(&partial).map(|m| m.len()).unwrap_or(0) } else { 0 };
        if offset != current {
            return refused_chunk("resume_offset_mismatch", current);
        }
        if current + request.payload.len() as u64 > manifest.total_bytes {
            return refused_chunk("size_overflow", current);
        }
        let mut file = match OpenOptions::new().create(true).append(true).open(&partial) {
            Ok(file) => file,
            Err(_) => return refused_chunk("partial_not_writable", current),
        };
        if let Err(error) = file.write_all(&request.payload).and_then(|_| file.sync_all()) {
            return json(&ChunkReply {
                accepted: false,
                next_offset: current,
                code: Some("partial_not_writable".to_string()),
                message: Some(error.to_string()),
            });
        }
        let next = current + request.payload.len() as u64;
        json(&ChunkReply { accepted: true, next_offset: next, code: None, message: None })
    }

    /// The gate. A file that arrived intact is verified and marked, not stored: the rename happens in `confirm`, which
    /// only this machine can call.
    fn commit(&self, owner: &str, id: String) -> Vec<u8> {
        if !valid_id(&id) {
            return refused_commit("invalid_transfer_id");
        }
        let manifest = {
            let active = match self.active.lock() {
                Ok(active) => active,
                Err(_) => return refused_commit("receiver_unavailable"),
            };
            match active.get(&id) {
                Some(entry) if entry.owner == owner => entry.manifest.clone(),
                Some(_) => return refused_commit("transfer_owned_by_other_peer"),
                None => return refused_commit("unknown_transfer"),
            }
        };
        let key = transfer_key(owner, &id);
        let partial = self.partial(&key);
        let length = fs::metadata(&partial).map(|meta| meta.len()).unwrap_or(0);
        if !partial.is_file() || length != manifest.total_bytes {
            self.record(owner, &id, "commit", length, "refused", Some("incomplete_transfer"));
            return refused_commit("incomplete_transfer");
        }
        let digest = match sha256_file(&partial) {
            Ok(digest) => digest,
            Err(_) => return refused_commit("partial_not_readable"),
        };
        if digest != manifest.sha256.to_lowercase() {
            self.record(owner, &id, "commit", length, "refused", Some("file_hash_mismatch"));
            return refused_commit("file_hash_mismatch");
        }
        if self.destination(owner, &manifest).exists() {
            self.record(owner, &id, "commit", length, "refused", Some("destination_exists"));
            return refused_commit("destination_exists");
        }
        if let Err(error) = fs::write(self.verified(&key), digest.as_bytes()) {
            return json(&CommitReply {
                accepted: false,
                stored_path: None,
                code: Some("verification_not_recorded".to_string()),
                message: Some(error.to_string()),
            });
        }
        // Everything about the transfer checked out and it still does not land: this is the confirmation gate.
        self.record(owner, &id, "commit", length, "awaiting_confirmation", Some("awaiting_confirmation"));
        refused_commit("awaiting_confirmation")
    }

    /// This machine says yes. Called by whatever local surface the owner uses, never by the peer.
    pub fn confirm(&self, owner: &str, id: &str) -> Result<PathBuf, String> {
        if !valid_id(id) {
            return Err("invalid_transfer_id".to_string());
        }
        let manifest = {
            let active = match self.active.lock() {
                Ok(active) => active,
                Err(_) => return Err("receiver_unavailable".to_string()),
            };
            match active.get(id) {
                Some(entry) if entry.owner == owner => entry.manifest.clone(),
                Some(_) => return Err("transfer_owned_by_other_peer".to_string()),
                None => return Err("unknown_transfer".to_string()),
            }
        };
        let key = transfer_key(owner, id);
        if !self.verified(&key).exists() {
            return Err("not_verified".to_string());
        }
        let partial = self.partial(&key);
        let destination = self.destination(owner, &manifest);
        if destination.exists() {
            return Err("destination_exists".to_string());
        }
        // A rename within the destination tree, never a copy: a copy that fails halfway leaves a file that looks stored.
        fs::rename(&partial, &destination).map_err(|error| error.to_string())?;
        let _ = fs::remove_file(self.verified(&key));
        let _ = fs::remove_file(self.manifest_path(&key));
        if let Ok(mut active) = self.active.lock() {
            active.remove(id);
        }
        self.record(owner, id, "confirm", manifest.total_bytes, "stored", None);
        Ok(destination)
    }

    pub fn cancel(&self, owner: &str, id: &str) -> bool {
        if !valid_id(id) {
            return false;
        }
        let owned = {
            let active = match self.active.lock() {
                Ok(active) => active,
                Err(_) => return false,
            };
            match active.get(id) {
                Some(entry) => entry.owner == owner,
                None => true,
            }
        };
        if !owned {
            return false;
        }
        let key = transfer_key(owner, id);
        let removed = fs::remove_file(self.partial(&key)).is_ok();
        let _ = fs::remove_file(self.verified(&key));
        let _ = fs::remove_file(self.manifest_path(&key));
        if let Ok(mut active) = self.active.lock() {
            active.remove(id);
        }
        self.record(owner, id, "cancel", 0, if removed { "removed" } else { "nothing_to_remove" }, None);
        removed
    }

    fn partial(&self, key: &str) -> PathBuf {
        self.root.join(format!("{key}.part"))
    }

    fn verified(&self, key: &str) -> PathBuf {
        self.root.join(format!("{key}.verified"))
    }

    fn manifest_path(&self, key: &str) -> PathBuf {
        self.root.join(format!("{key}.manifest"))
    }

    /// The stored name carries the transfer key, so a repeated id cannot overwrite an earlier file, and the name itself
    /// is stripped of every path separator before it is used.
    fn destination(&self, owner: &str, manifest: &TransferManifest) -> PathBuf {
        let key = transfer_key(owner, &manifest.transfer_id);
        self.root.join(format!("{}-{}", key, safe_file_name(&manifest.file_name)))
    }

    /// One line per event, appended and flushed. The audit is the other half of the gate: a file that landed has a
    /// record of who sent it, how big it was and what this machine decided.
    fn record(&self, owner: &str, id: &str, event: &str, bytes: u64, outcome: &str, code: Option<&str>) {
        let at = SystemTime::now().duration_since(UNIX_EPOCH).map(|elapsed| elapsed.as_millis()).unwrap_or(0);
        let line = serde_json::json!({
            "at": at,
            "event": event,
            "peer": owner,
            "transferId": id,
            "bytes": bytes,
            "outcome": outcome,
            "code": code,
        });
        if let Ok(mut file) = OpenOptions::new().create(true).append(true).open(&self.audit) {
            let _ = writeln!(file, "{}", line);
            let _ = file.flush();
        }
    }
}

fn meta<'a>(request: &'a TransportMessage, key: &str) -> Option<&'a str> {
    request.metadata.iter().find(|(name, _)| name == key).map(|(_, value)| value.as_str())
}

fn valid_id(id: &str) -> bool {
    let bytes = id.as_bytes();
    (8..=128).contains(&bytes.len())
        && !id.contains("..")
        && bytes.iter().all(|byte| byte.is_ascii_alphanumeric() || matches!(byte, b'.' | b'_' | b'-'))
}

fn is_sha256(value: &str) -> bool {
    value.len() == 64 && value.bytes().all(|byte| byte.is_ascii_hexdigit())
}

/// Both components are hashed, so a malformed transfer id cannot name a path outside the destination.
fn transfer_key(owner: &str, id: &str) -> String {
    sha256_hex(format!("{}\u{0}{}", owner, id).as_bytes())
}

fn safe_file_name(name: &str) -> String {
    let tail = name.rsplit(['/', '\\']).next().unwrap_or(name);
    let cleaned: String = tail
        .chars()
        .map(|character| if character.is_ascii_alphanumeric() || matches!(character, '.' | '_' | '-') { character } else { '_' })
        .take(120)
        .collect();
    if cleaned.is_empty() {
        "payload.bin".to_string()
    } else {
        cleaned
    }
}

fn sha256_file(path: &Path) -> std::io::Result<String> {
    use sha2::{Digest, Sha256};
    use std::io::Read;
    let mut hasher = Sha256::new();
    let mut file = std::fs::File::open(path)?;
    let mut buffer = vec![0u8; 256 * 1024];
    loop {
        let read = file.read(&mut buffer)?;
        if read == 0 {
            break;
        }
        hasher.update(&buffer[..read]);
    }
    Ok(hasher.finalize().iter().map(|byte| format!("{:02x}", byte)).collect())
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::omnilink::{TransportMessage, TransportMessageType};

    fn scratch(name: &str) -> PathBuf {
        let path = std::env::temp_dir().join(format!("bridge-transfer-{}-{}", name, std::process::id()));
        let _ = fs::remove_dir_all(&path);
        fs::create_dir_all(&path).unwrap();
        path
    }

    fn receiver(name: &str) -> (TransferReceiver, PathBuf) {
        let dir = scratch(name);
        let receiver = TransferReceiver::new(dir.join("store"), dir.join("audit.jsonl"), TransferPolicy::default()).unwrap();
        (receiver, dir)
    }

    fn request(capability: &str, payload: Vec<u8>, metadata: Vec<(&str, String)>) -> TransportMessage {
        TransportMessage {
            msg_type: TransportMessageType::Request,
            capability: capability.to_string(),
            correlation_id: Some("t-1".to_string()),
            metadata: metadata.into_iter().map(|(name, value)| (name.to_string(), value)).collect(),
            payload,
        }
    }

    fn manifest(bytes: &[u8]) -> TransferManifest {
        TransferManifest {
            transfer_id: "transfer-0001".to_string(),
            file_name: "report.txt".to_string(),
            mime_type: "text/plain".to_string(),
            total_bytes: bytes.len() as u64,
            sha256: sha256_hex(bytes),
            chunk_bytes: 4,
        }
    }

    fn open(receiver: &TransferReceiver, manifest: &TransferManifest) -> serde_json::Value {
        let payload = serde_json::to_vec(manifest).unwrap();
        let reply = receiver.handle("peer-a", &request(OPEN, payload, vec![])).unwrap();
        serde_json::from_slice(&reply).unwrap()
    }

    fn send_chunk(receiver: &TransferReceiver, id: &str, offset: u64, bytes: &[u8]) -> serde_json::Value {
        let reply = receiver
            .handle(
                "peer-a",
                &request(
                    CHUNK,
                    bytes.to_vec(),
                    vec![
                        ("transferId", id.to_string()),
                        ("offset", offset.to_string()),
                        ("chunkSha256", sha256_hex(bytes)),
                    ],
                ),
            )
            .unwrap();
        serde_json::from_slice(&reply).unwrap()
    }

    #[test]
    fn a_transfer_arrives_and_still_does_not_land() {
        let (receiver, dir) = receiver("gate");
        let bytes = b"abcdefghijkl".to_vec();
        let manifest = manifest(&bytes);
        assert_eq!(open(&receiver, &manifest)["accepted"], true);
        assert_eq!(send_chunk(&receiver, &manifest.transfer_id, 0, &bytes[..4])["nextOffset"], 4);
        assert_eq!(send_chunk(&receiver, &manifest.transfer_id, 4, &bytes[4..8])["nextOffset"], 8);
        assert_eq!(send_chunk(&receiver, &manifest.transfer_id, 8, &bytes[8..])["nextOffset"], 12);

        let commit = receiver
            .handle("peer-a", &request(COMMIT, manifest.transfer_id.clone().into_bytes(), vec![]))
            .unwrap();
        let commit: serde_json::Value = serde_json::from_slice(&commit).unwrap();
        assert_eq!(commit["accepted"], false);
        assert_eq!(commit["code"], "awaiting_confirmation");

        // Nothing in the destination: the phone cannot make a file appear.
        let stored: Vec<_> = fs::read_dir(dir.join("store"))
            .unwrap()
            .filter_map(Result::ok)
            .map(|entry| entry.file_name().to_string_lossy().to_string())
            .filter(|name| !name.ends_with(".part") && !name.ends_with(".manifest") && !name.ends_with(".verified"))
            .collect();
        assert!(stored.is_empty(), "a file landed without a confirmation: {:?}", stored);

        // The machine says yes, and only then does it land.
        let path = receiver.confirm("peer-a", &manifest.transfer_id).unwrap();
        assert_eq!(fs::read(&path).unwrap(), bytes);
        let audit = fs::read_to_string(dir.join("audit.jsonl")).unwrap();
        assert!(audit.contains("awaiting_confirmation"));
        assert!(audit.contains("\"outcome\":\"stored\""));
    }

    #[test]
    fn a_chunk_at_the_wrong_offset_is_refused() {
        let (receiver, _dir) = receiver("offset");
        let bytes = b"abcdefgh".to_vec();
        let manifest = manifest(&bytes);
        open(&receiver, &manifest);
        let reply = send_chunk(&receiver, &manifest.transfer_id, 4, &bytes[..4]);
        assert_eq!(reply["accepted"], false);
        assert_eq!(reply["code"], "resume_offset_mismatch");
        assert_eq!(reply["nextOffset"], 0);
    }

    #[test]
    fn a_chunk_whose_hash_does_not_match_is_refused() {
        let (receiver, _dir) = receiver("hash");
        let bytes = b"abcdefgh".to_vec();
        let manifest = manifest(&bytes);
        open(&receiver, &manifest);
        let reply = receiver
            .handle(
                "peer-a",
                &request(
                    CHUNK,
                    b"abcd".to_vec(),
                    vec![
                        ("transferId", manifest.transfer_id.clone()),
                        ("offset", "0".to_string()),
                        ("chunkSha256", sha256_hex(b"something else")),
                    ],
                ),
            )
            .unwrap();
        let reply: serde_json::Value = serde_json::from_slice(&reply).unwrap();
        assert_eq!(reply["code"], "chunk_hash_mismatch");
    }

    #[test]
    fn a_transfer_id_that_could_name_a_path_is_refused() {
        let (receiver, _dir) = receiver("id");
        let mut manifest = manifest(b"abc");
        manifest.transfer_id = "../../etc/passwd".to_string();
        assert_eq!(open(&receiver, &manifest)["code"], "invalid_transfer_id");
    }

    #[test]
    fn a_file_name_cannot_escape_the_destination() {
        let (receiver, dir) = receiver("name");
        let bytes = b"abcd".to_vec();
        let mut manifest = manifest(&bytes);
        manifest.file_name = "../../evil.sh".to_string();
        open(&receiver, &manifest);
        send_chunk(&receiver, &manifest.transfer_id, 0, &bytes);
        let commit = receiver
            .handle("peer-a", &request(COMMIT, manifest.transfer_id.clone().into_bytes(), vec![]))
            .unwrap();
        let commit: serde_json::Value = serde_json::from_slice(&commit).unwrap();
        assert_eq!(commit["code"], "awaiting_confirmation");
        let path = receiver.confirm("peer-a", &manifest.transfer_id).unwrap();
        assert!(path.starts_with(dir.join("store")), "stored outside the destination: {:?}", path);
        assert!(path.file_name().unwrap().to_string_lossy().ends_with("evil.sh"));
    }

    #[test]
    fn a_commit_of_an_incomplete_file_is_refused() {
        let (receiver, _dir) = receiver("incomplete");
        let bytes = b"abcdefgh".to_vec();
        let manifest = manifest(&bytes);
        open(&receiver, &manifest);
        send_chunk(&receiver, &manifest.transfer_id, 0, &bytes[..4]);
        let commit = receiver
            .handle("peer-a", &request(COMMIT, manifest.transfer_id.clone().into_bytes(), vec![]))
            .unwrap();
        let commit: serde_json::Value = serde_json::from_slice(&commit).unwrap();
        assert_eq!(commit["code"], "incomplete_transfer");
        assert!(receiver.confirm("peer-a", &manifest.transfer_id).is_err());
    }

    #[test]
    fn a_cancel_removes_the_partial_and_nothing_else() {
        let (receiver, _dir) = receiver("cancel");
        let bytes = b"abcdefgh".to_vec();
        let manifest = manifest(&bytes);
        open(&receiver, &manifest);
        send_chunk(&receiver, &manifest.transfer_id, 0, &bytes[..4]);
        assert!(receiver.cancel("peer-a", &manifest.transfer_id));
        assert!(receiver.confirm("peer-a", &manifest.transfer_id).is_err());
    }
}
