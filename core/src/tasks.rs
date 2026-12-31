//! The tasks store, read side: what the bridge has been asked to do, and how far it got.
//!
//! The table is the host's (`task`, migration 2), read through the same database file and the same settings. Only reads
//! live here so far, and that is deliberate: the write side of a task is the queue's, and a second writer of a queue is
//! the failure this migration keeps having to avoid. The core reads; the host still owns the writes until the queue moves.

use crate::db::Db;
use crate::json;

/// One row as the dashboard reads it. The field names are the host's, because the dashboard parses one shape.
pub struct TaskRow {
    pub id: String,
    pub state: String,
    pub tool: String,
    pub attempts: i64,
    pub max_attempts: i64,
    pub created_at: String,
    pub updated_at: String,
    pub error: Option<String>,
}

/// The newest tasks, newest first. `limit` is clamped the way the host clamps it: a dashboard asking for ten thousand
/// rows gets a thousand, because a route that can be asked for anything is a route that can be asked to stall.
pub fn list(db: &Db, limit: i64) -> Result<Vec<TaskRow>, String> {
    let take = limit.clamp(1, 1000);
    let connection = db.open(false)?;
    let mut statement = connection
        .prepare(
            "SELECT id, state, tool_name, attempts, max_attempts, created_at, updated_at, error \
             FROM task ORDER BY created_at DESC LIMIT ?1;",
        )
        .map_err(|error| format!("the tasks could not be read: {}", error))?;
    let rows = statement
        .query_map([take], |row| {
            Ok(TaskRow {
                id: row.get(0)?,
                state: row.get(1)?,
                tool: row.get(2)?,
                attempts: row.get(3)?,
                max_attempts: row.get(4)?,
                created_at: row.get(5)?,
                updated_at: row.get(6)?,
                error: row.get(7)?,
            })
        })
        .map_err(|error| format!("the tasks could not be read: {}", error))?;
    Ok(rows.filter_map(|row| row.ok()).collect())
}

/// The answer the host's `/admin/tasks` gives: an array of rows, in the host's field names.
pub fn listing(db: &Db, limit: i64) -> Result<String, String> {
    let rows = list(db, limit)?;
    let items: Vec<String> = rows
        .iter()
        .map(|row| {
            format!(
                "{{\"id\":{},\"state\":{},\"toolName\":{},\"attempts\":{},\"maxAttempts\":{},\"createdAt\":{},\"updatedAt\":{},\"error\":{}}}",
                json::quote(&row.id),
                json::quote(&row.state),
                json::quote(&row.tool),
                row.attempts,
                row.max_attempts,
                json::quote(&row.created_at),
                json::quote(&row.updated_at),
                match &row.error {
                    Some(error) => json::quote(error),
                    None => "null".to_string(),
                }
            )
        })
        .collect();
    Ok(format!("[{}]", items.join(",")))
}

#[cfg(test)]
mod tests {
    use super::*;
    use rusqlite::Connection;

    /// A database with the host's task table in it, written the way migration 2 writes it - a fixture made by hand here
    /// because the point is the read, and the real file is proven separately by the chat fixture the host made.
    fn a_database(name: &str) -> Db {
        let folder = std::env::temp_dir().join(format!("bridge-tasks-{}-{}", std::process::id(), name));
        let _ = std::fs::remove_dir_all(&folder);
        std::fs::create_dir_all(&folder).expect("a folder");
        let path = folder.join("bridge.db");
        let connection = Connection::open(&path).expect("a database");
        connection
            .execute_batch(
                "CREATE TABLE task (
                    id TEXT PRIMARY KEY, parent_id TEXT, created_at TEXT NOT NULL, updated_at TEXT NOT NULL,
                    state TEXT NOT NULL, tool_name TEXT NOT NULL, arguments_json TEXT NOT NULL,
                    idempotency_key TEXT, attempts INTEGER NOT NULL DEFAULT 0, max_attempts INTEGER NOT NULL DEFAULT 3,
                    lease_owner TEXT, lease_expires_at TEXT, result_json TEXT, error TEXT);",
            )
            .expect("the table");
        Db::at(path)
    }

    #[test]
    fn the_newest_tasks_come_back_first_in_the_hosts_field_names() {
        let db = a_database("order");
        let connection = db.open(true).expect("a connection");
        for (id, at) in [("a", "2026-12-31T01:00:00+00:00"), ("b", "2026-12-31T02:00:00+00:00")] {
            connection
                .execute(
                    "INSERT INTO task (id, created_at, updated_at, state, tool_name, arguments_json, attempts, max_attempts) \
                     VALUES (?1, ?2, ?2, 'done', 'filesystem.read_text', '{}', 1, 3);",
                    rusqlite::params![id, at],
                )
                .expect("a task");
        }
        let answer = listing(&db, 10).expect("a listing");
        assert!(answer.starts_with('['), "{}", answer);
        assert!(answer.contains("\"toolName\":\"filesystem.read_text\""), "{}", answer);
        assert!(answer.contains("\"maxAttempts\":3"), "{}", answer);
        let first = answer.find("\"b\"").unwrap();
        let second = answer.find("\"a\"").unwrap();
        assert!(first < second, "newest first: {}", answer);
    }

    #[test]
    fn a_database_that_is_not_there_is_a_sentence() {
        let missing = Db::at(std::env::temp_dir().join("bridge-tasks-nope").join("bridge.db"));
        let error = list(&missing, 10).err().expect("a refusal");
        assert!(error.contains("no bridge database yet"), "{}", error);
    }

    #[test]
    fn a_limit_is_clamped_rather_than_obeyed() {
        let db = a_database("clamp");
        assert!(list(&db, 0).is_ok(), "a limit of zero is a limit of one, not an error");
        assert!(list(&db, 100_000).is_ok());
    }
}
