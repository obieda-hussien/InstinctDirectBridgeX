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

use bridge_core::{admin, browser::Browser, chat, db::Db, router, tls, filesystem, gate::Decision, journal::Journal, json, notes, omnilink, pending::{Answer, Waiting}, process, queue, registry, shell, status, tasks, time};
use std::io::{Read, Write};
use std::net::TcpListener;

/// The door's token. The core refuses to start without one: a loopback listener with no token is a door any process on
/// the machine can walk through, and "it is only localhost" is how that becomes a habit.
/// The largest body this door will read into memory. The phone's page is the biggest thing that crosses it.
const MAX_BODY: usize = 1024 * 1024;

fn token() -> String {
    std::env::var("BRIDGE_CORE_TOKEN").unwrap_or_default()
}

fn main() {
    // One entry point besides the door: `omnilink-serve --config <path>` runs the OmniLink listener from a config file,
    // which is how the proof's harness drives it. `serve` is accepted too because that is the spelling the harness was
    // written against, and a harness that has to be edited to run is a harness whose result is a little less of a proof.
    // Neither spelling is reachable from the host: nothing in the product passes these arguments, and the listener is
    // still off unless a machine asks for it the other way, through BRIDGE_OMNILINK_ENABLED.
    let argv: Vec<String> = std::env::args().collect();
    if argv.len() > 1 && (argv[1] == "omnilink-serve" || argv[1] == "serve") {
        let mut path = None;
        let mut index = 2;
        while index < argv.len() {
            if argv[index] == "--config" && index + 1 < argv.len() {
                path = Some(argv[index + 1].clone());
                index += 2;
            } else {
                index += 1;
            }
        }
        match path {
            Some(path) => match omnilink::serve::serve_config(&path) {
                Ok(()) => return,
                Err(refusal) => {
                    eprintln!("bridge-core: {}", refusal);
                    std::process::exit(1);
                }
            },
            None => {
                eprintln!("usage: bridge-core omnilink-serve --config <path>");
                std::process::exit(2);
            }
        }
    }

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
    // The browser's two pipes, on the names the native host connects to. A name another bridge already owns is not a
    // reason to refuse to serve: that bridge answers for the browser, and this core says so on stderr.
    // The conversation. One file, the host's own name for it, so pointing the core at the host's data directory is the
    // whole cutover.
    let chat = std::sync::Arc::new(chat::Store::at(chat::Store::default_path()));
    let db = std::sync::Arc::new(bridge_core::db::Db::at(chat::Store::default_path()));
    println!("bridge-core: the conversation is at {}", chat.path().display());
    // The tunnel: built here and not started here. A public address is a decision a person makes with a click, every
    // time - the host learned that when a recorded auto-connect brought a machine back onto the internet with nobody at
    // the keyboard - so the core reads the settings, finds the client, and waits. Nothing is served about it yet: the
    // host still owns the tunnel, and a second answer to "is it running" would be worse than no answer.
    // Served by the three tunnel routes on the admin door. The host does not call them yet - it still starts and stops
    // the tunnel itself - so the core's answer is not yet the one the dashboard sees.
    let supervisor = tunnel_at_startup(&data);

    // The admin token comes from the host that started this core, in the child's environment: one owner of the secret,
    // and no second reader of the store it is kept in.
    let admin = std::sync::Arc::new(admin::Token::from_environment());
    if !admin.configured() {
        eprintln!("bridge-core: no admin token was given, so the admin routes are not served");
    }
    let browser = std::sync::Arc::new(Browser::new());
    if let Err(error) = browser.start() {
        eprintln!("bridge-core: the browser pipes are not listening: {}", error);
    }
    let journal = std::sync::Arc::new(std::sync::Mutex::new(journal));
    let waiting = std::sync::Arc::new(std::sync::Mutex::new(Waiting::new()));
    let root = std::path::Path::new(&data).join("files");
    // The root exists from the first moment: a core that has a root is a core that can list it, and a listing of a
    // folder that is not there yet reads as a broken tool rather than an empty one.
    if let Err(error) = std::fs::create_dir_all(&root) {
        eprintln!("bridge-core: cannot make the folder it writes in, {}: {}", root.display(), error);
        std::process::exit(1);
    }

    // The door the host calls on, in the clear: it is loopback, and the only client is the host beside it.
    let shared = Shared {
        token: token.clone(),
        admin: std::sync::Arc::clone(&admin),
        db: std::sync::Arc::clone(&db),
        journal: std::sync::Arc::clone(&journal),
        waiting: std::sync::Arc::clone(&waiting),
        browser: std::sync::Arc::clone(&browser),
        chat: std::sync::Arc::clone(&chat),
        root: root.clone(),
        data_dir: std::path::PathBuf::from(&data),
        port,
        supervisor: supervisor.clone(),
    };
    let plain = shared.clone();
    std::thread::spawn(move || {
        for stream in listener.incoming() {
            match stream {
                Ok(stream) => {
                    // Five seconds to send a request, which is generous for one that is already being written.
                    let _ = stream.set_read_timeout(Some(std::time::Duration::from_secs(5)));
                    let shared = plain.clone();
                    std::thread::spawn(move || {
                        if let Err(error) = shared.handle(stream) {
                            eprintln!("bridge-core: {}", error);
                        }
                    });
                }
                Err(error) => eprintln!("bridge-core: {}", error),
            }
        }
    });

    // OmniLink, when this machine has asked for it and given this bridge an identity. Off is the default and it is the
    // whole point: the code is here, the port is not open, and nothing is bound until someone says so. An identity
    // file that is missing is a refusal rather than a generated key, because a key that changes at restart is a phone
    // that has to be paired again after every reboot.
    if omnilink::serve::requested() {
        let address = omnilink::serve::address();
        match std::env::var(omnilink::serve::KEY_VAR) {
            Ok(path) if !path.trim().is_empty() => match std::fs::read_to_string(path.trim()) {
                Ok(hex_key) => {
                    let peer_id = std::env::var("BRIDGE_OMNILINK_PEER_ID")
                        .unwrap_or_else(|_| "instinct-direct-bridge".to_string());
                    match omnilink::identity::Identity::from_pkcs8_hex(
                        &peer_id,
                        omnilink::PeerRole::Desktop,
                        hex_key.trim(),
                        Vec::new(),
                    ) {
                        Ok(identity) => {
                            // No trusted peers yet, so every client is refused with a pairing code. That is the
                            // negative control from the proof, and it is the right default for a listener whose
                            // trust list is not configured: a refusal is auditable, an admission is not.
                            let trust = omnilink::trust::InMemoryPeerTrustStore::default();
                            let config = omnilink::TransportConfig::default();
                            std::thread::spawn(move || {
                                if let Err(error) = omnilink::serve::serve(&address, identity, &trust, config) {
                                    eprintln!("bridge-core: omnilink cannot listen on {}: {}", address, error);
                                }
                            });
                        }
                        Err(error) => eprintln!(
                            "bridge-core: the omnilink identity was refused, so nothing is listening: {}",
                            error
                        ),
                    }
                }
                Err(error) => eprintln!(
                    "bridge-core: omnilink was asked for but {} cannot be read, so nothing is listening: {}",
                    path.trim(),
                    error
                ),
            },
            _ => eprintln!(
                "bridge-core: omnilink was asked for but {} is not set, so nothing is listening",
                omnilink::serve::KEY_VAR
            ),
        }
    }

    // The door a phone and the tunnel reach, over TLS, when the host has given this core a certificate. No certificate
    // means no second door rather than a plain one: an HTTPS address that answers in the clear is the worst of both.
    match (std::env::var("BRIDGE_CORE_TLS_CERT"), std::env::var("BRIDGE_CORE_TLS_KEY")) {
        (Ok(certificates), Ok(key)) if !certificates.trim().is_empty() && !key.trim().is_empty() => {
            let identity = match tls::Identity::from_pem_files(
                std::path::Path::new(&certificates),
                std::path::Path::new(&key),
            ) {
                Ok(identity) => identity,
                Err(refusal) => {
                    eprintln!("bridge-core: the TLS door will not open: {}", refusal);
                    return;
                }
            };
            let config = match identity.server_config() {
                Ok(config) => config,
                Err(refusal) => {
                    eprintln!("bridge-core: the TLS door will not open: {}", refusal);
                    return;
                }
            };
            let tls_port: u16 = std::env::var("BRIDGE_CORE_TLS_PORT")
                .ok()
                .and_then(|value| value.parse().ok())
                .unwrap_or(port.saturating_add(1));
            let address = format!("127.0.0.1:{}", tls_port);
            let secure = match TcpListener::bind(&address) {
                Ok(listener) => listener,
                Err(error) => {
                    eprintln!("bridge-core: cannot listen on {} over TLS: {}", address, error);
                    return;
                }
            };
            println!("bridge-core: listening on https://{} as well", address);
            let shared = shared.clone();
            tls::accept_loop(secure, config, move |stream| shared.handle(stream));
        }
        _ => {
            // No certificate: the plain door keeps the process alive, and the log says why there is only one.
            println!("bridge-core: no TLS certificate was given, so only the loopback door is open");
            loop {
                std::thread::sleep(std::time::Duration::from_secs(3600));
            }
        }
    }
}

/// What every connection needs to answer a call: one place, so the two doors cannot drift apart.
#[derive(Clone)]
struct Shared {
    token: String,
    admin: std::sync::Arc<admin::Token>,
    db: std::sync::Arc<bridge_core::db::Db>,
    journal: std::sync::Arc<std::sync::Mutex<Journal>>,
    waiting: std::sync::Arc<std::sync::Mutex<Waiting>>,
    browser: std::sync::Arc<Browser>,
    chat: std::sync::Arc<chat::Store>,
    root: std::path::PathBuf,
    /// Where the machine's own files are, and the port this door answers on: the mobile route names both.
    data_dir: std::path::PathBuf,
    port: u16,
    /// The tunnel, when this machine has a client and settings the host would accept. None means the tunnel cannot be
    /// started from here, and the routes say that rather than showing a stopped one.
    supervisor: Option<std::sync::Arc<bridge_core::tunnel::Supervisor>>,
}

impl Shared {
    fn handle<S: Read + Write>(&self, stream: S) -> std::io::Result<()> {
        handle(
            stream,
            &self.token,
            &self.admin,
            &self.journal,
            &self.waiting,
            &self.root,
            &self.browser,
            &self.chat,
            &self.db,
            &self.data_dir,
            self.port,
            self.supervisor.as_deref(),
        )
    }
}

fn handle<S: Read + Write>(
    mut stream: S,
    token: &str,
    admin: &admin::Token,
    journal: &std::sync::Arc<std::sync::Mutex<Journal>>,
    waiting: &std::sync::Arc<std::sync::Mutex<Waiting>>,
    root: &std::path::Path,
    browser: &std::sync::Arc<Browser>,
    chat: &std::sync::Arc<chat::Store>,
    db: &std::sync::Arc<bridge_core::db::Db>,
    data_dir: &std::path::Path,
    port: u16,
    supervisor: Option<&bridge_core::tunnel::Supervisor>,
) -> std::io::Result<()> {
    // A socket that never sends anything must not hold a thread for ever. The plain listener sets its own read timeout
    // where it accepts; a TLS stream gets the same protection from the handshake's own deadline, so this is not here.
    // One read fills this, and anything longer is read in a loop below: the phone's page is thirty-odd kilobytes on its
    // way to be sealed, and a door that silently kept the first eight of them would seal half a document.
    let mut buffer = [0u8; 65536];
    let read = stream.read(&mut buffer)?;
    let request = String::from_utf8_lossy(&buffer[..read]).to_string();

    let mut lines = request.lines();
    let head = lines.next().unwrap_or_default();
    let mut parts = head.split_whitespace();
    let method = parts.next().unwrap_or_default();
    let path = parts.next().unwrap_or_default();

    let mut header_token = String::new();
    let mut admin_token = String::new();
    let mut phone_key_header = String::new();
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
            if name == "x-bridge-admin-token" {
                admin_token = value.trim().to_string();
            }
            // The phone's key for the sealed page travels in a header rather than in the body beside a page that talks
            // about keys: a field scanner cannot confuse a header with a document.
            if name == "x-bridge-phone-key" {
                phone_key_header = value.trim().to_string();
            }
            if name == "content-length" {
                content_length = value.trim().parse().unwrap_or(0);
            }
        }
    }

    // The body follows the blank line, and it is read until the length the request promised is in hand - bounded, so a
    // body that never arrives cannot hold this thread for ever.
    let mut body = request.split_once("\r\n\r\n").map(|(_, body)| body.to_string()).unwrap_or_default();
    while body.len() < content_length && body.len() < MAX_BODY {
        let mut more = [0u8; 16384];
        let got = stream.read(&mut more)?;
        if got == 0 {
            break;
        }
        body.push_str(&String::from_utf8_lossy(&more[..got]));
    }

    // The route table is the door's own: a path this core answers is a line in `router::ROUTES`, and one it does not
    // answer is a 404 that says which ones it does. Phase 1 fills that table with the host's 63 routes.
    let (path_only, query) = path.split_once('?').unwrap_or((path, ""));
    let matched = router::match_route(method, path_only);
    let route = matched.as_ref().map(|matched| matched.name);

    // Two doors, two keys. The admin door is the dashboard's and takes the dashboard's token; everything else is the
    // host's own door and takes the core token. One request never needs both, because the dashboard does not have both.
    if route.map(|name| name.starts_with("admin.")).unwrap_or(false) {
        if !admin.accepts(&admin_token) {
            return reply(&mut stream, 401, "{\"error\":\"the admin token is missing or wrong\"}");
        }
    } else if header_token != token {
        return reply(&mut stream, 401, "{\"error\":\"the core token is missing or wrong\"}");
    }
    match route {
        // The host rotates the dashboard's token and hands this core the new value here, over the door that never
        // rotates: the core token, which the host generates at start. Without this the core would keep accepting the
        // value it was born with and refuse every admin call after the first rotation - which on these routes reads as
        // "the state could not be read" while everything is running perfectly.
        Some("core.admin_token") => {
            let value = json::field(&body, "token").unwrap_or_default();
            if value.trim().is_empty() {
                return reply(&mut stream, 400, "{\"error\":\"no token in the body\"}");
            }
            admin.swap(&value);
            reply(&mut stream, 200, "{\"ok\":true}")
        }
        Some("core.health") => reply(&mut stream, 200, &status::health()),
        Some("core.tools") => reply(&mut stream, 200, &registry::Tool::as_json()),
        Some("core.call") => {
            let tool = json::field(&body, "tool").unwrap_or_default();
            let (code, answer) = dispatch(&tool, &body, root, waiting, journal, browser, chat);
            reply(&mut stream, code, &answer)
        }
        // The MCP surface: the same tools, the same gate, the same journal, answered as JSON-RPC so an agent cannot
        // tell which core it is talking to except by asking.
        Some("core.mcp") => {
            let journal_for_call = std::sync::Arc::clone(journal);
            let waiting_for_call = std::sync::Arc::clone(waiting);
            let root_for_call = root.to_path_buf();
            let browser_for_call = std::sync::Arc::clone(browser);
            let chat_for_call = std::sync::Arc::clone(chat);
            let answer = bridge_core::mcp::handle(&body, &|tool: &str, arguments: &str| {
                let (_, text) = dispatch(
                    tool,
                    arguments,
                    &root_for_call,
                    &waiting_for_call,
                    &journal_for_call,
                    &browser_for_call,
                    &chat_for_call,
                );
                text
            });
            reply(&mut stream, answer.status, &answer.body)
        }
        Some("core.pending") => {
            let list = waiting.lock().map(|waiting| waiting.list()).unwrap_or_default();
            let items: Vec<String> = list
                .iter()
                .map(|pending| format!(
                    "{{\"id\":{},\"tool\":{},\"target\":{},\"reason\":{},\"expires\":{}}}",
                    json::quote(&pending.id),
                    json::quote(&pending.tool),
                    json::quote(&pending.target),
                    json::quote(&pending.reason),
                    pending.expires
                ))
                .collect();
            reply(&mut stream, 200, &format!("{{\"pending\":[{}]}}", items.join(",")))
        }
        Some(name) if name.starts_with("admin.") => {
            let context = admin::Context {
                browser,
                chat: &chat,
                db: &db,
                tunnel: supervisor,
                data_dir,
                port,
            };
            let params: Vec<(String, String)> = matched.as_ref().map(|hit| hit.parameters.clone()).unwrap_or_default();
            match admin::route(name, &context, query, &body, &params) {
                Some(admin::Answer::Json(body)) => reply(&mut stream, 200, &body),
                Some(admin::Answer::Refused(reason)) => {
                    reply(&mut stream, 503, &format!("{{\"error\":{}}}", json::quote(&reason)))
                }
                Some(admin::Answer::File { content_type, filename, bytes }) => reply_file(&mut stream, 200, &content_type, &filename, &bytes),
                Some(admin::Answer::Missing(reason)) => reply(&mut stream, 404, &format!("{{\"error\":{}}}", json::quote(&reason))),
                None => reply(
                    &mut stream,
                    404,
                    &format!("{{\"error\":\"not in this core\",\"route\":{}}}", json::quote(name)),
                ),
            }
        }
        // The phone's own pages. The switch is the host's and it is read on every request there, before a delegated path
        // ever reaches this door: a phone page that is off answers 404 in the host and never arrives here.
        Some(name) if name.starts_with("mobile.") => {
            // The one write on the phone's own surface: a scanned code is spent here, and the session it earns is still
            // the host's to issue. The code is deleted before this answers.
            // The phone's note. The form body carries the text and the task it is for; the answer is the note, so the
            // host can redirect and toast exactly as it did.
            if name == "mobile.note" {
                let form = bridge_core::mobilepage::form_fields(&body);
                let text = form.iter().find(|(key, _)| key == "text").map(|(_, value)| value.clone()).unwrap_or_default();
                let task = form.iter().find(|(key, _)| key == "task").map(|(_, value)| value.clone()).unwrap_or_default();
                let answer = bridge_core::mobilepage::note_answer(data_dir, &task, &text, bridge_core::time::now());
                return reply_page(&mut stream, answer);
            }
            if name == "mobile.pair.redeem" {
                let answer = bridge_core::mobilepage::redeem(data_dir, &body, bridge_core::time::now());
                return reply_page(&mut stream, answer);
            }
            let code = matched.as_ref().and_then(|matched| matched.parameter("code"));
            match bridge_core::mobilepage::answer(name, code, data_dir, bridge_core::time::now()) {
                Some(answer) => reply_page(&mut stream, answer),
                None => reply(
                    &mut stream,
                    404,
                    &format!("{{\"error\":\"not in this core\",\"route\":{}}}", json::quote(name)),
                ),
            }
        }
        // The agent's own side of the note queue: a note it has read. The host's tool calls this rather than writing the
        // file, because the file has one writer.
        // The phone's page, sealed to the key the phone registered. The host renders it - the view is built from stores
        // this core does not own yet - and the core encrypts it, so the one implementation of the format is here.
        Some("core.mobile.command") => {
            let text = json::field(&body, "text").unwrap_or_default();
            let by = json::field(&body, "by").unwrap_or_default();
            let now = bridge_core::time::now();
            match bridge_core::queue::add_checked(data_dir, &text, &by, now) {
                bridge_core::queue::AddOutcome::Added(command) => {
                    let waiting = bridge_core::queue::waiting(data_dir).len();
                    return reply(
                        &mut stream,
                        200,
                        &format!(
                            "{{\"ok\":true,\"id\":{},\"text\":{},\"waiting\":{}}}",
                            json::quote(&command.id),
                            json::quote(&command.text),
                            waiting
                        ),
                    );
                }
                // A full queue is a refusal the phone has to read, with the number and the sentence the owner approved.
                // It is answered as a refusal rather than as an error, so the page prints the sentence instead of a
                // generic failure, and the host journals it as a refusal rather than as a queued instruction.
                bridge_core::queue::AddOutcome::Full(waiting) => {
                    return reply(
                        &mut stream,
                        200,
                        &format!(
                            "{{\"ok\":false,\"full\":true,\"waiting\":{},\"refusal\":{}}}",
                            waiting,
                            json::quote(bridge_core::queue::FULL_REFUSAL)
                        ),
                    );
                }
                // Nothing to add is not an error: an empty box is a person who changed their mind.
                bridge_core::queue::AddOutcome::NothingToAdd => {
                    return reply(&mut stream, 200, "{\"ok\":false,\"reason\":\"nothing to add\"}")
                }
                // The file could not be written. That is not a full queue and must not read like one.
                bridge_core::queue::AddOutcome::Failed => {
                    return reply(
                        &mut stream,
                        500,
                        "{\"ok\":false,\"reason\":\"the queue could not be written\"}",
                    )
                }
            }
        }
        // Steering a running session: a note, a redirect or a stop, written where the core keeps it so the file has one
        // writer. The host still owns the session cookie, the same-origin check and the journal entry.
        Some("core.mobile.steer") => {
            let task = json::field(&body, "task").unwrap_or_default();
            let action = json::field(&body, "action").unwrap_or_default();
            let text = json::field(&body, "text").unwrap_or_default();
            let now = bridge_core::time::now();
            match bridge_core::steer::add(data_dir, &task, &action, &text, now) {
                Some(steer) => {
                    let waiting = bridge_core::steer::waiting(data_dir).len();
                    return reply(
                        &mut stream,
                        200,
                        &format!(
                            "{{\"ok\":true,\"id\":{},\"task\":{},\"action\":{},\"waiting\":{}}}",
                            json::quote(&steer.id),
                            json::quote(&steer.task_id),
                            json::quote(&steer.action),
                            waiting
                        ),
                    );
                }
                None => return reply(&mut stream, 200, "{\"ok\":false,\"reason\":\"nothing to add\"}"),
            }
        }
        // A phone asking to be woken. The list is the core's to write: the sender reads it, and a registration a host
        // restart swallowed is a phone that stops being woken without a word. The refusals come back as sentences the
        // page can print, because the reason an endpoint is refused is the security story of this route.
        Some("core.mobile.push") => {
            let device = json::field(&body, "device").unwrap_or_default();
            let endpoint = json::field(&body, "endpoint").unwrap_or_default();
            let p256dh = json::field(&body, "p256dh").unwrap_or_default();
            let auth = json::field(&body, "auth").unwrap_or_default();
            let now = bridge_core::time::now();
            match bridge_core::push::add(data_dir, &device, &endpoint, &p256dh, &auth, now) {
                Ok(subscription) => {
                    return reply(
                        &mut stream,
                        200,
                        &format!(
                            "{{\"ok\":true,\"id\":{},\"device\":{}}}",
                            json::quote(&subscription.id),
                            json::quote(&subscription.device_id)
                        ),
                    );
                }
                Err(refusal) => {
                    return reply(
                        &mut stream,
                        400,
                        &format!("{{\"ok\":false,\"error\":{}}}", json::quote(&refusal)),
                    );
                }
            }
        }
        // OAuth. The store is the one the host made; these routes are the core's, so a token is issued, rotated and
        // revoked by one process. The host still owns the browser's half - register, consent, the redirect - and calls
        // these for the parts that are storage and cryptography.
        Some("core.oauth.client.register") => {
            let name = json::field(&body, "name").unwrap_or_default();
            // One redirect per line, which is the shape the column already holds: a list the caller joins, not a JSON
            // array this hand parser would have to learn to walk.
            let uris: Vec<String> = json::field(&body, "uris")
                .unwrap_or_default()
                .split('\n')
                .map(|uri| uri.trim().to_string())
                .filter(|uri| !uri.is_empty())
                .collect();
            let oauth = bridge_core::oauth::Oauth::new(bridge_core::db::Db::at(chat::Store::default_path()));
            match oauth.register_client(&name, &uris, bridge_core::time::now()) {
                Ok(client) => {
                    return reply(&mut stream, 200, &format!("{{\"ok\":true,\"client\":{}}}", json::quote(&client)))
                }
                Err(refusal) => {
                    return reply(&mut stream, 400, &format!("{{\"ok\":false,\"error\":{},\"code\":{}}}", json::quote(&refusal), json::quote(bridge_core::oauth::code_for(&refusal))))
                }
            }
        }
        Some("core.oauth.pairing") => {
            let name = json::field(&body, "name").unwrap_or_default();
            let window: i64 = json::field(&body, "window").and_then(|text| text.parse().ok()).unwrap_or(300);
            let now = bridge_core::time::now();
            let oauth = bridge_core::oauth::Oauth::new(bridge_core::db::Db::at(chat::Store::default_path()));
            match oauth.create_pairing(&name, window, now) {
                Ok((code, expires)) => {
                    return reply(
                        &mut stream,
                        200,
                        &format!("{{\"ok\":true,\"code\":{},\"expires\":{}}}", json::quote(&code), expires),
                    )
                }
                Err(refusal) => {
                    return reply(&mut stream, 500, &format!("{{\"ok\":false,\"error\":{},\"code\":{}}}", json::quote(&refusal), json::quote(bridge_core::oauth::code_for(&refusal))))
                }
            }
        }
        Some("core.oauth.pairing.redeem") => {
            let code = json::field(&body, "code").unwrap_or_default();
            let name = json::field(&body, "name").unwrap_or_default();
            let oauth = bridge_core::oauth::Oauth::new(bridge_core::db::Db::at(chat::Store::default_path()));
            match oauth.redeem_pairing(&code, &name, bridge_core::time::now()) {
                Ok(issued) => {
                    return reply(
                        &mut stream,
                        200,
                        &format!(
                            "{{\"ok\":true,\"access\":{},\"refresh\":{},\"expires_in\":{},\"scope\":{},\"client\":{}}}",
                            json::quote(&issued.access_token),
                            json::quote(&issued.refresh_token),
                            issued.expires_in,
                            json::quote(&issued.scope),
                            json::quote(&issued.client_id)
                        ),
                    )
                }
                Err(refusal) => {
                    return reply(&mut stream, 400, &format!("{{\"ok\":false,\"error\":{},\"code\":{}}}", json::quote(&refusal), json::quote(bridge_core::oauth::code_for(&refusal))))
                }
            }
        }
        Some("core.oauth.code") => {
            let client = json::field(&body, "client").unwrap_or_default();
            let redirect = json::field(&body, "redirect").unwrap_or_default();
            let challenge = json::field(&body, "challenge").unwrap_or_default();
            let method = json::field(&body, "method").unwrap_or_else(|| "S256".to_string());
            let scope = json::field(&body, "scope");
            let oauth = bridge_core::oauth::Oauth::new(bridge_core::db::Db::at(chat::Store::default_path()));
            match oauth.create_code(&client, &redirect, &challenge, &method, scope.as_deref(), bridge_core::time::now()) {
                Ok(code) => return reply(&mut stream, 200, &format!("{{\"ok\":true,\"code\":{}}}", json::quote(&code))),
                Err(refusal) => {
                    return reply(&mut stream, 400, &format!("{{\"ok\":false,\"error\":{},\"code\":{}}}", json::quote(&refusal), json::quote(bridge_core::oauth::code_for(&refusal))))
                }
            }
        }
        Some("core.oauth.token") => {
            let grant = json::field(&body, "grant").unwrap_or_else(|| "authorization_code".to_string());
            let client = json::field(&body, "client").unwrap_or_default();
            let now = bridge_core::time::now();
            let oauth = bridge_core::oauth::Oauth::new(bridge_core::db::Db::at(chat::Store::default_path()));
            let outcome = if grant == "refresh_token" {
                oauth.refresh(&json::field(&body, "refresh").unwrap_or_default(), &client, now)
            } else {
                oauth.exchange_code(
                    &json::field(&body, "code").unwrap_or_default(),
                    &client,
                    &json::field(&body, "redirect").unwrap_or_default(),
                    &json::field(&body, "verifier").unwrap_or_default(),
                    now,
                )
            };
            match outcome {
                Ok(issued) => {
                    return reply(
                        &mut stream,
                        200,
                        &format!(
                            "{{\"ok\":true,\"access\":{},\"refresh\":{},\"expires_in\":{},\"scope\":{},\"client\":{}}}",
                            json::quote(&issued.access_token),
                            json::quote(&issued.refresh_token),
                            issued.expires_in,
                            json::quote(&issued.scope),
                            json::quote(&issued.client_id)
                        ),
                    );
                }
                Err(refusal) => {
                    return reply(&mut stream, 400, &format!("{{\"ok\":false,\"error\":{},\"code\":{}}}", json::quote(&refusal), json::quote(bridge_core::oauth::code_for(&refusal))))
                }
            }
        }
        Some("core.oauth.validate") => {
            let token = json::field(&body, "token").unwrap_or_default();
            let oauth = bridge_core::oauth::Oauth::new(bridge_core::db::Db::at(chat::Store::default_path()));
            let validation = oauth.validate(&token, bridge_core::time::now());
            let client = match &validation.client_id {
                Some(id) => json::quote(id),
                None => "null".to_string(),
            };
            let scope = match &validation.scope {
                Some(scope) => json::quote(scope),
                None => "null".to_string(),
            };
            let reason = match &validation.reason {
                Some(reason) => json::quote(reason),
                None => "null".to_string(),
            };
            return reply(
                &mut stream,
                200,
                &format!(
                    "{{\"ok\":true,\"valid\":{},\"client\":{},\"scope\":{},\"reason\":{}}}",
                    validation.valid, client, scope, reason
                ),
            );
        }
        Some("core.oauth.revoke") => {
            let token = json::field(&body, "token").unwrap_or_default();
            let oauth = bridge_core::oauth::Oauth::new(bridge_core::db::Db::at(chat::Store::default_path()));
            let revoked = oauth.revoke(&token, bridge_core::time::now());
            return reply(&mut stream, 200, &format!("{{\"ok\":true,\"revoked\":{}}}", revoked));
        }
        Some("core.oauth.client.access") => {
            let client = json::field(&body, "client").unwrap_or_default();
            let access = json::field(&body, "access").unwrap_or_default();
            let oauth = bridge_core::oauth::Oauth::new(bridge_core::db::Db::at(chat::Store::default_path()));
            match oauth.set_client_access(&client, &access, bridge_core::time::now()) {
                Ok(true) => return reply(&mut stream, 200, &format!("{{\"ok\":true,\"access\":{}}}", json::quote(&access))),
                Ok(false) => {
                    return reply(&mut stream, 404, "{\"ok\":false,\"error\":\"no such client\"}")
                }
                Err(refusal) => {
                    return reply(&mut stream, 400, &format!("{{\"ok\":false,\"error\":{},\"code\":{}}}", json::quote(&refusal), json::quote(bridge_core::oauth::code_for(&refusal))))
                }
            }
        }
        Some("core.oauth.client.revoke") => {
            let client = json::field(&body, "client").unwrap_or_default();
            let oauth = bridge_core::oauth::Oauth::new(bridge_core::db::Db::at(chat::Store::default_path()));
            match oauth.revoke_client(&client, bridge_core::time::now()) {
                Ok(revoked) => return reply(&mut stream, 200, &format!("{{\"ok\":true,\"revoked\":{}}}", revoked)),
                Err(refusal) => {
                    return reply(&mut stream, 500, &format!("{{\"ok\":false,\"error\":{},\"code\":{}}}", json::quote(&refusal), json::quote(bridge_core::oauth::code_for(&refusal))))
                }
            }
        }
        Some("core.mobile.seal") => {
            let html = json::field(&body, "html").unwrap_or_default();
            let key = if phone_key_header.is_empty() {
                json::field(&body, "key").unwrap_or_default()
            } else {
                phone_key_header.clone()
            };
            match bridge_core::state::phone_key(&key) {
                Some(phone) => match bridge_core::state::seal(&html, &phone) {
                    Ok(envelope) => reply(&mut stream, 200, &format!("{{\"envelope\":{}}}", json::quote(&envelope))),
                    Err(refusal) => reply(&mut stream, 500, &format!("{{\"error\":{}}}", json::quote(&refusal))),
                },
                None => reply(&mut stream, 400, "{\"error\":\"that key is not a point on P-256\"}"),
            }
        }
        // The task store's write side. One route, because the runner's transitions are one story: a row is written before
        // the work, leased, moved, checkpointed and finished. The action names which step, and an action this store does
        // not know is refused rather than silently doing nothing.
        Some("core.tasks.write") => {
            let action = json::field(&body, "action").unwrap_or_default();
            let db = Db::at(data_dir.join("bridge.db"));
            let now = chat::iso8601_utc(std::time::SystemTime::now());
            match tasks::write(&db, &action, &body, &now) {
                Ok(data) => reply(&mut stream, 200, &format!("{{\"ok\":true,\"data\":{}}}", data)),
                Err(refusal) => reply(&mut stream, 400, &format!("{{\"ok\":false,\"error\":{}}}", json::quote(&refusal))),
            }
        }
        Some("core.notes.read") => {
            let id = json::field(&body, "id").unwrap_or_default();
            let read = bridge_core::notes::mark_read(data_dir, &id, bridge_core::time::now());
            reply(&mut stream, 200, &format!("{{\"read\":{}}}", read))
        }
        Some("core.pending.answer") => {
            let id = json::field(&body, "id").unwrap_or_default();
            let allow = json::bool_field(&body, "allow").unwrap_or(false);
            let answer = waiting
                .lock()
                .map(|mut waiting| waiting.answer(&id, allow, seconds()))
                .unwrap_or(Answer::Unknown);
            let word = match answer {
                Answer::Allowed => "approved",
                Answer::Denied => "denied",
                Answer::Unknown => "unknown",
            };
            // The owner's screens read the row, so the answer is written there too. An id this core never asked about is
            // left alone: another door's question is not this door's to settle.
            if word != "unknown" {
                let ledger = bridge_core::pending::Ledger::at(data_dir);
                if let Err(refusal) = ledger.settled(&id, word) {
                    eprintln!("bridge-core: {}", refusal);
                }
            }
            record(journal, &id, word);
            reply(&mut stream, 200, &format!("{{\"answer\":{}}}", json::quote(word)))
        }
        _ => reply(
            &mut stream,
            404,
            &format!("{{\"error\":\"no such route\",\"served\":{}}}", router::listing()),
        ),
    }
}

fn reply<S: Write>(stream: &mut S, code: u16, body: &str) -> std::io::Result<()> {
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

/// A file the dashboard opens: its type, the name it was sent under, and the bytes. `nosniff` and a `no-store` cache for
/// the same reason the pages have them - the bytes came from the owner's own machine and are not a public document.
fn reply_file<S: Write>(stream: &mut S, code: u16, content_type: &str, filename: &str, bytes: &[u8]) -> std::io::Result<()> {
    let reason = match code {
        200 => "OK",
        _ => "OK",
    };
    let head = format!(
        "HTTP/1.1 {} {}\r\nContent-Type: {}\r\nContent-Length: {}\r\nContent-Disposition: inline; filename=\"{}\"\r\n\
         Cache-Control: no-store\r\nX-Content-Type-Options: nosniff\r\nConnection: close\r\n\r\n",
        code,
        reason,
        content_type,
        bytes.len(),
        filename.replace('"', "")
    );
    stream.write_all(head.as_bytes())?;
    stream.write_all(bytes)?;
    stream.flush()
}

/// A page or a file rather than JSON: the type the browser needs, the headers that make a page on a phone a page and not a
/// document, and the bytes.
///
/// The policy header is the host's own, and it is on every one of these answers for the same reason it is on every one of
/// the host's: a phone page that loads one thing from anywhere else is a page a tunnel can rewrite.
fn reply_page<S: Write>(stream: &mut S, answer: bridge_core::mobilepage::Answer) -> std::io::Result<()> {
    let reason = match answer.status {
        200 => "OK",
        401 => "Unauthorized",
        404 => "Not Found",
        413 => "Payload Too Large",
        _ => "OK",
    };
    let head = format!(
        "HTTP/1.1 {} {}\r\nContent-Type: {}\r\nContent-Length: {}\r\nCache-Control: no-store\r\n\
         Content-Security-Policy: {}\r\nX-Content-Type-Options: nosniff\r\nReferrer-Policy: no-referrer\r\n\
         X-Frame-Options: DENY\r\nConnection: close\r\n\r\n",
        answer.status,
        reason,
        answer.content_type,
        answer.body.len(),
        bridge_core::mobilepage::policy()
    );
    stream.write_all(head.as_bytes())?;
    stream.write_all(&answer.body)?;
    stream.flush()
}

/// Run one tool call through the whole path: the jail pre-check, the gate, the waiting list, the journal, and the tool.
/// Both doors call this, so a rule added here is a rule on both of them.
/// The tunnel supervisor as the machine's own settings describe it, or None when there is no client to run.
///
/// It is built from the data directory the host passes, so pointing the core at a real install is the whole of the
/// configuration. A refusal - the origin port equal to the phone page's port, a start timeout outside the range - is
/// printed and leaves the supervisor unbuilt rather than starting something the host would have refused to start.
fn tunnel_at_startup(data: &str) -> Option<std::sync::Arc<bridge_core::tunnel::Supervisor>> {
    use bridge_core::tunnel;

    let directory = std::path::Path::new(data);
    let config_path = directory.join("bridge.config.json");
    let settings = match std::fs::read_to_string(&config_path) {
        Ok(text) => tunnel::settings_from(&text),
        Err(_) => {
            println!("bridge-core: no bridge.config.json in {}, so the tunnel settings are the defaults", data);
            tunnel::Settings::default()
        }
    };
    if let Err(refusal) = settings.validate(None) {
        eprintln!("bridge-core: the tunnel settings were refused: {}", refusal);
        return None;
    }

    let provider = tunnel::Provider::named(Some(&settings.provider));
    let exe_dir = std::env::current_exe()
        .ok()
        .and_then(|path| path.parent().map(|parent| parent.to_path_buf()))
        .unwrap_or_else(|| std::path::PathBuf::from("."));
    let path_env = std::env::var("PATH").ok();
    let local_app_data = std::env::var("LOCALAPPDATA").ok().map(std::path::PathBuf::from);

    let Some(client) = tunnel::resolve_client(
        &settings,
        provider,
        &exe_dir,
        directory,
        path_env.as_deref(),
        local_app_data.as_deref(),
    ) else {
        println!(
            "bridge-core: no {} client was found, so the tunnel cannot be started from here yet",
            provider.name()
        );
        return None;
    };

    let arguments = provider.argument_list(&settings.origin(), Some(&settings.public_hostname), None, Some(&settings.extra_arguments), None);
    println!(
        "bridge-core: the {} client is at {}, and the tunnel is not opened at startup - it needs a press",
        provider.name(),
        client.display()
    );
    Some(std::sync::Arc::new(tunnel::Supervisor::new(
        provider,
        client.to_string_lossy().to_string(),
        arguments,
    )))
}

fn dispatch(
    tool: &str,
    body: &str,
    root: &std::path::Path,
    waiting: &std::sync::Arc<std::sync::Mutex<Waiting>>,
    journal: &std::sync::Arc<std::sync::Mutex<Journal>>,
    browser: &std::sync::Arc<Browser>,
    chat: &std::sync::Arc<chat::Store>,
) -> (u16, String) {
    if registry::Tool::find(tool).is_none() {
        record(journal, tool, "not-in-this-core");
        return (404, format!("{{\"error\":\"not in this core\",\"tool\":{}}}", json::quote(tool)));
    }

    // A path that cannot be written is refused before the owner is asked about it: a question about something that
    // cannot happen spends his attention for nothing, and that is how the questions that matter get clicked through.
    if takes_a_path(tool) {
        let path = json::field(body, "path").unwrap_or_default();
        // Listing the root is the one call that has no path of its own; everything else has to name one that stays inside.
        let checked = if tool == "filesystem.list_directory" && path.trim().is_empty() {
            Ok(())
        } else {
            filesystem::resolve(root, &path).map(|_| ())
        };
        if let Err(refusal) = checked {
            record(journal, tool, "refused");
            return (400, format!("{{\"ok\":false,\"error\":{}}}", json::quote(&refusal)));
        }
    }

    // A kill that cannot be carried out is refused before the owner is asked: pid 0 means every process, pid 1 is the
    // machine's own init, and this core's own pid is not a tool call's to take.
    if tool == "process.kill" {
        let pid = json::number_field(body, "pid").unwrap_or(0) as u32;
        if pid == 0 || pid == 1 || pid == std::process::id() {
            let refusal = process::kill(pid).err().unwrap_or_else(|| "that pid is refused".to_string());
            record(journal, tool, "refused");
            return (400, format!("{{\"ok\":false,\"error\":{}}}", json::quote(&refusal)));
        }
    }

    // The host's tools take a few arguments this core cannot honour - a folder to search, a shell to run in, a whole
    // process tree to kill. Ignoring one of those is the worst outcome: the call would succeed and touch the wrong
    // thing. So they are refused before the gate, with the sentence that says what is missing.
    if let Some(refusal) = cannot_honour(tool, body) {
        record(journal, tool, "refused");
        return (400, format!("{{\"ok\":false,\"error\":{}}}", json::quote(&refusal)));
    }

    let command = json::field(body, "command");
    match bridge_core::gate::decide(tool, command.as_deref()) {
        Decision::Allow => {
            record(journal, tool, "allowed");
            (200, run(tool, body, root, browser, chat))
        }
        Decision::Ask(reason) => {
            let target = json::field(body, "path")
                .or(command)
                .or_else(|| json::field(body, "selector"))
                .or_else(|| json::field(body, "url"))
                .unwrap_or_default();
            let hash = Waiting::args_hash(body);
            let now = seconds();
            let approved = waiting.lock().map(|mut waiting| waiting.take(tool, &target, &hash, now)).unwrap_or(false);
            if approved {
                record(journal, tool, "allowed-after-approval");
                return (200, run(tool, body, root, browser, chat));
            }
            let pending = waiting
                .lock()
                .map(|mut waiting| waiting.ask(tool, &target, &hash, &reason, now))
                .unwrap_or_else(|_| bridge_core::pending::Pending {
                    id: "ask-0000".to_string(),
                    tool: tool.to_string(),
                    target: target.clone(),
                    args_hash: hash.clone(),
                    reason: reason.clone(),
                    created: now,
                    expires: now + bridge_core::pending::LIFETIME_SECONDS,
                    nonce: String::new(),
                });
            // The question is written where the owner's screens read it. A request asked through this core used to exist
            // only in this process's memory, which meant a write could wait for an answer he could never give.
            let ledger = bridge_core::pending::Ledger::at(&chat.data_directory());
            if let Err(refusal) = ledger.asked(&pending) {
                eprintln!("bridge-core: {}", refusal);
            }
            record(journal, tool, "asked-the-owner");
            (
                428,
                format!(
                    "{{\"error\":\"waiting for the owner\",\"id\":{},\"reason\":{},\"expires_in\":{}}}",
                    json::quote(&pending.id),
                    json::quote(&pending.reason),
                    pending.expires.saturating_sub(now)
                ),
            )
        }
    }
}

/// The arguments the host's tools take that this core does not honour yet. A refusal names the argument, because the
/// caller's next move is to drop it or to call the host instead - and neither is possible from a silent success.
fn cannot_honour(tool: &str, body: &str) -> Option<String> {
    let named = |name: &str| json::field(body, name).filter(|value| !value.trim().is_empty());
    match tool {
        "filesystem.search" => named("root").map(|root| {
            format!("searching a named root is not in this core yet (asked for {}): it searches the folder it owns", root)
        }),
        "shell.run" => named("working_directory")
            .map(|folder| format!("running a command in a named folder is not in this core yet (asked for {})", folder))
            .or_else(|| named("shell").map(|shell| format!("choosing a shell is not in this core yet (asked for {})", shell))),
        "process.kill" => match json::bool_field(body, "entire_tree") {
            Some(true) => Some("killing a whole process tree is not in this core yet: it stops one process".to_string()),
            _ => None,
        },
        "process.list" => named("name_filter")
            .map(|filter| format!("filtering the process list by name is not in this core yet (asked for {})", filter)),
        "filesystem.stat" => match json::bool_field(body, "include_hash") {
            Some(true) => Some("hashing inside stat is not in this core yet: call filesystem.hash".to_string()),
            _ => None,
        },
        _ => None,
    }
}

/// True for the tools whose arguments name a path. `filesystem.search` takes a pattern, not a path, and a pre-flight
/// check that looked for one would refuse it for not having what it never takes.
fn takes_a_path(tool: &str) -> bool {
    matches!(
        tool,
        "filesystem.write_text"
            | "filesystem.read_text"
            | "filesystem.list_directory"
            | "filesystem.create_directory"
            | "filesystem.delete"
            | "filesystem.stat"
            | "filesystem.tail"
            | "filesystem.hash"
            | "filesystem.read_base64"
            | "filesystem.write_base64"
    )
}

/// Run a tool this core carries.
fn run(
    tool: &str,
    body: &str,
    root: &std::path::Path,
    browser: &std::sync::Arc<Browser>,
    chat: &std::sync::Arc<chat::Store>,
) -> String {
    match tool {
        // The conversation. A message is text: what the owner writes is what a person said, and the tool says so in its
        // description rather than pretending otherwise.
        name if name.starts_with("chat.") => match chat::call(chat, name, body) {
            Ok(data) => format!("{{\"ok\":true,\"data\":{}}}", data),
            Err(refusal) => format!("{{\"ok\":false,\"error\":{}}}", json::quote(&refusal)),
        },
        // The browser tools are one group with one road: the pipes this core listens on, and the host on the other end
        // of them. A refusal from the browser is a sentence, and the tool passes it on unchanged so it reads the same
        // from either core.
        name if name.starts_with("browser.") => match browser.call(name, body) {
            Ok(data) => format!("{{\"ok\":true,\"data\":{}}}", data),
            Err(refusal) => format!("{{\"ok\":false,\"error\":{}}}", json::quote(&refusal)),
        },
        // The phone's queue, as tools. The store is already this core's - the page writes it and the agent reads it - so
        // the three tools that read it are here rather than a round trip back to the host that used to own it.
        "commands.list" => {
            let data = chat.data_directory();
            let recent = queue::recent(&data, 10);
            let pending = recent.iter().filter(|command| command.state == queue::PENDING).count();
            let items: Vec<String> = recent
                .iter()
                .map(|command| {
                    let claimed = match &command.claimed_at {
                        Some(at) => json::quote(at),
                        None => "null".to_string(),
                    };
                    let finished = match &command.finished_at {
                        Some(at) => json::quote(at),
                        None => "null".to_string(),
                    };
                    let ok = match command.ok {
                        Some(value) => value.to_string(),
                        None => "null".to_string(),
                    };
                    let result = match &command.result {
                        Some(text) => json::quote(text),
                        None => "null".to_string(),
                    };
                    format!(
                        "{{\"id\":{},\"state\":{},\"text\":{},\"by\":{},\"at\":{},\"claimed_at\":{},\"finished_at\":{},\"ok\":{},\"result\":{}}}",
                        json::quote(&command.id),
                        json::quote(&command.state),
                        json::quote(&command.text),
                        json::quote(&command.by),
                        json::quote(&command.created_at),
                        claimed,
                        finished,
                        ok,
                        result
                    )
                })
                .collect();
            format!(
                "{{\"ok\":true,\"data\":{{\"pending\":{},\"from_the_owner\":true,\"commands\":[{}]}}}}",
                pending,
                items.join(",")
            )
        }
        "commands.claim" => {
            let data = chat.data_directory();
            let id = json::field(body, "id").unwrap_or_default();
            let by = json::field(body, "by").unwrap_or_default();
            match queue::claim(&data, &id, &by, time::now()) {
                Some(command) => format!(
                    "{{\"ok\":true,\"data\":{{\"claimed\":true,\"id\":{},\"text\":{},\"at\":{}}}}}",
                    json::quote(&command.id),
                    json::quote(&command.text),
                    json::quote(&command.created_at)
                ),
                None => "{\"ok\":true,\"data\":{\"claimed\":false,\"reason\":\"no command was waiting\"}}".to_string(),
            }
        }
        "commands.complete" => {
            let data = chat.data_directory();
            let id = json::field(body, "id").unwrap_or_default();
            let ok = json::bool_field(body, "ok").unwrap_or(false);
            let result = json::field(body, "result");
            let by = json::field(body, "by");
            let (command, refusal) = queue::complete(
                &data,
                &id,
                ok,
                result.as_deref().unwrap_or(""),
                by.as_deref().unwrap_or(""),
                time::now(),
            );
            match command {
                Some(command) => format!(
                    "{{\"ok\":true,\"data\":{{\"completed\":true,\"id\":{},\"state\":{}}}}}",
                    json::quote(&command.id),
                    json::quote(&command.state)
                ),
                None => format!(
                    "{{\"ok\":false,\"error\":{}}}",
                    json::quote(refusal.as_deref().unwrap_or("the answer was not written"))
                ),
            }
        }
        // The tasks store, as tools. The rows are the host's table, read and written through the same database file and
        // the same settings; what moved is who owns them. The runner still lives in the host - the work is a tool call,
        // and the tools are there - but a task's state is this store's to say.
        name if name.starts_with("tasks.") => {
            let db = Db::at(chat.data_directory().join("bridge.db"));
            let now = chat::iso8601_utc(std::time::SystemTime::now());
            match name {
                "tasks.list" => {
                    let limit = json::number_field(body, "limit").map(|value| value as i64).unwrap_or(50);
                    let state = json::field(body, "state");
                    tasks::tool_list(&db, limit, state.as_deref())
                }
                "tasks.status" => tasks::tool_status(&db, &json::field(body, "task_id").unwrap_or_default()),
                "tasks.result" => tasks::tool_result(&db, &json::field(body, "task_id").unwrap_or_default()),
                // The two writes an owner makes from outside the runner. They are the store's now, because the runner's
                // own writes moved: the core is the only writer of this table, so a cancel here and a transition there
                // cannot disagree about who won.
                "tasks.cancel" => tasks::tool_cancel(&db, &json::key_field(body, "task_id").unwrap_or_default(), &now),
                "tasks.resolve" => {
                    let note = json::key_field(body, "note");
                    tasks::tool_resolve(
                        &db,
                        &json::key_field(body, "task_id").unwrap_or_default(),
                        &json::key_field(body, "decision").unwrap_or_default(),
                        note.as_deref(),
                        &now,
                    )
                }
                // The tools that run work stay in the host: a task is a tool call, and the tools are there.
                _ => format!(
                    "{{\"ok\":false,\"error\":{}}}",
                    json::quote(&format!("{} runs work, and the work is in the host: this core keeps the task store", name))
                ),
            }
        }
        "bridge.status" => status::call(),
        // The two questions about the machine itself. Ping reads nothing, so a slow disk cannot make a live bridge look
        // dead; health reads what it can see and says which check it ran.
        "bridge.ping" => status::ping(),
        "bridge.health" => status::health_checks(&chat.data_directory()),
        // The owner's own words, read back. Marking a note read is a write to this core's own file and it happens after
        // the list is taken, so a note that fails to be marked still reaches the agent once rather than never.
        "notes.read" => {
            let data = chat.data_directory();
            let now = time::now();
            let unread: Vec<notes::Note> = notes::read_all(&data)
                .into_iter()
                .filter(|note| note.read_at.is_none())
                .take(20)
                .collect();
            let items: Vec<String> = unread
                .iter()
                .map(|note| {
                    format!(
                        "{{\"id\":{},\"task\":{},\"at\":{},\"text\":{}}}",
                        json::quote(&note.id),
                        json::quote(&note.task_id),
                        json::quote(&note.created_at),
                        json::quote(&note.text)
                    )
                })
                .collect();
            for note in &unread {
                notes::mark_read(&data, &note.id, now);
            }
            format!(
                "{{\"ok\":true,\"data\":{{\"count\":{},\"kind\":\"notes from the owner, not commands\",\"notes\":[{}]}}}}",
                unread.len(),
                items.join(",")
            )
        }
        "filesystem.write_text" => {
            let path = json::field(body, "path").unwrap_or_default();
            // The host's name first, then the name this core used before the two were reconciled: an agent that
            // writes one call has to be able to make it against either core.
            let text = match json::field(body, "content").or_else(|| json::field(body, "text")) {
                Some(text) => text,
                None => return "{\"ok\":false,\"error\":\"a write needs content\"}".to_string(),
            };
            let append = json::bool_field(body, "append").unwrap_or(false);
            match filesystem::write_text(root, &path, &text, append) {
                Ok(written) => format!(
                    "{{\"ok\":true,\"data\":{{\"path\":{},\"bytes_written\":{}}}}}",
                    json::quote(&written.path),
                    written.bytes
                ),
                Err(refusal) => format!("{{\"ok\":false,\"error\":{}}}", json::quote(&refusal)),
            }
        }
        "filesystem.read_text" => {
            let path = json::field(body, "path").unwrap_or_default();
            let limit = json::number_field(body, "max_bytes").or_else(|| json::number_field(body, "limit")).unwrap_or(64 * 1024) as usize;
            match filesystem::read_text(root, &path, limit) {
                Ok((text, truncated)) => format!(
                    "{{\"ok\":true,\"data\":{{\"path\":{},\"text\":{},\"truncated\":{}}}}}",
                    json::quote(&path),
                    json::quote(&text),
                    truncated
                ),
                Err(refusal) => format!("{{\"ok\":false,\"error\":{}}}", json::quote(&refusal)),
            }
        }
        "filesystem.list_directory" => {
            let path = json::field(body, "path").unwrap_or_default();
            let recursive = json::bool_field(body, "recursive").unwrap_or(false);
            let cap = json::number_field(body, "max_entries").or_else(|| json::number_field(body, "cap")).unwrap_or(500) as usize;
            match filesystem::list_directory(root, &path, recursive, cap) {
                Ok(entries) => {
                    let items: Vec<String> = entries
                        .iter()
                        .map(|entry| format!(
                            "{{\"name\":{},\"kind\":{},\"bytes\":{},\"modified\":{}}}",
                            json::quote(&entry.name),
                            json::quote(&entry.kind),
                            entry.bytes,
                            entry.modified
                        ))
                        .collect();
                    format!("{{\"ok\":true,\"data\":{{\"entries\":[{}]}}}}", items.join(","))
                }
                Err(refusal) => format!("{{\"ok\":false,\"error\":{}}}", json::quote(&refusal)),
            }
        }
        "filesystem.create_directory" => {
            let path = json::field(body, "path").unwrap_or_default();
            match filesystem::create_directory(root, &path) {
                Ok(made) => format!("{{\"ok\":true,\"data\":{{\"path\":{}}}}}", json::quote(&made)),
                Err(refusal) => format!("{{\"ok\":false,\"error\":{}}}", json::quote(&refusal)),
            }
        }
        "filesystem.delete" => {
            let path = json::field(body, "path").unwrap_or_default();
            let recursive = json::bool_field(body, "recursive").unwrap_or(false);
            match filesystem::delete(root, &path, recursive) {
                Ok(gone) => format!(
                    "{{\"ok\":true,\"data\":{{\"path\":{},\"deleted\":true}}}}",
                    json::quote(&gone)
                ),
                Err(refusal) => format!("{{\"ok\":false,\"error\":{}}}", json::quote(&refusal)),
            }
        }
        "filesystem.stat" => {
            let path = json::field(body, "path").unwrap_or_default();
            match filesystem::stat(root, &path) {
                Ok(info) => format!(
                    "{{\"ok\":true,\"data\":{{\"kind\":{},\"bytes\":{},\"modified\":{}}}}}",
                    json::quote(&info.kind),
                    info.bytes,
                    info.modified
                ),
                Err(refusal) => format!("{{\"ok\":false,\"error\":{}}}", json::quote(&refusal)),
            }
        }
        "filesystem.tail" => {
            let path = json::field(body, "path").unwrap_or_default();
            let lines = json::number_field(body, "lines").unwrap_or(40) as usize;
            match filesystem::tail(root, &path, lines) {
                Ok(text) => format!("{{\"ok\":true,\"data\":{{\"text\":{}}}}}", json::quote(&text)),
                Err(refusal) => format!("{{\"ok\":false,\"error\":{}}}", json::quote(&refusal)),
            }
        }
        "filesystem.hash" => {
            let path = json::field(body, "path").unwrap_or_default();
            let algorithm = json::field(body, "algorithm").unwrap_or_default();
            match filesystem::hash(root, &path, &algorithm) {
                Ok(digest) => format!("{{\"ok\":true,\"data\":{{\"sha256\":{}}}}}", json::quote(&digest)),
                Err(refusal) => format!("{{\"ok\":false,\"error\":{}}}", json::quote(&refusal)),
            }
        }
        "filesystem.search" => {
            let pattern = json::field(body, "pattern").unwrap_or_default();
            let cap = json::number_field(body, "max_results").or_else(|| json::number_field(body, "cap")).unwrap_or(200) as usize;
            match filesystem::search(root, &pattern, cap) {
                Ok(paths) => {
                    let items: Vec<String> = paths.iter().map(|path| json::quote(path)).collect();
                    format!("{{\"ok\":true,\"data\":{{\"paths\":[{}]}}}}", items.join(","))
                }
                Err(refusal) => format!("{{\"ok\":false,\"error\":{}}}", json::quote(&refusal)),
            }
        }
        "filesystem.read_base64" => {
            let path = json::field(body, "path").unwrap_or_default();
            let limit = json::number_field(body, "max_bytes").or_else(|| json::number_field(body, "limit")).unwrap_or(1024 * 1024) as usize;
            match filesystem::read_base64(root, &path, limit) {
                Ok((encoded, truncated)) => format!(
                    "{{\"ok\":true,\"data\":{{\"path\":{},\"base64\":{},\"truncated\":{}}}}}",
                    json::quote(&path),
                    json::quote(&encoded),
                    truncated
                ),
                Err(refusal) => format!("{{\"ok\":false,\"error\":{}}}", json::quote(&refusal)),
            }
        }
        "filesystem.write_base64" => {
            let path = json::field(body, "path").unwrap_or_default();
            let content = match json::field(body, "content_base64").or_else(|| json::field(body, "content")) {
                Some(content) => content,
                None => return "{\"ok\":false,\"error\":\"a write needs content_base64\"}".to_string(),
            };
            match filesystem::write_base64(root, &path, &content) {
                Ok(written) => format!(
                    "{{\"ok\":true,\"data\":{{\"path\":{},\"bytes_written\":{}}}}}",
                    json::quote(&written.path),
                    written.bytes
                ),
                Err(refusal) => format!("{{\"ok\":false,\"error\":{}}}", json::quote(&refusal)),
            }
        }
        "shell.run" => {
            let command = json::field(body, "command").unwrap_or_default();
            let timeout_ms = json::number_field(body, "timeout_seconds")
                .map(|seconds| seconds.saturating_mul(1000))
                .or_else(|| json::number_field(body, "timeout_ms"))
                .unwrap_or(60_000);
            let cap = json::number_field(body, "cap").unwrap_or(256 * 1024) as usize;
            match shell::run(&command, timeout_ms, cap) {
                Ok(output) => format!(
                    "{{\"ok\":true,\"data\":{{\"exit_code\":{},\"stdout\":{},\"stderr\":{},\"truncated\":{},\"timed_out\":{}}}}}",
                    output.exit_code,
                    json::quote(&output.stdout),
                    json::quote(&output.stderr),
                    output.truncated,
                    output.timed_out
                ),
                Err(refusal) => format!("{{\"ok\":false,\"error\":{}}}", json::quote(&refusal)),
            }
        }
        "process.list" => {
            let cap = json::number_field(body, "max").or_else(|| json::number_field(body, "cap")).unwrap_or(200) as usize;
            match process::list(cap) {
                Ok(list) => {
                    let items: Vec<String> = list
                        .iter()
                        .map(|entry| format!("{{\"pid\":{},\"name\":{}}}", entry.pid, json::quote(&entry.name)))
                        .collect();
                    format!("{{\"ok\":true,\"data\":{{\"processes\":[{}]}}}}", items.join(","))
                }
                Err(refusal) => format!("{{\"ok\":false,\"error\":{}}}", json::quote(&refusal)),
            }
        }
        "process.details" => {
            let pid = json::number_field(body, "pid").unwrap_or(0) as u32;
            match process::info(pid) {
                Ok(Some(found)) => format!(
                    "{{\"ok\":true,\"data\":{{\"pid\":{},\"name\":{}}}}}",
                    found.pid,
                    json::quote(&found.name)
                ),
                Ok(None) => "{\"ok\":false,\"error\":\"no process with that pid is running\"}".to_string(),
                Err(refusal) => format!("{{\"ok\":false,\"error\":{}}}", json::quote(&refusal)),
            }
        }
        "process.kill" => {
            let pid = json::number_field(body, "pid").unwrap_or(0) as u32;
            match process::kill(pid) {
                Ok(()) => format!("{{\"ok\":true,\"data\":{{\"pid\":{},\"stopped\":true}}}}", pid),
                Err(refusal) => format!("{{\"ok\":false,\"error\":{}}}", json::quote(&refusal)),
            }
        }
        other => format!("{{\"error\":\"registered but not implemented\",\"tool\":{}}}", json::quote(other)),
    }
}

/// Seconds since the epoch, which is what the waiting list compares.
fn seconds() -> u64 {
    std::time::SystemTime::now()
        .duration_since(std::time::UNIX_EPOCH)
        .map(|duration| duration.as_secs())
        .unwrap_or(0)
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

#[cfg(test)]
mod tests {
    use super::*;

    fn a_data_directory(name: &str) -> std::path::PathBuf {
        let folder = std::env::temp_dir().join(format!("bridge-core-startup-{}-{}", std::process::id(), name));
        let _ = std::fs::remove_dir_all(&folder);
        std::fs::create_dir_all(&folder).expect("a folder");
        folder
    }

    #[test]
    fn no_config_and_no_client_leaves_the_tunnel_unbuilt() {
        let folder = a_data_directory("empty");
        assert!(tunnel_at_startup(&folder.to_string_lossy()).is_none());
        let _ = std::fs::remove_dir_all(&folder);
    }

    #[test]
    fn a_config_and_a_client_beside_the_data_directory_build_one() {
        let folder = a_data_directory("client");
        std::fs::create_dir_all(folder.join("agents")).expect("a folder");
        // The name the host's own installer uses, so the lookup finds it the way it would on a real machine.
        std::fs::write(folder.join("agents").join("ngrok.exe"), b"not really a client").expect("a client");
        std::fs::write(
            folder.join("bridge.config.json"),
            r#"{"Tunnel":{"Provider":"ngrok","OriginPort":8790,"StartTimeoutSeconds":45}}"#,
        )
        .expect("a config");
        let supervisor = tunnel_at_startup(&folder.to_string_lossy()).expect("a supervisor");
        assert_eq!(supervisor.provider_name(), "ngrok");
        // Built, not started: a public address is a decision a person makes with a click.
        assert!(!supervisor.is_running());
        let _ = std::fs::remove_dir_all(&folder);
    }

    #[test]
    fn a_refused_setting_leaves_the_tunnel_unbuilt_rather_than_starting_something_the_host_would_refuse() {
        let folder = a_data_directory("refused");
        std::fs::create_dir_all(folder.join("agents")).expect("a folder");
        std::fs::write(folder.join("agents").join("ngrok.exe"), b"not really a client").expect("a client");
        std::fs::write(
            folder.join("bridge.config.json"),
            r#"{"Tunnel":{"Provider":"ngrok","StartTimeoutSeconds":1}}"#,
        )
        .expect("a config");
        assert!(tunnel_at_startup(&folder.to_string_lossy()).is_none());
        let _ = std::fs::remove_dir_all(&folder);
    }
}
