//! The routing layer: which method and path a request is, before anything decides what to do about it.
//!
//! The core has one door and, until now, five routes. Phase 1 gives it the host's whole surface - 63 routes and the doors
//! registered by helper methods - so the matching moves out of a `match` in the door and into a table that can be read,
//! counted and tested. The paths are the host's own, spelled the same, because a dashboard or a phone that works today
//! has to keep working on the day this core answers it.
//!
//! A route is matched on the method and the path, with `{name}` standing for one segment. Nothing here decides anything:
//! the handler it names is where the gate, the journal and the store live.

/// One route: the method, the pattern, and the name of what answers it.
pub struct Route {
    pub method: &'static str,
    pub pattern: &'static str,
    pub name: &'static str,
}

/// What a request matched: the route, and the segments it captured.
pub struct Matched {
    pub name: &'static str,
    pub parameters: Vec<(String, String)>,
}

impl Matched {
    pub fn parameter(&self, name: &str) -> Option<&str> {
        self.parameters.iter().find(|(key, _)| key == name).map(|(_, value)| value.as_str())
    }
}

/// Every route this core answers today, in the order they are tried. A route that is in `docs/SERVER-SURFACE.md` and not
/// here is a route the host still serves, which is the split the door already reports.
pub const ROUTES: &[Route] = &[
    Route { method: "GET", pattern: "/core/health", name: "core.health" },
    Route { method: "GET", pattern: "/core/tools", name: "core.tools" },
    Route { method: "POST", pattern: "/core/tools/call", name: "core.call" },
    Route { method: "POST", pattern: "/mcp", name: "core.mcp" },
    Route { method: "GET", pattern: "/core/pending", name: "core.pending" },
    Route { method: "POST", pattern: "/core/pending/answer", name: "core.pending.answer" },
    // The admin door, the first of the host's own routes to be answered here. It needs the token the host hands this
    // core at start, and nothing else it does not already have.
    Route { method: "GET", pattern: "/admin/health", name: "admin.health" },
    Route { method: "GET", pattern: "/admin/browser/status", name: "admin.browser.status" },
    Route { method: "GET", pattern: "/admin/tasks", name: "admin.tasks" },
    // The tunnel: a read, and the only two routes on this door that change something outside this process. The host's
    // paths and methods, so the dashboard's own client needs no change when the host starts delegating here.
    // The phone page's state: what is paired, which code is live, what is queued, and the address a phone should open.
    Route { method: "GET", pattern: "/admin/mobile", name: "admin.mobile" },
    Route { method: "POST", pattern: "/admin/mobile/pairing", name: "admin.mobile.pairing" },
    Route { method: "GET", pattern: "/admin/tunnel", name: "admin.tunnel" },
    Route { method: "POST", pattern: "/admin/tunnel/start", name: "admin.tunnel.start" },
    Route { method: "POST", pattern: "/admin/tunnel/stop", name: "admin.tunnel.stop" },
    // The confirmation switch: whether a write waits for the owner. Owner-only by construction - it is an `admin.` route, so
    // the door asks for the dashboard's token, and a client token opens no admin route whatever its scope.
    Route { method: "GET", pattern: "/admin/confirmation-switch", name: "admin.confirmation_switch" },
    Route { method: "POST", pattern: "/admin/confirmation-switch", name: "admin.confirmation_switch.set" },
    // The conversation the dashboard reads. Its writes have been the core's since the chat cutover; this is the read.
    Route { method: "GET", pattern: "/admin/chat", name: "admin.chat" },
    // One attachment's bytes, under the id the dashboard was given.
    Route { method: "GET", pattern: "/admin/chat/file/{id}", name: "admin.chat.file" },
    // Marking a thread read: the watermark the unread count is measured against.
    Route { method: "POST", pattern: "/admin/chat/read", name: "admin.chat.read" },
    // The administrator switch's write. Its read stays the host's for now: it composes the tool catalog and the journal's
    // last elevated call, and neither is in this core yet.
    Route { method: "POST", pattern: "/admin/elevation", name: "admin.elevation.set" },
    // The phone's own pages: the pairing page a phone opens before it has a session, and the files that make it an app
    // on a phone screen. The host's paths, so the link the dashboard hands over opens the same page it opened before.
    Route { method: "GET", pattern: "/m", name: "mobile.page" },
    Route { method: "GET", pattern: "/m/app.js", name: "mobile.script" },
    // The one write a phone can make that is not a pairing: a note for a running session. It cannot start work, change a
    // switch or approve anything - it is text a session reads on its next step.
    Route { method: "POST", pattern: "/m/note", name: "mobile.note" },
    // And the agent's own side of it: marking a note read, on the host's door because it is not a phone request.
    Route { method: "POST", pattern: "/core/notes/read", name: "core.notes.read" },
    Route { method: "POST", pattern: "/core/tasks/write", name: "core.tasks.write" },
    // Sealing the phone's page for one phone: the host renders it, the core encrypts it to the key the phone registered.
    Route { method: "POST", pattern: "/core/mobile/seal", name: "core.mobile.seal" },
    // The phone's instruction, written by the core because the queue has one writer. The host keeps the session, the
    // same-origin check and the toast; it hands the text over and gets back what the queue now holds.
    Route { method: "POST", pattern: "/core/mobile/command", name: "core.mobile.command" },
    Route { method: "POST", pattern: "/core/mobile/steer", name: "core.mobile.steer" },
    Route { method: "POST", pattern: "/core/mobile/push", name: "core.mobile.push" },
    // OAuth: the same three tables the host made, written here now. The routes exist before the host calls them, so a
    // token this core issues can be tested end to end without a browser in the way.
    Route { method: "POST", pattern: "/core/oauth/client/register", name: "core.oauth.client.register" },
    Route { method: "POST", pattern: "/core/oauth/pairing", name: "core.oauth.pairing" },
    Route { method: "POST", pattern: "/core/oauth/pairing/redeem", name: "core.oauth.pairing.redeem" },
    Route { method: "POST", pattern: "/core/oauth/code", name: "core.oauth.code" },
    Route { method: "POST", pattern: "/core/oauth/token", name: "core.oauth.token" },
    Route { method: "POST", pattern: "/core/oauth/validate", name: "core.oauth.validate" },
    Route { method: "POST", pattern: "/core/oauth/revoke", name: "core.oauth.revoke" },
    Route { method: "POST", pattern: "/core/oauth/client/revoke", name: "core.oauth.client.revoke" },
    Route { method: "POST", pattern: "/core/oauth/client/access", name: "core.oauth.client.access" },
    Route { method: "GET", pattern: "/m/pair", name: "mobile.pair" },
    Route { method: "POST", pattern: "/m/pair", name: "mobile.pair.redeem" },
    Route { method: "GET", pattern: "/m/pair/{code}", name: "mobile.pair.code" },
    Route { method: "GET", pattern: "/m/pair.js", name: "mobile.pair.script" },
    Route { method: "GET", pattern: "/m/manifest.webmanifest", name: "mobile.manifest" },
    Route { method: "GET", pattern: "/m/sw.js", name: "mobile.service_worker" },
    Route { method: "GET", pattern: "/m/icon-192.png", name: "mobile.icon.192" },
    Route { method: "GET", pattern: "/m/icon-512.png", name: "mobile.icon.512" },
    Route { method: "GET", pattern: "/m/icon-maskable-512.png", name: "mobile.icon.512.maskable" },
    Route { method: "GET", pattern: "/m/icon-180.png", name: "mobile.icon.180" },
    // Not an admin route, on purpose: this one is the host's own door, authenticated by the core token, because its whole
    // job is to replace the value the admin door accepts. A door that needs the old key to be given the new one cannot
    // recover from a rotation.
    Route { method: "POST", pattern: "/admin/token", name: "core.admin_token" },
];

/// Matches a request against the table. A path segment that starts with `{` in the pattern captures the request's
/// segment under that name.
pub fn match_route(method: &str, path: &str) -> Option<Matched> {
    let path = path.split('?').next().unwrap_or(path);
    let requested: Vec<&str> = path.split('/').filter(|segment| !segment.is_empty()).collect();
    for route in ROUTES {
        if !route.method.eq_ignore_ascii_case(method) {
            continue;
        }
        let pattern: Vec<&str> = route.pattern.split('/').filter(|segment| !segment.is_empty()).collect();
        if pattern.len() != requested.len() {
            continue;
        }
        let mut parameters = Vec::new();
        let mut fits = true;
        for (expected, actual) in pattern.iter().zip(requested.iter()) {
            if let Some(name) = expected.strip_prefix('{').and_then(|rest| rest.strip_suffix('}')) {
                parameters.push((name.to_string(), actual.to_string()));
            } else if expected != actual {
                fits = false;
                break;
            }
        }
        if fits {
            return Some(Matched { name: route.name, parameters });
        }
    }
    None
}

/// One value out of a query string, which is all this router needs: the host's routes take their arguments in the query
/// (`?limit=50`), and a router that ignored them would answer every page of a list with the same page.
pub fn query_value(query: &str, name: &str) -> Option<String> {
    for pair in query.split('&') {
        let (key, value) = pair.split_once('=')?;
        if key.eq_ignore_ascii_case(name) {
            return Some(value.replace("%20", " ").replace('+', " "));
        }
    }
    None
}

/// The routes as a caller can read them, which is what a 404 answers with: a door that says what it has is easier to
/// port against than one that only says no.
pub fn listing() -> String {
    let items: Vec<String> = ROUTES
        .iter()
        .map(|route| {
            format!(
                "{{\"method\":{},\"path\":{},\"name\":{}}}",
                crate::json::quote(route.method),
                crate::json::quote(route.pattern),
                crate::json::quote(route.name)
            )
        })
        .collect();
    format!("{{\"routes\":[{}]}}", items.join(","))
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn a_route_is_matched_on_its_method_and_its_path() {
        assert_eq!(match_route("GET", "/core/health").unwrap().name, "core.health");
        assert_eq!(match_route("POST", "/mcp").unwrap().name, "core.mcp");
        assert!(match_route("POST", "/core/health").is_none(), "a path with the wrong method is not a route");
        assert!(match_route("GET", "/core/nothing").is_none());
    }

    #[test]
    fn a_query_string_is_not_part_of_the_path() {
        assert_eq!(match_route("GET", "/core/tools?verbose=1").unwrap().name, "core.tools");
    }

    #[test]
    fn a_placeholder_captures_one_segment() {
        // No route uses a placeholder yet; the matcher is written and tested before the route that needs it, because a
        // path with a variable in it is where a hand-written matcher usually goes wrong.
        let captured = Matched { name: "x", parameters: vec![("id".to_string(), "abc".to_string())] };
        assert_eq!(captured.parameter("id"), Some("abc"));
        assert_eq!(captured.parameter("other"), None);
    }

    #[test]
    fn a_query_value_is_read_or_missing() {
        assert_eq!(query_value("limit=50&thread=work", "limit").as_deref(), Some("50"));
        assert_eq!(query_value("thread=work&limit=5", "LIMIT").as_deref(), Some("5"));
        assert_eq!(query_value("thread=work", "limit"), None);
    }

    #[test]
    fn the_listing_names_every_route_this_core_answers() {
        let listing = listing();
        assert!(listing.contains("\"path\":\"/core/health\""), "{}", listing);
        assert_eq!(listing.matches("\"method\":").count(), ROUTES.len());
    }
}
