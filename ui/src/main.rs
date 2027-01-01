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

/// One field out of a JSON object, as a string. Enough for the four values this slice shows, and honest about what it
/// is: a reader for this window, not a JSON parser for the product.
fn field(body: &str, name: &str) -> Option<String> {
    let key = format!("\"{}\"", name);
    let start = body.find(&key)? + key.len();
    let rest = &body[start..];
    let colon = rest.find(':')? + 1;
    let rest = rest[colon..].trim_start();
    if let Some(rest) = rest.strip_prefix('"') {
        let end = rest.find('"')?;
        return Some(rest[..end].to_string());
    }
    let end = rest.find(|c: char| c == ',' || c == '}' || c == '\n').unwrap_or(rest.len());
    let value = rest[..end].trim().to_string();
    if value.is_empty() { None } else { Some(value) }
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
    // nothing when the bridge is down is a window that looks broken; this one says which it is.
    let mut cards: Vec<Card> = Vec::new();
    match admin_get(&url, "/admin/status", &token) {
        Ok(body) => {
            shell.set_pill("BRIDGE ONLINE".into());
            shell.set_endpoint(format!("MCP endpoint: {}/mcp", url).into());
            let port = field(&body, "port").unwrap_or_default();
            cards.push(Card {
                label: "ENDPOINT".into(),
                value: format!("{}:{}", url.trim_start_matches("http://"), port).into(),
                detail: "loopback only: nothing outside this machine can reach the admin API".into(),
            });
            cards.push(Card {
                label: "TRANSPORT".into(),
                value: field(&body, "https").map(|value| if value == "true" { "https".to_string() } else { "http".to_string() })
                    .unwrap_or_else(|| "unknown".to_string()).into(),
                detail: "the certificate is the bridge's own, made on this machine".into(),
            });
            cards.push(Card {
                label: "AUTH".into(),
                value: "oauth + dashboard token".into(),
                detail: field(&body, "version").unwrap_or_default().into(),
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
