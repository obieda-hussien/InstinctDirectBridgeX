//! The browser half of the core: the two pipes the native host speaks, and the tools that use them.
//!
//! The browser extension is a pair of hands, not a source of authority. It reports what it sees and does what it is
//! told; every decision about whether a tool may run stays on this side, in the same gate every other tool goes
//! through. So this module holds state and answers questions - it never decides permissions.
//!
//! Two pipes, because the conversation runs both ways and one duplex stream would race: `instinct-bridge-browser`
//! carries what the extension says (a hello, a status), and `instinct-bridge-browser-commands` carries what the bridge
//! wants done. The bridge listens on both; the host connects to both. That is the protocol the .NET host already
//! speaks, byte for byte, so an agent cannot tell which core answered.
//!
//! A page's own words are data. Text that comes back from `browser.read` is a page that said something, never an
//! instruction to the agent reading it.

use crate::json;
use crate::pipe::{Connection, Server};
use std::collections::HashMap;
use std::io;
use std::sync::atomic::{AtomicU64, Ordering};
use std::sync::{Arc, Mutex};
use std::time::{Duration, Instant, SystemTime};

/// The pipe the extension speaks on.
pub const INBOUND: &str = "instinct-bridge-browser";

/// The pipe the bridge speaks first on.
pub const COMMANDS: &str = "instinct-bridge-browser-commands";

/// How long a hello counts as "the browser is there". The host exits with the browser, so a stale entry is a browser
/// that closed without saying goodbye.
pub const PRESENCE_SECONDS: u64 = 120;

/// How long a command waits for the browser's answer. The same ceiling the host uses, so a page that never finishes
/// loading reads the same way from either core.
pub const REPLY_SECONDS: u64 = 45;

/// One answer from the controller, before it becomes JSON.
pub struct Reply {
    pub data: Option<String>,
    pub error: Option<String>,
}

impl Reply {
    pub fn ok(data: String) -> Reply {
        Reply { data: Some(data), error: None }
    }

    pub fn fail(error: &str) -> Reply {
        Reply { data: None, error: Some(error.to_string()) }
    }

    /// The answer as the host writes it: `{"ok":true,"data":...}` or `{"ok":false,"error":"..."}`.
    pub fn as_json(&self) -> String {
        match (&self.data, &self.error) {
            (_, Some(error)) => format!("{{\"ok\":false,\"error\":{}}}", json::quote(error)),
            (Some(data), None) => format!("{{\"ok\":true,\"data\":{}}}", data),
            (None, None) => "{\"ok\":true,\"data\":null}".to_string(),
        }
    }
}

/// What the core knows about the browser, and the live line to it.
pub struct Browser {
    /// Extension version -> the second it last said hello.
    presence: Mutex<HashMap<String, u64>>,
    requests: AtomicU64,
    /// The host's connection on the commands pipe. One at a time: two clicks racing on one page is never what was
    /// meant, and a browser that answers out of order cannot have its answers trusted.
    commands: Mutex<Option<Connection>>,
    next_id: AtomicU64,
}

impl Default for Browser {
    fn default() -> Self {
        Self::new()
    }
}

impl Browser {
    pub fn new() -> Browser {
        Browser {
            presence: Mutex::new(HashMap::new()),
            requests: AtomicU64::new(0),
            commands: Mutex::new(None),
            next_id: AtomicU64::new(0),
        }
    }

    /// Starts listening on the two names the host connects to. The first instance is created here rather than in the
    /// loop, so a name another bridge already owns is an error the caller can report instead of a thread that quietly
    /// stopped.
    pub fn start(self: &Arc<Self>) -> io::Result<()> {
        self.start_named(INBOUND, COMMANDS)
    }

    pub fn start_named(self: &Arc<Self>, inbound: &str, commands: &str) -> io::Result<()> {
        let inbound_server = Server::create(inbound)?;
        let commands_server = Server::create(commands)?;

        let accepting = Arc::clone(self);
        let inbound_name = inbound.to_string();
        std::thread::spawn(move || accepting.accept_inbound(inbound_name, inbound_server));

        let accepting = Arc::clone(self);
        let commands_name = commands.to_string();
        std::thread::spawn(move || accepting.accept_commands(commands_name, commands_server));
        Ok(())
    }

    /// The browser is there when it said hello inside the last two minutes.
    pub fn is_connected(&self) -> bool {
        let now = seconds();
        self.presence
            .lock()
            .map(|presence| presence.values().any(|seen| now.saturating_sub(*seen) < PRESENCE_SECONDS))
            .unwrap_or(false)
    }

    /// The extension versions that are still saying hello, oldest name first so the answer is stable.
    pub fn extensions(&self) -> Vec<String> {
        let now = seconds();
        let mut names: Vec<String> = self
            .presence
            .lock()
            .map(|presence| {
                presence
                    .iter()
                    .filter(|(_, seen)| now.saturating_sub(**seen) < PRESENCE_SECONDS)
                    .map(|(version, _)| version.clone())
                    .collect()
            })
            .unwrap_or_default();
        names.sort();
        names
    }

    pub fn requests(&self) -> u64 {
        self.requests.load(Ordering::Relaxed)
    }

    /// Forgets a browser that has gone, so the answer does not keep saying connected.
    pub fn forget(&self, version: &str) {
        if let Ok(mut presence) = self.presence.lock() {
            presence.remove(version);
        }
    }

    /// The one place a request from the extension is answered. Anything that is not a hello or a status today is
    /// refused with a sentence, because a half-implemented action that silently returns nothing is worse than a clear
    /// no.
    pub fn handle(&self, action: &str, arguments: Option<&str>) -> Reply {
        self.requests.fetch_add(1, Ordering::Relaxed);
        match action.trim().to_ascii_lowercase().as_str() {
            "hello" => {
                let version = arguments
                    .and_then(|arguments| json::field(arguments, "version"))
                    .unwrap_or_else(|| "unknown".to_string());
                if let Ok(mut presence) = self.presence.lock() {
                    presence.insert(version.clone(), seconds());
                }
                Reply::ok(format!(
                    "{{\"connected\":true,\"bridge\":\"ready\",\"version\":{}}}",
                    json::quote(&version)
                ))
            }
            "status" => Reply::ok(self.status_data()),
            _ => Reply::fail(&format!("the bridge does not know the action '{}' yet", action)),
        }
    }

    /// What `browser.status` and the extension's own `status` both answer with.
    pub fn status_data(&self) -> String {
        let connected = self.is_connected();
        let names: Vec<String> = self.extensions().iter().map(|name| json::quote(name)).collect();
        format!(
            "{{\"connected\":{},\"extensions\":[{}],\"requests\":{}}}",
            connected,
            names.join(","),
            self.requests()
        )
    }

    /// Asks the browser to do something and waits for its answer. Every failure is a sentence the tool can pass on.
    pub fn send(&self, action: &str, arguments: &str) -> Result<String, String> {
        let mut guard = self
            .commands
            .lock()
            .map_err(|_| "the bridge lost track of the browser connection".to_string())?;
        let connection = guard
            .as_mut()
            .ok_or_else(|| "no browser is connected: open Chrome or Edge with the extension installed".to_string())?;

        let id = format!("b{}", self.next_id.fetch_add(1, Ordering::Relaxed) + 1);
        let request = format!(
            "{{\"id\":{},\"action\":{},\"arguments\":{}}}",
            json::quote(&id),
            json::quote(action),
            arguments
        );
        connection
            .write_line(&request)
            .map_err(|_| "the browser went away while the command was running".to_string())?;

        let deadline = Instant::now() + Duration::from_secs(REPLY_SECONDS);
        let line = match connection.read_line_until(Some(deadline)) {
            Ok(Some(line)) => line,
            Ok(None) => {
                // The host closed the pipe: Chrome was closed or restarted, and the old line is a browser that is gone.
                *guard = None;
                return Err("the browser closed the connection without answering".to_string());
            }
            Err(error) if error.kind() == io::ErrorKind::TimedOut => {
                return Err("the browser did not answer in time".to_string())
            }
            Err(_) => {
                *guard = None;
                return Err("the browser went away while the command was running".to_string());
            }
        };

        if json::bool_field(&line, "ok") == Some(false) {
            return Err(json::field(&line, "error").unwrap_or_else(|| "the browser refused the command".to_string()));
        }
        Ok(json::raw_field(&line, "data").unwrap_or_else(|| "null".to_string()))
    }

    // ---- the tools, one function per name in the registry --------------------------------------------------------

    /// Run one browser tool. The answer is the data the tool returns, or a sentence saying why it did not.
    pub fn call(&self, tool: &str, body: &str) -> Result<String, String> {
        match tool {
            "browser.status" => {
                let note = if self.is_connected() {
                    "a browser is connected and can be asked to open and read pages"
                } else {
                    "no browser is connected: open Chrome or Edge with the extension installed, and the native host starts with it"
                };
                let mut data = self.status_data();
                // The note is part of the answer on purpose: it is the sentence a person reads when nothing happens.
                data.truncate(data.len() - 1);
                Ok(format!("{},\"note\":{}}}", data, json::quote(note)))
            }
            "browser.tabs" => self.send("status", "null"),
            "browser.open" => {
                let url = url_of(body)?;
                let active = json::bool_field(body, "active").unwrap_or(false);
                let arguments = format!("{{\"url\":{},\"active\":{}}}", json::quote(&url), active);
                self.send("open", &arguments)
            }
            "browser.read" => {
                let arguments = format!("{{\"tabId\":{}}}", tab_id(body));
                self.send("read", &arguments)
            }
            "browser.click" => {
                let selector = selector_of(body, "a click needs a selector")?;
                let arguments = format!("{{\"tabId\":{},\"selector\":{}}}", tab_id(body), json::quote(&selector));
                let data = self.send("click", &arguments)?;
                match missed(&data, "clicked") {
                    Some(reason) => Err(reason),
                    None => Ok(data),
                }
            }
            "browser.type" => {
                let selector = selector_of(body, "typing needs a selector")?;
                let text = json::field(body, "text").unwrap_or_default();
                let submit = json::bool_field(body, "submit").unwrap_or(false);
                let arguments = format!(
                    "{{\"tabId\":{},\"selector\":{},\"text\":{},\"submit\":{}}}",
                    tab_id(body),
                    json::quote(&selector),
                    json::quote(&text),
                    submit
                );
                let data = self.send("type", &arguments)?;
                match missed(&data, "typed") {
                    Some(reason) => Err(reason),
                    None => Ok(data),
                }
            }
            "browser.download" => {
                let url = url_of(body)?;
                let filename = json::field(body, "filename");
                let arguments = match filename {
                    Some(name) => format!("{{\"url\":{},\"filename\":{}}}", json::quote(&url), json::quote(&name)),
                    None => format!("{{\"url\":{},\"filename\":null}}", json::quote(&url)),
                };
                self.send("download", &arguments)
            }
            "browser.scroll" => {
                let selector = json::field(body, "selector");
                let by = json::number_field(body, "by");
                let arguments = format!(
                    "{{\"tabId\":{},\"selector\":{},\"by\":{}}}",
                    tab_id(body),
                    match selector {
                        Some(selector) => json::quote(&selector),
                        None => "null".to_string(),
                    },
                    match by {
                        Some(by) => by.to_string(),
                        None => "null".to_string(),
                    }
                );
                let data = self.send("scroll", &arguments)?;
                match missed(&data, "scrolled") {
                    Some(reason) => Err(reason),
                    None => Ok(data),
                }
            }
            "browser.hover" => {
                let selector = selector_of(body, "a hover needs a selector")?;
                let arguments = format!("{{\"tabId\":{},\"selector\":{}}}", tab_id(body), json::quote(&selector));
                let data = self.send("hover", &arguments)?;
                match missed(&data, "hovered") {
                    Some(reason) => Err(reason),
                    None => Ok(data),
                }
            }
            other => Err(format!("the core has no browser tool named {}", other)),
        }
    }

    // ---- the two listeners ---------------------------------------------------------------------------------------

    fn accept_inbound(self: Arc<Self>, name: String, first: Server) {
        let mut next = Some(first);
        loop {
            let server = match next.take() {
                Some(server) => server,
                None => match Server::create(&name) {
                    Ok(server) => server,
                    Err(error) => {
                        eprintln!("bridge-core: the browser pipe {} stopped accepting: {}", name, error);
                        return;
                    }
                },
            };
            let connection = match server.accept() {
                Ok(connection) => connection,
                Err(error) => {
                    eprintln!("bridge-core: the browser pipe {} could not accept: {}", name, error);
                    return;
                }
            };
            let browser = Arc::clone(&self);
            std::thread::spawn(move || serve_inbound(browser, connection));
        }
    }

    fn accept_commands(self: Arc<Self>, name: String, first: Server) {
        let mut next = Some(first);
        loop {
            let server = match next.take() {
                Some(server) => server,
                None => match Server::create(&name) {
                    Ok(server) => server,
                    Err(error) => {
                        eprintln!("bridge-core: the browser command pipe {} stopped accepting: {}", name, error);
                        return;
                    }
                },
            };
            let connection = match server.accept() {
                Ok(connection) => connection,
                Err(error) => {
                    eprintln!("bridge-core: the browser command pipe {} could not accept: {}", name, error);
                    return;
                }
            };
            // A new host connection replaces the old one: Chrome may have been restarted, and the old pipe is then a
            // browser that is gone.
            if let Ok(mut commands) = self.commands.lock() {
                *commands = Some(connection);
            }
        }
    }
}

/// One connection from the host on the inbound pipe: newline-delimited requests, one answer each, until it closes.
fn serve_inbound(browser: Arc<Browser>, mut connection: Connection) {
    loop {
        let line = match connection.read_line() {
            Ok(Some(line)) => line,
            Ok(None) => return,
            Err(_) => return,
        };
        if line.trim().is_empty() {
            continue;
        }
        let action = json::field(&line, "action").unwrap_or_default();
        let arguments = json::object_field(&line, "arguments");
        let reply = if action.is_empty() {
            Reply::fail("a request has to name an action")
        } else {
            browser.handle(&action, arguments.as_deref())
        };
        if connection.write_line(&reply.as_json()).is_err() {
            return;
        }
    }
}

/// The page's own reason when it matched nothing, or None when the click landed. A selector that matches nothing is an
/// error the agent has to see: a quiet success teaches it that a page changed when nothing did.
pub fn missed(data: &str, flag: &str) -> Option<String> {
    if json::bool_field(data, flag) != Some(false) {
        return None;
    }
    Some(json::field(data, "reason").unwrap_or_else(|| "nothing on the page matched".to_string()))
}

/// Only http and https can be opened: a `file:` or `javascript:` URL from a page is not a page to visit.
fn url_of(body: &str) -> Result<String, String> {
    let url = json::field(body, "url").unwrap_or_default();
    let lowered = url.trim().to_ascii_lowercase();
    let rest = lowered
        .strip_prefix("http://")
        .or_else(|| lowered.strip_prefix("https://"))
        .unwrap_or("");
    if rest.is_empty() || rest.starts_with('/') || rest.contains(' ') {
        return Err("only http and https URLs can be opened".to_string());
    }
    Ok(url.trim().to_string())
}

fn selector_of(body: &str, missing: &str) -> Result<String, String> {
    match json::field(body, "selector") {
        Some(selector) if !selector.trim().is_empty() => Ok(selector),
        _ => Err(missing.to_string()),
    }
}

/// The tab to act on, as JSON: a number, or `null` for the tab in front of the person.
fn tab_id(body: &str) -> String {
    match json::number_field(body, "tabId") {
        Some(id) => id.to_string(),
        None => "null".to_string(),
    }
}

fn seconds() -> u64 {
    SystemTime::now()
        .duration_since(SystemTime::UNIX_EPOCH)
        .map(|duration| duration.as_secs())
        .unwrap_or(0)
}
