//! The audit journal: one line per thing that happened, chained so a line cannot be changed behind the others.
//!
//! The .NET host keeps the same journal in SQLite with the same rule - each entry carries the hash of the one before it,
//! so removing or editing a line breaks every line after it and the break is visible without a secret. This is that rule
//! written to a file instead: one JSON object per line, in order, and the last hash is what the next entry chains to.
//!
//! Appending is a file open, a write and a flush, in that order, under one lock. An audit line that exists only in
//! memory when the process dies is not an audit line.

use crate::sha256;
use std::io::Write;

/// One entry: what happened, to what, and what the chain looked like afterwards.
pub struct Entry {
    pub seq: u64,
    pub at: String,
    pub actor: String,
    pub action: String,
    pub decision: String,
    pub target: String,
    pub detail: String,
    pub previous: String,
    pub hash: String,
}

/// The journal, at one path, with one writer at a time.
pub struct Journal {
    path: std::path::PathBuf,
    seq: u64,
    previous: String,
}

impl Journal {
    /// Open the journal at `path`, reading what is already there so the chain continues rather than restarts.
    pub fn open(path: impl Into<std::path::PathBuf>) -> std::io::Result<Journal> {
        let path = path.into();
        let mut journal = Journal { path, seq: 0, previous: "genesis".to_string() };
        if let Ok(text) = std::fs::read_to_string(&journal.path) {
            for line in text.lines().filter(|line| !line.trim().is_empty()) {
                if let Some(seq) = crate::json::number_field(line, "seq") {
                    journal.seq = seq;
                }
                if let Some(hash) = crate::json::field(line, "hash") {
                    journal.previous = hash;
                }
            }
        }
        Ok(journal)
    }

    /// Where this journal is.
    pub fn path(&self) -> &std::path::Path {
        &self.path
    }

    /// The hash of the last entry, or "genesis" when nothing has been written.
    pub fn head(&self) -> &str {
        &self.previous
    }

    /// How many entries have been written.
    pub fn len(&self) -> u64 {
        self.seq
    }

    pub fn is_empty(&self) -> bool {
        self.seq == 0
    }

    /// Append one entry and return it. The hash covers the entry's own fields and the hash before it, so neither the
    /// line nor its position can be changed without breaking the chain.
    pub fn append(
        &mut self,
        at: &str,
        actor: &str,
        action: &str,
        decision: &str,
        target: &str,
        detail: &str,
    ) -> std::io::Result<Entry> {
        let seq = self.seq + 1;
        let body = format!(
            "{}|{}|{}|{}|{}|{}|{}",
            seq,
            at,
            actor,
            action,
            decision,
            target,
            detail
        );
        let hash = sha256::hex(format!("{}|{}", self.previous, body).as_bytes());
        let entry = Entry {
            seq,
            at: at.to_string(),
            actor: actor.to_string(),
            action: action.to_string(),
            decision: decision.to_string(),
            target: target.to_string(),
            detail: detail.to_string(),
            previous: self.previous.clone(),
            hash: hash.clone(),
        };

        let line = format!(
            "{{\"seq\":{},\"at\":{},\"actor\":{},\"action\":{},\"decision\":{},\"target\":{},\"detail\":{},\"previous\":{},\"hash\":{}}}\n",
            entry.seq,
            crate::json::quote(&entry.at),
            crate::json::quote(&entry.actor),
            crate::json::quote(&entry.action),
            crate::json::quote(&entry.decision),
            crate::json::quote(&entry.target),
            crate::json::quote(&entry.detail),
            crate::json::quote(&entry.previous),
            crate::json::quote(&entry.hash),
        );

        if let Some(parent) = self.path.parent() {
            std::fs::create_dir_all(parent)?;
        }
        let mut file = std::fs::OpenOptions::new().create(true).append(true).open(&self.path)?;
        file.write_all(line.as_bytes())?;
        file.flush()?;
        file.sync_data()?;

        self.seq = seq;
        self.previous = hash;
        Ok(entry)
    }

    /// Check the chain end to end. Returns the number of entries when it holds, or the first sequence number that does
    /// not, with the reason - an audit trail that cannot be checked is a log with a nice font.
    pub fn verify(&self) -> Result<u64, (u64, String)> {
        let text = std::fs::read_to_string(&self.path).unwrap_or_default();
        let mut previous = "genesis".to_string();
        let mut count = 0u64;
        for line in text.lines().filter(|line| !line.trim().is_empty()) {
            let seq = crate::json::number_field(line, "seq").unwrap_or(0);
            let recorded_previous = crate::json::field(line, "previous").unwrap_or_default();
            if recorded_previous != previous {
                return Err((seq, "the line does not chain to the one before it".to_string()));
            }
            let body = format!(
                "{}|{}|{}|{}|{}|{}|{}",
                seq,
                crate::json::field(line, "at").unwrap_or_default(),
                crate::json::field(line, "actor").unwrap_or_default(),
                crate::json::field(line, "action").unwrap_or_default(),
                crate::json::field(line, "decision").unwrap_or_default(),
                crate::json::field(line, "target").unwrap_or_default(),
                crate::json::field(line, "detail").unwrap_or_default()
            );
            let expected = sha256::hex(format!("{}|{}", previous, body).as_bytes());
            let recorded = crate::json::field(line, "hash").unwrap_or_default();
            if expected != recorded {
                return Err((seq, "the line's own hash does not match its contents".to_string()));
            }
            previous = recorded;
            count += 1;
        }
        Ok(count)
    }
}
