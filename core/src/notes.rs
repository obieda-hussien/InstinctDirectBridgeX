//! The notes a phone leaves for a running session.
//!
//! A note is text a session reads on its next step. It is deliberately not a tool call and not a task: nothing about a note
//! can start work, change a switch or approve anything, and a note nobody reads expires from view after a week.
//!
//! The core writes this file now, because the phone's route that makes a note is the core's and a store with two writers is
//! a store that loses one of them. The host still reads it - the page shows the notes and the agent's own tool lists them -
//! and reading a file that is only ever replaced whole is safe.

use crate::json;
use crate::random;
use crate::time;

/// One note: what it says, which task it was meant for, and whether a session has read it.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Note {
    pub id: String,
    pub task_id: String,
    pub text: String,
    pub created_at: String,
    pub read_at: Option<String>,
}

/// The longest a note can be. A note is a line or two for a session to read, not a document.
pub const MAX_TEXT: usize = 500;

/// A read note is kept for a week, so the page can show what was said after it was taken.
const KEEP_READ_SECONDS: i64 = 7 * 24 * 3600;

pub fn path(data_dir: &std::path::Path) -> std::path::PathBuf {
    data_dir.join("mobile.notes.json")
}

/// Every note in the file. An unreadable file is no notes: losing a note is recoverable, and serving a half-written file to
/// every session is not.
pub fn read_all(data_dir: &std::path::Path) -> Vec<Note> {
    let text = std::fs::read_to_string(path(data_dir)).unwrap_or_default();
    objects_in(&text).into_iter().map(|entry| note_in(&entry)).collect()
}

/// Adds one note, or None when there is nothing to add.
///
/// The text is flattened to one line first: a note is shown in a row on a phone and read by a session in a log, and a
/// newline in it is a way to make one note look like two.
pub fn add(data_dir: &std::path::Path, task_id: &str, text: &str, now: i64) -> Option<Note> {
    let body: String = text.replace(['\r', '\n'], " ").trim().to_string();
    if body.is_empty() {
        return None;
    }
    let body: String = body.chars().take(MAX_TEXT).collect();

    let note = Note {
        id: format!("note-{}", hex(&random::bytes(6).ok()?)),
        task_id: task_id.trim().to_string(),
        text: body,
        created_at: iso(now),
        read_at: None,
    };

    let mut all: Vec<Note> = read_all(data_dir)
        .into_iter()
        .filter(|note| match &note.read_at {
            None => true,
            Some(at) => time::parse_iso8601(at).map(|read| now - read < KEEP_READ_SECONDS).unwrap_or(true),
        })
        .collect();
    all.push(note.clone());
    write(data_dir, &all).ok()?;
    Some(note)
}

/// Marks one note read, and says whether there was one.
pub fn mark_read(data_dir: &std::path::Path, id: &str, now: i64) -> bool {
    let mut all = read_all(data_dir);
    let Some(index) = all.iter().position(|note| note.id == id) else {
        return false;
    };
    all[index].read_at = Some(iso(now));
    write(data_dir, &all).is_ok()
}

fn write(data_dir: &std::path::Path, notes: &[Note]) -> std::io::Result<()> {
    std::fs::create_dir_all(data_dir)?;
    let destination = path(data_dir);
    let temporary = destination.with_extension("json.tmp");
    let body: Vec<String> = notes.iter().map(json_of).collect();
    std::fs::write(&temporary, format!("[{}]", body.join(",")))?;
    std::fs::rename(&temporary, &destination)?;
    #[cfg(unix)]
    {
        use std::os::unix::fs::PermissionsExt;
        let _ = std::fs::set_permissions(&destination, std::fs::Permissions::from_mode(0o600));
    }
    Ok(())
}

fn json_of(note: &Note) -> String {
    let read_at = match &note.read_at {
        Some(at) => json::quote(at),
        None => "null".to_string(),
    };
    format!(
        "{{\"Id\":{},\"TaskId\":{},\"Text\":{},\"CreatedAt\":{},\"ReadAt\":{}}}",
        json::quote(&note.id),
        json::quote(&note.task_id),
        json::quote(&note.text),
        json::quote(&note.created_at),
        read_at
    )
}

fn note_in(entry: &str) -> Note {
    Note {
        id: json::field(entry, "Id").unwrap_or_default(),
        task_id: json::field(entry, "TaskId").unwrap_or_default(),
        text: json::field(entry, "Text").unwrap_or_default(),
        created_at: json::field(entry, "CreatedAt").unwrap_or_default(),
        read_at: json::field(entry, "ReadAt"),
    }
}

fn objects_in(text: &str) -> Vec<String> {
    let mut objects = Vec::new();
    let mut depth = 0usize;
    let mut start: Option<usize> = None;
    let mut in_string = false;
    let mut escaped = false;
    for (index, character) in text.char_indices() {
        if in_string {
            if escaped {
                escaped = false;
            } else if character == '\\' {
                escaped = true;
            } else if character == '"' {
                in_string = false;
            }
            continue;
        }
        match character {
            '"' => in_string = true,
            '{' => {
                if depth == 0 {
                    start = Some(index);
                }
                depth += 1;
            }
            '}' => {
                depth = depth.saturating_sub(1);
                if depth == 0 {
                    if let Some(from) = start.take() {
                        objects.push(text[from..=index].to_string());
                    }
                }
            }
            _ => {}
        }
    }
    objects
}

fn hex(bytes: &[u8]) -> String {
    bytes.iter().map(|byte| format!("{:02x}", byte)).collect()
}

fn iso(at: i64) -> String {
    crate::chat::iso8601_utc(std::time::UNIX_EPOCH + std::time::Duration::from_secs(at.max(0) as u64))
}

#[cfg(test)]
mod tests {
    use super::*;

    fn data_dir(name: &str) -> std::path::PathBuf {
        let path = std::env::temp_dir().join(format!("bridge-notes-{}-{}", name, std::process::id()));
        let _ = std::fs::remove_dir_all(&path);
        std::fs::create_dir_all(&path).unwrap();
        path
    }

    const NOW: i64 = 1_800_000_000;

    #[test]
    fn a_note_is_written_in_the_shape_the_host_reads() {
        let dir = data_dir("add");
        let note = add(&dir, "task-1", "  look at the build  ", NOW).unwrap();
        assert!(note.id.starts_with("note-"));
        assert_eq!(note.task_id, "task-1");
        assert_eq!(note.text, "look at the build");
        assert!(note.read_at.is_none());

        let text = std::fs::read_to_string(path(&dir)).unwrap();
        assert!(text.starts_with('['));
        assert!(text.contains("\"Id\":\"note-"));
        assert!(text.contains("\"TaskId\":\"task-1\""));
        assert!(text.contains("\"ReadAt\":null"));
        let back = read_all(&dir);
        assert_eq!(back.len(), 1);
        assert_eq!(back[0], note);
    }

    #[test]
    fn a_note_is_one_line_whatever_it_arrived_as() {
        let dir = data_dir("lines");
        let note = add(&dir, "", "first\r\nsecond\nthird", NOW).unwrap();
        assert_eq!(note.text, "first  second third");
        assert!(!note.text.contains('\n'));
    }

    #[test]
    fn an_empty_note_is_no_note_and_a_long_one_is_cut() {
        let dir = data_dir("limits");
        assert!(add(&dir, "", "   ", NOW).is_none());
        assert!(read_all(&dir).is_empty());

        let long = "x".repeat(MAX_TEXT + 200);
        let note = add(&dir, "", &long, NOW).unwrap();
        assert_eq!(note.text.chars().count(), MAX_TEXT);
    }

    #[test]
    fn marking_a_note_read_keeps_it_for_a_week_and_then_it_falls_out() {
        let dir = data_dir("read");
        let note = add(&dir, "", "read me", NOW).unwrap();
        assert!(mark_read(&dir, &note.id, NOW + 60));
        assert!(!mark_read(&dir, "note-nothing", NOW + 60));
        let back = read_all(&dir);
        assert_eq!(back.len(), 1);
        assert!(back[0].read_at.is_some());

        // A note that was read eight days ago is gone the next time the file is written.
        add(&dir, "", "a new one", NOW + 8 * 24 * 3600).unwrap();
        let after = read_all(&dir);
        assert_eq!(after.len(), 1, "the read note expired and the new one stayed");
        assert_eq!(after[0].text, "a new one");
    }

    #[test]
    fn a_file_that_is_not_a_list_is_no_notes_rather_than_an_error() {
        let dir = data_dir("garbage");
        std::fs::write(path(&dir), "{ not a list").unwrap();
        assert!(read_all(&dir).is_empty());
        let note = add(&dir, "", "still works", NOW).unwrap();
        assert_eq!(read_all(&dir).len(), 1);
        assert_eq!(read_all(&dir)[0].id, note.id);
    }

    #[test]
    fn a_quote_in_a_note_cannot_break_the_file() {
        let dir = data_dir("quote");
        let note = add(&dir, "", "he said \"no\" \\ and left", NOW).unwrap();
        let back = read_all(&dir);
        assert_eq!(back.len(), 1);
        assert_eq!(back[0].text, note.text);
    }
}
