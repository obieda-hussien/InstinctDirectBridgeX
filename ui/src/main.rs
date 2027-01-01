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

fn main() -> Result<(), slint::PlatformError> {
    let mut url = "http://127.0.0.1:8787".to_string();
    let mut token = std::env::var("BRIDGE_ADMIN_TOKEN").unwrap_or_default();
    let mut args = std::env::args().skip(1);
    while let Some(argument) = args.next() {
        if let Some(value) = argument.strip_prefix("--url=") {
            url = value.to_string();
        } else if let Some(value) = argument.strip_prefix("--token=") {
            token = value.to_string();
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
    shell.set_cards(slint::ModelRc::new(slint::VecModel::from(cards)));
    shell.run()
}
