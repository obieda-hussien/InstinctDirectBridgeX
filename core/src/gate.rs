//! The confirmation gate: a change to the machine waits for the owner, once, on the machine itself.
//!
//! This is the decision, not the storage. It answers one question - for this tool, with these arguments, may the call
//! run now or does it wait for a person - and it reads its lists from `registry/gate.json` so the .NET host and this
//! core cannot decide differently. The pending request, the approval bound to the exact call, and the journal entry are
//! the next slice; they need a store and they need the door, and neither exists in this core yet.
//!
//! Two rules shape the lists. A rule that asks too often is a rule the owner learns to click through, which is worse
//! than no prompt at all - so everything a person reasonably runs in a day is known, and the prompt is kept for the
//! calls that genuinely cannot be read. And a read in the "ask" list is worse than a missing entry, because it spends
//! the owner's attention on a question that has no consequence.

use crate::registry::json_array;

/// What the gate says about one call.
#[derive(Debug, PartialEq, Eq)]
pub enum Decision {
    /// Run it now.
    Allow,
    /// Refuse it once and ask the owner, with the reason a person reads.
    Ask(String),
}

const GATE: &str = include_str!("../registry/gate.json");

/// The shared file, for the tests that check a rule against the list it was built from.
pub fn the_file() -> &'static str {
    GATE
}

fn list(name: &str) -> Vec<String> {
    json_array(GATE, name)
}

/// The tools that always ask, whatever their arguments.
pub fn always_confirm() -> Vec<String> {
    list("always_confirm")
}

/// The tools that never ask. Named so a test can hold the line between the two lists.
pub fn never_confirm() -> Vec<String> {
    list("never_confirm")
}

fn destructive_commands() -> Vec<String> {
    list("destructive_commands")
}

fn destructive_tokens() -> Vec<String> {
    list("destructive_tokens")
}

fn known_verbs() -> Vec<String> {
    list("known_verbs")
}

/// True when the tool's name says it destroys something. A name is a promise about what a call does, and this is the
/// rule that reads it: the last segment of the tool name, matched against the verbs in the shared file - except for the
/// compounds that contain a destructive verb but name a safety feature, because treating the tunnel's kill switch as a
/// delete would refuse the one call a frightened owner is most likely to make.
pub fn destructive_name(tool: &str) -> bool {
    let lower = tool.to_ascii_lowercase();
    let last = match lower.rfind('.') {
        Some(at) => &lower[at + 1..],
        None => lower.as_str(),
    };
    if list("not_destructive_compounds").iter().any(|word| last.contains(word.as_str())) {
        return false;
    }
    list("destructive_verbs").iter().any(|verb| {
        last == verb
            || last.starts_with(&format!("{}_", verb))
            || last.ends_with(&format!("_{}", verb))
    })
}

/// The decision for a tool call. `command` is the shell line for `shell.run` and is ignored for everything else.
pub fn decide(tool: &str, command: Option<&str>) -> Decision {
    if never_confirm().iter().any(|name| name == tool) {
        return Decision::Allow;
    }
    if always_confirm().iter().any(|name| name == tool) {
        return Decision::Ask(format!("{} changes something on this machine", tool));
    }
    if destructive_name(tool) {
        return Decision::Ask(format!("{} destroys something", tool));
    }
    if tool == "shell.run" {
        return decide_shell(command.unwrap_or(""));
    }
    Decision::Allow
}

/// A shell line asks when its first word destroys something, when it carries a token that only ever means deletion, or
/// when its first word is not one this file can read.
fn decide_shell(line: &str) -> Decision {
    let trimmed = line.trim();
    if trimmed.is_empty() {
        return Decision::Ask("an empty command line asks, because there is nothing to read".to_string());
    }
    let words: Vec<String> = trimmed
        .split_whitespace()
        .map(|word| word.trim_matches(|c| c == '"' || c == '\'').to_ascii_lowercase())
        .collect();

    if let Some(token) = words.iter().find(|word| destructive_tokens().contains(word)) {
        return Decision::Ask(format!("`{}` deletes, wherever it appears", token));
    }

    // The first word, or the first word after a launcher such as `cmd /c`.
    let mut index = 0usize;
    if words[0] == "cmd" || words[0] == "powershell" || words[0] == "pwsh" || words[0] == "bash" || words[0] == "sh" {
        if let Some(next) = words.iter().position(|word| word == "/c" || word == "-c" || word == "-command") {
            index = next + 1;
        }
    }
    let verb = words.get(index).cloned().unwrap_or_default();
    let verb = verb.rsplit(['\\', '/']).next().unwrap_or(&verb).to_string();
    let verb = verb.strip_suffix(".exe").unwrap_or(&verb).to_string();

    if destructive_commands().iter().any(|name| name == &verb) {
        return Decision::Ask(format!("`{}` is a command whose job is to destroy", verb));
    }
    if known_verbs().iter().any(|name| name == &verb) {
        return Decision::Allow;
    }
    Decision::Ask(format!("the effect of `{}` cannot be read from its name", verb))
}
