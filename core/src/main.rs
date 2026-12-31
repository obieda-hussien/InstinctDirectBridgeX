//! The Rust core of Instinct Direct Bridge X.
//!
//! This is the process that is meant to own the tool registry, the auth, the confirmation gate and the audit journal,
//! serving the same MCP and HTTP surfaces as the .NET host so an agent cannot tell which core it is talking to.
//!
//! It starts with one door and one tool. The door is the HTTP surface the host already speaks - a health line, the
//! registry, and a call route - and the tool is `bridge.status`, which is the first in the order the port follows:
//! status, filesystem, shell, process, browser, chat. Anything not yet in this core answers `not in this core` rather
//! than an empty success, because the split has to be visible to the caller: a tool that silently does nothing is
//! worse than one that says where it lives.

use bridge_core::{journal::Journal, json, registry, status};
use std::io::{Read, Write};
use std::net::{TcpListener, TcpStream};

/// The door's token. The core refuses to start without one: a loopback listener with no token is a door any process on
/// the machine can walk through, and "it is only localhost" is how that becomes a habit.
fn token() -> String {
    std::env::var("BRIDGE_CORE_TOKEN").unwrap_or_default()
}

fn main() {
    let token = token();
    if token.trim().is_empty() {
        eprintln!("bridge-core: BRIDGE_CORE_TOKEN is not set. The core will not serve a door without a token.");
        std::process::exit(2);
    }
    let port: u16 = std::env::var("BRIDGE_CORE_PORT").ok().and_then(|p| p.parse().ok()).unwrap_or(8799);
    let address = format!("127.0.0.1:{}", port);
    let listener = match TcpListener::bind(&address) {
        Ok(listener) => listener,
        Err(error) => {
            eprintln!("bridge-core: cannot listen on {}: {}", address, error);
            std::process::exit(1);
        }
    };
    let data = std::env::var("BRIDGE_CORE_DATA").unwrap_or_else(|_| "core-data".to_string());
    let journal = match Journal::open(std::path::Path::new(&data).join("audit.jsonl")) {
        Ok(journal) => journal,
        Err(error) => {
            eprintln!("bridge-core: cannot open the journal in {}: {}", data, error);
            std::process::exit(1);
        }
    };
    println!(
        "bridge-core: listening on http://{} with {} tool(s), journal {} entries at {}",
        address,
        registry::Tool::all().len(),
        journal.len(),
        journal.path().display()
    );
    let journal = std::sync::Arc::new(std::sync::Mutex::new(journal));

    for stream in listener.incoming() {
        match stream {
            Ok(stream) => {
                let token = token.clone();
                let journal = std::sync::Arc::clone(&journal);
                std::thread::spawn(move || {
                    if let Err(error) = handle(stream, &token, &journal) {
                        eprintln!("bridge-core: {}", error);
                    }
                });
            }
            Err(error) => eprintln!("bridge-core: {}", error),
        }
    }
}

fn handle(mut stream: TcpStream, token: &str, journal: &std::sync::Arc<std::sync::Mutex<Journal>>) -> std::io::Result<()> {
    stream.set_read_timeout(Some(std::time::Duration::from_secs(5)))?;
    let mut buffer = [0u8; 8192];
    let read = stream.read(&mut buffer)?;
    let request = String::from_utf8_lossy(&buffer[..read]).to_string();

    let mut lines = request.lines();
    let head = lines.next().unwrap_or_default();
    let mut parts = head.split_whitespace();
    let method = parts.next().unwrap_or_default();
    let path = parts.next().unwrap_or_default();

    let mut header_token = String::new();
    let mut content_length = 0usize;
    for line in lines {
        if line.is_empty() {
            break;
        }
        if let Some((name, value)) = line.split_once(':') {
            let name = name.trim().to_ascii_lowercase();
            if name == "x-bridge-core-token" {
                header_token = value.trim().to_string();
            }
            if name == "content-length" {
                content_length = value.trim().parse().unwrap_or(0);
            }
        }
    }

    // The body follows the blank line. A call is small; anything larger is not a call this door serves.
    let body = request.split_once("\r\n\r\n").map(|(_, body)| body.to_string()).unwrap_or_default();
    let body = if body.len() >= content_length { body } else { body };

    if header_token != token {
        return reply(&mut stream, 401, "{\"error\":\"the core token is missing or wrong\"}");
    }

    match (method, path) {
        ("GET", "/core/health") => reply(&mut stream, 200, &status::health()),
        ("GET", "/core/tools") => reply(&mut stream, 200, &registry::Tool::as_json()),
        ("POST", "/core/tools/call") => {
            let tool = json::field(&body, "tool").unwrap_or_default();
            record(journal, &tool, if registry::Tool::find(&tool).is_some() { "allowed" } else { "not-in-this-core" });
            match registry::Tool::find(&tool) {
                None => reply(&mut stream, 404, &format!(
                    "{{\"error\":\"not in this core\",\"tool\":{}}}", json::quote(&tool))),
                Some(_) => match tool.as_str() {
                    "bridge.status" => reply(&mut stream, 200, &status::call()),
                    other => reply(&mut stream, 501, &format!(
                        "{{\"error\":\"registered but not implemented\",\"tool\":{}}}", json::quote(other))),
                },
            }
        }
        _ => reply(&mut stream, 404, "{\"error\":\"no such route\"}"),
    }
}

fn reply(stream: &mut TcpStream, code: u16, body: &str) -> std::io::Result<()> {
    let reason = match code {
        200 => "OK",
        401 => "Unauthorized",
        404 => "Not Found",
        501 => "Not Implemented",
        _ => "OK",
    };
    let head = format!(
        "HTTP/1.1 {} {}\r\nContent-Type: application/json; charset=utf-8\r\nContent-Length: {}\r\nConnection: close\r\n\r\n",
        code,
        reason,
        body.len()
    );
    stream.write_all(head.as_bytes())?;
    stream.write_all(body.as_bytes())?;
    stream.flush()
}

/// One journal line per call. The entry says which tool, what the core decided, and nothing about the arguments: an audit
/// line that quotes what an agent was doing becomes a copy of the owner's data in a second place.
fn record(journal: &std::sync::Arc<std::sync::Mutex<Journal>>, tool: &str, decision: &str) {
    let at = std::time::SystemTime::now()
        .duration_since(std::time::UNIX_EPOCH)
        .map(|d| d.as_secs())
        .unwrap_or(0);
    if let Ok(mut journal) = journal.lock() {
        if let Err(error) = journal.append(&format!("{}", at), "core", "tools/call", decision, tool, "") {
            eprintln!("bridge-core: the journal could not be written: {}", error);
        }
    }
}
