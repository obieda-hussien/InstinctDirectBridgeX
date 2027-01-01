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

/// One task, whole, in the field names the host's tools answer with. The tool names are the host's on purpose: an agent
/// that has read `tasks.status` on the host has to read the same keys from this core.
struct Detail {
    id: String,
    parent_id: Option<String>,
    tool: String,
    state: String,
    attempts: i64,
    max_attempts: i64,
    created_at: String,
    updated_at: String,
    finished_at: Option<String>,
    checkpoint: Option<String>,
    error: Option<String>,
    result: Option<String>,
}

fn nullable(value: &Option<String>) -> String {
    match value {
        Some(text) => json::quote(text),
        None => "null".to_string(),
    }
}

impl Detail {
    /// The summary the host calls `Summarise`, key for key.
    fn summary(&self) -> String {
        format!(
            "{{\"task_id\":{},\"parent_id\":{},\"tool\":{},\"state\":{},\"attempts\":{},\"max_attempts\":{},\"created_at\":{},\"updated_at\":{},\"finished_at\":{},\"checkpoint\":{},\"error\":{}}}",
            json::quote(&self.id),
            nullable(&self.parent_id),
            json::quote(&self.tool),
            json::quote(&self.state),
            self.attempts,
            self.max_attempts,
            json::quote(&self.created_at),
            json::quote(&self.updated_at),
            nullable(&self.finished_at),
            nullable(&self.checkpoint),
            nullable(&self.error)
        )
    }
}

const DETAIL_COLUMNS: &str = "id, parent_id, tool_name, state, attempts, max_attempts, created_at, updated_at, finished_at, checkpoint_json, error, result_json";

fn detail_from(row: &rusqlite::Row) -> rusqlite::Result<Detail> {
    Ok(Detail {
        id: row.get(0)?,
        parent_id: row.get(1)?,
        tool: row.get(2)?,
        state: row.get(3)?,
        attempts: row.get(4)?,
        max_attempts: row.get(5)?,
        created_at: row.get(6)?,
        updated_at: row.get(7)?,
        finished_at: row.get(8)?,
        checkpoint: row.get(9)?,
        error: row.get(10)?,
        result: row.get(11)?,
    })
}

/// The states this store uses. A filter that is not one of them is no filter, which is what the host does: a typo in a
/// filter should not look like a machine with no tasks.
const STATES: [&str; 8] = ["Pending", "Running", "Completed", "Failed", "Canceled", "Unknown", "RecoveryRequired", "AwaitingApproval"];

fn state_filter(state: Option<&str>) -> Option<String> {
    let wanted = state?.trim();
    STATES.iter().find(|known| known.eq_ignore_ascii_case(wanted)).map(|known| known.to_string())
}

fn one(db: &Db, id: &str) -> Result<Option<Detail>, String> {
    let connection = db.open(false)?;
    let mut statement = connection
        .prepare(&format!("SELECT {} FROM task WHERE id = ?1;", DETAIL_COLUMNS))
        .map_err(|error| format!("the task could not be read: {}", error))?;
    let mut rows = statement
        .query_map([id], |row| detail_from(row))
        .map_err(|error| format!("the task could not be read: {}", error))?;
    Ok(rows.next().and_then(|row| row.ok()))
}

fn not_found(id: &str) -> String {
    format!("{{\"ok\":false,\"error\":{}}}", json::quote(&format!("no task {}", id)))
}

/// `tasks.list`: the newest tasks, newest first, optionally narrowed to one state.
pub fn tool_list(db: &Db, limit: i64, state: Option<&str>) -> String {
    let take = limit.clamp(1, 500);
    let wanted = state_filter(state);
    let connection = match db.open(false) {
        Ok(connection) => connection,
        Err(refusal) => return format!("{{\"ok\":false,\"error\":{}}}", json::quote(&refusal)),
    };
    let sql = match &wanted {
        Some(_) => format!("SELECT {} FROM task WHERE state = ?1 ORDER BY created_at DESC LIMIT ?2;", DETAIL_COLUMNS),
        None => format!("SELECT {} FROM task ORDER BY created_at DESC LIMIT ?1;", DETAIL_COLUMNS),
    };
    let read = |statement: &mut rusqlite::Statement, params: &[&dyn rusqlite::ToSql]| -> Result<Vec<Detail>, String> {
        let rows = statement
            .query_map(params, |row| detail_from(row))
            .map_err(|error| format!("the tasks could not be read: {}", error))?;
        Ok(rows.filter_map(|row| row.ok()).collect())
    };
    let tasks = match connection.prepare(&sql) {
        Ok(mut statement) => match &wanted {
            Some(state) => read(&mut statement, &[state, &take]),
            None => read(&mut statement, &[&take]),
        },
        Err(error) => Err(format!("the tasks could not be read: {}", error)),
    };
    let tasks = match tasks {
        Ok(tasks) => tasks,
        Err(refusal) => return format!("{{\"ok\":false,\"error\":{}}}", json::quote(&refusal)),
    };
    let items: Vec<String> = tasks.iter().map(|task| task.summary()).collect();
    format!(
        "{{\"ok\":true,\"data\":{{\"count\":{},\"tasks\":[{}]}}}}",
        items.len(),
        items.join(",")
    )
}

/// `tasks.status`: one task and its step rows.
pub fn tool_status(db: &Db, id: &str) -> String {
    let id = id.trim();
    if id.is_empty() {
        return not_found("");
    }
    let task = match one(db, id) {
        Ok(Some(task)) => task,
        Ok(None) => return not_found(id),
        Err(refusal) => return format!("{{\"ok\":false,\"error\":{}}}", json::quote(&refusal)),
    };
    let steps = match steps(db, id) {
        Ok(steps) => steps,
        Err(refusal) => return format!("{{\"ok\":false,\"error\":{}}}", json::quote(&refusal)),
    };
    let rows: Vec<String> = steps
        .iter()
        .map(|(seq, name, state, error)| {
            format!(
                "{{\"seq\":{},\"name\":{},\"state\":{},\"error\":{}}}",
                seq,
                json::quote(name),
                json::quote(state),
                nullable(error)
            )
        })
        .collect();
    format!(
        "{{\"ok\":true,\"data\":{{\"task\":{},\"steps\":[{}]}}}}",
        task.summary(),
        rows.join(",")
    )
}

fn steps(db: &Db, id: &str) -> Result<Vec<(i64, String, String, Option<String>)>, String> {
    let connection = db.open(false)?;
    let mut statement = connection
        .prepare("SELECT seq, name, state, error FROM task_step WHERE task_id = ?1 ORDER BY seq;")
        .map_err(|error| format!("the steps could not be read: {}", error))?;
    let rows = statement
        .query_map([id], |row| Ok((row.get(0)?, row.get(1)?, row.get(2)?, row.get(3)?)))
        .map_err(|error| format!("the steps could not be read: {}", error))?;
    Ok(rows.filter_map(|row| row.ok()).collect())
}

/// `tasks.result`: what was recorded, not what would be computed now.
pub fn tool_result(db: &Db, id: &str) -> String {
    let id = id.trim();
    if id.is_empty() {
        return not_found("");
    }
    match one(db, id) {
        Ok(Some(task)) => format!(
            "{{\"ok\":true,\"data\":{{\"task_id\":{},\"state\":{},\"result\":{},\"error\":{}}}}}",
            json::quote(&task.id),
            json::quote(&task.state),
            nullable(&task.result),
            nullable(&task.error)
        ),
        Ok(None) => not_found(id),
        Err(refusal) => format!("{{\"ok\":false,\"error\":{}}}", json::quote(&refusal)),
    }
}

/// `tasks.cancel`: a task that has not finished is marked Canceled and its lease is dropped, so nothing can pick it up.
pub fn tool_cancel(db: &Db, id: &str, now: &str) -> String {
    let id = id.trim();
    let task = match one(db, id) {
        Ok(Some(task)) => task,
        Ok(None) => return not_found(id),
        Err(refusal) => return format!("{{\"ok\":false,\"error\":{}}}", json::quote(&refusal)),
    };
    if matches!(task.state.as_str(), "Completed" | "Failed" | "Canceled") {
        return format!(
            "{{\"ok\":true,\"data\":{{\"task_id\":{},\"state\":{},\"changed\":false}}}}",
            json::quote(&task.id),
            json::quote(&task.state)
        );
    }
    let written = db.open(true).and_then(|connection| {
        connection
            .execute(
                "UPDATE task SET state = 'Canceled', error = 'canceled by request', updated_at = ?1, finished_at = ?1,                  lease_owner = NULL, lease_expires_at = NULL WHERE id = ?2;",
                rusqlite::params![now, id],
            )
            .map(|_| ())
            .map_err(|error| format!("the task could not be canceled: {}", error))
    });
    match written {
        Ok(()) => format!(
            "{{\"ok\":true,\"data\":{{\"task_id\":{},\"state\":\"Canceled\",\"changed\":true}}}}",
            json::quote(&task.id)
        ),
        Err(refusal) => format!("{{\"ok\":false,\"error\":{}}}", json::quote(&refusal)),
    }
}

/// `tasks.resolve`: the only way an Unknown task can run again, and only when the caller says retry.
pub fn tool_resolve(db: &Db, id: &str, decision: &str, note: Option<&str>, now: &str) -> String {
    let id = id.trim();
    let task = match one(db, id) {
        Ok(Some(task)) => task,
        Ok(None) => return not_found(id),
        Err(refusal) => return format!("{{\"ok\":false,\"error\":{}}}", json::quote(&refusal)),
    };
    let note = note.unwrap_or("").trim().to_string();
    let written = match decision.trim().to_ascii_lowercase().as_str() {
        "completed" => {
            let result = if note.is_empty() { "{\"ok\":true,\"data\":\"marked completed by operator\"}".to_string() } else { note.clone() };
            db.open(true).and_then(|connection| {
                connection
                    .execute(
                        "UPDATE task SET state = 'Completed', result_json = ?1, updated_at = ?2, finished_at = ?2,                          lease_owner = NULL, lease_expires_at = NULL WHERE id = ?3;",
                        rusqlite::params![result, now, id],
                    )
                    .map(|_| ())
                    .map_err(|error| format!("the task could not be resolved: {}", error))
            })
        }
        "failed" => {
            let error = if note.is_empty() { "marked failed by operator".to_string() } else { note.clone() };
            db.open(true).and_then(|connection| {
                connection
                    .execute(
                        "UPDATE task SET state = 'Failed', error = ?1, updated_at = ?2, finished_at = ?2,                          lease_owner = NULL, lease_expires_at = NULL WHERE id = ?3;",
                        rusqlite::params![error, now, id],
                    )
                    .map(|_| ())
                    .map_err(|error| format!("the task could not be resolved: {}", error))
            })
        }
        "retry" => db.open(true).and_then(|connection| {
            connection
                .execute(
                    "UPDATE task SET state = 'Pending', error = NULL, finished_at = NULL, updated_at = ?1 WHERE id = ?2;",
                    rusqlite::params![now, id],
                )
                .map(|_| ())
                .map_err(|error| format!("the task could not be resolved: {}", error))
        }),
        _ => return "{\"ok\":false,\"error\":\"decision must be completed, failed or retry\"}".to_string(),
    };
    match written {
        Ok(()) => match one(db, &task.id) {
            Ok(Some(after)) => format!("{{\"ok\":true,\"data\":{}}}", after.summary()),
            Ok(None) => not_found(&task.id),
            Err(refusal) => format!("{{\"ok\":false,\"error\":{}}}", json::quote(&refusal)),
        },
        Err(refusal) => format!("{{\"ok\":false,\"error\":{}}}", json::quote(&refusal)),
    }
}

/// One transition written, or the sentence that says why it was not.
fn exec(db: &Db, sql: &str, params: &[&dyn rusqlite::ToSql], what: &str) -> Result<usize, String> {
    let connection = db.open(true)?;
    connection
        .execute(sql, params)
        .map_err(|error| format!("the task could not be {}: {}", what, error))
}

fn identifier() -> String {
    format!("task-{}", crate::random::bytes(8).map(|bytes| bytes.iter().map(|byte| format!("{:02x}", byte)).collect::<String>()).unwrap_or_default())
}

/// The host's `TaskState` names, because the column is the host's and a state this store invented would read as a task
/// nobody can place.
const KNOWN_STATES: [&str; 8] = ["Pending", "Running", "Completed", "Failed", "Canceled", "Unknown", "RecoveryRequired", "AwaitingApproval"];

fn known_state(state: &str) -> Result<String, String> {
    STATES
        .iter()
        .find(|known| known.eq_ignore_ascii_case(state.trim()))
        .map(|known| known.to_string())
        .ok_or_else(|| format!("{} is not a task state this store knows", state))
}

/// Writes one row before the work starts, so an interrupted run leaves a record with a state instead of a gap.
///
/// An idempotency key that already has a row returns that row and writes nothing: a retried call must find the original
/// task, not a second one doing the same thing.
#[allow(clippy::too_many_arguments)]
pub fn create(
    db: &Db,
    tool: &str,
    arguments_json: &str,
    idempotency_key: &str,
    timeout_seconds: i64,
    parent_id: &str,
    max_attempts: i64,
    state: &str,
    now: &str,
) -> Result<Detail, String> {
    let tool = tool.trim();
    if tool.is_empty() {
        return Err("a task needs a tool to run".to_string());
    }
    let key = idempotency_key.trim();
    if !key.is_empty() {
        let connection = db.open(false)?;
        let existing: Option<String> = connection
            .query_row("SELECT id FROM task WHERE idempotency_key = ?1;", [key], |row| row.get(0))
            .ok();
        if let Some(id) = existing {
            return one(db, &id)?.ok_or_else(|| format!("no task {}", id));
        }
    }
    let state = known_state(state)?;
    let id = identifier();
    let arguments = if arguments_json.trim().is_empty() { "{}" } else { arguments_json };
    let parent = parent_id.trim();
    exec(
        db,
        "INSERT INTO task (id, parent_id, created_at, updated_at, state, tool_name, arguments_json, idempotency_key, \
         attempts, max_attempts, timeout_seconds) VALUES (?1, ?2, ?3, ?3, ?4, ?5, ?6, ?7, 0, ?8, ?9);",
        rusqlite::params![
            id,
            if parent.is_empty() { None } else { Some(parent) },
            now,
            state,
            tool,
            arguments,
            if key.is_empty() { None } else { Some(key) },
            max_attempts.max(1),
            timeout_seconds.max(1)
        ],
        "written",
    )?;
    one(db, &id)?.ok_or_else(|| format!("no task {}", id))
}

/// Takes the lease on a task, or says it was already taken. A lease that has expired, or one this owner already holds,
/// can be taken again: the point of a lease is to stop a second runner, not to lock out the first one after a restart.
pub fn lease(db: &Db, id: &str, owner: &str, seconds: i64, now: &str) -> Result<bool, String> {
    let expires = crate::time::parse_iso8601(now)
        .map(|at| crate::chat::iso8601_utc(std::time::UNIX_EPOCH + std::time::Duration::from_secs((at + seconds.max(1)) as u64)))
        .unwrap_or_else(|| now.to_string());
    let written = exec(
        db,
        "UPDATE task SET lease_owner = ?1, lease_expires_at = ?2, updated_at = ?3 \
         WHERE id = ?4 AND (lease_owner IS NULL OR lease_expires_at < ?3 OR lease_owner = ?1);",
        rusqlite::params![owner, expires, now, id],
        "leased",
    )?;
    Ok(written > 0)
}

pub fn transition(db: &Db, id: &str, state: &str, error: Option<&str>, now: &str) -> Result<(), String> {
    let state = known_state(state)?;
    let started = if state == "Running" { Some(now) } else { None };
    let finished = if matches!(state.as_str(), "Completed" | "Failed" | "Canceled") { Some(now) } else { None };
    exec(
        db,
        "UPDATE task SET state = ?1, updated_at = ?2, error = COALESCE(?3, error), \
         started_at = COALESCE(started_at, ?4), finished_at = COALESCE(?5, finished_at) WHERE id = ?6;",
        rusqlite::params![state, now, error, started, finished, id],
        "moved",
    )?;
    Ok(())
}

pub fn attempts(db: &Db, id: &str, now: &str) -> Result<(), String> {
    exec(db, "UPDATE task SET attempts = attempts + 1, updated_at = ?1 WHERE id = ?2;", rusqlite::params![now, id], "counted")?;
    Ok(())
}

pub fn checkpoint(db: &Db, id: &str, checkpoint: &str, now: &str) -> Result<(), String> {
    exec(
        db,
        "UPDATE task SET checkpoint_json = ?1, updated_at = ?2 WHERE id = ?3;",
        rusqlite::params![checkpoint, now, id],
        "checkpointed",
    )?;
    Ok(())
}

pub fn complete(db: &Db, id: &str, result: &str, now: &str) -> Result<(), String> {
    exec(
        db,
        "UPDATE task SET state = 'Completed', result_json = ?1, updated_at = ?2, finished_at = ?2, \
         lease_owner = NULL, lease_expires_at = NULL WHERE id = ?3;",
        rusqlite::params![result, now, id],
        "completed",
    )?;
    Ok(())
}

pub fn fail(db: &Db, id: &str, error: &str, state: &str, now: &str) -> Result<(), String> {
    let state = known_state(state)?;
    exec(
        db,
        "UPDATE task SET state = ?1, error = ?2, updated_at = ?3, finished_at = ?3, \
         lease_owner = NULL, lease_expires_at = NULL WHERE id = ?4;",
        rusqlite::params![state, error, now, id],
        "failed",
    )?;
    Ok(())
}

pub fn add_step(db: &Db, task_id: &str, seq: i64, name: &str, state: &str, output: Option<&str>, error: Option<&str>, now: &str) -> Result<(), String> {
    let finished = if matches!(state, "completed" | "failed") { Some(now) } else { None };
    exec(
        db,
        "INSERT INTO task_step (task_id, seq, name, state, started_at, finished_at, output_json, error) \
         VALUES (?1, ?2, ?3, ?4, ?5, ?6, ?7, ?8);",
        rusqlite::params![task_id, seq, name, state, now, finished, output, error],
        "stepped",
    )?;
    Ok(())
}

/// Tasks left behind by a process that stopped: a running one may or may not have taken effect, and one that never
/// started can be run again. The host reconciles at startup, and this is the same reconciliation, written once.
pub fn recover(db: &Db, assume_single_runner: bool, now: &str) -> Result<Vec<Detail>, String> {
    let orphans: Vec<(String, String)> = {
        let connection = db.open(false)?;
        let sql = if assume_single_runner {
            "SELECT id, state FROM task WHERE state IN ('Running','Pending');"
        } else {
            "SELECT id, state FROM task WHERE state IN ('Running','Pending') AND (lease_expires_at IS NULL OR lease_expires_at < ?1);"
        };
        let mut statement = connection
            .prepare(sql)
            .map_err(|error| format!("the tasks could not be read: {}", error))?;
        let mapper = |row: &rusqlite::Row| Ok((row.get::<_, String>(0)?, row.get::<_, String>(1)?));
        let rows = if assume_single_runner {
            statement.query_map([], mapper).map_err(|error| format!("the tasks could not be read: {}", error))?
        } else {
            statement.query_map([now], mapper).map_err(|error| format!("the tasks could not be read: {}", error))?
        };
        rows.filter_map(|row| row.ok()).collect()
    };

    let mut recovered = Vec::new();
    for (id, state) in orphans {
        let (target, reason) = if state == "Running" {
            ("Unknown", "the host stopped while this task was running; the operation may or may not have taken effect")
        } else {
            ("RecoveryRequired", "the host stopped before this task started; it can be run again")
        };
        exec(
            db,
            "UPDATE task SET state = ?1, updated_at = ?2, lease_owner = NULL, lease_expires_at = NULL, \
             error = COALESCE(error, ?3) WHERE id = ?4;",
            rusqlite::params![target, now, reason, id],
            "recovered",
        )?;
        if let Some(detail) = one(db, &id)? {
            recovered.push(detail);
        }
    }
    Ok(recovered)
}

/// One write, named by its action, from the host's door.
///
/// The action is a word rather than a guess: `create`, `lease`, `transition`, `attempts`, `checkpoint`, `complete`,
/// `fail`, `step`, `recover`, `cancel`, `resolve`. An action this store does not know is refused, so a typo cannot
/// become a write that quietly did nothing.
pub fn write(db: &Db, action: &str, body: &str, now: &str) -> Result<String, String> {
    // Every field below is read from the key rather than from the first mention of the name: an action called
    // "checkpoint" beside a field called "checkpoint" is exactly the collision that made this reader hand back the task
    // id as a checkpoint. Values can spell a field's name; keys cannot.
    match action.trim() {
        "create" => {
            let detail = create(
                db,
                &json::key_field(body, "tool").unwrap_or_default(),
                &json::key_field(body, "arguments_json").unwrap_or_default(),
                &json::key_field(body, "idempotency_key").unwrap_or_default(),
                json::number_field(body, "timeout_seconds").unwrap_or(60) as i64,
                &json::key_field(body, "parent_id").unwrap_or_default(),
                json::number_field(body, "max_attempts").unwrap_or(3) as i64,
                &json::key_field(body, "state").unwrap_or_else(|| "Pending".to_string()),
                now,
            )?;
            Ok(detail.summary())
        }
        "lease" => {
            let id = json::key_field(body, "id").unwrap_or_default();
            let leased = lease(
                db,
                &id,
                &json::key_field(body, "owner").unwrap_or_default(),
                json::number_field(body, "seconds").unwrap_or(60) as i64,
                now,
            )?;
            Ok(format!("{{\"leased\":{},\"task_id\":{}}}", leased, json::quote(&id)))
        }
        "transition" => {
            let id = json::key_field(body, "id").unwrap_or_default();
            let error = json::key_field(body, "error");
            transition(db, &id, &json::key_field(body, "state").unwrap_or_default(), error.as_deref(), now)?;
            Ok(format!("{{\"task_id\":{}}}", json::quote(&id)))
        }
        "attempts" => {
            let id = json::key_field(body, "id").unwrap_or_default();
            attempts(db, &id, now)?;
            Ok(format!("{{\"task_id\":{}}}", json::quote(&id)))
        }
        "checkpoint" => {
            let id = json::key_field(body, "id").unwrap_or_default();
            checkpoint(db, &id, &json::key_field(body, "checkpoint").unwrap_or_default(), now)?;
            Ok(format!("{{\"task_id\":{}}}", json::quote(&id)))
        }
        "complete" => {
            let id = json::key_field(body, "id").unwrap_or_default();
            complete(db, &id, &json::key_field(body, "result").unwrap_or_default(), now)?;
            Ok(format!("{{\"task_id\":{}}}", json::quote(&id)))
        }
        "fail" => {
            let id = json::key_field(body, "id").unwrap_or_default();
            fail(
                db,
                &id,
                &json::key_field(body, "error").unwrap_or_default(),
                &json::key_field(body, "state").unwrap_or_else(|| "Failed".to_string()),
                now,
            )?;
            Ok(format!("{{\"task_id\":{}}}", json::quote(&id)))
        }
        "step" => {
            let task_id = json::key_field(body, "task_id").unwrap_or_default();
            let output = json::key_field(body, "output");
            let error = json::key_field(body, "error");
            add_step(
                db,
                &task_id,
                json::number_field(body, "seq").unwrap_or(0) as i64,
                &json::key_field(body, "name").unwrap_or_default(),
                &json::key_field(body, "state").unwrap_or_default(),
                output.as_deref(),
                error.as_deref(),
                now,
            )?;
            Ok(format!("{{\"task_id\":{}}}", json::quote(&task_id)))
        }
        "recover" => {
            let single = json::bool_field(body, "assume_single_runner").unwrap_or(true);
            let recovered = recover(db, single, now)?;
            let items: Vec<String> = recovered.iter().map(|task| task.summary()).collect();
            Ok(format!("{{\"recovered\":{},\"tasks\":[{}]}}", items.len(), items.join(",")))
        }
        "cancel" => Ok(strip_envelope(&tool_cancel(db, &json::key_field(body, "id").unwrap_or_default(), now))),
        "resolve" => {
            let note = json::key_field(body, "note");
            Ok(strip_envelope(&tool_resolve(
                db,
                &json::key_field(body, "id").unwrap_or_default(),
                &json::key_field(body, "decision").unwrap_or_default(),
                note.as_deref(),
                now,
            )))
        }
        other => Err(format!("{} is not a task write this store knows", other)),
    }
}

/// The tool answers carry the `{"ok":…,"data":…}` envelope because that is what a tool answers with. A write route hands
/// back the data alone, so the door's caller reads one envelope rather than two.
fn strip_envelope(answer: &str) -> String {
    match answer.find("\"data\":") {
        Some(at) => {
            let rest = &answer[at + 7..];
            rest.strip_suffix('}').unwrap_or(rest).to_string()
        }
        None => answer.to_string(),
    }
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
        // Migration 2's own DDL, column for column. The tools read the columns the host writes, so a fixture that left
        // one out would pass here and fail on the owner's machine.
        connection
            .execute_batch(
                "CREATE TABLE task (
                    id TEXT PRIMARY KEY,
                    parent_id TEXT,
                    created_at TEXT NOT NULL,
                    updated_at TEXT NOT NULL,
                    state TEXT NOT NULL,
                    tool_name TEXT NOT NULL,
                    arguments_json TEXT NOT NULL,
                    idempotency_key TEXT,
                    attempts INTEGER NOT NULL DEFAULT 0,
                    max_attempts INTEGER NOT NULL DEFAULT 3,
                    lease_owner TEXT,
                    lease_expires_at TEXT,
                    checkpoint_json TEXT,
                    result_json TEXT,
                    error TEXT,
                    started_at TEXT,
                    finished_at TEXT,
                    timeout_seconds INTEGER NOT NULL DEFAULT 60
                );
                CREATE TABLE task_step (
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    task_id TEXT NOT NULL,
                    seq INTEGER NOT NULL,
                    name TEXT NOT NULL,
                    state TEXT NOT NULL,
                    started_at TEXT,
                    finished_at TEXT,
                    output_json TEXT,
                    error TEXT
                );",
            )
            .expect("the tables");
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

    fn a_row(db: &Db, id: &str, state: &str, at: &str) {
        let connection = db.open(true).expect("a connection");
        connection
            .execute(
                "INSERT INTO task (id, created_at, updated_at, state, tool_name, arguments_json, attempts, max_attempts, finished_at) \
                 VALUES (?1, ?2, ?2, ?3, 'shell.run', '{}', 1, 3, ?4);",
                rusqlite::params![id, at, state, if state == "Completed" { Some(at) } else { None }],
            )
            .expect("a task");
    }

    #[test]
    fn the_tool_listing_carries_every_key_the_hosts_tool_promises() {
        let db = a_database("tool-list");
        a_row(&db, "task-a", "Completed", "2026-12-31T01:00:00+00:00");
        let answer = tool_list(&db, 10, None);
        assert!(answer.starts_with("{\"ok\":true,\"data\":{\"count\":1"), "{}", answer);
        for key in ["task_id", "parent_id", "tool", "state", "attempts", "max_attempts", "created_at", "updated_at", "finished_at", "checkpoint", "error"] {
            assert!(answer.contains(&format!("\"{}\":", key)), "{} is missing {}: {}", "tasks.list", key, answer);
        }
    }

    #[test]
    fn a_state_filter_narrows_the_list_and_a_typo_is_no_filter_at_all() {
        let db = a_database("tool-filter");
        a_row(&db, "task-a", "Completed", "2026-12-31T01:00:00+00:00");
        a_row(&db, "task-b", "Failed", "2026-12-31T02:00:00+00:00");
        let failed = tool_list(&db, 10, Some("failed"));
        assert!(failed.contains("\"count\":1") && failed.contains("task-b") && !failed.contains("task-a"), "{}", failed);
        let typo = tool_list(&db, 10, Some("Fialed"));
        assert!(typo.contains("\"count\":2"), "a filter that is not a state must not hide the tasks: {}", typo);
    }

    #[test]
    fn the_status_carries_the_task_and_its_steps_and_a_missing_one_is_a_sentence() {
        let db = a_database("tool-status");
        a_row(&db, "task-a", "Running", "2026-12-31T01:00:00+00:00");
        db.open(true)
            .unwrap()
            .execute(
                "INSERT INTO task_step (task_id, seq, name, state, error) VALUES ('task-a', 1, 'the first call', 'done', NULL);",
                [],
            )
            .unwrap();
        let answer = tool_status(&db, "task-a");
        assert!(answer.contains("\"task\":{") && answer.contains("\"steps\":[{"), "{}", answer);
        assert!(answer.contains("the first call"), "{}", answer);
        let missing = tool_status(&db, "task-nope");
        assert!(missing.contains("\"ok\":false") && missing.contains("no task task-nope"), "{}", missing);
    }

    #[test]
    fn the_result_is_what_was_recorded_and_not_what_would_be_computed_now() {
        let db = a_database("tool-result");
        a_row(&db, "task-a", "Completed", "2026-12-31T01:00:00+00:00");
        db.open(true)
            .unwrap()
            .execute("UPDATE task SET result_json = '{\"ok\":true,\"data\":\"84 GB\"}' WHERE id = 'task-a';", [])
            .unwrap();
        let answer = tool_result(&db, "task-a");
        assert!(answer.contains("\"task_id\":\"task-a\""), "{}", answer);
        assert!(answer.contains("84 GB"), "{}", answer);
    }

    #[test]
    fn a_cancel_marks_an_unfinished_task_and_leaves_a_finished_one_alone() {
        let db = a_database("tool-cancel");
        a_row(&db, "task-running", "Running", "2026-12-31T01:00:00+00:00");
        a_row(&db, "task-done", "Completed", "2026-12-31T02:00:00+00:00");
        let now = "2026-12-31T03:00:00+00:00";

        let canceled = tool_cancel(&db, "task-running", now);
        assert!(canceled.contains("\"changed\":true") && canceled.contains("Canceled"), "{}", canceled);
        assert_eq!(one(&db, "task-running").unwrap().unwrap().state, "Canceled");

        let already = tool_cancel(&db, "task-done", now);
        assert!(already.contains("\"changed\":false"), "{}", already);
        assert_eq!(one(&db, "task-done").unwrap().unwrap().state, "Completed");
    }

    #[test]
    fn a_resolve_is_the_only_way_an_unknown_task_moves_and_only_on_a_known_decision() {
        let db = a_database("tool-resolve");
        a_row(&db, "task-unknown", "Unknown", "2026-12-31T01:00:00+00:00");
        let now = "2026-12-31T03:00:00+00:00";

        let bad = tool_resolve(&db, "task-unknown", "maybe", None, now);
        assert!(bad.contains("\"ok\":false") && bad.contains("completed, failed or retry"), "{}", bad);
        assert_eq!(one(&db, "task-unknown").unwrap().unwrap().state, "Unknown", "a bad decision changes nothing");

        let retry = tool_resolve(&db, "task-unknown", "retry", None, now);
        assert!(retry.contains("\"state\":\"Pending\""), "{}", retry);
        assert!(retry.contains("\"error\":null"), "a retry clears the old error: {}", retry);

        let failed = tool_resolve(&db, "task-unknown", "failed", Some("the disk was full"), now);
        assert!(failed.contains("\"state\":\"Failed\"") && failed.contains("the disk was full"), "{}", failed);
    }

    #[test]
    fn every_read_answers_with_the_keys_the_registry_promised() {
        // The registry is the contract the host and this core are held to. A tool that answers with a different key is a
        // tool an agent has to learn twice, so each answer is checked against the file rather than against memory.
        let db = a_database("tool-keys");
        a_row(&db, "task-a", "Completed", "2026-12-31T01:00:00+00:00");
        a_row(&db, "task-b", "Pending", "2026-12-31T02:00:00+00:00");
        a_row(&db, "task-c", "Unknown", "2026-12-31T03:00:00+00:00");
        for (name, answer) in [
            ("tasks.list", tool_list(&db, 10, None)),
            ("tasks.status", tool_status(&db, "task-a")),
            ("tasks.result", tool_result(&db, "task-a")),
            ("tasks.cancel", tool_cancel(&db, "task-b", "2026-12-31T04:00:00+00:00")),
            ("tasks.resolve", tool_resolve(&db, "task-c", "failed", None, "2026-12-31T04:00:00+00:00")),
        ] {
            let tool = crate::registry::Tool::find(name).expect("the registry names it");
            for key in &tool.returns {
                assert!(
                    answer.contains(&format!("\"{}\":", key)),
                    "{} is missing the key the registry promised: {} in {}",
                    name,
                    key,
                    answer
                );
            }
        }
    }

    const T0: &str = "2026-12-31T01:00:00+00:00";

    #[test]
    fn a_task_is_written_before_it_runs_and_a_repeat_key_finds_the_original() {
        let db = a_database("write-create");
        let task = create(&db, "shell.run", "{\"command\":\"dir\"}", "", 60, "", 3, "Pending", T0).expect("a task");
        assert!(task.id.starts_with("task-") && task.id.len() == 21, "{}", task.id);
        assert_eq!(task.state, "Pending");
        assert_eq!(task.tool, "shell.run");
        assert_eq!(task.created_at, T0);

        let first = create(&db, "shell.run", "{}", "the-key", 60, "", 3, "Pending", T0).expect("a task");
        let again = create(&db, "shell.run", "{}", "the-key", 60, "", 3, "Pending", T0).expect("the same task");
        assert_eq!(first.id, again.id, "a repeat with the same key is the same task, not a second one");
        assert_eq!(list(&db, 10).unwrap().len(), 2, "the repeat wrote nothing");
    }

    #[test]
    fn a_task_needs_a_tool_and_a_state_this_store_knows() {
        let db = a_database("write-refusals");
        assert!(create(&db, "  ", "{}", "", 60, "", 3, "Pending", T0).is_err());
        assert!(create(&db, "shell.run", "{}", "", 60, "", 3, "Finished", T0).is_err());
        assert!(list(&db, 10).unwrap().is_empty(), "a refused task wrote nothing");
    }

    #[test]
    fn a_lease_stops_a_second_runner_and_lets_the_same_one_back_in() {
        let db = a_database("write-lease");
        let task = create(&db, "shell.run", "{}", "", 60, "", 3, "Pending", T0).expect("a task");
        assert!(lease(&db, &task.id, "runner-a", 60, T0).unwrap(), "the first runner takes it");
        assert!(!lease(&db, &task.id, "runner-b", 60, T0).unwrap(), "a second runner does not");
        assert!(lease(&db, &task.id, "runner-a", 60, T0).unwrap(), "the same runner can renew");
        // An expired lease can be taken by anyone: a lease exists to stop two runners, not to lock out the next process.
        let later = "2026-12-31T05:00:00+00:00";
        assert!(lease(&db, &task.id, "runner-b", 60, later).unwrap());
    }

    #[test]
    fn the_transitions_write_the_times_the_host_reads() {
        let db = a_database("write-transitions");
        let task = create(&db, "shell.run", "{}", "", 60, "", 3, "Pending", T0).expect("a task");
        lease(&db, &task.id, "runner-a", 60, T0).unwrap();
        attempts(&db, &task.id, T0).unwrap();
        transition(&db, &task.id, "running", None, T0).unwrap();
        let running = one(&db, &task.id).unwrap().unwrap();
        assert_eq!(running.state, "Running", "a lowercase state is the same state");
        assert_eq!(running.attempts, 1);

        checkpoint(&db, &task.id, "{\"phase\":\"started\"}", T0).unwrap();
        complete(&db, &task.id, "{\"ok\":true}", T0).unwrap();
        let done = one(&db, &task.id).unwrap().unwrap();
        assert_eq!(done.state, "Completed");
        assert_eq!(done.finished_at.as_deref(), Some(T0));
        assert_eq!(done.checkpoint.as_deref(), Some("{\"phase\":\"started\"}"));

        let other = create(&db, "shell.run", "{}", "", 60, "", 3, "Pending", T0).expect("a task");
        fail(&db, &other.id, "the client hung up", "Unknown", T0).unwrap();
        let unknown = one(&db, &other.id).unwrap().unwrap();
        assert_eq!(unknown.state, "Unknown");
        assert_eq!(unknown.error.as_deref(), Some("the client hung up"));
    }

    #[test]
    fn a_step_row_carries_its_finish_time_only_when_it_has_one() {
        let db = a_database("write-step");
        let task = create(&db, "tasks.batch", "{}", "", 60, "", 3, "Pending", T0).expect("a task");
        add_step(&db, &task.id, 1, "the first call", "completed", Some("{\"ok\":true}"), None, T0).unwrap();
        add_step(&db, &task.id, 2, "the second call", "running", None, None, T0).unwrap();
        let steps = steps(&db, &task.id).unwrap();
        assert_eq!(steps.len(), 2);
        assert_eq!(steps[0].1, "the first call");
        let connection = db.open(false).unwrap();
        let finished: Option<String> = connection
            .query_row("SELECT finished_at FROM task_step WHERE task_id = ?1 AND seq = 1;", [&task.id], |row| row.get(0))
            .unwrap();
        assert_eq!(finished.as_deref(), Some(T0));
        let open: Option<String> = connection
            .query_row("SELECT finished_at FROM task_step WHERE task_id = ?1 AND seq = 2;", [&task.id], |row| row.get(0))
            .unwrap();
        assert!(open.is_none(), "a step that is still running has no finish time");
    }

    #[test]
    fn a_recover_moves_a_running_task_to_unknown_and_an_unstarted_one_to_recovery_required() {
        let db = a_database("write-recover");
        let running = create(&db, "shell.run", "{}", "", 60, "", 3, "Pending", T0).expect("a task");
        transition(&db, &running.id, "Running", None, T0).unwrap();
        let pending = create(&db, "shell.run", "{}", "", 60, "", 3, "Pending", T0).expect("a task");

        let recovered = recover(&db, true, "2026-12-31T06:00:00+00:00").unwrap();
        assert_eq!(recovered.len(), 2, "both were left behind");
        assert_eq!(one(&db, &running.id).unwrap().unwrap().state, "Unknown");
        assert_eq!(one(&db, &pending.id).unwrap().unwrap().state, "RecoveryRequired");
        assert!(one(&db, &running.id).unwrap().unwrap().error.unwrap().contains("may or may not have taken effect"));
    }

    #[test]
    fn the_write_route_names_its_actions_and_refuses_one_it_does_not_know() {
        let db = a_database("write-route");
        let created = write(&db, "create", "{\"tool\":\"shell.run\",\"arguments_json\":\"{}\"}", T0).expect("a write");
        let id = created.split("\"task_id\":\"").nth(1).unwrap().split('"').next().unwrap().to_string();
        assert!(created.contains("\"state\":\"Pending\""), "{}", created);

        assert!(write(&db, "transition", &format!("{{\"id\":\"{}\",\"state\":\"Running\"}}", id), T0).is_ok());
        assert_eq!(one(&db, &id).unwrap().unwrap().state, "Running");
        assert!(write(&db, "complete", &format!("{{\"id\":\"{}\",\"result\":\"{{\\\"ok\\\":true}}\"}}", id), T0).is_ok());
        assert_eq!(one(&db, &id).unwrap().unwrap().state, "Completed");

        // The action's name is also a field's name, which is the collision that made this reader hand back the task id.
        assert!(write(&db, "checkpoint", &format!("{{\"id\":\"{}\",\"checkpoint\":\"{{\\\"phase\\\":\\\"started\\\"}}\"}}", id), T0).is_ok());
        let checkpointed = one(&db, &id).unwrap().unwrap().checkpoint;
        assert_eq!(checkpointed.as_deref(), Some("{\"phase\":\"started\"}"), "the checkpoint is the checkpoint, not the id");

        let refused = write(&db, "delete-everything", "{}", T0).err().expect("a refusal");
        assert!(refused.contains("not a task write"), "{}", refused);
    }

    #[test]
    fn the_write_route_hands_back_the_data_and_not_a_second_envelope() {
        let db = a_database("write-envelope");
        a_row(&db, "task-a", "Running", T0);
        let canceled = write(&db, "cancel", "{\"id\":\"task-a\"}", T0).expect("a write");
        assert!(canceled.starts_with("{\"task_id\":\"task-a\""), "{}", canceled);
        assert!(!canceled.contains("\"ok\":true"), "one envelope, not two: {}", canceled);
    }

    #[test]
    fn a_limit_is_clamped_rather_than_obeyed() {
        let db = a_database("clamp");
        assert!(list(&db, 0).is_ok(), "a limit of zero is a limit of one, not an error");
        assert!(list(&db, 100_000).is_ok());
    }
}
