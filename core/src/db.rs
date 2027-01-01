//! The bridge's database, as both processes see it: one file, one set of settings, one schema version.
//!
//! The core reads and writes the same `bridge.db` the .NET host made. Opening it the same way every time is not tidiness:
//! WAL and a busy timeout are what let two processes take turns instead of failing at each other, and a store that opened
//! the file with different settings would be the one that lost a write under load.

use rusqlite::{Connection, OpenFlags};
use std::path::{Path, PathBuf};

/// One file, opened per call. A long-lived connection would hold the file across a restart of the other process, and
/// SQLite is quicker to open than to explain.
pub struct Db {
    path: PathBuf,
}

impl Db {
    pub fn at(path: impl Into<PathBuf>) -> Db {
        Db { path: path.into() }
    }

    pub fn path(&self) -> &Path {
        &self.path
    }

    pub fn exists(&self) -> bool {
        self.path.exists()
    }

    /// A connection with the host's own settings. Read-only when this is only a read, so a read cannot be the thing that
    /// creates the file.
    pub fn open(&self, write: bool) -> Result<Connection, String> {
        if !write && !self.path.exists() {
            return Err(format!("there is no bridge database yet: {} does not exist", self.path.display()));
        }
        if write {
            if let Some(folder) = self.path.parent() {
                if !folder.as_os_str().is_empty() {
                    std::fs::create_dir_all(folder)
                        .map_err(|error| format!("the folder for the database could not be made: {}", error))?;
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
        .map_err(|error| format!("the database at {} could not be opened: {}", self.path.display(), error))?;
        connection
            .busy_timeout(std::time::Duration::from_secs(10))
            .map_err(|error| format!("the database could not be prepared: {}", error))?;
        connection
            .pragma_update(None, "journal_mode", "WAL")
            .map_err(|error| format!("the database could not be put in WAL mode: {}", error))?;
        Ok(connection)
    }

    /// The schema version the host keeps in `PRAGMA user_version`. Both processes read the same number, so "which schema
    /// is this" has one answer and it is not the core's opinion.
    pub fn schema_version(&self) -> Option<i64> {
        let connection = self.open(false).ok()?;
        connection.query_row("PRAGMA user_version;", [], |row| row.get::<_, i64>(0)).ok()
    }

    /// One settings value, as the host stores it. `None` is a row that was never written, which is not the same answer as
    /// an empty string: the caller decides what a missing row means, and for the confirmation gate it means "on".
    pub fn setting(&self, key: &str) -> Result<Option<String>, String> {
        let connection = self.open(false)?;
        match connection.query_row("SELECT value FROM settings WHERE key = ?1 LIMIT 1;", [key], |row| {
            row.get::<_, String>(0)
        }) {
            Ok(value) => Ok(Some(value)),
            Err(rusqlite::Error::QueryReturnedNoRows) => Ok(None),
            Err(error) => Err(format!("the setting {} could not be read: {}", key, error)),
        }
    }

    /// Write one settings value the way the host writes it: one row per key, replaced in place, carrying the time it
    /// changed. The table is the host's own (`settings`, key/value/updated_at) and this does not create it - a core that
    /// invented a schema beside the host's would be the second schema this file exists to prevent.
    pub fn set_setting(&self, key: &str, value: &str) -> Result<(), String> {
        let connection = self.open(true)?;
        let at = crate::chat::iso8601_utc(std::time::SystemTime::now());
        connection
            .execute(
                "INSERT INTO settings (key, value, updated_at) VALUES (?1, ?2, ?3) \
                 ON CONFLICT(key) DO UPDATE SET value = ?2, updated_at = ?3;",
                rusqlite::params![key, value, at],
            )
            .map_err(|error| format!("the setting {} could not be written: {}", key, error))?;
        Ok(())
    }
}
