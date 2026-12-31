//! The pending request and the approval bound to it.
//!
//! The gate decides that a call has to wait for the owner; this is where it waits. A request names the exact call - the
//! tool, the target it would touch, and a hash of its arguments - and an approval is spent on that call and no other.
//! An approval for deleting one file cannot be spent on deleting another, and it is spent once.
//!
//! Nothing here travels through the model. The owner answers on the machine, through the door's own route, and the
//! answer is a value this file holds; a client that echoes back what it was handed approves nothing.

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
        let pending = Pending {
            id: format!("ask-{:04}", self.next),
            tool: tool.to_string(),
            target: target.to_string(),
            args_hash: args_hash.to_string(),
            reason: reason.to_string(),
            created: now,
            expires: now + LIFETIME_SECONDS,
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
