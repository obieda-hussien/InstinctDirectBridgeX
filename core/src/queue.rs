//! The queue behind the phone's composer.
//!
//! An instruction in the owner's own words, waiting for an agent on this machine to take it. It is a queue and not an
//! execution: nothing here interprets the text or turns it into a tool call. The agent claims it, does the work with the
//! same tools, the same profile and the same confirmation gate it uses for anything else, and writes the answer back.
//! That split is the safety story - a phone can ask, and only the gate can let the answer touch the machine.
//!
//! It lives in the core for the reason every other store does: the route that adds to it is the core's, and a store with
//! two writers is a store that loses one of them. The host reads the same file for the page and the agent's tools.

use crate::json;
use crate::random;
use crate::time;

pub const PENDING: &str = "pending";
pub const CLAIMED: &str = "claimed";
pub const DONE: &str = "done";
pub const FAILED: &str = "failed";
/// A session took the instruction and never came back. It stays in the history with the reason, because an instruction
/// that vanishes is one the owner cannot tell from one that was never sent.
pub const ABANDONED: &str = "abandoned";

/// How long a claimed instruction is given before it is closed as abandoned.
pub const CLAIM_SECONDS: i64 = 24 * 3600;
/// Long enough for a paragraph, short enough that the queue stays a queue.
pub const MAX_TEXT: usize = 2000;
/// The answer is for a phone screen: a summary, not a log.
pub const MAX_RESULT: usize = 4000;
/// Finished instructions are kept so the phone can show the answers, and no longer.
const KEEP_FINISHED: usize = 50;

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Command {
    pub id: String,
    pub text: String,
    pub by: String,
    pub created_at: String,
    pub state: String,
    pub claimed_at: Option<String>,
    pub finished_at: Option<String>,
    pub ok: Option<bool>,
    pub result: Option<String>,
    /// Who took it for work. Empty when the claim did not say, and then any session may answer: the phone's own label
    /// lives in `by` and is not an identity for the answer.
    pub claimed_by: Option<String>,
}

pub fn path(data_dir: &std::path::Path) -> std::path::PathBuf {
    data_dir.join("mobile.commands.json")
}

pub fn quarantine_path(data_dir: &std::path::Path, now: i64) -> std::path::PathBuf {
    let stamp = iso(now).replace(['-', ':'], "").replace('T', "T");
    data_dir.join(format!("mobile.commands.corrupt-{}.json", stamp.trim_end_matches('Z')))
}

fn note_path(data_dir: &std::path::Path) -> std::path::PathBuf {
    data_dir.join("mobile.commands.recovered.txt")
}

/// Every instruction in the file, in file order. An unreadable file is no instructions here - `problem` is what says so,
/// and the write path is what sets a bad file aside instead of overwriting it.
pub fn read_all(data_dir: &std::path::Path) -> Vec<Command> {
    let text = std::fs::read_to_string(path(data_dir)).unwrap_or_default();
    if text.trim().is_empty() {
        return Vec::new();
    }
    objects_in(&text).into_iter().map(|entry| command_in(&entry)).collect()
}

/// What is wrong with the file itself, in a sentence, or None when nothing is.
///
/// This is the difference between a queue that is empty and a queue that could not be read. Answering "empty" to both is
/// how the next write puts an empty list over the file and every waiting instruction disappears without a word.
pub fn problem(data_dir: &std::path::Path) -> Option<String> {
    let text = match std::fs::read_to_string(path(data_dir)) {
        Ok(text) => text,
        Err(error) if error.kind() == std::io::ErrorKind::NotFound => return None,
        Err(error) => return Some(format!("the queue file could not be read ({})", error.kind())),
    };
    if text.trim().is_empty() {
        return None;
    }
    let objects = objects_in(&text);
    if objects.is_empty() {
        return Some("the queue file is not readable as a command list".to_string());
    }
    for entry in &objects {
        if json::field(entry, "Id").unwrap_or_default().is_empty() {
            return Some("the queue file is not readable as a command list".to_string());
        }
    }
    None
}

/// Adds one instruction, or None when there is nothing to add.
pub fn add(data_dir: &std::path::Path, text: &str, by: &str, now: i64) -> Option<Command> {
    let body: String = text.replace("\r\n", "\n").trim().to_string();
    if body.is_empty() {
        return None;
    }
    let body: String = body.chars().take(MAX_TEXT).collect();

    let command = Command {
        id: format!("cmd-{}", hex(&random::bytes(6).ok()?)),
        text: body,
        by: by.trim().to_string(),
        created_at: iso(now),
        state: PENDING.to_string(),
        claimed_at: None,
        finished_at: None,
        ok: None,
        result: None,
        claimed_by: None,
    };

    let mut all = load_for_write(data_dir, now)?;
    all.push(command.clone());
    let pruned = prune(all, now);
    write(data_dir, &pruned).ok()?;
    Some(command)
}

/// What is still waiting to be taken, oldest first. Named waiting rather than pending because the state's own name is
/// pending, and one identifier cannot be both.
pub fn waiting(data_dir: &std::path::Path) -> Vec<Command> {
    let mut open: Vec<Command> = read_all(data_dir).into_iter().filter(|c| c.state == PENDING).collect();
    open.sort_by(|a, b| a.created_at.cmp(&b.created_at));
    open
}

/// What the phone shows: what is still open, oldest first, then the newest answers, newest first.
pub fn recent(data_dir: &std::path::Path, count: usize) -> Vec<Command> {
    let all = read_all(data_dir);
    let mut open: Vec<Command> = all
        .iter()
        .filter(|c| c.state == PENDING || c.state == CLAIMED)
        .cloned()
        .collect();
    open.sort_by(|a, b| a.created_at.cmp(&b.created_at));
    let mut finished: Vec<Command> = all
        .iter()
        .filter(|c| c.state == DONE || c.state == FAILED || c.state == ABANDONED)
        .cloned()
        .collect();
    finished.sort_by(|a, b| {
        let left = a.finished_at.clone().unwrap_or_else(|| a.created_at.clone());
        let right = b.finished_at.clone().unwrap_or_else(|| b.created_at.clone());
        right.cmp(&left)
    });
    finished.truncate(count);
    open.into_iter().chain(finished).collect()
}

/// Takes one instruction for work. A named id must still be pending; no id takes the oldest. Claiming is what stops two
/// sessions from doing the same instruction twice.
pub fn claim(data_dir: &std::path::Path, id: &str, by: &str, now: i64) -> Option<Command> {
    let mut all = load_for_write(data_dir, now)?;
    let wanted = id.trim();
    let index = if wanted.is_empty() {
        all.iter()
            .enumerate()
            .filter(|(_, c)| c.state == PENDING)
            .min_by(|(_, a), (_, b)| a.created_at.cmp(&b.created_at))
            .map(|(index, _)| index)?
    } else {
        all.iter().position(|c| c.id == wanted && c.state == PENDING)?
    };

    let claimer = by.trim();
    all[index].state = CLAIMED.to_string();
    all[index].claimed_at = Some(iso(now));
    if !claimer.is_empty() {
        all[index].claimed_by = Some(claimer.to_string());
    }
    let claimed = all[index].clone();
    let pruned = prune(all, now);
    write(data_dir, &pruned).ok()?;
    Some(claimed)
}

/// Writes the answer back, and says why when it does not happen.
///
/// A claimed instruction belongs to the session that claimed it: another session answering it would be answering work it
/// never did, and the phone would read an answer to a question somebody else asked. A completion that names nobody
/// cannot be matched to a claim at all.
pub fn complete(
    data_dir: &std::path::Path,
    id: &str,
    ok: bool,
    result: &str,
    by: &str,
    now: i64,
) -> (Option<Command>, Option<String>) {
    let Some(mut all) = load_for_write(data_dir, now) else {
        return (None, Some("the queue file could not be written, so nothing was recorded".to_string()));
    };
    let wanted = id.trim();
    let Some(index) = all
        .iter()
        .position(|c| c.id == wanted && (c.state == PENDING || c.state == CLAIMED))
    else {
        return (None, Some("no open command had that id".to_string()));
    };

    let command = all[index].clone();
    let who = by.trim();
    if command.state == CLAIMED {
        if let Some(owner) = command.claimed_by.as_deref().filter(|name| !name.is_empty()) {
            if who.is_empty() {
                return (
                    None,
                    Some(format!(
                        "this command was taken by {}; say who is completing it with by=<the same name>",
                        owner
                    )),
                );
            }
            if !owner.eq_ignore_ascii_case(who) {
                return (
                    None,
                    Some(format!("this command was taken by {}, so only that session can answer it", owner)),
                );
            }
        }
    }

    all[index].state = if ok { DONE } else { FAILED }.to_string();
    all[index].finished_at = Some(iso(now));
    all[index].ok = Some(ok);
    let summary: String = result.trim().chars().take(MAX_RESULT).collect();
    all[index].result = Some(summary);
    if !who.is_empty() {
        all[index].claimed_by = Some(who.to_string());
    }
    let answered = all[index].clone();
    match write(data_dir, &prune(all, now)) {
        Ok(()) => (Some(answered), None),
        Err(error) => (None, Some(format!("the queue file could not be written ({})", error.kind()))),
    }
}

/// Closes a claim nobody came back to, so the phone is not left waiting on a session that has gone.
pub fn close_abandoned(data_dir: &std::path::Path, now: i64) -> Vec<Command> {
    let Some(mut all) = load_for_write(data_dir, now) else {
        return Vec::new();
    };
    let mut closed = Vec::new();
    for command in all.iter_mut() {
        if command.state != CLAIMED {
            continue;
        }
        let claimed = command
            .claimed_at
            .as_deref()
            .and_then(time::parse_iso8601)
            .unwrap_or(0);
        if claimed > 0 && now - claimed > CLAIM_SECONDS {
            command.state = ABANDONED.to_string();
            command.finished_at = Some(iso(now));
            command.ok = Some(false);
            command.result = Some("the session that took this did not come back within a day".to_string());
            closed.push(command.clone());
        }
    }
    if !closed.is_empty() {
        let _ = write(data_dir, &prune(all, now));
    }
    closed
}

/// The list a write starts from. A file that cannot be parsed is set aside, by name, and the queue starts again; a file
/// that cannot even be set aside stops the write, because overwriting it is the one outcome that destroys the owner's
/// instructions.
fn load_for_write(data_dir: &std::path::Path, now: i64) -> Option<Vec<Command>> {
    let complaint = problem(data_dir);
    let mut all = read_all(data_dir);
    let Some(complaint) = complaint else {
        return Some(all);
    };
    let aside = quarantine_path(data_dir, now);
    if std::fs::create_dir_all(data_dir).is_err() {
        return None;
    }
    if std::fs::rename(path(data_dir), &aside).is_err() {
        return None;
    }
    all.clear();
    let sentence = format!(
        "{}; it was set aside as {} and the queue started empty",
        complaint,
        aside.file_name().map(|name| name.to_string_lossy().to_string()).unwrap_or_default()
    );
    let _ = std::fs::write(note_path(data_dir), sentence);
    Some(all)
}

fn prune(mut all: Vec<Command>, now: i64) -> Vec<Command> {
    // A claim nobody came back to is closed before anything else looks at the list.
    for command in all.iter_mut() {
        if command.state != CLAIMED {
            continue;
        }
        let claimed = command
            .claimed_at
            .as_deref()
            .and_then(time::parse_iso8601)
            .unwrap_or(0);
        if claimed > 0 && now - claimed > CLAIM_SECONDS {
            command.state = ABANDONED.to_string();
            command.finished_at = Some(iso(now));
            command.ok = Some(false);
            command.result = Some("the session that took this did not come back within a day".to_string());
        }
    }
    // Finished instructions are kept newest-first up to the limit, and open ones are always kept.
    let mut finished: Vec<usize> = all
        .iter()
        .enumerate()
        .filter(|(_, c)| c.state != PENDING && c.state != CLAIMED)
        .map(|(index, _)| index)
        .collect();
    finished.sort_by(|a, b| {
        let left = all[*a].finished_at.clone().unwrap_or_else(|| all[*a].created_at.clone());
        let right = all[*b].finished_at.clone().unwrap_or_else(|| all[*b].created_at.clone());
        right.cmp(&left)
    });
    let drop: std::collections::HashSet<usize> = finished.into_iter().skip(KEEP_FINISHED).collect();
    all.into_iter()
        .enumerate()
        .filter(|(index, _)| !drop.contains(index))
        .map(|(_, command)| command)
        .collect()
}

fn write(data_dir: &std::path::Path, commands: &[Command]) -> std::io::Result<()> {
    std::fs::create_dir_all(data_dir)?;
    let destination = path(data_dir);
    let temporary = destination.with_extension("json.tmp");
    let body: Vec<String> = commands.iter().map(json_of).collect();
    std::fs::write(&temporary, format!("[{}]", body.join(",")))?;
    std::fs::rename(&temporary, &destination)?;
    #[cfg(unix)]
    {
        use std::os::unix::fs::PermissionsExt;
        let _ = std::fs::set_permissions(&destination, std::fs::Permissions::from_mode(0o600));
    }
    Ok(())
}

fn json_of(command: &Command) -> String {
    let optional = |value: &Option<String>| match value {
        Some(text) => json::quote(text),
        None => "null".to_string(),
    };
    let ok = match command.ok {
        Some(value) => value.to_string(),
        None => "null".to_string(),
    };
    format!(
        "{{\"Id\":{},\"Text\":{},\"By\":{},\"CreatedAt\":{},\"State\":{},\"ClaimedAt\":{},\"FinishedAt\":{},\"Ok\":{},\"Result\":{},\"ClaimedBy\":{}}}",
        json::quote(&command.id),
        json::quote(&command.text),
        json::quote(&command.by),
        json::quote(&command.created_at),
        json::quote(&command.state),
        optional(&command.claimed_at),
        optional(&command.finished_at),
        ok,
        optional(&command.result),
        optional(&command.claimed_by)
    )
}

fn command_in(entry: &str) -> Command {
    Command {
        id: json::field(entry, "Id").unwrap_or_default(),
        text: json::field(entry, "Text").unwrap_or_default(),
        by: json::field(entry, "By").unwrap_or_default(),
        created_at: json::field(entry, "CreatedAt").unwrap_or_default(),
        state: json::field(entry, "State").unwrap_or_default(),
        claimed_at: json::field(entry, "ClaimedAt"),
        finished_at: json::field(entry, "FinishedAt"),
        ok: json::bool_field(entry, "Ok"),
        result: json::field(entry, "Result"),
        claimed_by: json::field(entry, "ClaimedBy"),
    }
}

/// The objects in a JSON array, each as its own slice of text. Tolerant on purpose: a queue file written by an older
/// build, or by hand, must be readable rather than fatal.
fn objects_in(text: &str) -> Vec<String> {
    let mut objects = Vec::new();
    let mut depth = 0usize;
    let mut start: Option<usize> = None;
    let mut in_string = false;
    let mut escaped = false;
    for (index, byte) in text.bytes().enumerate() {
        if in_string {
            if escaped {
                escaped = false;
            } else if byte == b'\\' {
                escaped = true;
            } else if byte == b'"' {
                in_string = false;
            }
            continue;
        }
        match byte {
            b'"' => in_string = true,
            b'{' => {
                if depth == 0 {
                    start = Some(index);
                }
                depth += 1;
            }
            b'}' => {
                depth = depth.saturating_sub(1);
                if depth == 0 {
                    if let Some(begin) = start.take() {
                        objects.push(text[begin..=index].to_string());
                    }
                }
            }
            _ => {}
        }
    }
    objects
}

fn hex(bytes: &[u8]) -> String {
    let mut out = String::with_capacity(bytes.len() * 2);
    for byte in bytes {
        out.push_str(&format!("{:02x}", byte));
    }
    out
}

fn iso(now: i64) -> String {
    // The same shape the host writes: 2026-12-31T21:00:00Z, to the second.
    let (year, month, day, hour, minute, second) = civil(now);
    format!(
        "{:04}-{:02}-{:02}T{:02}:{:02}:{:02}Z",
        year, month, day, hour, minute, second
    )
}

fn civil(epoch: i64) -> (i64, u32, u32, u32, u32, u32) {
    let days = epoch.div_euclid(86_400);
    let seconds = epoch.rem_euclid(86_400);
    // Howard Hinnant's civil_from_days, which is the same arithmetic the rest of the core uses through time.rs.
    let z = days + 719_468;
    let era = if z >= 0 { z } else { z - 146_096 } / 146_097;
    let doe = z - era * 146_097;
    let yoe = (doe - doe / 1_460 + doe / 36_524 - doe / 146_096) / 365;
    let y = yoe + era * 400;
    let doy = doe - (365 * yoe + yoe / 4 - yoe / 100);
    let mp = (5 * doy + 2) / 153;
    let d = doy - (153 * mp + 2) / 5 + 1;
    let m = if mp < 10 { mp + 3 } else { mp - 9 };
    let year = if m <= 2 { y + 1 } else { y };
    (
        year,
        m as u32,
        d as u32,
        (seconds / 3600) as u32,
        ((seconds % 3600) / 60) as u32,
        (seconds % 60) as u32,
    )
}

#[cfg(test)]
mod tests {
    use super::*;

    fn dir() -> std::path::PathBuf {
        let path = std::env::temp_dir().join(format!("queue-{}", hex(&random::bytes(6).unwrap())));
        std::fs::create_dir_all(&path).unwrap();
        path
    }

    #[test]
    fn an_instruction_is_added_pending_and_waiting_returns_it_oldest_first() {
        let data = dir();
        let first = add(&data, "  first thing  ", "phone", 1_000).unwrap();
        let second = add(&data, "second thing", "phone", 1_001).unwrap();
        assert_eq!(first.text, "first thing");
        assert_eq!(first.state, PENDING);
        assert_eq!(first.by, "phone");
        let waiting = waiting(&data);
        assert_eq!(waiting.len(), 2);
        assert_eq!(waiting[0].id, first.id);
        assert_eq!(waiting[1].id, second.id);
    }

    #[test]
    fn an_empty_instruction_is_nothing_to_add() {
        let data = dir();
        assert!(add(&data, "   \n  ", "phone", 1_000).is_none());
        assert!(waiting(&data).is_empty());
    }

    #[test]
    fn the_oldest_waiting_instruction_is_claimed_once_and_not_handed_out_twice() {
        let data = dir();
        add(&data, "one", "phone", 1_000);
        add(&data, "two", "phone", 1_001);
        let claimed = claim(&data, "", "session-a", 1_002).unwrap();
        assert_eq!(claimed.text, "one");
        assert_eq!(claimed.state, CLAIMED);
        assert_eq!(claimed.claimed_by.as_deref(), Some("session-a"));
        let next = claim(&data, "", "session-b", 1_003).unwrap();
        assert_eq!(next.text, "two");
        assert!(claim(&data, "", "session-c", 1_004).is_none());
    }

    #[test]
    fn a_named_id_that_is_not_pending_is_not_claimed() {
        let data = dir();
        let command = add(&data, "one", "phone", 1_000).unwrap();
        claim(&data, &command.id, "session-a", 1_001);
        assert!(claim(&data, &command.id, "session-b", 1_002).is_none());
    }

    #[test]
    fn the_answer_is_written_back_and_the_phone_sees_it() {
        let data = dir();
        let command = add(&data, "one", "phone", 1_000).unwrap();
        claim(&data, &command.id, "session-a", 1_001);
        let (answered, refusal) = complete(&data, &command.id, true, "done it", "session-a", 1_002);
        assert!(refusal.is_none());
        let answered = answered.unwrap();
        assert_eq!(answered.state, DONE);
        assert_eq!(answered.ok, Some(true));
        assert_eq!(answered.result.as_deref(), Some("done it"));
        let shown = recent(&data, 10);
        assert_eq!(shown.len(), 1);
        assert_eq!(shown[0].id, command.id);
    }

    #[test]
    fn another_session_cannot_answer_a_claim_it_did_not_take() {
        let data = dir();
        let command = add(&data, "one", "phone", 1_000).unwrap();
        claim(&data, &command.id, "session-a", 1_001);
        let (none, refusal) = complete(&data, &command.id, true, "done", "session-b", 1_002);
        assert!(none.is_none());
        assert!(refusal.unwrap().contains("session-a"));
        let (_, nameless) = complete(&data, &command.id, true, "done", "", 1_003);
        assert!(nameless.unwrap().contains("say who is completing it"));
    }

    #[test]
    fn a_claim_nobody_came_back_to_is_closed_as_abandoned_with_the_reason() {
        let data = dir();
        let command = add(&data, "one", "phone", 1_000).unwrap();
        claim(&data, &command.id, "session-a", 1_000);
        let closed = close_abandoned(&data, 1_000 + CLAIM_SECONDS + 1);
        assert_eq!(closed.len(), 1);
        assert_eq!(closed[0].state, ABANDONED);
        assert!(closed[0].result.as_deref().unwrap().contains("did not come back"));
        // The same rule applies to any write, so a queue nobody touched still tells the truth when it is next read.
        let shown = recent(&data, 10);
        assert_eq!(shown[0].state, ABANDONED);
    }

    #[test]
    fn a_corrupt_file_is_set_aside_and_the_queue_starts_again_rather_than_being_overwritten() {
        let data = dir();
        std::fs::write(path(&data), "this is not a queue").unwrap();
        assert!(problem(&data).is_some());
        let added = add(&data, "after the damage", "phone", 1_000).unwrap();
        assert_eq!(added.state, PENDING);
        assert!(problem(&data).is_none());
        let aside = std::fs::read_dir(&data)
            .unwrap()
            .filter_map(|entry| entry.ok())
            .any(|entry| entry.file_name().to_string_lossy().starts_with("mobile.commands.corrupt-"));
        assert!(aside, "the bad file has to still be there, under a name that says what it was");
        assert!(note_path(&data).exists());
    }

    #[test]
    fn finished_instructions_are_kept_to_a_limit_and_open_ones_are_never_dropped() {
        let data = dir();
        for index in 0..(KEEP_FINISHED + 10) {
            let command = add(&data, &format!("command {}", index), "phone", 1_000 + index as i64).unwrap();
            let _ = complete(&data, &command.id, true, "ok", "", 1_000 + index as i64);
        }
        let open = add(&data, "still waiting", "phone", 2_000).unwrap();
        let all = read_all(&data);
        assert!(all.len() <= KEEP_FINISHED + 1);
        assert!(all.iter().any(|c| c.id == open.id));
    }

    #[test]
    fn the_file_shape_is_the_one_the_host_reads() {
        let data = dir();
        add(&data, "one", "phone", 1_000);
        let text = std::fs::read_to_string(path(&data)).unwrap();
        for field in ["\"Id\"", "\"Text\"", "\"By\"", "\"CreatedAt\"", "\"State\"", "\"ClaimedBy\""] {
            assert!(text.contains(field), "missing {}", field);
        }
    }
}
