//! The pending request and the approval bound to it.
//!
//! The gate decides that a call has to wait for the owner; this is where it waits. A request names the exact call - the
//! tool, the target it would touch, and a hash of its arguments - and an approval is spent on that call and no other.
//! An approval for deleting one file cannot be spent on deleting another, and it is spent once.
//!
//! Nothing here travels through the model. The owner answers on the machine, through the door's own route, and the
//! answer is a value this file holds; a client that echoes back what it was handed approves nothing.

use crate::db::Db;
use crate::random;
use crate::sha256;
use std::collections::HashMap;

/// How long a request waits before it has to be asked again.
pub const LIFETIME_SECONDS: u64 = 300;

/// One call waiting for the owner.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Pending {
    pub id: String,
    pub tool: String,
    pub target: String,
    pub args_hash: String,
    pub reason: String,
    pub created: u64,
    pub expires: u64,
    /// The secret a phone signs over. It is what makes an answer this request's answer and not another's, and it is
    /// never shown to a model: the page reads it, the phone signs it, and the answer comes back with the signature.
    pub nonce: String,
}

/// What answering a request did.
#[derive(Debug, PartialEq, Eq)]
pub enum Answer {
    /// The owner said yes; the next matching call runs and the approval is spent.
    Allowed,
    /// The owner said no; the request is gone and the call will be asked again if it comes back.
    Denied,
    /// No such request, or it had already expired.
    Unknown,
}

/// The requests waiting, and the approvals not yet spent.
#[derive(Default)]
pub struct Waiting {
    requests: HashMap<String, Pending>,
    approved: HashMap<String, Pending>,
    next: u64,
}

impl Waiting {
    pub fn new() -> Waiting {
        Waiting::default()
    }

    /// A stable hash of a call's arguments, so an approval is bound to what it was granted for.
    pub fn args_hash(arguments: &str) -> String {
        sha256::hex(arguments.trim().as_bytes())
    }

    /// Ask the owner. The id is short and readable; it is not a secret, it is a name for a question.
    pub fn ask(&mut self, tool: &str, target: &str, args_hash: &str, reason: &str, now: u64) -> Pending {
        self.next += 1;
        // A name that does not repeat after a restart: the counter starts again at one every time this process starts,
        // and an id that names two different questions is an id the owner's answer can land on the wrong one.
        let pending = Pending {
            id: format!("ask-{}", hex(&random::bytes(6).unwrap_or_else(|_| vec![0; 6]))),
            tool: tool.to_string(),
            target: target.to_string(),
            args_hash: args_hash.to_string(),
            reason: reason.to_string(),
            created: now,
            expires: now + LIFETIME_SECONDS,
            nonce: base64url(&random::bytes(16).unwrap_or_else(|_| vec![0; 16])),
        };
        self.requests.insert(pending.id.clone(), pending.clone());
        pending
    }

    /// Everything waiting, oldest first.
    pub fn list(&self) -> Vec<Pending> {
        let mut all: Vec<Pending> = self.requests.values().cloned().collect();
        all.sort_by_key(|pending| pending.created);
        all
    }

    /// The owner's answer.
    pub fn answer(&mut self, id: &str, allow: bool, now: u64) -> Answer {
        self.sweep(now);
        let Some(pending) = self.requests.remove(id) else {
            return Answer::Unknown;
        };
        if !allow {
            return Answer::Denied;
        }
        self.approved.insert(pending.id.clone(), pending);
        Answer::Allowed
    }

    /// Spend an approval on the exact call it was granted for. True means run it now.
    pub fn take(&mut self, tool: &str, target: &str, args_hash: &str, now: u64) -> bool {
        self.sweep(now);
        let found = self
            .approved
            .values()
            .find(|pending| pending.tool == tool && pending.target == target && pending.args_hash == args_hash)
            .map(|pending| pending.id.clone());
        match found {
            Some(id) => {
                self.approved.remove(&id);
                true
            }
            None => false,
        }
    }

    /// Drop what has expired. An approval that outlives its question is an approval nobody is watching.
    pub fn sweep(&mut self, now: u64) {
        self.requests.retain(|_, pending| pending.expires > now);
        self.approved.retain(|_, pending| pending.expires > now);
    }

    pub fn waiting(&self) -> usize {
        self.requests.len()
    }
}

fn hex(bytes: &[u8]) -> String {
    bytes.iter().map(|byte| format!("{:02x}", byte)).collect()
}

/// The same alphabet the host mints its nonces in, so a phone signs one shape whatever asked.
fn base64url(bytes: &[u8]) -> String {
    const ALPHABET: &[u8] = b"ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-_";
    let mut out = String::new();
    for chunk in bytes.chunks(3) {
        let b = [chunk[0], *chunk.get(1).unwrap_or(&0), *chunk.get(2).unwrap_or(&0)];
        let n = ((b[0] as u32) << 16) | ((b[1] as u32) << 8) | b[2] as u32;
        out.push(ALPHABET[((n >> 18) & 63) as usize] as char);
        out.push(ALPHABET[((n >> 12) & 63) as usize] as char);
        if chunk.len() > 1 { out.push(ALPHABET[((n >> 6) & 63) as usize] as char); }
        if chunk.len() > 2 { out.push(ALPHABET[(n & 63) as usize] as char); }
    }
    out
}

/// The row this request leaves in the database.
///
/// The host's gate has always written its requests down, and the dashboard and the phone read that table: it is the one
/// place a question is visible. A request asked by a call through this core was written nowhere, so it was invisible to
/// the owner - a write waiting for an answer he could not see. This is the same row, written here.
pub struct Ledger {
    db: Db,
}

impl Ledger {
    pub fn at(data_dir: &std::path::Path) -> Ledger {
        Ledger { db: Db::at(data_dir.join("bridge.db")) }
    }

    /// Records the request. A failure to write is not a failure to ask: the question still waits in memory, and the
    /// owner still sees it in the answer the caller gets. What is lost is the row, and that is said in the journal.
    pub fn asked(&self, pending: &Pending) -> Result<(), String> {
        let connection = self.db.open(true)?;
        connection
            .execute(
                "INSERT INTO confirmation_request (id, tool, target, args_hash, client, state, created_at, expires_at, nonce) \
                 VALUES (?1, ?2, ?3, ?4, ?5, 'pending', ?6, ?7, ?8) \
                 ON CONFLICT(id) DO UPDATE SET state = 'pending', expires_at = ?7;",
                rusqlite::params![
                    pending.id,
                    pending.tool,
                    pending.target,
                    pending.args_hash,
                    "the core",
                    crate::chat::iso8601_utc(std::time::UNIX_EPOCH + std::time::Duration::from_secs(pending.created)),
                    crate::chat::iso8601_utc(std::time::UNIX_EPOCH + std::time::Duration::from_secs(pending.expires)),
                    pending.nonce
                ],
            )
            .map(|_| ())
            .map_err(|error| format!("the request could not be written down: {}", error))
    }

    /// The state an answer left the request in, written where the owner's screens read it.
    pub fn settled(&self, id: &str, state: &str) -> Result<(), String> {
        let connection = self.db.open(true)?;
        connection
            .execute("UPDATE confirmation_request SET state = ?1 WHERE id = ?2;", rusqlite::params![state, id])
            .map(|_| ())
            .map_err(|error| format!("the answer could not be written down: {}", error))
    }
}

#[cfg(test)]
mod ledger_tests {
    use super::*;

    fn a_database(name: &str) -> std::path::PathBuf {
        let folder = std::env::temp_dir().join(format!("bridge-pending-{}-{}", std::process::id(), name));
        let _ = std::fs::remove_dir_all(&folder);
        std::fs::create_dir_all(&folder).expect("a folder");
        let connection = rusqlite::Connection::open(folder.join("bridge.db")).expect("a database");
        connection
            .execute_batch(
                "CREATE TABLE confirmation_request (
                    id TEXT PRIMARY KEY, tool TEXT NOT NULL, target TEXT, args_hash TEXT, client TEXT,
                    state TEXT NOT NULL, created_at TEXT NOT NULL, expires_at TEXT NOT NULL,
                    nonce TEXT NOT NULL DEFAULT ''
                );",
            )
            .expect("the table");
        folder
    }

    #[test]
    fn a_question_is_written_where_the_owner_reads_it() {
        // The hole this closes: a request asked by a call through this core used to live in this process's memory only,
        // so the dashboard and the phone - which read the table - never showed it. The owner could not answer what he
        // could not see.
        let folder = a_database("ledger");
        let ledger = Ledger::at(&folder);
        let mut waiting = Waiting::new();
        let pending = waiting.ask("filesystem.write_text", "notes.txt", "hash-1", "changes something", 1_800_000_000);
        ledger.asked(&pending).expect("the row");

        let connection = rusqlite::Connection::open(folder.join("bridge.db")).unwrap();
        let (id, tool, state, nonce): (String, String, String, String) = connection
            .query_row("SELECT id, tool, state, nonce FROM confirmation_request;", [], |row| {
                Ok((row.get(0)?, row.get(1)?, row.get(2)?, row.get(3)?))
            })
            .expect("a row");
        assert_eq!(id, pending.id);
        assert_eq!(tool, "filesystem.write_text");
        assert_eq!(state, "pending");
        assert_eq!(nonce, pending.nonce, "the nonce the phone signs is the one written down");
        assert!(!nonce.is_empty(), "a request with no nonce cannot be answered from a phone");

        ledger.settled(&pending.id, "approved").expect("the answer");
        let after: String = connection
            .query_row("SELECT state FROM confirmation_request WHERE id = ?1;", [&pending.id], |row| row.get(0))
            .unwrap();
        assert_eq!(after, "approved");
    }

    #[test]
    fn two_requests_never_share_a_name_even_across_a_restart() {
        // The counter starts at one every time this process starts. An id that names two questions is an id whose answer
        // can land on the wrong one.
        let mut first = Waiting::new();
        let one = first.ask("filesystem.write_text", "a.txt", "h", "why", 1_800_000_000);
        let mut second = Waiting::new();
        let two = second.ask("filesystem.write_text", "b.txt", "h", "why", 1_800_000_000);
        assert_ne!(one.id, two.id);
        assert!(one.id.starts_with("ask-"), "{}", one.id);
        assert_ne!(one.nonce, two.nonce, "two requests do not share the secret a phone signs");
    }
}
