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

/// The token the dashboard sends in `X-Bridge-Admin-Token`.
pub struct Token(String);

impl Token {
    /// Reads `BRIDGE_CORE_ADMIN_TOKEN`. Empty or absent means no admin door.
    pub fn from_environment() -> Token {
        Token(std::env::var("BRIDGE_CORE_ADMIN_TOKEN").unwrap_or_default())
    }

    pub fn configured(&self) -> bool {
        !self.0.trim().is_empty()
    }

    /// The comparison is constant-time in the length and in the bytes: a token compared with `==` leaks how much of it
    /// was right to anything that can time the answer.
    pub fn accepts(&self, provided: &str) -> bool {
        if !self.configured() || provided.is_empty() {
            return false;
        }
        let expected = self.0.as_bytes();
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

/// What one admin route answers: the JSON body, or the sentence saying why not.
pub enum Answer {
    Json(String),
    Refused(String),
}

/// The admin routes this core answers, by name. Anything else is the host's until it is ported, and the door says so
/// rather than answering an empty success.
pub fn route(name: &str, browser: &Browser, db: &Db, query: &str) -> Option<Answer> {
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
        _ => None,
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn a_token_accepts_only_itself() {
        let token = Token("the-token".to_string());
        assert!(token.accepts("the-token"));
        assert!(!token.accepts("the-toke"));
        assert!(!token.accepts("the-tokenn"));
        assert!(!token.accepts(""));
        assert!(!token.accepts("THE-TOKEN"));
    }

    #[test]
    fn a_core_with_no_admin_token_serves_no_admin_route() {
        let token = Token(String::new());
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
        let answer = route("admin.health", &browser, &db, "").expect("a route");
        match answer {
            Answer::Json(body) => {
                assert!(body.contains("\"status\":\"ok\""), "{}", body);
                assert!(body.contains("\"schema\":10"), "{}", body);
            }
            Answer::Refused(reason) => panic!("refused: {}", reason),
        }
        let nowhere = crate::db::Db::at(std::env::temp_dir().join(format!("admin-health-none-{}", std::process::id())).join("bridge.db"));
        let missing = route("admin.health", &browser, &nowhere, "").expect("a route");
        match missing {
            Answer::Json(body) => assert!(body.contains("unavailable"), "{}", body),
            Answer::Refused(reason) => panic!("refused: {}", reason),
        }
    }

    #[test]
    fn the_browser_route_says_what_the_browser_controller_knows() {
        let browser = Browser::new();
        browser.handle("hello", Some("{\"version\":\"0.1.0\"}"));
        let db = crate::db::Db::at(std::env::temp_dir().join("admin-browser-test").join("bridge.db"));
        let answer = route("admin.browser.status", &browser, &db, "").expect("a route");
        match answer {
            Answer::Json(body) => {
                assert!(body.contains("\"connected\":true"), "{}", body);
                assert!(body.contains("\"extensions\":[\"0.1.0\"]"), "{}", body);
            }
            Answer::Refused(reason) => panic!("refused: {}", reason),
        }
    }

    #[test]
    fn the_tasks_route_reads_the_query_the_host_reads() {
        let browser = Browser::new();
        let db = crate::db::Db::at(std::env::temp_dir().join("admin-tasks-missing").join("bridge.db"));
        let answer = route("admin.tasks", &browser, &db, "limit=5").expect("a route");
        match answer {
            // No database here: the route says so rather than answering an empty list, which would read as "no tasks".
            Answer::Refused(reason) => assert!(reason.contains("no bridge database yet"), "{}", reason),
            Answer::Json(body) => panic!("answered with a list it could not have read: {}", body),
        }
    }

    #[test]
    fn a_route_this_core_does_not_answer_is_not_answered() {
        let browser = Browser::new();
        let db = crate::db::Db::at(std::env::temp_dir().join("admin-none-test").join("bridge.db"));
        assert!(route("admin.tunnel.start", &browser, &db, "").is_none());
    }
}
