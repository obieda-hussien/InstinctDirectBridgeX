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
/// How a tab is laid out. The rule is what the tab's value is made of: a tab whose value is prose - the journal, a
/// task and the error that stopped it - is one full-width column, because prose in a two-column grid is either cut
/// short or read out of order. A tab whose value is values stays the grid, where scanning is what a person does.
#[derive(Clone, Copy)]
enum Layout {
    Grid,
    /// One column: the height of a row and the height of the note inside it, both in pixels.
    Rows { row: i32, note: i32 },
}

fn split_columns(shell: &Shell, cards: &[Card], layout: Layout) {
    let wide = matches!(layout, Layout::Rows { .. });
    shell.set_wide(wide);
    shell.set_grid(!wide);
    if let Layout::Rows { row, note } = layout {
        shell.set_wide_cards(slint::ModelRc::new(slint::VecModel::from(cards.to_vec())));
        shell.set_row_height(row as f32);
        shell.set_note_height(note as f32);
        // The stride is the row plus the 10px gap between rows, and the scroll range is arithmetic over both.
        shell.set_row_stride(row + 10);
        shell.set_rows(cards.len() as i32);
        return;
    }
    let mut left: Vec<Card> = Vec::new();
    let mut right: Vec<Card> = Vec::new();
    for (index, card) in cards.iter().enumerate() {
        if index % 2 == 0 { left.push(card.clone()); } else { right.push(card.clone()); }
    }
    shell.set_cards_left(slint::ModelRc::new(slint::VecModel::from(left)));
    shell.set_cards_right(slint::ModelRc::new(slint::VecModel::from(right)));
    shell.set_cards(slint::ModelRc::new(slint::VecModel::from(cards.to_vec())));
    shell.set_row_stride(106);
    // The window needs the number of rows to know how far it can scroll, and a card is a fixed 96px plus a 10px gap.
    shell.set_rows(((cards.len() + 1) / 2) as i32);
}

/// The wall clock as UTC HH:MM:SS, for the line that says when the numbers on screen were read. UTC because a bare
/// time in a window that talks to a local server is a time a person has to guess the zone of.
fn clock() -> String {
    let now = std::time::SystemTime::now()
        .duration_since(std::time::UNIX_EPOCH)
        .unwrap_or_default()
        .as_secs();
    let seconds = now % 86_400;
    format!("{:02}:{:02}:{:02} UTC", seconds / 3600, (seconds % 3600) / 60, seconds % 60)
}

/// An ISO timestamp cut to `YYYY-MM-DD HH:MM`, which is what fits on a card and is how a person reads a pairing date.
/// The date is kept because two clients paired on the same day differ by nothing else a card can show.
fn when(iso: &str) -> String {
    let cut: String = iso.chars().take(16).collect();
    cut.replace('T', " ")
}

/// Every tab's cards, read from the bridge in one pass. It takes no window, so the reading can happen on a thread of
/// its own and a slow route makes the numbers late instead of freezing the window. The flag says whether the bridge
/// answered at all, and the string is the endpoint line the header shows.
fn snapshot(url: &str, token: &str) -> (Vec<(String, Vec<Card>, Layout)>, bool, String) {
    let url = url.to_string();
    let token = token.to_string();
    let mut online = true;
    let mut endpoint_line = String::new();

    // What the bridge says about itself, or the sentence saying why it could not be asked. A window that shows
    // nothing when the bridge is down is a window that looks broken; this one says which it is. Every value below is
    // read from the field /admin/status actually returns, and a field the answer does not carry says so rather than
    // showing a dash or a guess.
    let mut cards: Vec<Card> = Vec::new();
    match admin_get(&url, "/admin/status", &token) {
        Ok(body) => {
            let listening = field(&body, "listeningOn").unwrap_or_default();
            let endpoint = field(&body, "mcpEndpoint").unwrap_or_default();
            endpoint_line = if endpoint.is_empty() { url.clone() } else { endpoint.clone() };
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
            online = false;
            endpoint_line = url.clone();
            cards.push(Card { label: "ENDPOINT".into(), value: url.clone().into(), detail: refusal.clone().into() });
        }
    }
    let mut per_tab: Vec<(String, Vec<Card>, Layout)> = Vec::new();
    // In the strip's own order: Status, Connections, Permissions, Tasks, Execution Log, Internet Access, Chat,
    // Pairing & Access. A click hands back the strip's index, so this vector and the strip must not drift apart.
    per_tab.push(("RUNNING NOW".to_string(), cards, Layout::Grid));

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
    }, Layout::Grid));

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
            for row in rows.iter() {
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
            cards
        }
        Err(refusal) => vec![Card { label: "PERMISSIONS".into(), value: "not reported".into(), detail: refusal.into() }],
    }, Layout::Grid));

    // Tasks: every task the bridge knows about, newest first, one full-width row each. A task's useful text is the
    // error that stopped it, and an error cut to one line in a card is a failure nobody can diagnose - so this tab is
    // a column like the journal, with a taller row to give the error four lines before it elides.
    per_tab.push(("TASKS".to_string(), match admin_get(&url, "/admin/tasks?limit=50", &token) {
        Ok(body) => {
            let rows = objects(&body);
            let count = |state: &str| rows.iter().filter(|row| field(row, "state").as_deref() == Some(state)).count();
            let running = count("running");
            let failed = count("failed");
            let done = count("done") + count("completed");
            let pending = count("pending") + count("queued");
            let mut cards: Vec<Card> = vec![Card {
                label: "TASKS".into(),
                value: format!("{} tasks", rows.len()).into(),
                detail: if rows.is_empty() {
                    "the bridge has not recorded a task yet".to_string()
                } else {
                    format!("{} running, {} pending, {} failed, {} done", running, pending, failed, done)
                }.into(),
            }];
            for row in &rows {
                let state = field(row, "state").unwrap_or_else(|| "unreported".into());
                let tool = field(row, "toolName").unwrap_or_else(|| "a tool".into());
                let at = field(row, "createdAt")
                    .or_else(|| field(row, "updatedAt"))
                    .map(|stamp| when(&stamp))
                    .unwrap_or_else(|| "--".into());
                // The error is the reason, so it goes on the row in full and the attempts line follows it. A task
                // that has not failed says how many tries it has had instead, which is the same question asked of a
                // task that is still going.
                let error = field(row, "error").filter(|text| !text.is_empty() && text != "null");
                let attempts = match (number(row, "attempts"), number(row, "maxAttempts")) {
                    (Some(tries), Some(max)) => format!("attempt {} of {}", tries, max),
                    (Some(tries), None) => format!("attempt {}", tries),
                    _ => "no attempt recorded".to_string(),
                };
                let note = match error {
                    Some(error) => format!("{} - {}", error, attempts),
                    None => attempts,
                };
                cards.push(Card {
                    label: format!("{}  {}", at, state).into(),
                    value: tool.into(),
                    detail: note.into(),
                });
            }
            cards
        }
        Err(refusal) => vec![Card { label: "TASKS".into(), value: "not reported".into(), detail: refusal.into() }],
    }, Layout::Rows { row: 132, note: 60 }));

    // Execution log: the rows the bridge keeps, newest first, as a list a person can read down rather than a count.
    // The endpoint returns a plain array of the newest `limit` rows and no total, so the first card says which of the
    // two things this is: everything the journal holds, or the newest fifty of something longer.
    per_tab.push(("EXECUTION LOG".to_string(), match admin_get(&url, "/admin/log?limit=50", &token) {
        Ok(body) => {
            let rows = objects(&body);
            let mut cards: Vec<Card> = Vec::new();
            // How much this is a tail of, when the bridge will say. A bridge that does not report a total falls back
            // to the two sentences, which are still true: what was asked for came back whole, or it did not.
            let total = admin_get(&url, "/admin/log/total", &token)
                .ok()
                .and_then(|body| number(&body, "total"));
            let (value, showing) = match total {
                Some(total) if rows.is_empty() => (
                    "nothing yet".to_string(),
                    "the journal is empty: the bridge has not recorded anything yet".to_string(),
                ),
                Some(total) if (rows.len() as u64) < total => (
                    format!("{} of {}", rows.len(), total),
                    format!("showing the newest {} of the {} rows this journal holds", rows.len(), total),
                ),
                Some(total) => (
                    format!("{} of {}", rows.len(), total),
                    format!("showing all {} rows this journal holds", total),
                ),
                None if rows.is_empty() => (
                    "nothing yet".to_string(),
                    "the journal is empty: the bridge has not recorded anything yet".to_string(),
                ),
                None if rows.len() >= 50 => (
                    format!("{} rows", rows.len()),
                    format!("the newest {} rows; the journal may hold older ones", rows.len()),
                ),
                None => (
                    format!("{} rows", rows.len()),
                    format!("all {} rows the journal holds", rows.len()),
                ),
            };
            cards.push(Card {
                label: "WHAT THIS LIST IS".into(),
                value: value.into(),
                detail: showing.into(),
            });
            for row in &rows {
                // The time as the bridge wrote it, without the date: a journal read down a screen is read by time,
                // and the date is the same for every row in almost every case.
                let at = field(row, "ts")
                    .map(|ts| ts.get(11..19).unwrap_or(ts.as_str()).to_string())
                    .unwrap_or_else(|| "--:--:--".into());
                let actor = field(row, "actor").unwrap_or_else(|| "?".into());
                let action = field(row, "action").unwrap_or_else(|| "?".into());
                let tool = field(row, "toolName").filter(|name| !name.is_empty()).unwrap_or_else(|| action.clone());
                let mut note = field(row, "decision").unwrap_or_default();
                let detail = field(row, "detail").unwrap_or_default();
                if !detail.is_empty() {
                    if !note.is_empty() { note.push_str(" - "); }
                    note.push_str(&detail);
                }
                cards.push(Card {
                    label: format!("{}  {}", at, actor).into(),
                    value: tool.into(),
                    detail: note.into(),
                });
            }
            cards
        }
        Err(refusal) => vec![Card { label: "EXECUTION LOG".into(), value: "not reported".into(), detail: refusal.into() }],
    }, Layout::Rows { row: 94, note: 30 }));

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
    }, Layout::Grid));

    // Chat: the conversation itself, newest first, one full-width row per message. The message is prose, so it gets a
    // column like the journal and the tasks: the author above it in bold, the words underneath and wrapped, and the
    // time in small type beside the author. A chat read as a count and a clipped first line is not a conversation.
    per_tab.push(("CHAT".to_string(), match admin_get(&url, "/admin/chat?limit=50", &token) {
        Ok(body) => {
            if let Some(refusal) = field(&body, "error") {
                vec![Card { label: "CHAT".into(), value: "not readable".into(), detail: refusal.into() }]
            } else {
                let messages = array_after(&body, "messages").map(|list| objects(&list)).unwrap_or_default();
                let unread = number(&body, "unread");
                let thread = field(&body, "thread").unwrap_or_else(|| "default".into());
                let mut cards: Vec<Card> = vec![Card {
                    label: "CONVERSATION".into(),
                    value: match unread {
                        Some(count) => format!("{} messages, {} unread", messages.len(), count).into(),
                        None => format!("{} messages", messages.len()).into(),
                    },
                    detail: if messages.is_empty() {
                        format!("nothing has been said in the {} thread yet", thread)
                    } else {
                        format!("the {} thread, newest first", thread)
                    }.into(),
                }];
                for row in &messages {
                    let author = field(row, "author").unwrap_or_else(|| "?".into());
                    let at = field(row, "at").map(|stamp| when(&stamp)).unwrap_or_else(|| "--".into());
                    let text = field(row, "text").unwrap_or_default();
                    let attached = array_after(row, "attachments").map(|list| objects(&list).len()).unwrap_or(0);
                    let note = if attached == 0 {
                        text
                    } else {
                        format!("{} [{} attachment{}]", text, attached, if attached == 1 { "" } else { "s" })
                    };
                    cards.push(Card {
                        label: at.into(),
                        value: author.into(),
                        detail: note.into(),
                    });
                }
                cards
            }
        }
        Err(refusal) => vec![Card { label: "CHAT".into(), value: "not reported".into(), detail: refusal.into() }],
    }, Layout::Rows { row: 112, note: 60 }));

    // Pairing and access: every client that may act through this bridge, one card each. A count says how many there
    // are; the list says which, and which of them is still holding a live token - and that is the question a person
    // opens this tab with.
    per_tab.push(("PAIRING & ACCESS".to_string(), match admin_get(&url, "/admin/clients", &token) {
        Ok(body) => {
            let rows = array_after(&body, "clients").map(|list| objects(&list)).unwrap_or_default();
            let revoked = rows.iter().filter(|row| field(row, "revoked").as_deref() == Some("true")).count();
            let live: u64 = rows.iter().filter_map(|row| number(row, "liveTokens")).sum();
            let summary = if rows.is_empty() {
                "no client has been paired: nothing can act through this bridge yet".to_string()
            } else {
                format!("{} live tokens, {} revoked", live, revoked)
            };
            let mut cards: Vec<Card> = vec![Card {
                label: "PAIRED CLIENTS".into(),
                value: format!("{} clients", rows.len()).into(),
                detail: summary.into(),
            }];
            for row in &rows {
                let name = field(row, "name")
                    .filter(|name| !name.is_empty())
                    .or_else(|| field(row, "id"))
                    .unwrap_or_else(|| "an unnamed client".into());
                let kind = field(row, "kind").unwrap_or_else(|| "client".into());
                let is_revoked = field(row, "revoked").as_deref() == Some("true");
                let note = if is_revoked {
                    match field(row, "revokedAt").filter(|at| at != "null" && !at.is_empty()) {
                        Some(at) => format!("revoked {}", when(&at)),
                        None => "revoked".to_string(),
                    }
                } else {
                    let tokens = number(row, "liveTokens").unwrap_or(0);
                    match field(row, "lastSeenAt").filter(|at| at != "null" && !at.is_empty()) {
                        Some(at) => format!("{} live tokens, last seen {}", tokens, when(&at)),
                        None => format!("{} live tokens, never seen", tokens),
                    }
                };
                cards.push(Card {
                    label: format!("{} - {}", kind, if is_revoked { "revoked" } else { "active" }).into(),
                    value: name.into(),
                    detail: note.into(),
                });
            }
            cards
        }
        Err(refusal) => vec![Card { label: "PAIRING & ACCESS".into(), value: "not reported".into(), detail: refusal.into() }],
    }, Layout::Grid));

    (per_tab, online, endpoint_line)
}

/// One read of the bridge, on a thread of its own, applied to the window when it comes back. The timer and the
/// refresh control both come through here, so pressing refresh does exactly what the timer would have done. One read
/// at a time: a request that arrives while one is still out is dropped rather than queued behind a slow route.
fn start_read(
    weak: slint::Weak<Shell>,
    shared: std::sync::Arc<std::sync::Mutex<Vec<(String, Vec<Card>, Layout)>>>,
    front: std::sync::Arc<std::sync::atomic::AtomicUsize>,
    busy: std::sync::Arc<std::sync::atomic::AtomicBool>,
    good: std::sync::Arc<std::sync::Mutex<String>>,
    read_url: String,
    read_token: String,
) {
    if busy.swap(true, std::sync::atomic::Ordering::SeqCst) {
        return;
    }
    std::thread::spawn(move || {
        let (fresh, online, endpoint) = snapshot(&read_url, &read_token);
        let stamp = clock();
        let index = front.load(std::sync::atomic::Ordering::SeqCst);
        let _ = slint::invoke_from_event_loop(move || {
            busy.store(false, std::sync::atomic::Ordering::SeqCst);
            let Some(shell) = weak.upgrade() else { return };
            // A failed read keeps the cards the window already has. Swapping in the failure would throw away the
            // last good numbers to say it could not get new ones, which is the wrong trade: the old numbers are
            // still the best answer, and the line at the bottom says how old they are.
            if online {
                if let Ok(mut kept) = good.lock() {
                    *kept = stamp.clone();
                }
                if let Ok(mut tabs) = shared.lock() {
                    *tabs = fresh;
                    if let Some((section, cards, wide)) = tabs.get(index) {
                        shell.set_section(section.clone().into());
                        split_columns(&shell, cards, *wide);
                    }
                }
                shell.set_endpoint(endpoint.into());
            }
            shell.set_pill(if online { "BRIDGE ONLINE".into() } else { "BRIDGE NOT ANSWERING".into() });
            shell.set_read_at(if online {
                format!("read at {}", stamp)
            } else {
                let since = good.lock().map(|kept| kept.clone()).unwrap_or_else(|_| "an earlier read".into());
                format!("the bridge could not be reached at {} - these are the numbers from {}", stamp, since)
            }.into());
        });
    });
}

/// The same read, as a callback that can be handed to a control. Each call clones the shared handles, so the timer
/// and the refresh control are two independent callbacks over one read path.
fn reader(
    weak: slint::Weak<Shell>,
    shared: std::sync::Arc<std::sync::Mutex<Vec<(String, Vec<Card>, Layout)>>>,
    front: std::sync::Arc<std::sync::atomic::AtomicUsize>,
    busy: std::sync::Arc<std::sync::atomic::AtomicBool>,
    good: std::sync::Arc<std::sync::Mutex<String>>,
    read_url: String,
    read_token: String,
) -> impl Fn() {
    move || {
        start_read(
            weak.clone(),
            std::sync::Arc::clone(&shared),
            std::sync::Arc::clone(&front),
            std::sync::Arc::clone(&busy),
            std::sync::Arc::clone(&good),
            read_url.clone(),
            read_token.clone(),
        )
    }
}

fn main() -> Result<(), slint::PlatformError> {
    let mut url = "http://127.0.0.1:8787".to_string();
    let mut token = std::env::var("BRIDGE_ADMIN_TOKEN").unwrap_or_default();
    // Which tab to show first. Only a capture needs it: the runner photographs each tab in turn, and clicking a tab
    // in a photograph is not a thing a test can do.
    let mut first_tab = 0usize;
    let mut scroll_end = false;
    // How often the window reads the bridge again on its own. Fifteen seconds is short enough that a task starting
    // shows up while a person is still looking at the tab, and long enough that an idle window is not a busy one.
    let mut refresh_seconds = 15u64;
    let mut args = std::env::args().skip(1);
    while let Some(argument) = args.next() {
        if let Some(value) = argument.strip_prefix("--url=") {
            url = value.to_string();
        } else if let Some(value) = argument.strip_prefix("--token=") {
            token = value.to_string();
        } else if let Some(value) = argument.strip_prefix("--tab=") {
            first_tab = value.parse::<usize>().unwrap_or(0);
        } else if let Some(value) = argument.strip_prefix("--scroll=") {
            scroll_end = value.eq_ignore_ascii_case("end");
        } else if let Some(value) = argument.strip_prefix("--refresh=") {
            refresh_seconds = value.parse::<u64>().unwrap_or(15).max(1);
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

    // The first read happens before the window is shown, so it opens with numbers rather than an empty pane.
    let (mut per_tab, online, endpoint_line) = snapshot(&url, &token);
    shell.set_pill(if online { "BRIDGE ONLINE".into() } else { "BRIDGE NOT ANSWERING".into() });
    shell.set_endpoint(endpoint_line.into());
    let opening = per_tab.get(first_tab).map(|_| first_tab).unwrap_or(0);
    shell.set_current(opening as i32);
    shell.set_scroll_end(scroll_end);
    shell.set_section(per_tab[opening].0.clone().into());
    split_columns(&shell, &per_tab[opening].1, per_tab[opening].2);

    shell.set_read_at(format!("read at {}", clock()).into());
    // Slint carries a duration as milliseconds.
    shell.set_refresh_every((refresh_seconds as i64) * 1000);

    // What the window shows, shared with the reading thread: the cards, which tab is in front, whether a read is
    // already out, and when the last read that worked happened. A second read while the first is still out would
    // queue behind a slow route and pile up, so a tick that arrives mid-read is dropped.
    let tabs = std::sync::Arc::new(std::sync::Mutex::new(per_tab));
    let current = std::sync::Arc::new(std::sync::atomic::AtomicUsize::new(opening));
    let reading = std::sync::Arc::new(std::sync::atomic::AtomicBool::new(false));
    let last_good = std::sync::Arc::new(std::sync::Mutex::new(clock()));

    let weak = shell.as_weak();
    let picked = std::sync::Arc::clone(&tabs);
    let picked_index = std::sync::Arc::clone(&current);
    shell.on_pick(move |index| {
        let Some(shell) = weak.upgrade() else { return };
        picked_index.store(index.max(0) as usize, std::sync::atomic::Ordering::SeqCst);
        let Ok(tabs) = picked.lock() else { return };
        let Some((section, cards, wide)) = tabs.get(index as usize) else { return };
        shell.set_current(index);
        shell.set_section(section.clone().into());
        split_columns(&shell, cards, *wide);
    });

    // The refresh. It reads on a thread of its own and hands the result back to the UI thread, so a route that takes
    // ten seconds makes the numbers late, never the window frozen.
    let tick = reader(
        shell.as_weak(),
        std::sync::Arc::clone(&tabs),
        std::sync::Arc::clone(&current),
        std::sync::Arc::clone(&reading),
        std::sync::Arc::clone(&last_good),
        url.clone(),
        token.clone(),
    );
    let refresh = reader(
        shell.as_weak(),
        std::sync::Arc::clone(&tabs),
        std::sync::Arc::clone(&current),
        std::sync::Arc::clone(&reading),
        std::sync::Arc::clone(&last_good),
        url.clone(),
        token.clone(),
    );
    shell.on_tick(tick);

    // The refresh control: a person who has just changed something should not have to wait out the timer. The footer
    // says a read is going out, so the press is answered at once even when the bridge is slow to answer.
    let label = shell.as_weak();
    shell.on_refresh_now(move || {
        if let Some(shell) = label.upgrade() {
            shell.set_read_at("reading the bridge...".into());
        }
        refresh();
    });
    shell.run()
}
