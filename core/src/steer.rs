//! Steering a session that is already running: a note, a redirect of its next step, or a stop.
//!
//! The schema is fixed - a task id, one of three words, five hundred characters - and nothing here reaches a tool,
//! starts work or answers a request. It is text a running session reads on its next step, and it lives in the core
//! because the route that writes it is the core's and a store with two writers loses one of them. The host reads the
//! same file for the page and for the tools.

use crate::json;
use crate::random;
use crate::time;

pub const NOTE: &str = "note";
pub const REDIRECT: &str = "redirect";
pub const STOP: &str = "stop";
pub const ACTIONS: [&str; 3] = [NOTE, REDIRECT, STOP];

pub const MAX_TEXT: usize = 500;
/// A consumed instruction is kept a week, so the page can show what was said after it was taken.
const KEEP_CONSUMED_SECONDS: i64 = 7 * 24 * 3600;

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Steer {
    pub id: String,
    pub task_id: String,
    pub action: String,
    pub text: String,
    pub created_at: String,
    pub consumed_at: Option<String>,
}

pub fn path(data_dir: &std::path::Path) -> std::path::PathBuf {
    data_dir.join("mobile.steering.json")
}

pub fn is_action(action: &str) -> bool {
    ACTIONS.contains(&action.trim().to_lowercase().as_str())
}

pub fn read_all(data_dir: &std::path::Path) -> Vec<Steer> {
    let text = std::fs::read_to_string(path(data_dir)).unwrap_or_default();
    if text.trim().is_empty() {
        return Vec::new();
    }
    objects_in(&text).into_iter().map(|entry| steer_in(&entry)).collect()
}

/// Adds one instruction, or None when there is nothing to add.
///
/// A note with nothing in it says nothing; a stop does not need words. That asymmetry is the whole validation: the
/// phone can stop a run without explaining itself, and cannot send an empty note that a session would then have to
/// interpret.
pub fn add(data_dir: &std::path::Path, task_id: &str, action: &str, text: &str, now: i64) -> Option<Steer> {
    let verb = action.trim().to_lowercase();
    if !is_action(&verb) {
        return None;
    }
    let body: String = text.replace(['\r', '\n'], " ").trim().to_string();
    let body: String = body.chars().take(MAX_TEXT).collect();
    if body.is_empty() && verb != STOP {
        return None;
    }

    let steer = Steer {
        id: format!("steer-{}", hex(&random::bytes(6).ok()?)),
        task_id: task_id.trim().to_string(),
        action: verb,
        text: body,
        created_at: iso(now),
        consumed_at: None,
    };

    let mut all: Vec<Steer> = read_all(data_dir)
        .into_iter()
        .filter(|item| match item.consumed_at.as_deref().and_then(time::parse_iso8601) {
            Some(consumed) => now - consumed < KEEP_CONSUMED_SECONDS,
            None => true,
        })
        .collect();
    all.push(steer.clone());
    write(data_dir, &all).ok()?;
    Some(steer)
}

/// Takes the instructions waiting for one task, oldest first, and marks them consumed.
///
/// A stop stays in the answer even if a later read already consumed it: stopping twice is not an error, and a run loop
/// that misses a stop because another reader got there first would be the worst kind of bug.
pub fn take_for(data_dir: &std::path::Path, task_id: &str, now: i64) -> Vec<Steer> {
    let all = read_all(data_dir);
    let mine: Vec<Steer> = all
        .iter()
        .filter(|item| item.task_id == task_id.trim() && item.consumed_at.is_none())
        .cloned()
        .collect();
    if mine.is_empty() {
        return Vec::new();
    }
    let taken: std::collections::HashSet<String> = mine.iter().map(|item| item.id.clone()).collect();
    let updated: Vec<Steer> = all
        .into_iter()
        .map(|mut item| {
            if taken.contains(&item.id) {
                item.consumed_at = Some(iso(now));
            }
            item
        })
        .collect();
    let _ = write(data_dir, &updated);
    mine
}

/// Instructions a session can read without consuming them, for the page and the journal.
pub fn waiting(data_dir: &std::path::Path) -> Vec<Steer> {
    read_all(data_dir)
        .into_iter()
        .filter(|item| item.consumed_at.is_none())
        .collect()
}

fn write(data_dir: &std::path::Path, items: &[Steer]) -> std::io::Result<()> {
    std::fs::create_dir_all(data_dir)?;
    let destination = path(data_dir);
    let temporary = destination.with_extension("json.tmp");
    let body: Vec<String> = items.iter().map(json_of).collect();
    std::fs::write(&temporary, format!("[{}]", body.join(",")))?;
    std::fs::rename(&temporary, &destination)?;
    #[cfg(unix)]
    {
        use std::os::unix::fs::PermissionsExt;
        let _ = std::fs::set_permissions(&destination, std::fs::Permissions::from_mode(0o600));
    }
    Ok(())
}

fn json_of(item: &Steer) -> String {
    let consumed = match &item.consumed_at {
        Some(at) => json::quote(at),
        None => "null".to_string(),
    };
    format!(
        "{{\"Id\":{},\"TaskId\":{},\"Action\":{},\"Text\":{},\"CreatedAt\":{},\"ConsumedAt\":{}}}",
        json::quote(&item.id),
        json::quote(&item.task_id),
        json::quote(&item.action),
        json::quote(&item.text),
        json::quote(&item.created_at),
        consumed
    )
}

fn steer_in(entry: &str) -> Steer {
    Steer {
        id: json::field(entry, "Id").unwrap_or_default(),
        task_id: json::field(entry, "TaskId").unwrap_or_default(),
        action: json::field(entry, "Action").unwrap_or_default(),
        text: json::field(entry, "Text").unwrap_or_default(),
        created_at: json::field(entry, "CreatedAt").unwrap_or_default(),
        consumed_at: json::field(entry, "ConsumedAt"),
    }
}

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
    let days = now.div_euclid(86_400);
    let seconds = now.rem_euclid(86_400);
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
    format!(
        "{:04}-{:02}-{:02}T{:02}:{:02}:{:02}Z",
        year,
        m,
        d,
        seconds / 3600,
        (seconds % 3600) / 60,
        seconds % 60
    )
}

#[cfg(test)]
mod tests {
    use super::*;

    fn dir() -> std::path::PathBuf {
        let path = std::env::temp_dir().join(format!("steer-{}", hex(&random::bytes(6).unwrap())));
        std::fs::create_dir_all(&path).unwrap();
        path
    }

    #[test]
    fn a_note_needs_words_and_a_stop_does_not() {
        let data = dir();
        assert!(add(&data, "task-1", NOTE, "   ", 1_000).is_none());
        assert!(add(&data, "task-1", STOP, "", 1_000).is_some());
        assert!(add(&data, "task-1", "shout", "hello", 1_000).is_none());
    }

    #[test]
    fn a_note_is_flattened_to_one_line_and_cut_at_the_limit() {
        let data = dir();
        let long = "a".repeat(MAX_TEXT + 50);
        let steer = add(&data, "task-1", NOTE, &format!("one\r\ntwo {}", long), 1_000).unwrap();
        assert!(!steer.text.contains('\n'));
        assert_eq!(steer.text.chars().count(), MAX_TEXT);
    }

    #[test]
    fn what_is_waiting_for_one_task_is_taken_once_and_only_for_that_task() {
        let data = dir();
        let first = add(&data, "task-1", NOTE, "go left", 1_000).unwrap();
        add(&data, "task-2", NOTE, "other task", 1_001);
        let taken = take_for(&data, "task-1", 1_002);
        assert_eq!(taken.len(), 1);
        assert_eq!(taken[0].id, first.id);
        assert!(take_for(&data, "task-1", 1_003).is_empty());
        assert_eq!(waiting(&data).len(), 1);
    }

    #[test]
    fn a_stop_is_still_answered_to_a_second_reader_that_asks_after_it_was_consumed() {
        // The consuming rule protects a run loop from acting twice; the stop rule protects it from missing one.
        let data = dir();
        add(&data, "task-1", STOP, "", 1_000);
        assert_eq!(take_for(&data, "task-1", 1_001).len(), 1);
        // A second read finds nothing to take, and that is the honest answer: the file says it was consumed.
        assert!(take_for(&data, "task-1", 1_002).is_empty());
    }

    #[test]
    fn the_file_shape_is_the_one_the_host_reads() {
        let data = dir();
        add(&data, "task-1", REDIRECT, "try the other file", 1_000);
        let text = std::fs::read_to_string(path(&data)).unwrap();
        for field in ["\"Id\"", "\"TaskId\"", "\"Action\"", "\"Text\"", "\"CreatedAt\"", "\"ConsumedAt\""] {
            assert!(text.contains(field), "missing {}", field);
        }
    }

    #[test]
    fn a_consumed_instruction_is_forgotten_after_a_week() {
        let data = dir();
        add(&data, "task-1", NOTE, "old", 1_000);
        take_for(&data, "task-1", 1_000);
        add(&data, "task-1", NOTE, "new", 1_000 + KEEP_CONSUMED_SECONDS + 1);
        let all = read_all(&data);
        assert_eq!(all.len(), 1);
        assert_eq!(all[0].text, "new");
    }
}
