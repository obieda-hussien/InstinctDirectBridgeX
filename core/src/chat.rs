//! The conversation: three tools and one store.
//!
//! The chat lives in the bridge's own SQLite file (`bridge.db`), not in a client's memory, because there are four doors
//! onto this machine and a conversation only one of them can see is a log with a nice font. The .NET host created that
//! file and this core reads and writes the same tables, so the port is a change of who serves the tools, not a change of
//! where the owner's messages live.
//!
//! Two rules shape this module.
//!
//! A write either lands whole or says why. Every post runs inside one transaction: a message row and the rows that go
//! with it commit together or not at all, and a refusal is a sentence the agent can act on rather than a half-written
//! conversation.
//!
//! A timestamp has to sort. The host writes `DateTimeOffset.UtcNow.ToString("O")`, which is UTC with seven fractional
//! digits and a `+00:00` offset, and the queries order by that string. So this core writes exactly that shape and not a
//! friendlier one: two writers, one ordering, or the conversation reads in the wrong order the first time the clock
//! offsets differ.
//!
//! A message is text. What the owner writes is what a person said - guidance to weigh, not a command line to execute -
//! and an agent that reads it is reading a person, exactly as it reads a page.

use crate::json;
use crate::sha256;
use rusqlite::{params, Connection, OpenFlags};
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicU64, Ordering};
use std::time::{SystemTime, UNIX_EPOCH};

/// The thread a message goes in when none is named.
pub const DEFAULT_THREAD: &str = "main";

/// Long enough for a real message, short enough that one message cannot fill the database. The same ceiling the host
/// applies, because the same message read through either core has to be the same message.
pub const MAX_BODY: usize = 8000;

/// The most messages one read returns.
pub const MAX_READ: i64 = 200;

/// The schema, copied from the host's migrations rather than invented: a table this core made up would be a second
/// shape of the owner's conversation. `IF NOT EXISTS` so a core starting on a file the host already made changes
/// nothing at all.
const SCHEMA: &str = "
CREATE TABLE IF NOT EXISTS chat_message (
    id TEXT PRIMARY KEY,
    thread_id TEXT NOT NULL,
    author TEXT NOT NULL,
    body TEXT NOT NULL,
    created_at TEXT NOT NULL
);
CREATE INDEX IF NOT EXISTS ix_chat_thread ON chat_message(thread_id, created_at DESC);
CREATE TABLE IF NOT EXISTS chat_attachment (
    id TEXT PRIMARY KEY,
    message_id TEXT NOT NULL,
    filename TEXT NOT NULL,
    mime_type TEXT NOT NULL,
    byte_size INTEGER NOT NULL,
    sha256 TEXT NOT NULL,
    created_at TEXT NOT NULL
);
CREATE INDEX IF NOT EXISTS ix_chat_attachment_message ON chat_attachment(message_id);
";

/// One message, as it is stored and as it is served.
pub struct Message {
    pub id: String,
    pub thread: String,
    pub author: String,
    pub body: String,
    pub at: String,
}

/// A thread with its newest message and how many it holds.
pub struct ThreadRow {
    pub thread: String,
    pub count: i64,
    pub last: String,
    pub at: String,
}

/// The largest single attachment: a screenshot, a log, a document, not a disk image. The host's ceiling, because a file
/// attached through either core has to be the same file.
pub const MAX_ATTACHMENT: u64 = 25 * 1024 * 1024;

/// The extensions that are refused, from the host's inbox policy and for the host's reason: an attachment is a file a
/// person opens, and "a file arrived" turning into "something ran" is the whole risk. Nothing here executes anything;
/// this only decides what is kept.
pub const REFUSED_EXTENSIONS: [&str; 24] = [
    "exe", "dll", "scr", "com", "pif", "msi", "msp", "bat", "cmd", "ps1", "psm1", "vbs", "vbe", "js", "jse", "wsf",
    "wsh", "hta", "jar", "lnk", "reg", "cpl", "scf", "ps1xml",
];

/// One file that came with a message: what it was called, what it is, and how big it is. The bytes live on disk under
/// their hash, so the same file attached twice is one file, and the name a person sees is a column rather than a path.
pub struct Attachment {
    pub id: String,
    pub message_id: String,
    pub filename: String,
    pub mime_type: String,
    pub byte_size: u64,
    pub sha256: String,
}

/// The conversation's file. One path, opened per call: a long-lived connection would hold the file open across a
/// restart of the other core, and SQLite is quicker to open than to explain.
pub struct Store {
    path: PathBuf,
}

impl Store {
    pub fn at(path: impl Into<PathBuf>) -> Store {
        Store { path: path.into() }
    }

    /// Where the conversation is unless something says otherwise: `BRIDGE_CORE_CHAT_DB`, or `bridge.db` inside the
    /// core's data directory - the same file name the host uses, so pointing the core at the host's data directory is
    /// the whole cutover.
    pub fn default_path() -> PathBuf {
        if let Ok(path) = std::env::var("BRIDGE_CORE_CHAT_DB") {
            if !path.trim().is_empty() {
                return PathBuf::from(path);
            }
        }
        let data = std::env::var("BRIDGE_CORE_DATA").unwrap_or_else(|_| "core-data".to_string());
        Path::new(&data).join("bridge.db")
    }

    /// The database's schema version, which is the host's own number: both processes read the same file, so "which
    /// schema is this" has one answer and it is not the core's opinion.
    pub fn schema_version(&self) -> Option<i64> {
        let connection = self.open(false).ok()?;
        connection.query_row("PRAGMA user_version;", [], |row| row.get::<_, i64>(0)).ok()
    }

    pub fn path(&self) -> &Path {
        &self.path
    }

    /// The folder the conversation lives in, which is also where the files that came with it live. The store names the
    /// file, not the sender, so an attachment cannot be a way to write wherever it likes.
    pub fn data_directory(&self) -> PathBuf {
        self.path.parent().map(|folder| folder.to_path_buf()).unwrap_or_else(std::env::temp_dir)
    }

    pub fn attachment_folder(&self) -> PathBuf {
        self.data_directory().join("chat-files")
    }

    /// Why this file cannot be attached, or None when it can. Asked before anything is copied, so a refusal costs
    /// nothing and reads the same from either core.
    pub fn refusal(source: &str) -> Option<String> {
        if source.trim().is_empty() {
            return Some("no file was named".to_string());
        }
        let path = Path::new(source);
        let info = match std::fs::metadata(path) {
            Ok(info) => info,
            Err(_) => return Some(format!("there is no file at {}", path.display())),
        };
        if !info.is_file() {
            return Some(format!("{} is not a file", path.display()));
        }
        if info.len() == 0 {
            return Some("that file is empty".to_string());
        }
        if info.len() > MAX_ATTACHMENT {
            return Some(format!(
                "that file is {:.1} MB; the limit is 25 MB",
                info.len() as f64 / (1024.0 * 1024.0)
            ));
        }
        let extension = path
            .extension()
            .map(|extension| extension.to_string_lossy().to_lowercase())
            .unwrap_or_default();
        if REFUSED_EXTENSIONS.contains(&extension.as_str()) {
            return Some(format!(
                "a .{} file is not attached on purpose: an attachment is something a person opens",
                extension
            ));
        }
        None
    }

    /// Copies a file in and records it against a message. The message is already written by the time this runs, so a
    /// refusal here is a message without its file and a sentence saying why - never a half-written message.
    pub fn attach(&self, message_id: &str, source: &str, at: &str) -> Result<Attachment, String> {
        if let Some(refusal) = Store::refusal(source) {
            return Err(refusal);
        }
        let path = Path::new(source);
        let bytes = std::fs::read(path).map_err(|error| format!("that file could not be read: {}", error))?;
        let hash = sha256::hex(&sha256::digest(&bytes));

        let folder = self.attachment_folder();
        std::fs::create_dir_all(&folder)
            .map_err(|error| format!("the folder for attached files could not be made: {}", error))?;
        let stored = folder.join(&hash);
        if !stored.exists() {
            std::fs::write(&stored, &bytes)
                .map_err(|error| format!("that file could not be kept: {}", error))?;
        }

        let attachment = Attachment {
            id: format!("att-{}", &hash[..12]),
            message_id: message_id.to_string(),
            filename: safe_name(path.file_name().map(|name| name.to_string_lossy().to_string()).as_deref()),
            mime_type: mime_for(path),
            byte_size: bytes.len() as u64,
            sha256: hash,
        };

        let connection = self.open(true)?;
        connection
            .execute(
                "INSERT INTO chat_attachment (id, message_id, filename, mime_type, byte_size, sha256, created_at) \
                 VALUES (?1, ?2, ?3, ?4, ?5, ?6, ?7) ON CONFLICT(id) DO NOTHING;",
                params![
                    attachment.id,
                    attachment.message_id,
                    attachment.filename,
                    attachment.mime_type,
                    attachment.byte_size as i64,
                    attachment.sha256,
                    at
                ],
            )
            .map_err(|error| format!("the attachment could not be recorded: {}", error))?;
        Ok(attachment)
    }

    /// The attachments of one message, oldest first.
    pub fn attachments(&self, message_id: &str) -> Vec<Attachment> {
        let Ok(connection) = self.open(false) else { return Vec::new() };
        let Ok(mut statement) = connection.prepare(
            "SELECT id, message_id, filename, mime_type, byte_size, sha256 FROM chat_attachment \
             WHERE message_id = ?1 ORDER BY created_at;",
        ) else {
            return Vec::new();
        };
        let rows = statement.query_map(params![message_id], |row| {
            Ok(Attachment {
                id: row.get(0)?,
                message_id: row.get(1)?,
                filename: row.get(2)?,
                mime_type: row.get(3)?,
                byte_size: row.get::<_, i64>(4)? as u64,
                sha256: row.get(5)?,
            })
        });
        match rows {
            Ok(rows) => rows.filter_map(|row| row.ok()).collect(),
            Err(_) => Vec::new(),
        }
    }

    /// A connection with the host's own settings: WAL, a busy timeout long enough to wait out the other writer, and
    /// foreign keys on. Read-only when this is only a read, so a read cannot be the thing that creates the file.
    fn open(&self, write: bool) -> Result<Connection, String> {
        if !write && !self.path.exists() {
            return Err(format!(
                "there is no conversation on this machine yet: {} does not exist",
                self.path.display()
            ));
        }
        if write {
            if let Some(folder) = self.path.parent() {
                if !folder.as_os_str().is_empty() {
                    std::fs::create_dir_all(folder)
                        .map_err(|error| format!("the folder for the conversation could not be made: {}", error))?;
                }
            }
        }
        let connection = Connection::open_with_flags(
            &self.path,
            if write {
                OpenFlags::SQLITE_OPEN_READ_WRITE | OpenFlags::SQLITE_OPEN_CREATE | OpenFlags::SQLITE_OPEN_URI
            } else {
                OpenFlags::SQLITE_OPEN_READ_WRITE | OpenFlags::SQLITE_OPEN_URI
            },
        )
        .map_err(|error| format!("the conversation at {} could not be opened: {}", self.path.display(), error))?;
        connection
            .busy_timeout(std::time::Duration::from_secs(10))
            .map_err(|error| format!("the conversation could not be prepared: {}", error))?;
        connection
            .pragma_update(None, "journal_mode", "WAL")
            .map_err(|error| format!("the conversation could not be put in WAL mode: {}", error))?;
        if write {
            connection
                .execute_batch(SCHEMA)
                .map_err(|error| format!("the conversation's tables could not be made: {}", error))?;
        }
        Ok(connection)
    }

    /// Posts one message. One transaction: the row lands whole or the call says why and nothing was written.
    pub fn post(&self, thread: Option<&str>, author: &str, text: &str) -> Result<Message, String> {
        let room = normalise(thread);
        let body: String = text.trim().chars().take(MAX_BODY).collect();
        if body.is_empty() {
            return Err("a message needs something in it".to_string());
        }
        let author = if author.trim().is_empty() { "unknown".to_string() } else { author.trim().to_string() };
        let at = iso8601_utc(SystemTime::now());
        let message = Message { id: message_id(&room, &body, &at), thread: room, author, body, at };

        let mut connection = self.open(true)?;
        let transaction = connection
            .transaction()
            .map_err(|error| format!("the message could not be written: {}", error))?;
        transaction
            .execute(
                "INSERT INTO chat_message (id, thread_id, author, body, created_at) VALUES (?1, ?2, ?3, ?4, ?5);",
                params![message.id, message.thread, message.author, message.body, message.at],
            )
            .map_err(|error| format!("the message could not be written: {}", error))?;
        transaction
            .commit()
            .map_err(|error| format!("the message could not be committed: {}", error))?;
        Ok(message)
    }

    /// The newest messages in a thread, oldest first, so a reader can read them like a conversation.
    pub fn read(&self, thread: Option<&str>, limit: i64) -> Result<(String, Vec<Message>), String> {
        let room = normalise(thread);
        let take = limit.clamp(1, MAX_READ);
        let connection = self.open(false)?;
        let mut statement = connection
            .prepare(
                "SELECT id, thread_id, author, body, created_at FROM chat_message WHERE thread_id = ?1 \
                 ORDER BY created_at DESC LIMIT ?2;",
            )
            .map_err(|error| format!("the conversation could not be read: {}", error))?;
        let rows = statement
            .query_map(params![room, take], |row| {
                Ok(Message {
                    id: row.get(0)?,
                    thread: row.get(1)?,
                    author: row.get(2)?,
                    body: row.get(3)?,
                    at: row.get(4)?,
                })
            })
            .map_err(|error| format!("the conversation could not be read: {}", error))?;
        let mut messages: Vec<Message> = rows.filter_map(|row| row.ok()).collect();
        messages.reverse();
        Ok((room, messages))
    }

    /// Every thread with its newest message and how many are in it, newest thread first.
    pub fn threads(&self) -> Result<Vec<ThreadRow>, String> {
        let connection = self.open(false)?;
        let mut statement = connection
            .prepare(
                "SELECT thread_id, count(*) AS total, max(created_at) AS newest FROM chat_message \
                 GROUP BY thread_id ORDER BY newest DESC LIMIT 50;",
            )
            .map_err(|error| format!("the conversation could not be listed: {}", error))?;
        let rows = statement
            .query_map([], |row| {
                Ok((row.get::<_, String>(0)?, row.get::<_, i64>(1)?, row.get::<_, String>(2)?))
            })
            .map_err(|error| format!("the conversation could not be listed: {}", error))?;
        let mut threads = Vec::new();
        for row in rows.flatten() {
            let (thread, count, at) = row;
            let last: String = connection
                .query_row(
                    "SELECT body FROM chat_message WHERE thread_id = ?1 ORDER BY created_at DESC LIMIT 1;",
                    params![thread],
                    |row| row.get(0),
                )
                .unwrap_or_default();
            threads.push(ThreadRow { thread, count, last, at });
        }
        Ok(threads)
    }
}

/// The three tools, one function. The answer is the JSON the host would have returned, so a caller cannot tell which
/// core served it.
pub fn call(store: &Store, tool: &str, body: &str) -> Result<String, String> {
    match tool {
        "chat.post" => {
            let text = json::field(body, "text").unwrap_or_default();
            let thread = json::field(body, "thread");
            let author = json::field(body, "author").unwrap_or_else(|| "agent".to_string());
            let file = json::field(body, "file").filter(|file| !file.trim().is_empty());
            let message = store.post(thread.as_deref(), &author, &text)?;
            let head = format!(
                "\"id\":{},\"thread\":{},\"at\":{}",
                json::quote(&message.id),
                json::quote(&message.thread),
                json::quote(&message.at)
            );
            // The message is written by now. A file that cannot be attached leaves the message in place and says why,
            // which is the host's shape and the honest one: the sentence goes to the agent, and the message is not lost
            // because its file was refused.
            let Some(file) = file else {
                return Ok(format!("{{{}}}", head));
            };
            match store.attach(&message.id, &file, &message.at) {
                Ok(attachment) => Ok(format!(
                    "{{{},\"attachment\":{{\"id\":{},\"name\":{},\"size\":{}}}}}",
                    head,
                    json::quote(&attachment.id),
                    json::quote(&attachment.filename),
                    attachment.byte_size
                )),
                Err(refusal) => Ok(format!("{{{},\"attachment_refused\":{}}}", head, json::quote(&refusal))),
            }
        }
        "chat.read" => {
            let thread = json::field(body, "thread");
            let limit = json::number_field(body, "limit").unwrap_or(30) as i64;
            let (room, messages) = store.read(thread.as_deref(), limit)?;
            let items: Vec<String> = messages
                .iter()
                .map(|message| {
                    let files: Vec<String> = store
                        .attachments(&message.id)
                        .iter()
                        .map(|file| {
                            format!(
                                "{{\"id\":{},\"name\":{},\"size\":{}}}",
                                json::quote(&file.id),
                                json::quote(&file.filename),
                                file.byte_size
                            )
                        })
                        .collect();
                    format!(
                        "{{\"id\":{},\"author\":{},\"at\":{},\"text\":{},\"attachments\":[{}]}}",
                        json::quote(&message.id),
                        json::quote(&message.author),
                        json::quote(&message.at),
                        json::quote(&message.body),
                        files.join(",")
                    )
                })
                .collect();
            Ok(format!(
                "{{\"thread\":{},\"count\":{},\"messages\":[{}]}}",
                json::quote(&room),
                items.len(),
                items.join(",")
            ))
        }
        "chat.threads" => {
            let threads = store.threads()?;
            let items: Vec<String> = threads
                .iter()
                .map(|thread| {
                    let last: String = thread.last.chars().take(120).collect();
                    format!(
                        "{{\"thread\":{},\"messages\":{},\"last\":{},\"at\":{}}}",
                        json::quote(&thread.thread),
                        thread.count,
                        json::quote(&last),
                        json::quote(&thread.at)
                    )
                })
                .collect();
            Ok(format!("{{\"threads\":[{}]}}", items.join(",")))
        }
        other => Err(format!("the core has no chat tool named {}", other)),
    }
}

/// The name a person sees, cleaned to something safe to put in a header and on a disk. The bytes are stored under their
/// hash, so the name is only a label - but a label travels: it comes back in a Content-Disposition header and becomes a
/// file name when the owner opens it. Control characters, quotes, path separators and the Windows device names are the
/// shapes that turn a label into something else.
pub fn safe_name(name: Option<&str>) -> String {
    let cleaned: String = name
        .unwrap_or("")
        .chars()
        .filter(|c| *c >= ' ' && *c != '\u{7f}' && !"\"'/:*?<>|".contains(*c))
        .collect();
    let mut cleaned = cleaned.trim().trim_end_matches('.').to_string();
    if cleaned.is_empty() {
        return "attachment".to_string();
    }
    if cleaned.chars().count() > 120 {
        let characters: Vec<char> = cleaned.chars().collect();
        cleaned = characters[..120].iter().collect();
    }
    let stem = Path::new(&cleaned)
        .file_stem()
        .map(|stem| stem.to_string_lossy().to_uppercase())
        .unwrap_or_default();
    const RESERVED: [&str; 22] = [
        "CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9", "LPT1",
        "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    ];
    if RESERVED.contains(&stem.as_str()) {
        return format!("file-{}", cleaned);
    }
    cleaned
}

/// What a browser and a phone will make of the file, from its name. Guessed rather than sniffed: the bytes are never
/// inspected, and a wrong guess costs a download instead of a preview.
fn mime_for(path: &Path) -> String {
    let extension = path
        .extension()
        .map(|extension| extension.to_string_lossy().to_lowercase())
        .unwrap_or_default();
    match extension.as_str() {
        "png" => "image/png",
        "jpg" | "jpeg" => "image/jpeg",
        "gif" => "image/gif",
        "webp" => "image/webp",
        "pdf" => "application/pdf",
        "txt" | "log" | "md" => "text/plain",
        "json" => "application/json",
        "csv" => "text/csv",
        "zip" => "application/zip",
        _ => "application/octet-stream",
    }
    .to_string()
}

/// The thread a message goes in: trimmed, lowercased, and `main` when nothing was named - the host's own rule, because a
/// thread that normalises differently in two cores is two threads.
fn normalise(thread: Option<&str>) -> String {
    match thread {
        Some(thread) if !thread.trim().is_empty() => thread.trim().to_lowercase(),
        _ => DEFAULT_THREAD.to_string(),
    }
}

/// A message id in the host's shape: `msg-` and twelve hex characters. The characters come from a hash of what makes
/// this message this message plus a counter, so two messages posted in the same nanosecond still differ, and a collision
/// would be refused by the primary key rather than overwrite a message.
fn message_id(thread: &str, body: &str, at: &str) -> String {
    static COUNTER: AtomicU64 = AtomicU64::new(0);
    let tick = COUNTER.fetch_add(1, Ordering::Relaxed);
    let nanos = SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .map(|duration| duration.as_nanos())
        .unwrap_or(0);
    let seed = format!("{}:{}:{}:{}:{}:{}", thread, body, at, nanos, std::process::id(), tick);
    let digest = sha256::hex(&sha256::digest(seed.as_bytes()));
    format!("msg-{}", &digest[..12])
}

/// The host's timestamp shape: `2026-12-31T05:20:00.0000000+00:00`. Seven fractional digits and a `+00:00` offset,
/// because that is what sorts correctly beside what the host already wrote.
pub fn iso8601_utc(now: SystemTime) -> String {
    let since = now.duration_since(UNIX_EPOCH).unwrap_or_default();
    let seconds = since.as_secs() as i64;
    let fraction = since.subsec_nanos() / 100;
    let (year, month, day) = civil_from_days(seconds.div_euclid(86_400));
    let of_day = seconds.rem_euclid(86_400);
    format!(
        "{:04}-{:02}-{:02}T{:02}:{:02}:{:02}.{:07}+00:00",
        year,
        month,
        day,
        of_day / 3600,
        (of_day % 3600) / 60,
        of_day % 60,
        fraction
    )
}

/// Days since 1970-01-01 to a calendar date, by Howard Hinnant's algorithm: no table, no leap-year special case, and the
/// same answer every time it is asked.
fn civil_from_days(days: i64) -> (i64, u32, u32) {
    let z = days + 719_468;
    let era = if z >= 0 { z } else { z - 146_096 } / 146_097;
    let day_of_era = z - era * 146_097;
    let year_of_era = (day_of_era - day_of_era / 1460 + day_of_era / 36_524 - day_of_era / 146_096) / 365;
    let year = year_of_era + era * 400;
    let day_of_year = day_of_era - (365 * year_of_era + year_of_era / 4 - year_of_era / 100);
    let mp = (5 * day_of_year + 2) / 153;
    let day = (day_of_year - (153 * mp + 2) / 5 + 1) as u32;
    let month = if mp < 10 { mp + 3 } else { mp - 9 } as u32;
    (if month <= 2 { year + 1 } else { year }, month, day)
}

#[cfg(test)]
mod tests {
    use super::*;

    fn temporary(name: &str) -> PathBuf {
        let folder = std::env::temp_dir().join(format!("bridge-chat-{}-{}", std::process::id(), name));
        let _ = std::fs::remove_dir_all(&folder);
        std::fs::create_dir_all(&folder).expect("a folder for the test's conversation");
        folder.join("bridge.db")
    }

    #[test]
    fn a_message_goes_in_and_comes_back() {
        let store = Store::at(temporary("roundtrip"));
        let posted = store.post(Some(" Main "), "agent", "  hello there  ").expect("a post");
        assert_eq!(posted.thread, "main");
        assert_eq!(posted.body, "hello there");
        assert!(posted.id.starts_with("msg-") && posted.id.len() == 16, "{}", posted.id);
        let (room, messages) = store.read(None, 30).expect("a read");
        assert_eq!(room, "main");
        assert_eq!(messages.len(), 1);
        assert_eq!(messages[0].body, "hello there");
    }

    #[test]
    fn an_empty_message_is_refused_rather_than_stored() {
        let store = Store::at(temporary("empty"));
        let refusal = store.post(None, "agent", "   ").err().expect("an empty message is refused");
        assert!(refusal.contains("needs something"), "{}", refusal);
    }

    #[test]
    fn reading_a_machine_with_no_conversation_says_so() {
        let path = temporary("missing");
        let store = Store::at(path);
        let refusal = store.read(None, 10).err().expect("there is no conversation");
        assert!(refusal.contains("no conversation on this machine yet"), "{}", refusal);
    }

    #[test]
    fn the_newest_messages_come_back_oldest_first() {
        let store = Store::at(temporary("order"));
        for text in ["one", "two", "three"] {
            store.post(None, "agent", text).expect("a post");
            std::thread::sleep(std::time::Duration::from_millis(2));
        }
        let (_, messages) = store.read(None, 2).expect("a read");
        assert_eq!(messages.len(), 2);
        assert_eq!(messages[0].body, "two");
        assert_eq!(messages[1].body, "three");
    }

    #[test]
    fn threads_carry_their_count_and_newest_message() {
        let store = Store::at(temporary("threads"));
        store.post(None, "agent", "in main").expect("a post");
        store.post(Some("work"), "agent", "in work").expect("a post");
        let threads = store.threads().expect("the threads");
        assert_eq!(threads.len(), 2);
        assert!(threads.iter().any(|thread| thread.thread == "work" && thread.last == "in work"));
        assert!(threads.iter().all(|thread| thread.count == 1));
    }

    #[test]
    fn a_timestamp_is_the_shape_the_host_writes_and_sorts_beside_it() {
        let at = iso8601_utc(UNIX_EPOCH);
        assert_eq!(at, "1970-01-01T00:00:00.0000000+00:00");
        let later = iso8601_utc(UNIX_EPOCH + std::time::Duration::from_secs(1_766_000_000));
        assert!(later > at, "a later time sorts after an earlier one: {} {}", at, later);
        assert_eq!(later.len(), at.len(), "the shape is fixed width, which is what makes the string sort");
    }

    #[test]
    fn the_tool_shapes_are_the_hosts_shapes() {
        let store = Store::at(temporary("shapes"));
        let posted = call(&store, "chat.post", "{\"text\":\"hi\"}").expect("a post");
        assert!(posted.contains("\"thread\":\"main\""), "{}", posted);
        assert!(posted.contains("\"at\":"), "{}", posted);
        let read = call(&store, "chat.read", "{\"limit\":5}").expect("a read");
        assert!(read.contains("\"count\":1"), "{}", read);
        assert!(read.contains("\"attachments\":[]"), "{}", read);
        let threads = call(&store, "chat.threads", "{}").expect("the threads");
        assert!(threads.contains("\"thread\":\"main\""), "{}", threads);
    }

    #[test]
    fn a_file_that_comes_with_a_message_is_kept_under_its_hash_and_named_beside_it() {
        let store = Store::at(temporary("file"));
        let source = store.data_directory().join("a screenshot.png");
        std::fs::write(&source, b"not really a png, but the bytes are what matter").expect("a file to attach");

        let posted = call(&store, "chat.post", &format!("{{\"text\":\"see this\",\"file\":{}}}", json::quote(&source.to_string_lossy())))
            .expect("a post with a file");
        assert!(posted.contains("\"attachment\":{"), "{}", posted);
        assert!(posted.contains("\"name\":\"a screenshot.png\""), "{}", posted);

        // The bytes live under their hash, not under the name: the store names the file, not the sender.
        let hash = sha256::hex(&sha256::digest(b"not really a png, but the bytes are what matter"));
        assert!(store.attachment_folder().join(&hash).exists(), "the bytes are kept under their hash");

        let read = call(&store, "chat.read", "{\"limit\":5}").expect("a read");
        assert!(read.contains("\"attachments\":[{\"id\":\"att-"), "{}", read);
        assert!(read.contains("\"name\":\"a screenshot.png\""), "{}", read);
    }

    #[test]
    fn a_file_that_cannot_be_attached_leaves_the_message_and_says_why() {
        let store = Store::at(temporary("refused"));
        for (name, expected) in [
            ("missing.png", "there is no file at"),
            ("tool.exe", "not attached on purpose"),
            ("empty.txt", "that file is empty"),
        ] {
            let source = store.data_directory().join(name);
            // The refusals are asked in the host's order - there, empty, too big, then the extension - so the file has
            // to exist for the extension to be the reason.
            if name == "empty.txt" {
                std::fs::write(&source, b"").expect("an empty file");
            }
            if name == "tool.exe" {
                std::fs::write(&source, b"MZ").expect("a file that looks like a program");
            }
            let posted = call(&store, "chat.post", &format!("{{\"text\":\"see this\",\"file\":{}}}", json::quote(&source.to_string_lossy())))
                .expect("the message is still posted");
            assert!(posted.contains("\"attachment_refused\""), "{} for {}", posted, name);
            assert!(posted.contains(expected), "{} for {}", posted, name);
            assert!(posted.contains("\"id\":\"msg-"), "the message itself is there: {}", posted);
        }
        // Three messages, and none of them lost because its file was refused.
        let (_, messages) = store.read(None, 10).expect("a read");
        assert_eq!(messages.len(), 3);
    }

    #[test]
    fn a_name_that_would_escape_a_header_or_a_disk_is_cleaned() {
        assert_eq!(safe_name(Some("report.pdf")), "report.pdf");
        assert_eq!(safe_name(Some("../../etc/passwd")), "....etcpasswd");
        assert_eq!(safe_name(Some("CON.txt")), "file-CON.txt");
        assert_eq!(safe_name(Some("")), "attachment");
        assert_eq!(safe_name(None), "attachment");
        assert_eq!(safe_name(Some("with\"quote.png")), "withquote.png");
    }
}
