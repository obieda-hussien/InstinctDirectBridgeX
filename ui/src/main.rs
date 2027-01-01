//! The dashboard, as a Rust program. Phase 2, first slice.
//!
//! This is a second thing that runs, not a replacement: the WPF dashboard is still what ships. What this proves is
//! that the shell - the window, the header, the tab strip, and one tab reading the bridge's own admin API - can be a
//! Slint program with no WebView in it.
//!
//! The bridge is asked over the same loopback admin API the WPF window uses, with the same token, so the port has no
//! private road into the product: what this window can see, the shipped window can see, and a change that breaks one
//! breaks the other.

slint::include_modules!();

use std::io::{Read, Write};
use std::net::TcpStream;

/// One admin call, over loopback, with the dashboard's token. Written by hand because this binary takes no HTTP
/// dependency: the request is one line, and the answer is parsed by looking for the fields this window shows.
fn admin_get(url: &str, path: &str, token: &str) -> Result<String, String> {
    let host = url.trim_start_matches("http://").trim_end_matches('/');
    let address = if host.contains(':') { host.to_string() } else { format!("{}:80", host) };
    let mut stream = TcpStream::connect(&address).map_err(|error| format!("the bridge is not answering on {}: {}", address, error))?;
    stream
        .set_read_timeout(Some(std::time::Duration::from_secs(10)))
        .map_err(|error| format!("the connection could not be timed: {}", error))?;
    let request = format!(
        "GET {} HTTP/1.1\r\nHost: {}\r\nX-Bridge-Admin-Token: {}\r\nAccept: application/json\r\nConnection: close\r\n\r\n",
        path, host, token
    );
    stream.write_all(request.as_bytes()).map_err(|error| format!("the request could not be sent: {}", error))?;
    let mut answer = Vec::new();
    stream.read_to_end(&mut answer).map_err(|error| format!("the answer could not be read: {}", error))?;
    let text = String::from_utf8_lossy(&answer).to_string();
    let (head, body) = text.split_once("\r\n\r\n").unwrap_or((text.as_str(), ""));
    if !head.starts_with("HTTP/1.1 200") && !head.starts_with("HTTP/1.0 200") {
        let first = head.lines().next().unwrap_or_default();
        return Err(format!("the bridge answered {}: {}", first, body.chars().take(200).collect::<String>()));
    }
    Ok(body.to_string())
}

/// One field of the top-level object, as text.
///
/// Top level, not "the first place that name appears": a status answer carries a device object and a network object,
/// and a reader that took the first match would happily show a nested value as if it were the bridge's own. A window
/// that shows a plausible wrong number is worse than one that says the bridge did not report it.
fn field(body: &str, name: &str) -> Option<String> {
    let bytes = body.as_bytes();
    let mut depth = 0i32;
    let mut index = 0usize;
    while index < bytes.len() {
        match bytes[index] as char {
            '"' => {
                let start = index + 1;
                let mut end = start;
                let mut escaped = false;
                while end < bytes.len() {
                    let c = bytes[end] as char;
                    if escaped {
                        escaped = false;
                    } else if c == '\\' {
                        escaped = true;
                    } else if c == '"' {
                        break;
                    }
                    end += 1;
                }
                let text = &body[start..end];
                if depth == 1 && text == name {
                    let mut cursor = end + 1;
                    while cursor < bytes.len() && (bytes[cursor] as char).is_whitespace() {
                        cursor += 1;
                    }
                    if cursor < bytes.len() && bytes[cursor] as char == ':' {
                        cursor += 1;
                        while cursor < bytes.len() && (bytes[cursor] as char).is_whitespace() {
                            cursor += 1;
                        }
                        if cursor < bytes.len() && bytes[cursor] as char == '"' {
                            let value_start = cursor + 1;
                            let mut value_end = value_start;
                            let mut inner_escape = false;
                            while value_end < bytes.len() {
                                let c = bytes[value_end] as char;
                                if inner_escape {
                                    inner_escape = false;
                                } else if c == '\\' {
                                    inner_escape = true;
                                } else if c == '"' {
                                    break;
                                }
                                value_end += 1;
                            }
                            return Some(body[value_start..value_end].to_string());
                        }
                        let mut value_end = cursor;
                        while value_end < bytes.len() && !matches!(bytes[value_end] as char, ',' | '}' | ']') {
                            value_end += 1;
                        }
                        let value = body[cursor..value_end].trim();
                        return if value.is_empty() { None } else { Some(value.to_string()) };
                    }
                }
                index = end + 1;
            }
            '{' | '[' => {
                depth += 1;
                index += 1;
            }
            '}' | ']' => {
                depth -= 1;
                index += 1;
            }
            _ => index += 1,
        }
    }
    None
}

/// Every object in a JSON array, as its own text, so the same field reader works on a row as on an answer.
///
/// Not a JSON parser: it walks braces and strings and cuts at depth 1. The window reads three shapes the bridge
/// writes itself, and a dependency for that would be a dependency to keep current for no gain.
fn objects(body: &str) -> Vec<String> {
    let bytes = body.as_bytes();
    let mut rows = Vec::new();
    let mut depth = 0i32;
    let mut start = 0usize;
    let mut index = 0usize;
    let mut in_string = false;
    let mut escaped = false;
    while index < bytes.len() {
        let c = bytes[index] as char;
        if in_string {
            if escaped {
                escaped = false;
            } else if c == '\\' {
                escaped = true;
            } else if c == '"' {
                in_string = false;
            }
        } else {
            match c {
                '"' => in_string = true,
                '{' => {
                    if depth == 0 {
                        start = index;
                    }
                    depth += 1;
                }
                '}' => {
                    depth -= 1;
                    if depth == 0 {
                        rows.push(body[start..=index].to_string());
                    }
                }
                _ => {}
            }
        }
        index += 1;
    }
    rows
}

/// The list that sits under a named field, as text, or nothing when the answer has no such list.
///
/// `/admin/clients` answers `{"clients": [...]}` and `/admin/chat` answers `{"threads": [...], "messages": [...]}`.
/// Reading those with a top-level list reader finds no rows and counts the enclosing object instead, which is how the
/// Pairing tab came to say "1 paired" for any bridge at all.
fn array_after(body: &str, name: &str) -> Option<String> {
    let marker = format!("\"{}\"", name);
    let mut from = 0usize;
    while let Some(found) = body[from..].find(&marker) {
        let key_end = from + found + marker.len();
        let rest = &body[key_end..];
        let colon = rest.find(':')?;
        let value = rest[colon + 1..].trim_start();
        if let Some(inner) = value.strip_prefix('[') {
            let mut depth = 1i32;
            let mut in_string = false;
            let mut escaped = false;
            for (index, c) in inner.char_indices() {
                if in_string {
                    if escaped {
                        escaped = false;
                    } else if c == '\\' {
                        escaped = true;
                    } else if c == '"' {
                        in_string = false;
                    }
                    continue;
                }
                match c {
                    '"' => in_string = true,
                    '[' => depth += 1,
                    ']' => {
                        depth -= 1;
                        if depth == 0 {
                            return Some(inner[..index].to_string());
                        }
                    }
                    _ => {}
                }
            }
            return None;
        }
        from = key_end;
    }
    None
}

/// A switch the bridge reported, or nothing when it did not report it. `Some(false)` and `None` are different answers:
/// one is a bridge that says the transport is plain, the other is a bridge that did not say.
fn flag(body: &str, name: &str) -> Option<bool> {
    match field(body, name)?.as_str() {
        "true" => Some(true),
        "false" => Some(false),
        _ => None,
    }
}

/// A number the bridge reported, or nothing.
fn number(body: &str, name: &str) -> Option<u64> {
    field(body, name)?.parse::<u64>().ok()
}

/// Fills the two columns from one list, alternating, so reading down the left column and then down the right is the
/// order the program built the cards in.
fn split_columns(shell: &Shell, cards: &[Card]) {
    let mut left: Vec<Card> = Vec::new();
    let mut right: Vec<Card> = Vec::new();
    for (index, card) in cards.iter().enumerate() {
        if index % 2 == 0 { left.push(card.clone()); } else { right.push(card.clone()); }
    }
    shell.set_cards_left(slint::ModelRc::new(slint::VecModel::from(left)));
    shell.set_cards_right(slint::ModelRc::new(slint::VecModel::from(right)));
    shell.set_cards(slint::ModelRc::new(slint::VecModel::from(cards.to_vec())));
}

/// How many tools the Permissions tab puts on the screen before it says how many are left. Eight tools plus the
/// profile card and the "not on this screen" card is ten cards: five rows of two, which is what the window holds.
/// Twelve was the first try and the sixth row ran off the bottom of the window, halfway down a card.
const SHOWN_PERMISSIONS: usize = 8;

fn main() -> Result<(), slint::PlatformError> {
    let mut url = "http://127.0.0.1:8787".to_string();
    let mut token = std::env::var("BRIDGE_ADMIN_TOKEN").unwrap_or_default();
    // Which tab to show first. Only a capture needs it: the runner photographs each tab in turn, and clicking a tab
    // in a photograph is not a thing a test can do.
    let mut first_tab = 0usize;
    let mut args = std::env::args().skip(1);
    while let Some(argument) = args.next() {
        if let Some(value) = argument.strip_prefix("--url=") {
            url = value.to_string();
        } else if let Some(value) = argument.strip_prefix("--token=") {
            token = value.to_string();
        } else if let Some(value) = argument.strip_prefix("--tab=") {
            first_tab = value.parse::<usize>().unwrap_or(0);
        }
    }

    let shell = Shell::new()?;
    shell.set_tabs(slint::ModelRc::new(slint::VecModel::from(vec![
        "Status".into(),
        "Connections".into(),
        "Permissions".into(),
        "Tasks".into(),
        "Execution Log".into(),
        "Internet Access".into(),
        "Chat".into(),
        "Pairing & Access".into(),
    ])));

    // What the bridge says about itself, or the sentence saying why it could not be asked. A window that shows
    // nothing when the bridge is down is a window that looks broken; this one says which it is. Every value below is
    // read from the field /admin/status actually returns, and a field the answer does not carry says so rather than
    // showing a dash or a guess.
    let mut cards: Vec<Card> = Vec::new();
    match admin_get(&url, "/admin/status", &token) {
        Ok(body) => {
            shell.set_pill("BRIDGE ONLINE".into());
            let listening = field(&body, "listeningOn").unwrap_or_default();
            let endpoint = field(&body, "mcpEndpoint").unwrap_or_default();
            shell.set_endpoint(if endpoint.is_empty() { format!("{}", url) } else { endpoint.clone() }.into());
            cards.push(Card {
                label: "ENDPOINT".into(),
                value: if listening.is_empty() { url.clone() } else { listening }.into(),
                detail: if endpoint.is_empty() {
                    "the bridge did not report its MCP endpoint".into()
                } else {
                    endpoint.into()
                },
            });
            cards.push(Card {
                label: "TRANSPORT".into(),
                value: match flag(&body, "httpsEnabled") {
                    Some(true) => "https".into(),
                    Some(false) => "http".into(),
                    None => "not reported".into(),
                },
                detail: match flag(&body, "httpsEnabled") {
                    Some(true) => "the certificate is this bridge's own, made on this machine",
                    Some(false) => "plain http on loopback only: nothing outside this machine can reach it",
                    None => "the bridge did not report whether it serves https",
                }.into(),
            });
            cards.push(Card {
                label: "AUTH".into(),
                value: match flag(&body, "oauthEnabled") {
                    Some(true) => "oauth for clients + dashboard token".into(),
                    Some(false) => "dashboard token only".into(),
                    None => "not reported".into(),
                },
                detail: match field(&body, "activeProfile") {
                    Some(profile) => format!("permission profile: {}", profile),
                    None => "the bridge did not report the permission profile".into(),
                }.into(),
            });
            cards.push(Card {
                label: "TOOLS".into(),
                value: match number(&body, "toolsTotal") {
                    Some(total) => format!("{}", total).into(),
                    None => "not reported".into(),
                },
                detail: "tools this bridge can call, across every door".into(),
            });
            cards.push(Card {
                label: "TASKS".into(),
                value: match (number(&body, "tasksRunning"), number(&body, "tasksPending")) {
                    (Some(running), Some(pending)) => format!("{} running, {} waiting", running, pending).into(),
                    _ => "not reported".into(),
                },
                detail: "tasks the bridge is running or has queued".into(),
            });
            cards.push(Card {
                label: "CONNECTIONS".into(),
                value: match number(&body, "connectionsActive") {
                    Some(active) => format!("{}", active).into(),
                    None => "not reported".into(),
                },
                detail: match field(&body, "bridgeVersion") {
                    Some(version) => format!("this bridge is version {}", version),
                    None => "the bridge did not report its version".into(),
                }.into(),
            });
        }
        Err(refusal) => {
            shell.set_pill("BRIDGE NOT ANSWERING".into());
            cards.push(Card { label: "ENDPOINT".into(), value: url.clone().into(), detail: refusal.clone().into() });
        }
    }
    let mut per_tab: Vec<(String, Vec<Card>)> = Vec::new();
    // In the strip's own order: Status, Connections, Permissions, Tasks, Execution Log, Internet Access, Chat,
    // Pairing & Access. A click hands back the strip's index, so this vector and the strip must not drift apart.
    per_tab.push(("RUNNING NOW".to_string(), cards));

    // Connections: what has talked to this bridge, newest first.
    per_tab.push(("CONNECTIONS".to_string(), match admin_get(&url, "/admin/connections?limit=50", &token) {
        Ok(body) => {
            let rows = objects(&body);
            let newest = rows.first().map(|row| {
                format!("newest: {} {} from {}",
                    field(row, "kind").unwrap_or_else(|| "?".into()),
                    field(row, "outcome").unwrap_or_else(|| "?".into()),
                    field(row, "clientName").or_else(|| field(row, "clientId")).unwrap_or_else(|| "an unnamed client".into()))
            }).unwrap_or_else(|| "nothing has connected yet".to_string());
            vec![Card {
                label: "CONNECTIONS".into(),
                value: format!("{} in the last 50", rows.len()).into(),
                detail: newest.into(),
            }]
        }
        Err(refusal) => vec![Card { label: "CONNECTIONS".into(), value: "not reported".into(), detail: refusal.into() }],
    }));

    // Permissions: the profile's own table of tools, one card per tool, because a count answers "how many" and the
    // question this tab is for is "which ones". The summary comes first, then the tools in the order the bridge
    // lists them, then a card that says how many are not on the screen - a list that silently stops is a list that
    // lies about being complete.
    per_tab.push(("PERMISSIONS".to_string(), match admin_get(&url, "/admin/permissions", &token) {
        Ok(body) => {
            let rows = objects(&body);
            let allowed = rows.iter().filter(|row| field(row, "allowed").as_deref() == Some("true")).count();
            let profile = rows.first().and_then(|row| field(row, "profileName")).unwrap_or_else(|| "unreported".into());
            let mut cards = vec![Card {
                label: "PERMISSION PROFILE".into(),
                value: profile.into(),
                detail: format!("{} allowed of {} tools in this profile", allowed, rows.len()).into(),
            }];
            for row in rows.iter().take(SHOWN_PERMISSIONS) {
                let name = field(row, "toolName").unwrap_or_else(|| "a tool the bridge no longer has".into());
                let category = field(row, "category").unwrap_or_else(|| "?".into());
                let permitted = field(row, "allowed").as_deref() == Some("true");
                let elevation = field(row, "requiresElevation").as_deref() == Some("true");
                cards.push(Card {
                    label: category.to_uppercase().into(),
                    value: name.into(),
                    detail: match (permitted, elevation) {
                        (true, true) => "allowed, and it needs elevation".into(),
                        (true, false) => "allowed".into(),
                        (false, _) => "not allowed in this profile".into(),
                    },
                });
            }
            if rows.len() > SHOWN_PERMISSIONS {
                cards.push(Card {
                    label: "NOT ON THIS SCREEN".into(),
                    value: format!("{} more tools", rows.len() - SHOWN_PERMISSIONS).into(),
                    detail: "the window shows the first ones; /admin/permissions has the whole list".into(),
                });
            }
            cards
        }
        Err(refusal) => vec![Card { label: "PERMISSIONS".into(), value: "not reported".into(), detail: refusal.into() }],
    }));

    // Tasks: what the bridge ran, and what state it is in. A count with no newest row makes the reader open
    // something else to find out what the bridge is doing.
    per_tab.push(("TASKS".to_string(), match admin_get(&url, "/admin/tasks?limit=50", &token) {
        Ok(body) => {
            let rows = objects(&body);
            let running = rows.iter().filter(|row| field(row, "state").as_deref() == Some("running")).count();
            let newest = rows.first().map(|row| {
                format!("newest: {} is {}",
                    field(row, "toolName").unwrap_or_else(|| "a tool".into()),
                    field(row, "state").unwrap_or_else(|| "in an unreported state".into()))
            }).unwrap_or_else(|| "no task has run yet".to_string());
            vec![Card {
                label: "TASKS".into(),
                value: format!("{} recorded, {} running", rows.len(), running).into(),
                detail: newest.into(),
            }]
        }
        Err(refusal) => vec![Card { label: "TASKS".into(), value: "not reported".into(), detail: refusal.into() }],
    }));

    // Execution log: what the bridge did, newest first, and the newest row in words.
    per_tab.push(("EXECUTION LOG".to_string(), match admin_get(&url, "/admin/log?limit=50", &token) {
        Ok(body) => {
            let rows = objects(&body);
            let newest = rows.first().map(|row| {
                format!("newest: {} {} {}",
                    field(row, "actor").unwrap_or_else(|| "?".into()),
                    field(row, "action").unwrap_or_else(|| "?".into()),
                    field(row, "decision").unwrap_or_else(|| "".into())).trim_end().to_string()
            }).unwrap_or_else(|| "the journal is empty".to_string());
            vec![Card {
                label: "EXECUTION LOG".into(),
                value: format!("{} in the last 50", rows.len()).into(),
                detail: newest.into(),
            }]
        }
        Err(refusal) => vec![Card { label: "EXECUTION LOG".into(), value: "not reported".into(), detail: refusal.into() }],
    }));

    // Internet access: what this bridge serves, and whether anything of it is reachable from outside.
    per_tab.push(("INTERNET ACCESS".to_string(), match admin_get(&url, "/admin/status", &token) {
        Ok(body) => {
            let public = field(&body, "publicAddress");
            vec![Card {
                label: "LISTENING".into(),
                value: match flag(&body, "httpsEnabled") {
                    Some(true) => "https on loopback".into(),
                    Some(false) => "http on loopback".into(),
                    None => "not reported".into(),
                },
                detail: field(&body, "listeningOn").unwrap_or_else(|| "the bridge did not report where it listens".into()).into(),
            },
            Card {
                label: "PUBLIC ADDRESS".into(),
                value: public.clone().unwrap_or_else(|| "none".into()).into(),
                detail: match public {
                    Some(_) => "a public address is reported by this bridge".into(),
                    None => "nothing of this bridge is published: only this machine can reach it".into(),
                },
            }]
        }
        Err(refusal) => vec![Card { label: "INTERNET ACCESS".into(), value: "not reported".into(), detail: refusal.into() }],
    }));

    // Chat: the conversation the bridge keeps with the person. The answer is one object holding a messages list, and
    // this window reads the object's own fields rather than guessing at a nested array it has no reader for yet.
    per_tab.push(("CHAT".to_string(), match admin_get(&url, "/admin/chat?limit=50", &token) {
        Ok(body) => {
            if let Some(refusal) = field(&body, "error") {
                vec![Card { label: "CHAT".into(), value: "not readable".into(), detail: refusal.into() }]
            } else {
                let messages = array_after(&body, "messages").map(|list| objects(&list)).unwrap_or_default();
                let unread = number(&body, "unread");
                let newest = messages.first().map(|row| {
                    let text = field(row, "text").unwrap_or_default();
                    let shown: String = text.chars().take(60).collect();
                    format!("newest from {}: {}", field(row, "author").unwrap_or_else(|| "?".into()), shown)
                }).unwrap_or_else(|| "no message yet".to_string());
                vec![Card {
                    label: "CHAT".into(),
                    value: match unread {
                        Some(count) => format!("{} messages, {} unread", messages.len(), count).into(),
                        None => format!("{} messages", messages.len()).into(),
                    },
                    detail: newest.into(),
                }]
            }
        }
        Err(refusal) => vec![Card { label: "CHAT".into(), value: "not reported".into(), detail: refusal.into() }],
    }));

    // Pairing and access: who may act through this bridge.
    per_tab.push(("PAIRING & ACCESS".to_string(), match admin_get(&url, "/admin/clients", &token) {
        Ok(body) => {
            let rows = array_after(&body, "clients").map(|list| objects(&list)).unwrap_or_default();
            let newest = rows.first().map(|row| {
                format!("newest: {}", field(row, "name").or_else(|| field(row, "id"))
                    .unwrap_or_else(|| "an unnamed client".into()))
            }).unwrap_or_else(|| "no client has been paired".to_string());
            vec![Card {
                label: "CLIENTS".into(),
                value: format!("{} paired", rows.len()).into(),
                detail: newest.into(),
            }]
        }
        Err(refusal) => vec![Card { label: "PAIRING & ACCESS".into(), value: "not reported".into(), detail: refusal.into() }],
    }));

    let opening = per_tab.get(first_tab).map(|_| first_tab).unwrap_or(0);
    shell.set_current(opening as i32);
    shell.set_section(per_tab[opening].0.clone().into());
    split_columns(&shell, &per_tab[opening].1);

    let weak = shell.as_weak();
    let per_tab = std::rc::Rc::new(per_tab);
    shell.on_pick(move |index| {
        let Some(shell) = weak.upgrade() else { return };
        let Some((section, cards)) = per_tab.get(index as usize) else { return };
        shell.set_current(index);
        shell.set_section(section.clone().into());
        split_columns(&shell, cards);
    });
    shell.run()
}
