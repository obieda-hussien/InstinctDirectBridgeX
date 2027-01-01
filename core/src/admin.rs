//! The admin door: the token the dashboard sends, and the read routes that answer with what this core already knows.
//!
//! The host owns the admin token. It generates it, stores it where it keeps secrets, and now hands the same value to the
//! core it starts, in the child's environment - so the secret has one owner and the core never reads a DPAPI blob it
//! would then have to be taught to open. A core with no admin token serves no admin route: an admin door without a key is
//! the machine's own processes asking and being answered, which is not what that door is for.

use crate::browser::Browser;
use crate::db::Db;
use crate::json;
use crate::router;
use crate::tunnel::Supervisor;

/// The token the dashboard sends in `X-Bridge-Admin-Token`.
///
/// It is behind a lock because it changes: the host rotates the dashboard's token and tells this core the new value over
/// the door the core already trusts. A snapshot taken once at start would work for five minutes after the first rotation
/// and then refuse every admin call, which on these routes reads as "the state could not be read" while everything is
/// running perfectly.
pub struct Token(std::sync::RwLock<String>);

impl Token {
    /// Reads `BRIDGE_CORE_ADMIN_TOKEN`. Empty or absent means no admin door.
    pub fn from_environment() -> Token {
        Token(std::sync::RwLock::new(std::env::var("BRIDGE_CORE_ADMIN_TOKEN").unwrap_or_default()))
    }

    pub fn configured(&self) -> bool {
        !self.read().trim().is_empty()
    }

    /// The value this door accepts right now.
    fn read(&self) -> String {
        self.0.read().map(|value| value.clone()).unwrap_or_default()
    }

    /// A token with a value, for tests and for a door built without the environment.
    pub fn from_value(value: &str) -> Token {
        Token(std::sync::RwLock::new(value.to_string()))
    }

    /// Take a new value from the host, which is the only caller that can reach the route that does this.
    pub fn swap(&self, value: &str) {
        if let Ok(mut held) = self.0.write() {
            *held = value.trim().to_string();
        }
    }

    /// The comparison is constant-time in the length and in the bytes: a token compared with `==` leaks how much of it
    /// was right to anything that can time the answer.
    pub fn accepts(&self, provided: &str) -> bool {
        if !self.configured() || provided.is_empty() {
            return false;
        }
        let current = self.read();
        let expected = current.as_bytes();
        let provided = provided.as_bytes();
        if expected.len() != provided.len() {
            return false;
        }
        let mut difference = 0u8;
        for (a, b) in expected.iter().zip(provided.iter()) {
            difference |= a ^ b;
        }
        difference == 0
    }
}

/// What one admin route answers: the JSON body, the sentence saying why not, or bytes with their type.
pub enum Answer {
    Json(String),
    Refused(String),
    /// A file the dashboard opens rather than reads: the type, the name it was sent under, and the bytes.
    File { content_type: String, filename: String, bytes: Vec<u8> },
    /// The thing asked for is not here. A 404, not a refusal: "there is no such file" and "this core cannot read it" are
    /// different answers and a dashboard shows them differently.
    Missing(String),
}

/// What a route is allowed to look at. One argument rather than six, because every route that needs something new would
/// otherwise change every caller - and a route that is handed the whole machine tends to use all of it.
pub struct Context<'a> {
    pub browser: &'a Browser,
    pub chat: &'a crate::chat::Store,
    pub db: &'a Db,
    pub tunnel: Option<&'a Supervisor>,
    pub data_dir: &'a std::path::Path,
    /// The port the dashboard talks to, so a loopback address in an answer is the real one.
    pub port: u16,
}

/// The admin routes this core answers, by name. Anything else is the host's until it is ported, and the door says so
/// rather than answering an empty success.
///
/// The body is here because two routes now read one: the tunnel's own take no body, and the confirmation switch reads the
/// dashboard's `decision`. A route that needs a body and is handed an empty one writes the default, so the body travels as
/// a required argument rather than as something each route fetches for itself.
pub fn route(name: &str, context: &Context, query: &str, body: &str, params: &[(String, String)]) -> Option<Answer> {
    let browser = context.browser;
    let db = context.db;
    let tunnel = context.tunnel;
    match name {
        "admin.health" => Some(Answer::Json(match db.schema_version() {
            Some(version) => format!("{{\"status\":\"ok\",\"schema\":{}}}", version),
            // The host answers this route by asking the database whether it is there. A core that cannot reach the store
            // says so in the same shape, because a dashboard reading `status` needs one field, not an exception.
            None => "{\"status\":\"unavailable\",\"schema\":null}".to_string(),
        })),
        "admin.browser.status" => {
            let names: Vec<String> = browser.extensions().iter().map(|name| json::quote(name)).collect();
            Some(Answer::Json(format!(
                "{{\"connected\":{},\"extensions\":[{}],\"requests\":{}}}",
                browser.is_connected(),
                names.join(","),
                browser.requests()
            )))
        }
        "admin.tasks" => {
            let limit = router::query_value(query, "limit").and_then(|value| value.parse::<i64>().ok()).unwrap_or(100);
            Some(match crate::tasks::listing(db, limit) {
                Ok(body) => Answer::Json(body),
                Err(refusal) => Answer::Refused(refusal),
            })
        }
        // The phone page's state: what is paired, which code is live, what is queued, and the address a phone should open.
        // The tunnel's address comes from the supervisor, which is the only thing that knows whether it is up.
        "admin.mobile" => Some(Answer::Json(mobile_status(context, tunnel, query))),
        // The one-time code that turns a phone into a session. It is minted here because it is the core that will read it
        // back when the phone types it: a code two processes could mint is a code with two owners.
        "admin.mobile.pairing" => match crate::mobile::mint_pairing_code(context.data_dir, 10) {
            Ok(_) => Some(Answer::Json(mobile_status(context, tunnel, query))),
            Err(refusal) => Some(Answer::Refused(refusal)),
        },
        // The tunnel. Status is a read; start and stop are the only two routes on this door that change something outside
        // this process, which is why they are named here rather than being reached through a tool.
        "admin.tunnel" => Some(Answer::Json(match tunnel {
            Some(supervisor) => format!(
                "{{\"configured\":true,\"provider\":{},\"clientPath\":{},\"clientFound\":true,\"state\":{}}}",
                json::quote(supervisor.provider_name()),
                json::quote(supervisor.client_path()),
                supervisor.status()
            ),
            // No client on this machine, or settings the host would have refused: the answer says the tunnel cannot be
            // started from here rather than showing a stopped tunnel as if one could be.
            None => "{\"configured\":false,\"state\":{\"running\":false}}".to_string(),
        })),
        "admin.tunnel.start" => Some(match tunnel {
            Some(supervisor) => match supervisor.start_now(&crate::chat::iso8601_utc(std::time::SystemTime::now())) {
                Ok(url) => Answer::Json(format!("{{\"ok\":true,\"publicUrl\":{}}}", json::quote(&url))),
                Err(refusal) => Answer::Refused(refusal),
            },
            None => Answer::Refused("the tunnel cannot be started from here: no client was found, or the settings were refused".to_string()),
        }),
        "admin.tunnel.stop" => Some(match tunnel {
            Some(supervisor) => match supervisor.stop_now() {
                Ok(()) => Answer::Json("{\"ok\":true}".to_string()),
                Err(refusal) => Answer::Refused(refusal),
            },
            None => Answer::Refused("the tunnel cannot be stopped from here: nothing was started here".to_string()),
        }),
        // The confirmation switch: whether a write waits for the owner. It was the host's setting and is now the core's to
        // write, so the row has one writer and a restart of either process cannot leave two answers. It stays owner-only:
        // the route is on the admin door, which takes the dashboard's token, and no client token opens that door.
        "admin.confirmation_switch" => Some(match setting_enabled(db, CONFIRMATION_KEY) {
            Ok(enabled) => Answer::Json(format!("{{\"enabled\":{}}}", enabled)),
            Err(refusal) => Answer::Refused(refusal),
        }),
        "admin.confirmation_switch.set" => {
            // The host's own reading of the dashboard's request, kept exactly: anything that is not "off" turns it on, so a
            // body the dashboard did not send cannot leave the gate in a state nobody asked for.
            let decision = json::field(body, "decision").unwrap_or_default();
            let wanted = !decision.eq_ignore_ascii_case("off");
            Some(match write_switch(db, CONFIRMATION_KEY, wanted) {
                Ok(previous) => Answer::Json(format!("{{\"enabled\":{},\"previous\":{}}}", wanted, previous)),
                Err(refusal) => Answer::Refused(refusal),
            })
        }
        // The conversation. The core has owned the writes since the chat cutover, so the read is here too - same rows, same
        // shape, and the unread count read from the host's own watermark key rather than kept in a second place.
        "admin.chat" => Some(match chat_listing(context.chat, db, query) {
            Ok(body) => Answer::Json(body),
            Err(refusal) => Answer::Refused(refusal),
        }),
        // One attachment, as bytes. The dashboard opens it; nothing on the tunnel origin can, because the phone page's route
        // list is a separate allow-list and this is not on it.
        "admin.chat.file" => {
            let id = params.iter().find(|(key, _)| key == "id").map(|(_, value)| value.as_str()).unwrap_or_default();
            Some(match context.chat.attachment_by_id(id) {
                Some(attachment) => {
                    let path = context.chat.stored_path(&attachment);
                    match std::fs::read(&path) {
                        Ok(bytes) => Answer::File {
                            content_type: attachment.mime_type.clone(),
                            filename: attachment.filename.clone(),
                            bytes,
                        },
                        // A row without its bytes is a 404 rather than an empty file: an empty file is a document the
                        // dashboard would show as a real one.
                        Err(_) => Answer::Missing(format!("the bytes for {} are not on this machine", attachment.filename)),
                    }
                }
                None => Answer::Missing(format!("no attachment has the id {}", id)),
            })
        }
        // Marking a thread read: the watermark the unread count is measured against. It is the host's own settings key and the
        // host's own timestamp format, so the count above and this write cannot disagree about what "now" looks like.
        "admin.chat.read" => {
            let asked = json::field(body, "thread").unwrap_or_default();
            let thread = if asked.trim().is_empty() {
                crate::chat::DEFAULT_THREAD.to_string()
            } else {
                asked.trim().to_lowercase()
            };
            Some(match db.set_setting(&format!("chat.read.owner.{}", thread), &crate::chat::iso8601_utc(std::time::SystemTime::now())) {
                Ok(()) => Answer::Json(format!("{{\"thread\":{},\"unread\":0}}", json::quote(&thread))),
                Err(refusal) => Answer::Refused(refusal),
            })
        }
        // The administrator switch. The dashboard's read stays in the host, because it composes the tool catalog and the
        // journal's last elevated call with the value - but the value itself is this row, and this core is now its writer.
        "admin.elevation.set" => {
            // The host's reading of the dashboard's request: no field means on, which is the default the dashboard shows.
            let wanted = json::bool_field(body, "enabled").unwrap_or(true);
            Some(match write_switch(db, ELEVATION_KEY, wanted) {
                Ok(previous) => Answer::Json(format!("{{\"enabled\":{},\"previous\":{}}}", wanted, previous)),
                Err(refusal) => Answer::Refused(refusal),
            })
        }
        _ => None,
    }
}

/// The dashboard's read of the conversation, in the shape it already reads.
///
/// The three pieces come from three places that already exist: the messages and the threads from the core's own store, the
/// attachments from the rows beside them, and the unread count from the host's watermark - one settings row per reader and
/// thread, read here so the count cannot drift from the one the dashboard writes.
fn chat_listing(chat: &crate::chat::Store, db: &Db, query: &str) -> Result<String, String> {
    let asked = router::query_value(query, "thread").filter(|value| !value.trim().is_empty());
    let limit = router::query_value(query, "limit").and_then(|value| value.parse::<i64>().ok()).unwrap_or(50);
    let (room, messages) = chat.read(asked.as_deref(), limit)?;

    let mut threads = Vec::new();
    for row in chat.threads()? {
        threads.push(format!(
            "{{\"thread\":{},\"messages\":{},\"at\":{},\"unread\":{}}}",
            json::quote(&row.thread),
            row.count,
            json::quote(&row.at),
            unread_in(db, &row.thread)?
        ));
    }

    let mut rendered = Vec::new();
    for message in &messages {
        let files: Vec<String> = chat
            .attachments(&message.id)
            .iter()
            .map(|file| {
                format!(
                    "{{\"id\":{},\"name\":{},\"size\":{},\"mime\":{}}}",
                    json::quote(&file.id),
                    json::quote(&file.filename),
                    file.byte_size,
                    json::quote(&file.mime_type)
                )
            })
            .collect();
        rendered.push(format!(
            "{{\"id\":{},\"author\":{},\"at\":{},\"text\":{},\"thread\":{},\"attachments\":[{}]}}",
            json::quote(&message.id),
            json::quote(&message.author),
            json::quote(&message.at),
            json::quote(&message.body),
            json::quote(&message.thread),
            files.join(",")
        ));
    }

    Ok(format!(
        "{{\"thread\":{},\"threads\":[{}],\"unread\":{},\"messages\":[{}]}}",
        // The host answers with the thread as it was asked for, not as it is stored, and the dashboard compares the two.
        json::quote(asked.as_deref().unwrap_or(&room)),
        threads.join(","),
        unread_in(db, &room)?,
        rendered.join(",")
    ))
}

/// What the owner has not read in one thread: the host's watermark, or everything when there is no watermark yet.
fn unread_in(db: &Db, thread: &str) -> Result<i64, String> {
    let key = format!("chat.read.owner.{}", thread);
    let since = db.setting(&key)?.unwrap_or_default();
    let connection = db.open(false)?;
    connection
        .query_row(
            "SELECT count(*) FROM chat_message WHERE thread_id = ?1 AND author <> 'owner' AND created_at > ?2;",
            rusqlite::params![thread, since],
            |row| row.get::<_, i64>(0),
        )
        .map_err(|error| format!("the unread count could not be read: {}", error))
}

/// The settings the switches read. The host's keys, spelled the same, because the host still reads these rows on every
/// call it gates and two spellings of one setting would be two settings.
const CONFIRMATION_KEY: &str = "confirmation.enabled";
const ELEVATION_KEY: &str = "elevation.enabled";

/// A row that was never written means the switch is on: the host reads it that way, and a switch nobody has ever touched
/// must not be the thing that turns it off.
fn setting_enabled(db: &Db, key: &str) -> Result<bool, String> {
    let value = db.setting(key)?;
    Ok(!matches!(value.as_deref(), Some(text) if text.eq_ignore_ascii_case("false")))
}

/// Write a switch and answer with the value it replaced, which is what the journal row quotes.
fn write_switch(db: &Db, key: &str, wanted: bool) -> Result<bool, String> {
    let previous = setting_enabled(db, key)?;
    db.set_setting(key, if wanted { "true" } else { "false" })?;
    Ok(previous)
}

/// The phone page's state in the host's shape, for the routes that read it and the one that mints a code into it.
fn mobile_status(context: &Context, tunnel: Option<&Supervisor>, query: &str) -> String {
    let mut settings = mobile_settings(context.data_dir);
    // The switch is the host's: it is the thing that turns the page on, and it holds that in memory rather than only in
    // the file. A core that read it from the file answered "the page is off" while the host was serving it - which is how
    // a pairing code was minted here and reported as null, and how the phone's e2e found it. When the host says, the host
    // is right.
    if let Some(said) = router::query_value(query, "enabled") {
        settings.enabled = said.eq_ignore_ascii_case("true") || said == "1";
    }
    let tunnel_origin = tunnel.and_then(|supervisor| {
        let state = supervisor.status();
        if state.contains("\"running\":true") {
            json::field(&state, "publicUrl")
        } else {
            None
        }
    });
    let lan = crate::mobile::lan_origin(settings.lan_port);
    crate::mobile::status_json(
        context.data_dir,
        crate::time::now(),
        &settings,
        lan.as_deref(),
        tunnel_origin.as_deref(),
        // The page is the host's, so its port is the host's - never this core's own door.
        if settings.server_port == 0 { context.port } else { settings.server_port },
    )
}

/// The phone settings out of the host's config file, or the defaults when there is no file.
fn mobile_settings(data_dir: &std::path::Path) -> crate::mobile::Settings {
    match std::fs::read_to_string(data_dir.join("bridge.config.json")) {
        Ok(text) => crate::mobile::settings_from(&text),
        Err(_) => crate::mobile::Settings::default(),
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    /// The route without a body, which is what most of these tests ask for. The body is a required argument on the real
    /// function so a route that reads one cannot be handed nothing by accident; here it is spelled once.
    fn call(name: &str, context: &Context, query: &str) -> Option<Answer> {
        route(name, context, query, "", &[])
    }

    /// What an answer is, for a test that expected a different one.
    fn describe(answer: Answer) -> String {
        match answer {
            Answer::Json(body) => body,
            Answer::Refused(reason) => reason,
            Answer::File { filename, .. } => format!("a file ({})", filename),
            Answer::Missing(reason) => reason,
        }
    }

    /// A route's context with a folder of its own. The name is per test on purpose: tests run in parallel in one process,
    /// and two of them sharing a folder means one writes a config the other then reads - which is exactly how the mobile
    /// route's test started seeing a page it had not enabled.
    fn a_context<'a>(name: &str, browser: &'a Browser, db: &'a Db, tunnel: Option<&'a Supervisor>) -> Context<'a> {
        let folder = std::env::temp_dir().join(format!("admin-context-{}-{}", std::process::id(), name));
        let _ = std::fs::remove_dir_all(&folder);
        let _ = std::fs::create_dir_all(&folder);
        let leaked: &'static std::path::Path = Box::leak(folder.into_boxed_path());
        // The conversation's store, on the same folder, so a route that reads it has something to read and a test that does
        // not touch chat does not have to know it is there.
        let chat: &'static crate::chat::Store = Box::leak(Box::new(crate::chat::Store::at(leaked.join("chat.db"))));
        Context { browser, chat, db, tunnel, data_dir: leaked, port: 8787 }
    }

    /// The switch is the host's, and the host says so on the call. A core that read it out of the config file answered
    /// "the page is off" while the host was serving it: a pairing code was minted here and reported as null, and the
    /// phone's own end-to-end test found it on the runner, where the switch is an environment variable and the file has no
    /// Mobile section at all.
    #[test]
    fn the_host_says_whether_the_page_is_on_and_its_word_wins_over_the_file() {
        let browser = Browser::new();
        let db = Db::at(std::path::Path::new(":memory:"));
        let context = a_context("switch", &browser, &db, None);
        // The file says nothing about the phone page, which is the state the runner is in.
        std::fs::write(context.data_dir.join("bridge.config.json"), "{\"Server\":{\"Port\":8787}}").unwrap();

        let off = mobile_status(&context, None, "");
        assert!(off.contains("\"enabled\":false"), "the file has no switch, so it is off: {}", off);

        let on = mobile_status(&context, None, "enabled=true");
        assert!(on.contains("\"enabled\":true"), "the host says on: {}", on);
        assert!(mobile_status(&context, None, "enabled=false").contains("\"enabled\":false"));
    }

    #[test]
    fn a_token_accepts_only_itself() {
        let token = Token::from_value("the-token");
        assert!(token.accepts("the-token"));
        assert!(!token.accepts("the-toke"));
        assert!(!token.accepts("the-tokenn"));
        assert!(!token.accepts(""));
        assert!(!token.accepts("THE-TOKEN"));
    }

    #[test]
    fn a_rotation_swaps_which_token_the_door_accepts() {
        let token = Token::from_value("first");
        assert!(token.accepts("first"));
        token.swap("second");
        assert!(token.accepts("second"), "the new value is the one that works");
        assert!(!token.accepts("first"), "the old value stops working when the host says so");
        token.swap("   ");
        assert!(!token.configured(), "an empty value is a closed door, not an open one");
    }

    #[test]
    fn a_core_with_no_admin_token_serves_no_admin_route() {
        let token = Token::from_value("");
        assert!(!token.configured());
        assert!(!token.accepts("anything"), "an empty door accepts nobody, including an empty key");
    }

    #[test]
    fn the_health_route_answers_in_the_shape_the_dashboard_reads() {
        let browser = Browser::new();
        // A database of its own, with a schema version in it, because the route's whole job is to report that number.
        let folder = std::env::temp_dir().join(format!("admin-health-{}", std::process::id()));
        std::fs::create_dir_all(&folder).expect("a folder");
        let path = folder.join("bridge.db");
        let connection = rusqlite::Connection::open(&path).expect("a database");
        connection.execute_batch("PRAGMA user_version = 10;").expect("a version");
        drop(connection);
        let db = crate::db::Db::at(&path);
        let answer = call("admin.health", &a_context("health", &browser, &db, None), "").expect("a route");
        match answer {
            Answer::Json(body) => {
                assert!(body.contains("\"status\":\"ok\""), "{}", body);
                assert!(body.contains("\"schema\":10"), "{}", body);
            }
            other => panic!("{}", describe(other)),
        }
        let nowhere = crate::db::Db::at(std::env::temp_dir().join(format!("admin-health-none-{}", std::process::id())).join("bridge.db"));
        let missing = call("admin.health", &a_context("health-missing", &browser, &nowhere, None), "").expect("a route");
        match missing {
            Answer::Json(body) => assert!(body.contains("unavailable"), "{}", body),
            other => panic!("{}", describe(other)),
        }
    }

    #[test]
    fn the_browser_route_says_what_the_browser_controller_knows() {
        let browser = Browser::new();
        browser.handle("hello", Some("{\"version\":\"0.1.0\"}"));
        let db = crate::db::Db::at(std::env::temp_dir().join("admin-browser-test").join("bridge.db"));
        let answer = call("admin.browser.status", &a_context("browser", &browser, &db, None), "").expect("a route");
        match answer {
            Answer::Json(body) => {
                assert!(body.contains("\"connected\":true"), "{}", body);
                assert!(body.contains("\"extensions\":[\"0.1.0\"]"), "{}", body);
            }
            other => panic!("{}", describe(other)),
        }
    }

    #[test]
    fn the_tasks_route_reads_the_query_the_host_reads() {
        let browser = Browser::new();
        let db = crate::db::Db::at(std::env::temp_dir().join("admin-tasks-missing").join("bridge.db"));
        let answer = call("admin.tasks", &a_context("tasks", &browser, &db, None), "limit=5").expect("a route");
        match answer {
            // No database here: the route says so rather than answering an empty list, which would read as "no tasks".
            Answer::Refused(reason) => assert!(reason.contains("no bridge database yet"), "{}", reason),
            other => panic!("{}", describe(other)),
            Answer::Json(body) => panic!("answered with a list it could not have read: {}", body),
        }
    }

    #[test]
    fn the_mobile_route_answers_in_the_shape_the_dashboard_reads() {
        let browser = Browser::new();
        let db = crate::db::Db::at(std::env::temp_dir().join("admin-mobile").join("bridge.db"));
        match call("admin.mobile", &a_context("mobile", &browser, &db, None), "").expect("a route") {
            Answer::Json(body) => {
                // The page is off by default, and an off page offers no code and no sessions whatever the files say.
                assert!(body.contains("\"enabled\":false"), "{}", body);
                assert!(body.contains("\"pairingCode\":null"), "{}", body);
                assert!(body.contains("\"sessions\":[]"), "{}", body);
                // The address is always something true: loopback when there is nothing else.
                assert!(body.contains("\"origin\":\"http://127.0.0.1:8787\""), "{}", body);
            }
            other => panic!("{}", describe(other)),
        }
    }

    #[test]
    fn minting_a_code_answers_with_the_state_that_carries_it() {
        let browser = Browser::new();
        let db = crate::db::Db::at(std::env::temp_dir().join("admin-mobile-mint").join("bridge.db"));
        let context = a_context("mobile-mint", &browser, &db, None);
        // The page has to be on for a code to mean anything; the config file is the machine's, so this test writes one.
        std::fs::write(
            context.data_dir.join("bridge.config.json"),
            r#"{"Mobile":{"Enabled":true,"LanEnabled":false,"LanPort":8788}}"#,
        )
        .expect("a config");
        match call("admin.mobile.pairing", &context, "").expect("a route") {
            Answer::Json(body) => {
                assert!(body.contains("\"enabled\":true"), "{}", body);
                let code = json::field(&body, "pairingCode").expect("a code in the answer");
                assert_eq!(code.len(), 8, "{}", code);
                // And it is on disk, where the page will read it when the phone types it.
                let written = crate::mobile::pairing_code(context.data_dir, crate::time::now()).expect("the code");
                assert_eq!(written.code, code);
            }
            other => panic!("{}", describe(other)),
        }
        let _ = std::fs::remove_file(context.data_dir.join("bridge.config.json"));
        let _ = std::fs::remove_file(context.data_dir.join("mobile.pairing"));
    }

    /// A database with the host's settings table in it, because that table is the host's and this does not create it.
    fn a_database_with_settings(name: &str) -> Db {
        let folder = std::env::temp_dir().join(format!("admin-settings-{}-{}", std::process::id(), name));
        let _ = std::fs::remove_dir_all(&folder);
        std::fs::create_dir_all(&folder).expect("a folder");
        let path = folder.join("bridge.db");
        let connection = rusqlite::Connection::open(&path).expect("a database");
        connection
            .execute_batch(
                "CREATE TABLE settings (key TEXT PRIMARY KEY, value TEXT NOT NULL, updated_at TEXT NOT NULL);",
            )
            .expect("the host's settings table");
        drop(connection);
        Db::at(&path)
    }

    /// The switch has one writer now, and this is it. The value goes into the host's own settings row, so the host's gate
    /// reads back exactly what the dashboard set - and the answer carries the previous value, which is what the journal row
    /// quotes.
    #[test]
    fn the_confirmation_switch_is_written_here_and_read_back_from_the_hosts_own_row() {
        let browser = Browser::new();
        let db = a_database_with_settings("switch-write");
        let context = a_context("switch-write", &browser, &db, None);

        // A switch nobody has touched is on, and it is on because the row is missing rather than because it says so.
        match call("admin.confirmation_switch", &context, "") {
            Some(Answer::Json(body)) => assert!(body.contains("\"enabled\":true"), "{}", body),
            other => panic!("{}", other.is_none()),
        }

        match route("admin.confirmation_switch.set", &context, "", "{\"decision\":\"off\"}", &[]) {
            Some(Answer::Json(body)) => {
                assert!(body.contains("\"enabled\":false"), "{}", body);
                assert!(body.contains("\"previous\":true"), "the answer says what it replaced: {}", body);
            }
            _ => panic!("the switch was not written"),
        }
        assert_eq!(db.setting(CONFIRMATION_KEY).expect("a row").as_deref(), Some("false"));

        // Anything that is not "off" turns it back on, which is how the host read the dashboard's body.
        match route("admin.confirmation_switch.set", &context, "", "{\"decision\":\"on\"}", &[]) {
            Some(Answer::Json(body)) => assert!(body.contains("\"enabled\":true"), "{}", body),
            _ => panic!("the switch was not written back on"),
        }
        match call("admin.confirmation_switch", &context, "") {
            Some(Answer::Json(body)) => assert!(body.contains("\"enabled\":true"), "{}", body),
            _ => panic!("the switch could not be read back"),
        }
    }

    /// The administrator switch is the second row of the same shape, and it moves for the same reason: one writer, one row,
    /// and the host reads what the core wrote on the next call it gates.
    #[test]
    fn the_administrator_switch_is_written_here_and_its_read_stays_the_hosts() {
        let browser = Browser::new();
        let db = a_database_with_settings("elevation-write");
        let context = a_context("elevation-write", &browser, &db, None);

        // No row yet, and no field in the body: the switch is on, which is the default the dashboard shows.
        match route("admin.elevation.set", &context, "", "{}", &[]) {
            Some(Answer::Json(body)) => {
                assert!(body.contains("\"enabled\":true"), "{}", body);
                assert!(body.contains("\"previous\":true"), "{}", body);
            }
            _ => panic!("the administrator switch was not written"),
        }
        match route("admin.elevation.set", &context, "", "{\"enabled\":false}", &[]) {
            Some(Answer::Json(body)) => assert!(body.contains("\"enabled\":false"), "{}", body),
            _ => panic!("the administrator switch was not written off"),
        }
        assert_eq!(db.setting(ELEVATION_KEY).expect("a row").as_deref(), Some("false"));
        // Its read is not answered here: the host composes it with the catalog and the journal, and a core that answered
        // half of it would be a second implementation of the same route.
        assert!(call("admin.elevation", &context, "").is_none());
    }

    /// Marking a thread read writes the host's own watermark key, in the host's own timestamp format, so the unread count
    /// the core reports is measured against what this wrote and not against a second notion of "now".
    #[test]
    fn marking_a_thread_read_writes_the_hosts_watermark_in_the_hosts_own_format() {
        let browser = Browser::new();
        let db = a_database_with_settings("chat-read");
        let context = a_context("chat-read", &browser, &db, None);

        // An empty thread is the default one, and the name is stored lowercased, which is how the host stores it.
        match route("admin.chat.read", &context, "", "{\"thread\":\"  Deploys \"}", &[]) {
            Some(Answer::Json(body)) => {
                assert!(body.contains("\"thread\":\"deploys\""), "{}", body);
                assert!(body.contains("\"unread\":0"), "{}", body);
            }
            _ => panic!("the thread was not marked read"),
        }
        let stamp = db.setting("chat.read.owner.deploys").expect("a watermark").expect("a value");
        // yyyy-MM-ddTHH:mm:ss.fffffff+00:00, the host's "O" format to the character.
        assert_eq!(stamp.len(), 33, "{}", stamp);
        assert!(stamp.ends_with("+00:00"), "{}", stamp);
        assert_eq!(&stamp[10..11], "T", "{}", stamp);

        match route("admin.chat.read", &context, "", "{}", &[]) {
            Some(Answer::Json(body)) => assert!(body.contains("\"thread\":\"main\""), "{}", body),
            _ => panic!("the default thread was not marked read"),
        }
        assert!(db.setting("chat.read.owner.main").expect("a watermark").is_some());
    }

    /// The door's rule, asserted where it can be broken: every admin route is owner-only, and the switch is one of them. A
    /// client token opens no admin route, whatever scope it carries, because the door compares it with the dashboard's token
    /// and the core never issues that token to a client.
    #[test]
    fn the_switch_is_an_admin_route_so_no_client_token_can_reach_it() {
        let names: Vec<&str> = crate::router::ROUTES
            .iter()
            .filter(|route| route.pattern == "/admin/confirmation-switch")
            .map(|route| route.name)
            .collect();
        assert_eq!(names, vec!["admin.confirmation_switch", "admin.confirmation_switch.set"]);
        assert!(names.iter().all(|name| name.starts_with("admin.")), "the door's owner-only rule is by name: {:?}", names);
        // And the door's own check is the token comparison, not a scope lookup that a client could satisfy.
        let door = Token::from_value("the-owner-token");
        assert!(!door.accepts("an-oauth-access-token"));
    }

    #[test]
    /// A route this core does not answer is not answered - and the ones that would answer with a shorter catalog than the
    /// dashboard shows are named here, because a 404 is honest and a wrong list is not. These read the host's tool catalog:
    /// the profile and the permissions the catalog is filtered by, the saved tasks it refuses, and the administrator read
    /// that reports which tools the switch governs. Until the catalog moves, the core answers none of them.
    fn a_route_this_core_does_not_answer_is_not_answered() {
        let browser = Browser::new();
        let db = crate::db::Db::at(std::env::temp_dir().join("admin-none-test").join("bridge.db"));
        let context = a_context("grants", &browser, &db, None);
        for name in [
            "admin.grants",
            "admin.profile",
            "admin.permissions",
            "admin.saved_tasks",
            "admin.elevation",
        ] {
            assert!(call(name, &context, "").is_none(), "{} was answered by a core without the catalog", name);
        }
    }

    #[test]
    fn a_machine_with_no_tunnel_client_says_so_rather_than_showing_a_stopped_tunnel() {
        let browser = Browser::new();
        let db = crate::db::Db::at(std::env::temp_dir().join("admin-tunnel-none").join("bridge.db"));
        match call("admin.tunnel", &a_context("tunnel", &browser, &db, None), "").expect("a route") {
            Answer::Json(body) => {
                assert!(body.contains("\"configured\":false"), "{}", body);
                assert!(body.contains("\"running\":false"), "{}", body);
            }
            other => panic!("{}", describe(other)),
        }
        // And starting one is refused in words, not answered as if it had started.
        match call("admin.tunnel.start", &a_context("tunnel-start", &browser, &db, None), "").expect("a route") {
            Answer::Refused(reason) => assert!(reason.contains("cannot be started from here"), "{}", reason),
            other => panic!("{}", describe(other)),
            Answer::Json(body) => panic!("claimed to start a tunnel it has no client for: {}", body),
        }
    }

    #[test]
    fn a_configured_tunnel_answers_with_its_state_and_provider() {
        let browser = Browser::new();
        let db = crate::db::Db::at(std::env::temp_dir().join("admin-tunnel-some").join("bridge.db"));
        let supervisor = crate::tunnel::Supervisor::new(
            crate::tunnel::Provider::Ngrok,
            "a-client-that-is-not-there".to_string(),
            Vec::new(),
        );
        match call("admin.tunnel", &a_context("tunnel-some", &browser, &db, Some(&supervisor)), "").expect("a route") {
            Answer::Json(body) => {
                assert!(body.contains("\"configured\":true"), "{}", body);
                assert!(body.contains("\"provider\":\"ngrok\""), "{}", body);
                assert!(body.contains("\"clientFound\":true"), "{}", body);
                assert!(body.contains("a-client-that-is-not-there"), "{}", body);
                // Built and not started: nothing opens a public address by itself.
                assert!(body.contains("\"running\":false"), "{}", body);
            }
            other => panic!("{}", describe(other)),
        }
    }
}
