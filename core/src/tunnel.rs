//! The tunnel, as far as it is a decision rather than a process: which client to run, which line of its
//! output is the public address, what a rejection looks like, and what the window and the journal are told.
//!
//! This is the first half of the supervisor port and it is deliberately the half with the knowledge in it. The
//! second half - spawning the client, the kill-on-close job object, the health probe and the stop that confirms the
//! address is gone - needs a Windows dependency for the job object, and that arrives with its cost measured like the
//! two before it. Nothing calls this yet: the host still owns the tunnel until the supervisor moves whole, because a
//! core that could report a tunnel state it does not own would be a second answer to the same question.

use crate::json;

/// Which client carries the public address. ngrok is the default: a free account's reserved domain survives a
/// restart, and its edge passes Server-Sent Events, which the MCP transport needs. Tailscale Funnel is the swap-in.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum Provider {
    Ngrok,
    Tailscale,
}

impl Provider {
    /// The provider named in the host's config, defaulting to ngrok the way the host defaults it.
    pub fn named(configured: Option<&str>) -> Provider {
        match configured.map(|value| value.trim().to_lowercase()).as_deref() {
            Some("tailscale") => Provider::Tailscale,
            _ => Provider::Ngrok,
        }
    }

    pub fn name(&self) -> &'static str {
        match self {
            Provider::Ngrok => "ngrok",
            Provider::Tailscale => "tailscale",
        }
    }

    /// The public address in one line of the client's output, or None when the line carries none.
    ///
    /// ngrok logs JSON, and the address is the `url` field of the "started tunnel" event. The plain-text shapes are
    /// accepted too, because the agent's log format has changed across versions and a missed line must not read as a
    /// failed start. Tailscale prints an https address on a `.ts.net` host.
    pub fn parse_public_url(&self, line: &str) -> Option<String> {
        if line.trim().is_empty() {
            return None;
        }
        match self {
            Provider::Ngrok => {
                if let Some(marker) = find(line, "\"url\"") {
                    if let Some(start) = find(&line[marker..], "https://") {
                        return trim_url(line, marker + start);
                    }
                }
                // A line with no marker at all is some other log line. The markers are the ones an agent has used to
                // announce an address; anything else is ignored rather than scanned for a URL that might be the API's.
                let announced = find(line, "\"msg\"").is_some()
                    || find(line, "started tunnel").is_some()
                    || find(line, "url=").is_some();
                if !announced {
                    return None;
                }
                // A URL in an announcement line is only this tunnel's if it is on a host ngrok hands out. The agent
                // prints "visit https://dashboard.ngrok.com/signup" when it cannot open a session, and taking that as
                // the public address told the owner his machine was reachable from the internet when nothing was
                // answering - the dashboard showed ngrok's own signup page as his public address.
                find(line, "https://")
                    .and_then(|start| trim_url(line, start))
                    .filter(|url| is_public_ngrok_host(url))
            }
            Provider::Tailscale => {
                let start = find(line, "https://")?;
                if find(line, ".ts.net").is_none() {
                    return None;
                }
                trim_url(line, start)
            }
        }
    }

    /// A rejection the owner has to see, taken from the line the client printed. ngrok says it in the `err` field of
    /// a JSON line, or in a line carrying ERR_NGROK; both mean the same thing to him: the tunnel did not open.
    pub fn parse_error(&self, line: &str) -> Option<String> {
        match self {
            Provider::Ngrok => {
                for field in ["err", "error"] {
                    if let Some(value) = json::field(line, field) {
                        if !value.trim().is_empty() {
                            return Some(value);
                        }
                    }
                }
                if find(line, "ERR_NGROK").is_some() {
                    return Some(line.trim().to_string());
                }
                None
            }
            Provider::Tailscale => {
                if find(line, "error").is_some() || find(line, "failed").is_some() {
                    return Some(line.trim().to_string());
                }
                None
            }
        }
    }

    /// The arguments the client is started with, one element each.
    ///
    /// A list rather than a line on purpose: this process is started without a shell, so a quoted string would have to be
    /// split again by something, and the thing that splits it is the thing that gets a path with a space in it wrong. The
    /// origin is the loopback URL of the tunnel-origin listener, which refuses the admin API outright: a public visitor
    /// cannot reach the dashboard's token surface at all.
    pub fn argument_list(
        &self,
        origin: &str,
        public_hostname: Option<&str>,
        config_path: Option<&str>,
        extra: Option<&str>,
        ca_pem: Option<&str>,
    ) -> Vec<String> {
        let mut arguments: Vec<String> = match self {
            Provider::Ngrok => {
                // --upstream-tls-verify with the bridge's own CA is the point of the hop being verified rather than
                // accepted blindly; ngrok does not verify its upstream by default, and that flag is what stops the
                // origin being the weak link.
                let mut list: Vec<String> = [
                    "http",
                    origin,
                    "--log",
                    "stdout",
                    "--log-format",
                    "json",
                    "--log-level",
                    "info",
                    "--upstream-tls-verify",
                ]
                .iter()
                .map(|part| part.to_string())
                .collect();
                if let Some(pem) = ca_pem {
                    list.push("--upstream-tls-verify-cas".to_string());
                    list.push(pem.to_string());
                }
                list
            }
            // Funnel only listens on 443, 8443 or 10000, so it targets the origin port rather than the URL.
            Provider::Tailscale => vec![
                "funnel".to_string(),
                "--bg".to_string(),
                origin.trim_end_matches('/').to_string(),
            ],
        };
        if let Some(host) = public_hostname {
            let host = host.trim().trim_end_matches('/');
            if !host.is_empty() && matches!(self, Provider::Ngrok) {
                arguments.push("--url".to_string());
                arguments.push(format!("https://{}", host));
            }
        }
        if let Some(path) = config_path {
            if !path.trim().is_empty() {
                arguments.push("--config".to_string());
                arguments.push(path.to_string());
            }
        }
        if let Some(extra) = extra {
            // The extra arguments are the owner's own words in the config file, and they are split on whitespace here
            // because that is the only reading a single config value can have.
            arguments.extend(extra.split_whitespace().map(|part| part.to_string()));
        }
        arguments
    }

    /// The same list as one line, for the journal and for a log nobody has to re-join by eye.
    pub fn arguments(
        &self,
        origin: &str,
        public_hostname: Option<&str>,
        config_path: Option<&str>,
        extra: Option<&str>,
        ca_pem: Option<&str>,
    ) -> String {
        self.argument_list(origin, public_hostname, config_path, extra, ca_pem).join(" ")
    }
}

/// What a request to the public address actually reached.
///
/// The distinction is the whole point of asking: only the bridge's own health payload means the machine is reachable
/// through that address, and an edge that answers with an error page means it is not - which is a different sentence to
/// the owner, and on a free plan usually a quota rather than a dropped tunnel.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum ProbeOutcome {
    BridgeAnswered,
    EdgeRefused,
    Unreachable,
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct ProbeResult {
    pub outcome: ProbeOutcome,
    /// ngrok's own code (ERR_NGROK_4004 and so on) when the edge refused, because that is the one piece of information
    /// that says "quota" rather than "broken".
    pub edge_code: Option<String>,
    pub detail: String,
}

impl ProbeResult {
    /// The machine is reachable through the public address. Only the bridge answering qualifies.
    pub fn still_up(&self) -> bool {
        self.outcome == ProbeOutcome::BridgeAnswered
    }
}

/// The verdict on one answer from the public address: the status code and the first part of the body.
pub fn classify(status_code: u16, body: &str) -> ProbeResult {
    if (200..300).contains(&status_code) && body.contains("\"status\":\"ok\"") {
        return ProbeResult {
            outcome: ProbeOutcome::BridgeAnswered,
            edge_code: None,
            detail: "the bridge answered /health".to_string(),
        };
    }
    if let Some(code) = find_edge_code(body) {
        return ProbeResult {
            outcome: ProbeOutcome::EdgeRefused,
            edge_code: Some(code.clone()),
            detail: format!("the edge answered with {} and the bridge did not answer", code),
        };
    }
    match status_code {
        429 => refused("the edge answered 429 and the bridge did not answer"),
        402 => refused("the edge answered 402 and the bridge did not answer"),
        code if code >= 500 => ProbeResult {
            outcome: ProbeOutcome::Unreachable,
            edge_code: None,
            detail: format!("the address answered {} and nothing of ours came back", code),
        },
        code if code >= 300 => refused(&format!("the address answered {} and the bridge did not answer", code)),
        code => refused(&format!(
            "something answered {} but it was not the bridge's health payload",
            code
        )),
    }
}

fn refused(detail: &str) -> ProbeResult {
    ProbeResult {
        outcome: ProbeOutcome::EdgeRefused,
        edge_code: None,
        detail: detail.to_string(),
    }
}

/// The ERR_NGROK_xxxx code in an edge error page, or None when there is none.
pub fn find_edge_code(body: &str) -> Option<String> {
    let at = find(body, "err_ngrok_")?;
    let mut end = at;
    for (offset, character) in body[at..].char_indices() {
        if !(character.is_ascii_alphanumeric() || character == '_') {
            break;
        }
        end = at + offset + character.len_utf8();
    }
    let code = &body[at..end];
    if code.len() > "ERR_NGROK_".len() {
        Some(code.to_uppercase())
    } else {
        None
    }
}

/// What the public address answered: the status code and the first part of the body, which is all a verdict needs.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Answer {
    pub status: u16,
    pub body: String,
}

/// One request to the public address, over TLS, against the roots the machine trusts.
///
/// Hand-rolled on purpose: the core already links rustls for its own doors, and an HTTP client crate for a single GET
/// would be a second TLS stack and a dependency nobody measured. What it does not do is redirect, retry or parse
/// anything beyond the status line - the question is only whether our own health payload came back.
pub fn get(url: &str, timeout: std::time::Duration) -> Result<Answer, String> {
    let mut store = rustls::RootCertStore::empty();
    store.extend(webpki_roots::TLS_SERVER_ROOTS.iter().cloned());
    get_with_store(url, timeout, &store)
}

/// The same request against a given set of roots, so a test can trust one certificate and nothing else.
fn get_with_store(
    url: &str,
    timeout: std::time::Duration,
    store: &rustls::RootCertStore,
) -> Result<Answer, String> {
    use std::io::{Read, Write};
    use std::net::TcpStream;
    use std::sync::Arc;

    let (host, port, path) = split(url)?;
    #[allow(deprecated)]
    let provider = rustls::crypto::ring::default_provider();
    #[allow(deprecated)]
    let config = rustls::ClientConfig::builder_with_provider(Arc::new(provider))
        .with_safe_default_protocol_versions()
        .map_err(|error| format!("the client's protocol versions: {}", error))?
        .with_root_certificates(store.clone())
        .with_no_client_auth();

    let name = host
        .clone()
        .try_into()
        .map_err(|_| format!("{} is not a name a certificate can be checked against", host))?;
    let connection = rustls::ClientConnection::new(Arc::new(config), name)
        .map_err(|error| format!("the client could not be made: {}", error))?;
    let socket = TcpStream::connect((host.as_str(), port))
        .map_err(|error| format!("nothing answered on {}:{}: {}", host, port, error))?;
    let _ = socket.set_read_timeout(Some(timeout));
    let _ = socket.set_write_timeout(Some(timeout));

    let mut stream = rustls::StreamOwned::new(connection, socket);
    let request = format!("GET {} HTTP/1.1\r\nHost: {}\r\nConnection: close\r\n\r\n", path, host);
    stream
        .write_all(request.as_bytes())
        .map_err(|error| format!("the request could not be sent: {}", error))?;

    // The verdict needs the status line and enough of the body to recognise a payload or an edge code, not a page.
    let mut answer = Vec::new();
    let mut chunk = [0u8; 2048];
    loop {
        match stream.read(&mut chunk) {
            Ok(0) => break,
            Ok(read) => {
                answer.extend_from_slice(&chunk[..read]);
                if answer.len() >= 8192 {
                    break;
                }
            }
            Err(error) => {
                if answer.is_empty() {
                    return Err(format!("the answer could not be read: {}", error));
                }
                break;
            }
        }
    }

    let text = String::from_utf8_lossy(&answer).to_string();
    let status = text
        .lines()
        .next()
        .and_then(|line| line.split_whitespace().nth(1))
        .and_then(|code| code.parse::<u16>().ok())
        .ok_or_else(|| "the answer did not begin with a status line".to_string())?;
    let body = match text.find("\r\n\r\n") {
        Some(at) => text[at + 4..].to_string(),
        None => String::new(),
    };
    Ok(Answer { status, body })
}

/// The host, port and path a request needs, from an https URL.
fn split(url: &str) -> Result<(String, u16, String), String> {
    let rest = url
        .strip_prefix("https://")
        .ok_or_else(|| format!("{} is not an https address", url))?;
    let (authority, path) = match rest.find('/') {
        Some(at) => (&rest[..at], &rest[at..]),
        None => (rest, "/"),
    };
    let (host, port) = match authority.rsplit_once(':') {
        Some((host, port)) => (
            host.to_string(),
            port.parse::<u16>()
                .map_err(|_| format!("{} is not a port", port))?,
        ),
        None => (authority.to_string(), 443),
    };
    if host.is_empty() {
        return Err(format!("{} has no host in it", url));
    }
    Ok((host, port, path.to_string()))
}

/// Ask the public address for the bridge's health payload and read the answer into a verdict.
/// True when a URL is on a host ngrok actually publishes a tunnel on.
///
/// The agent's own log carries other URLs - the signup page, documentation, its API - and any of them taken as the
/// public address is a screen that says the machine is reachable when nothing is listening on it. That is exactly what
/// the owner saw: "REACHABLE FROM THE INTERNET" with the public address set to ngrok's signup page, while the old
/// reserved domain answered 404. Only the hosts ngrok hands out count.
fn is_public_ngrok_host(url: &str) -> bool {
    let rest = match url.strip_prefix("https://").or_else(|| url.strip_prefix("http://")) {
        Some(rest) => rest,
        None => return false,
    };
    let host = rest
        .split(['/', ':', '?', '#'])
        .next()
        .unwrap_or("")
        .trim_end_matches('.')
        .to_ascii_lowercase();
    let labels: Vec<&str> = host.split('.').collect();
    if labels.len() < 3 {
        return false;
    }
    // A tunnel host has a label of its own in front of the domain: abc123.ngrok-free.app. "ngrok.com" and
    // "dashboard.ngrok.com" do not.
    let domain = format!("{}.{}", labels[labels.len() - 2], labels[labels.len() - 1]);
    let first = labels[labels.len() - 3];
    matches!(domain.as_str(), "ngrok-free.app" | "ngrok-free.dev" | "ngrok.app" | "ngrok.dev" | "ngrok.io")
        && first != "dashboard"
        && first != "www"
}

pub fn probe_health(public_url: &str, timeout: std::time::Duration) -> ProbeResult {
    let mut store = rustls::RootCertStore::empty();
    store.extend(webpki_roots::TLS_SERVER_ROOTS.iter().cloned());
    probe_health_with(public_url, timeout, &store)
}

/// The same question against a given set of roots, which is how a test can trust one certificate and nothing else.
pub fn probe_health_with(
    public_url: &str,
    timeout: std::time::Duration,
    store: &rustls::RootCertStore,
) -> ProbeResult {
    let url = format!("{}/health", public_url.trim_end_matches('/'));
    match get_with_store(&url, timeout, store) {
        Ok(answer) => classify(answer.status, &answer.body),
        Err(error) => ProbeResult {
            outcome: ProbeOutcome::Unreachable,
            edge_code: None,
            detail: error,
        },
    }
}

/// Stop the client, then ask the public address whether anything of ours still answers there.
///
/// The order matters: the client is killed first, because asking while it is up would only prove it was up. One request
/// is made rather than a series - the host does the same, and a stop that waits politely is a stop the owner believes
/// while the machine is still reachable.
pub fn stop(mut running: Running, timeout: std::time::Duration) -> Result<(), String> {
    let url = running.url.clone();
    running.kill()?;
    let verdict = probe_health(&url, timeout);
    confirm_stopped(&verdict)
}

/// The kill-on-close guard, where the platform has one.
///
/// On Windows the client is placed in a job object the kernel destroys when this process dies, so a hard crash cannot
/// leave a machine reachable from the internet. Elsewhere there is no equivalent that costs nothing, and the guard is
/// inactive: the caller is told so rather than being left to assume it is covered.
pub mod guard {
    #[cfg(windows)]
    pub fn attach(child: &std::process::Child) -> bool {
        use std::os::windows::io::AsRawHandle;
        use windows_sys::Win32::Foundation::HANDLE;
        use windows_sys::Win32::System::JobObjects::{
            AssignProcessToJobObject, CreateJobObjectW, JobObjectExtendedLimitInformation, SetInformationJobObject,
            JOBOBJECT_EXTENDED_LIMIT_INFORMATION, JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE,
        };

        unsafe {
            let job = CreateJobObjectW(std::ptr::null(), std::ptr::null());
            if job.is_null() {
                return false;
            }
            let mut limits: JOBOBJECT_EXTENDED_LIMIT_INFORMATION = std::mem::zeroed();
            limits.BasicLimitInformation.LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE;
            let set = SetInformationJobObject(
                job,
                JobObjectExtendedLimitInformation,
                &limits as *const _ as *const std::ffi::c_void,
                std::mem::size_of::<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>() as u32,
            );
            if set == 0 {
                return false;
            }
            // The handle is deliberately never closed: it has to outlive this call and die with the process, which is
            // exactly what kill-on-close needs.
            AssignProcessToJobObject(job, child.as_raw_handle() as HANDLE) != 0
        }
    }

    #[cfg(not(windows))]
    pub fn attach(_child: &std::process::Child) -> bool {
        false
    }
}

/// What the host's config says about the tunnel, read the way the host reads it.
///
/// The defaults are the host's defaults, not convenient ones: the origin port is 8790 rather than the main port, the
/// start timeout is 45 seconds, the health check is minutes rather than seconds because every check is one request
/// against the provider's monthly quota, and a tunnel closes itself after four hours because forgetting to press
/// Disconnect is an oversight with a public address attached to it.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Settings {
    pub provider: String,
    pub public_hostname: String,
    pub enabled: bool,
    pub client_path: String,
    pub extra_arguments: String,
    pub start_timeout_seconds: u64,
    pub health_check_minutes: u64,
    pub origin_port: u16,
    pub auto_close_hours: u64,
}

impl Default for Settings {
    fn default() -> Settings {
        Settings {
            provider: "ngrok".to_string(),
            public_hostname: String::new(),
            enabled: false,
            client_path: String::new(),
            extra_arguments: String::new(),
            start_timeout_seconds: 45,
            health_check_minutes: 10,
            origin_port: 8790,
            auto_close_hours: 4,
        }
    }
}

impl Settings {
    /// The origin the client is pointed at: a loopback listener of the core's own, not the main door. The tunnel must
    /// never be able to reach the admin surface, so this is a different port and the routes on it are chosen by port.
    pub fn origin(&self) -> String {
        format!("https://127.0.0.1:{}", self.origin_port)
    }

    /// The rule the host learned the hard way in 1.15.0: the tunnel's origin port must not be the phone page's LAN
    /// port. The two doors look identical to a request, and a match hands tunnel traffic to the phone page's gate, so
    /// every agent-facing path answers 404 from outside. The host refuses to start in that state; so does this.
    pub fn validate(&self, lan_port: Option<u16>) -> Result<(), String> {
        if let Some(lan) = lan_port {
            if lan == self.origin_port {
                return Err(format!(
                    "the tunnel origin port {} is also the phone page's LAN port, so the two doors cannot be told apart; \
                     set Tunnel:OriginPort to a different port",
                    self.origin_port
                ));
            }
        }
        if self.start_timeout_seconds < 5 || self.start_timeout_seconds > 300 {
            return Err(format!(
                "the tunnel start timeout {} is outside the five to three hundred seconds the host allows",
                self.start_timeout_seconds
            ));
        }
        Ok(())
    }
}

/// Where the client is, in the host's own order of looking.
///
/// The order matters and is the host's: an explicit path first, then a copy beside the executable, then one on the PATH,
/// then the copy this product installed into its own data directory, then the conventional location the client's own
/// installer uses. The last two are why an owner who installed the agent once keeps working after an upgrade moved the
/// executable: the search finds it where it already is rather than asking him to install it again.
pub fn resolve_client(
    settings: &Settings,
    provider: Provider,
    exe_dir: &std::path::Path,
    data_dir: &std::path::Path,
    path_env: Option<&str>,
    local_app_data: Option<&std::path::Path>,
) -> Option<std::path::PathBuf> {
    if !settings.client_path.trim().is_empty() {
        let explicit = std::path::PathBuf::from(settings.client_path.trim());
        if explicit.is_file() {
            return Some(explicit);
        }
    }

    let names: &[&str] = match provider {
        Provider::Ngrok => &["ngrok.exe", "ngrok"],
        Provider::Tailscale => &["tailscale.exe", "tailscale"],
    };

    for name in names {
        let beside = exe_dir.join(name);
        if beside.is_file() {
            return Some(beside);
        }
        if let Some(path) = path_env {
            for directory in path.split(if cfg!(windows) { ';' } else { ':' }) {
                let directory = directory.trim();
                if directory.is_empty() {
                    continue;
                }
                let candidate = std::path::Path::new(directory).join(name);
                if candidate.is_file() {
                    return Some(candidate);
                }
            }
        }
    }

    match provider {
        Provider::Ngrok => {
            let managed = data_dir.join("agents").join("ngrok.exe");
            if managed.is_file() {
                return Some(managed);
            }
            if let Some(base) = local_app_data {
                let conventional = base.join("ngrok").join("ngrok.exe");
                if conventional.is_file() {
                    return Some(conventional);
                }
            }
            None
        }
        // Funnel's client is installed by Tailscale itself, beside its own program or on the PATH - and the loop above
        // has already looked in both. There is no managed copy of it and no conventional folder to guess at, so the
        // answer here is honestly "not found" rather than a path this code invented.
        Provider::Tailscale => None,
    }
}

/// The tunnel settings out of the host's config file, which is PascalCase and read case-insensitively here because the
/// host's own binding is case-insensitive.
pub fn settings_from(config: &str) -> Settings {
    let section = json::object_field(config, "Tunnel")
        .or_else(|| json::object_field(config, "tunnel"))
        .unwrap_or_default();
    let defaults = Settings::default();
    Settings {
        provider: text(&section, &["Provider"]).unwrap_or(defaults.provider),
        public_hostname: text(&section, &["PublicHostname"]).unwrap_or_default(),
        enabled: flag(&section, &["Enabled"]).unwrap_or(defaults.enabled),
        client_path: text(&section, &["ClientPath"]).unwrap_or_default(),
        extra_arguments: text(&section, &["ExtraArguments"]).unwrap_or_default(),
        start_timeout_seconds: number(&section, &["StartTimeoutSeconds"])
            .unwrap_or(defaults.start_timeout_seconds),
        health_check_minutes: number(&section, &["HealthCheckMinutes"])
            .unwrap_or(defaults.health_check_minutes),
        origin_port: number(&section, &["OriginPort"]).unwrap_or(defaults.origin_port as u64) as u16,
        auto_close_hours: number(&section, &["AutoCloseHours"]).unwrap_or(defaults.auto_close_hours),
    }
}

/// A string field under either spelling of its name.
fn text(section: &str, names: &[&str]) -> Option<String> {
    names
        .iter()
        .find_map(|name| json::field(section, name).or_else(|| json::field(section, &lower_first(name))))
}

fn number(section: &str, names: &[&str]) -> Option<u64> {
    names
        .iter()
        .find_map(|name| json::number_field(section, name).or_else(|| json::number_field(section, &lower_first(name))))
}

fn flag(section: &str, names: &[&str]) -> Option<bool> {
    names
        .iter()
        .find_map(|name| json::bool_field(section, name).or_else(|| json::bool_field(section, &lower_first(name))))
}

fn lower_first(name: &str) -> String {
    let mut characters = name.chars();
    match characters.next() {
        Some(first) => first.to_lowercase().collect::<String>() + characters.as_str(),
        None => String::new(),
    }
}

/// The tunnel as one thing: the client it runs, the state the window reads, and the two answers - start and stop.
///
/// It owns the child. Everything that could leave a machine reachable lives behind this: a start that fails kills what
/// it started, a stop is confirmed only when the bridge stops answering at the public address, and the guard is attached
/// before anything waits on the client.
pub struct Supervisor {
    provider: Provider,
    client: String,
    arguments: Vec<String>,
    state: std::sync::Mutex<State>,
    running: std::sync::Mutex<Option<Running>>,
    /// The roots the reachability question is asked against. The machine's own, unless a test says otherwise.
    roots: rustls::RootCertStore,
    /// How long a start waits for an address before it is a failure, and how long a question to the public address may
    /// take. Both come from the machine's settings; these are the host's defaults.
    start_timeout: std::time::Duration,
    probe_timeout: std::time::Duration,
}

impl Supervisor {
    pub fn new(provider: Provider, client: String, arguments: Vec<String>) -> Supervisor {
        let mut roots = rustls::RootCertStore::empty();
        roots.extend(webpki_roots::TLS_SERVER_ROOTS.iter().cloned());
        Supervisor::with_roots(provider, client, arguments, roots)
    }

    /// The same, trusting only what it is given. A test's own certificate, or a private address the machine reaches
    /// through a certificate of its own.
    pub fn with_roots(
        provider: Provider,
        client: String,
        arguments: Vec<String>,
        roots: rustls::RootCertStore,
    ) -> Supervisor {
        Supervisor {
            provider,
            client,
            arguments,
            state: std::sync::Mutex::new(State::default()),
            running: std::sync::Mutex::new(None),
            roots,
            start_timeout: std::time::Duration::from_secs(45),
            probe_timeout: std::time::Duration::from_secs(10),
        }
    }

    /// The two clocks the settings carry, in the form this uses.
    pub fn with_timeouts(mut self, start: std::time::Duration, probe: std::time::Duration) -> Supervisor {
        self.start_timeout = start;
        self.probe_timeout = probe;
        self
    }

    /// Start with the machine's own clock, and answer with the public address.
    pub fn start_now(&self, now: &str) -> Result<String, String> {
        self.start(self.start_timeout, now)
    }

    /// Stop with the machine's own clock, and confirm the address is gone.
    pub fn stop_now(&self) -> Result<(), String> {
        self.stop(self.probe_timeout)
    }

    pub fn start_timeout(&self) -> std::time::Duration {
        self.start_timeout
    }

    pub fn provider_name(&self) -> &'static str {
        self.provider.name()
    }

    /// Where the client this supervisor would run is. A supervisor only exists when one was found, so this is the answer
    /// to "which client" and `true` is the answer to "was one found" - the host reads both from here rather than looking
    /// again in its own order, which would be two answers to one question.
    pub fn client_path(&self) -> &str {
        &self.client
    }

    /// What the window shows and the journal records, in the host's field names.
    pub fn status(&self) -> String {
        self.state.lock().expect("the tunnel state").to_json()
    }

    /// Start the client, unless it is already running. The address it reported is the answer.
    pub fn start(&self, timeout: std::time::Duration, now: &str) -> Result<String, String> {
        let mut slot = self.running.lock().expect("the tunnel");
        if let Some(existing) = slot.as_ref() {
            return Ok(existing.url.clone());
        }
        let started = start(self.provider, &self.client, &self.arguments, timeout, now)?;
        let url = started.url.clone();
        let guard = started.crash_guard;
        *slot = Some(started);
        let mut state = self.state.lock().expect("the tunnel state");
        state.mark_started(&url, now);
        state.set_crash_guard(guard);
        Ok(url)
    }

    /// Stop the client and confirm the public address is gone. A stop that cannot be confirmed is reported as a failure
    /// with the reason, because "stopped" that still answers is the one thing this must never say.
    pub fn stop(&self, timeout: std::time::Duration) -> Result<(), String> {
        let taken = self.running.lock().expect("the tunnel").take();
        let Some(mut running) = taken else {
            return Ok(());
        };
        let url = running.url.clone();
        let killed = running.kill();
        let verdict = probe_health_with(&url, timeout, &self.roots);
        let answer = match killed {
            Err(error) => Err(error),
            Ok(()) => confirm_stopped(&verdict),
        };
        let mut state = self.state.lock().expect("the tunnel state");
        match &answer {
            Ok(()) => state.mark_stopped(None),
            Err(error) => state.mark_stopped(Some(error)),
        }
        answer
    }

    /// One look at the public address while the tunnel is up, recorded where the window reads it.
    pub fn watch(&self, timeout: std::time::Duration) -> Option<ProbeResult> {
        let url = self
            .running
            .lock()
            .expect("the tunnel")
            .as_ref()
            .map(|running| running.url.clone())?;
        let verdict = probe_health_with(&url, timeout, &self.roots);
        let mut state = self.state.lock().expect("the tunnel state");
        if verdict.still_up() {
            state.mark_reachable();
        } else {
            state.mark_unreachable(&describe(&verdict));
        }
        Some(verdict)
    }

    /// True while a client is held, which is what the process' own lifetime depends on.
    pub fn is_running(&self) -> bool {
        self.running.lock().expect("the tunnel").is_some()
    }
}

/// What one turn of the watch decided.
#[derive(Debug, Clone, PartialEq, Eq)]
pub enum Tick {
    /// Nothing is running, so there is nothing to ask.
    Idle,
    /// The public address was asked and the answer recorded.
    Probed(ProbeResult),
    /// The tunnel had been open longer than the cap and was closed. The reason is the stop's own answer.
    Closed(Result<(), String>),
}

impl Supervisor {
    /// One turn of the watch: close the tunnel if it has been open longer than the cap, otherwise ask the public
    /// address whether the bridge is still there.
    ///
    /// The cap exists because leaving a machine on the internet by accident is the failure this product can least
    /// afford, and forgetting to press Disconnect is not a decision - it is an oversight with a public address attached
    /// to it. It is checked on the same clock as the health check because both are "while it is up" questions.
    pub fn tick(&self, auto_close: Option<std::time::Duration>, probe_timeout: std::time::Duration) -> Tick {
        let open_for = {
            let slot = self.running.lock().expect("the tunnel");
            match slot.as_ref() {
                Some(running) => running.started.elapsed(),
                None => return Tick::Idle,
            }
        };
        if let Some(cap) = auto_close {
            if !cap.is_zero() && open_for >= cap {
                return Tick::Closed(self.stop(probe_timeout));
            }
        }
        match self.watch(probe_timeout) {
            Some(verdict) => Tick::Probed(verdict),
            None => Tick::Idle,
        }
    }

    /// The loop the core runs while a tunnel is up: one tick every `every`, until nothing is running.
    ///
    /// It is a thread rather than a timer because the core has no scheduler and does not need one for this: the only
    /// thing on the clock is a question every few minutes and a cap measured in hours.
    pub fn spawn_watch(
        self: &std::sync::Arc<Supervisor>,
        every: std::time::Duration,
        auto_close: Option<std::time::Duration>,
        probe_timeout: std::time::Duration,
    ) -> std::thread::JoinHandle<()> {
        let supervisor = std::sync::Arc::clone(self);
        std::thread::spawn(move || loop {
            std::thread::sleep(every);
            match supervisor.tick(auto_close, probe_timeout) {
                Tick::Idle => return,
                Tick::Probed(_) | Tick::Closed(_) => {}
            }
        })
    }
}

impl Drop for Supervisor {
    fn drop(&mut self) {
        // Dropping the supervisor must not drop a public address with it: the client is killed and reaped here, even
        // though the confirmation that the address is gone cannot be made from a destructor.
        if let Ok(mut slot) = self.running.lock() {
            if let Some(mut running) = slot.take() {
                let _ = running.kill();
            }
        }
    }
}

/// Whether a stop may be called confirmed, given what the public address answered afterwards.
///
/// The rule is one sentence and it is the reason this is a function with tests rather than an `if` in the supervisor: a
/// stop is confirmed only when the bridge is not answering at that address. An edge error page counts - the machine is
/// already unreachable, and the address is only being honest about it - while anything of ours still answering means the
/// tunnel is not stopped, whatever the client process did.
pub fn confirm_stopped(probe: &ProbeResult) -> Result<(), String> {
    if probe.still_up() {
        return Err("the public address still answers after the tunnel stopped".to_string());
    }
    Ok(())
}

/// The sentence the window shows about a probe that did not find the bridge.
pub fn describe(probe: &ProbeResult) -> String {
    match probe.outcome {
        ProbeOutcome::BridgeAnswered => "the bridge answered at the public address".to_string(),
        ProbeOutcome::EdgeRefused => match &probe.edge_code {
            Some(code) => format!("the edge refused with {}; the tunnel may have reached its plan's limit", code),
            None => format!("the edge answered but the bridge did not: {}", probe.detail),
        },
        ProbeOutcome::Unreachable => format!("the public address stopped answering: {}", probe.detail),
    }
}

/// A client that reported a public address and is still running.
///
/// Holding the child here is the point: whoever owns this owns the tunnel, and dropping it without stopping it would
/// leave a machine reachable with nothing watching it.
#[derive(Debug)]
pub struct Running {
    pub child: std::process::Child,
    pub url: String,
    pub started_at: String,
    /// The same moment as `started_at`, in the form a clock can subtract. The string is what the window shows; this is
    /// what decides whether the tunnel has been open longer than the cap.
    pub started: std::time::Instant,
    /// True when the client is in a job object the kernel destroys with this process. False is reported rather than
    /// assumed: an owner told "guarded" when it is not is worse off than one told the truth.
    pub crash_guard: bool,
}

impl Running {
    /// Stop the client and reap it. The confirmation that the public address no longer answers is the supervisor's
    /// step, because it needs a request to the internet and this file has no client for one yet.
    pub fn kill(&mut self) -> Result<(), String> {
        let _ = self.child.kill();
        self.child
            .wait()
            .map(|_| ())
            .map_err(|error| format!("the tunnel client could not be reaped: {}", error))
    }
}

enum Line {
    Text(String),
    Closed,
}

/// Start the client, read both of its streams, and answer with the public address it announced.
///
/// The wait is bounded: a client that starts and says nothing is a start that failed, and a caller left waiting on one
/// is a dashboard that never answers. A client that exits first is told apart from one that is merely slow, and the
/// rejection it printed is carried into the message rather than left in a log the owner will not read.
pub fn start(
    provider: Provider,
    client: &str,
    arguments: &[String],
    timeout: std::time::Duration,
    now: &str,
) -> Result<Running, String> {
    use std::io::{BufRead, BufReader};
    use std::process::{Command, Stdio};
    use std::sync::mpsc::{channel, RecvTimeoutError};

    let mut child = Command::new(client)
        .args(arguments)
        .stdout(Stdio::piped())
        .stderr(Stdio::piped())
        .spawn()
        .map_err(|error| format!("the {} client could not be started: {}", provider.name(), error))?;

    // Before anything else waits on the client: a start that fails must not leave an unguarded process behind, and a
    // crash between here and the return must not leave one reachable.
    let crash_guard = guard::attach(&child);

    let (sender, receiver) = channel::<Line>();
    for stream in [child.stdout.take().map(|pipe| Box::new(pipe) as Box<dyn std::io::Read + Send>),
                   child.stderr.take().map(|pipe| Box::new(pipe) as Box<dyn std::io::Read + Send>)]
        .into_iter()
        .flatten()
    {
        let sender = sender.clone();
        std::thread::spawn(move || {
            for line in BufReader::new(stream).lines() {
                match line {
                    Ok(text) => {
                        if sender.send(Line::Text(text)).is_err() {
                            return;
                        }
                    }
                    Err(_) => break,
                }
            }
            let _ = sender.send(Line::Closed);
        });
    }
    drop(sender);

    let deadline = std::time::Instant::now() + timeout;
    let mut closed = 0;
    let mut rejection: Option<String> = None;
    loop {
        let remaining = deadline.saturating_duration_since(std::time::Instant::now());
        if remaining.is_zero() {
            let _ = child.kill();
            let _ = child.wait();
            return Err(match rejection {
                Some(error) => format!("the tunnel client did not report a public address within {}s: {}", timeout.as_secs(), error),
                None => format!("the tunnel client did not report a public address within {}s", timeout.as_secs()),
            });
        }
        match receiver.recv_timeout(remaining) {
            Ok(Line::Text(text)) => {
                if let Some(url) = provider.parse_public_url(&text) {
                    return Ok(Running {
                        child,
                        url,
                        started_at: now.to_string(),
                        started: std::time::Instant::now(),
                        crash_guard,
                    });
                }
                if let Some(error) = provider.parse_error(&text) {
                    // Kept rather than acted on: an agent can print a rejection and keep running, and the answer the
                    // owner needs is the one that says the tunnel did not open, not the first line that looked bad.
                    rejection = Some(error);
                }
            }
            Ok(Line::Closed) => {
                closed += 1;
                if closed >= 2 {
                    let _ = child.kill();
                    let _ = child.wait();
                    return Err(match rejection {
                        Some(error) => format!("the tunnel client exited before it reported a public address: {}", error),
                        None => "the tunnel client exited before it reported a public address".to_string(),
                    });
                }
            }
            Err(RecvTimeoutError::Timeout) => continue,
            Err(RecvTimeoutError::Disconnected) => {
                closed = 2;
            }
        }
    }
}

/// The ngrok agent's config file, which is how its token reaches it. The token is quoted so a value with a colon in
/// it is still a string, and quotes inside it are dropped: the file is read by a parser, not by a person.
pub fn ngrok_config(token: &str) -> String {
    format!("version: 3\nagent:\n  authtoken: \"{}\"\n", token.replace('"', ""))
}

/// What the window shows and the journal records about the tunnel. The fields are the host's, because the dashboard
/// parses one shape.
#[derive(Debug, Clone, Default, PartialEq)]
pub struct State {
    pub running: bool,
    pub url: Option<String>,
    pub started_at: Option<String>,
    pub last_error: Option<String>,
    /// True when the client is in a job object that kills it if this process dies. A crash that leaves a machine
    /// reachable is the one outcome the job object exists to prevent, so the window is told when it is not.
    pub crash_guard: bool,
    /// False when the periodic check found the public address not answering.
    pub reachable: bool,
}

impl State {
    pub fn mark_started(&mut self, url: &str, now: &str) {
        self.running = true;
        self.url = Some(url.to_string());
        self.started_at = Some(now.to_string());
        self.last_error = None;
        self.reachable = true;
    }

    pub fn mark_stopped(&mut self, error: Option<&str>) {
        self.running = false;
        self.url = None;
        self.started_at = None;
        self.last_error = error.map(|text| text.to_string());
    }

    pub fn mark_error(&mut self, error: &str) {
        self.last_error = Some(error.to_string());
    }

    pub fn set_crash_guard(&mut self, active: bool) {
        self.crash_guard = active;
    }

    pub fn mark_reachable(&mut self) {
        self.reachable = true;
        self.last_error = None;
    }

    pub fn mark_unreachable(&mut self, reason: &str) {
        self.reachable = false;
        self.last_error = Some(reason.to_string());
    }

    /// The answer the dashboard's tunnel state reads, in the host's field names.
    pub fn to_json(&self) -> String {
        format!(
            "{{\"running\":{},\"publicUrl\":{},\"startedAt\":{},\"lastError\":{},\"crashGuard\":{},\"reachable\":{}}}",
            self.running,
            optional(&self.url),
            optional(&self.started_at),
            optional(&self.last_error),
            self.crash_guard,
            self.reachable
        )
    }
}

fn optional(value: &Option<String>) -> String {
    match value {
        Some(text) => json::quote(text),
        None => "null".to_string(),
    }
}

/// A case-insensitive find that returns a byte offset, which the slices above need.
fn find(haystack: &str, needle: &str) -> Option<usize> {
    haystack.to_lowercase().find(&needle.to_lowercase())
}

/// The URL that starts at `start`, ending at the first character that cannot be part of one in a log line. Trailing
/// punctuation is dropped because the address is quoted, or ends a sentence, more often than it ends a line.
fn trim_url(line: &str, start: usize) -> Option<String> {
    let mut end = start;
    for (offset, character) in line[start..].char_indices() {
        if character.is_whitespace() || character == '"' || character == '\\' || character == ',' || character == '}' {
            break;
        }
        end = start + offset + character.len_utf8();
    }
    let url = line[start..end].trim_end_matches(['.', ';', ')']);
    if url.len() > "https://".len() {
        Some(url.to_string())
    } else {
        None
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn a_help_line_offering_the_signup_page_is_not_this_tunnels_address() {
        // The agent prints this when it cannot open a session. Taking it as the public address told the owner his
        // machine was reachable from the internet while nothing answered on the address he was given, and the agent
        // prompt copied ngrok's own signup page as the place to connect to.
        let line = "ERR_NGROK_8012: visit https://dashboard.ngrok.com/signup to start a free account";
        assert_eq!(Provider::Ngrok.parse_public_url(line), None);
        assert_eq!(
            Provider::Ngrok.parse_public_url("started tunnel url=https://abc123.ngrok-free.dev"),
            Some("https://abc123.ngrok-free.dev".to_string())
        );
        // A reserved domain on the account's own subdomain is a real address and still reads.
        assert_eq!(
            Provider::Ngrok.parse_public_url("started tunnel url=https://unvocal-bubbly-glare.ngrok-free.dev"),
            Some("https://unvocal-bubbly-glare.ngrok-free.dev".to_string())
        );
    }

    #[test]
    fn the_ngrok_json_line_names_the_address() {
        let line = r#"{"t":"2026-12-31T08:00:00Z","msg":"started tunnel","url":"https://abc123.ngrok-free.app"}"#;
        assert_eq!(
            Provider::Ngrok.parse_public_url(line).as_deref(),
            Some("https://abc123.ngrok-free.app")
        );
    }

    #[test]
    fn an_older_plain_line_is_still_read() {
        let line = "started tunnel name=command_line addr=https://def456.ngrok-free.app";
        assert_eq!(
            Provider::Ngrok.parse_public_url(line).as_deref(),
            Some("https://def456.ngrok-free.app")
        );
    }

    #[test]
    fn a_line_with_no_address_in_it_is_not_one() {
        assert_eq!(Provider::Ngrok.parse_public_url(r#"{"msg":"starting web service"}"#), None);
        assert_eq!(Provider::Ngrok.parse_public_url(""), None);
    }

    #[test]
    fn the_hosts_rule_for_a_url_field_is_kept_even_where_it_is_loose() {
        // The host takes any line with a "url" field, not only the one that announces the tunnel. Ported as it is,
        // because a port that quietly improves a rule is how two implementations of one thing start to differ, and
        // this is the half of the tunnel that can see the public address. Tightening it is a change to make in both
        // places at once, on the day the tunnel moves - and this test fails there first.
        let line = r#"{"msg":"client session established","url":"https://api.ngrok.com"}"#;
        assert_eq!(
            Provider::Ngrok.parse_public_url(line).as_deref(),
            Some("https://api.ngrok.com")
        );
    }

    #[test]
    fn the_address_loses_its_trailing_punctuation() {
        let line = r#"{"msg":"started tunnel","url":"https://abc.ngrok-free.app"},"#;
        assert_eq!(
            Provider::Ngrok.parse_public_url(line).as_deref(),
            Some("https://abc.ngrok-free.app")
        );
    }

    #[test]
    fn tailscale_needs_its_own_host_shape() {
        let line = "https://bridge.tailnet.ts.net is available";
        assert_eq!(
            Provider::Tailscale.parse_public_url(line).as_deref(),
            Some("https://bridge.tailnet.ts.net")
        );
        assert_eq!(Provider::Tailscale.parse_public_url("https://example.com is available"), None);
    }

    #[test]
    fn a_rejected_token_is_reported_as_the_client_said_it() {
        let line = r#"{"err":"authentication failed: invalid authtoken"}"#;
        assert_eq!(
            Provider::Ngrok.parse_error(line).as_deref(),
            Some("authentication failed: invalid authtoken")
        );
        let plain = "ERROR:  ERR_NGROK_4018 authentication failed";
        assert!(Provider::Ngrok.parse_error(plain).is_some());
        assert_eq!(Provider::Ngrok.parse_error(r#"{"msg":"started tunnel"}"#), None);
    }

    #[test]
    fn the_origin_hop_is_verified_and_a_reserved_name_is_pinned() {
        let list = Provider::Ngrok.argument_list(
            "https://127.0.0.1:8790",
            Some("owner.ngrok.app"),
            Some("/data/tunnel/ngrok.yml"),
            Some("--region eu"),
            Some("/data/certs/ca.pem"),
        );
        // Each of these is one argument, so a path with a space in it is still one argument when the client gets it.
        let pairs: Vec<(&str, &str)> = list
            .windows(2)
            .map(|pair| (pair[0].as_str(), pair[1].as_str()))
            .collect();
        assert!(pairs.contains(&("--upstream-tls-verify-cas", "/data/certs/ca.pem")), "{:?}", list);
        assert!(pairs.contains(&("--url", "https://owner.ngrok.app")), "{:?}", list);
        assert!(pairs.contains(&("--config", "/data/tunnel/ngrok.yml")), "{:?}", list);
        assert!(list.iter().any(|part| part == "--upstream-tls-verify"), "{:?}", list);
        assert_eq!(list.last().map(String::as_str), Some("eu"), "{:?}", list);
        assert_eq!(list[0], "http");
        assert_eq!(list[1], "https://127.0.0.1:8790");
    }

    #[test]
    fn the_provider_name_is_the_hosts_own_word() {
        assert_eq!(Provider::named(Some("TailScale")).name(), "tailscale");
        assert_eq!(Provider::named(Some(" ngrok ")).name(), "ngrok");
        assert_eq!(Provider::named(None).name(), "ngrok");
    }

    #[test]
    fn the_config_file_quotes_the_token_and_drops_stray_quotes() {
        assert_eq!(ngrok_config("abc\"def"), "version: 3\nagent:\n  authtoken: \"abcdef\"\n");
    }

    /// A stand-in client: it prints one line and then waits, the way the real one announces an address and stays up.
    /// Windows has no shebang, so the stand-in there is cmd's own echo with a ping to keep the process alive.
    fn a_stand_in(line: Option<&str>, keep_running: bool) -> (String, Vec<String>) {
        // Every stand-in script gets a name nobody else is using, so no test can write one while another runs it.
        fn next_stand_in() -> u64 {
            static NEXT: std::sync::atomic::AtomicU64 = std::sync::atomic::AtomicU64::new(0);
            NEXT.fetch_add(1, std::sync::atomic::Ordering::Relaxed)
        }

        #[cfg(windows)]
        {
            let mut script = String::from("@echo off\r\n");
            if let Some(text) = line {
                script.push_str(&format!("echo {}\r\n", text));
            }
            if keep_running {
                script.push_str("ping -n 20 127.0.0.1 >nul\r\n");
            }
            // A name of its own for every call. Two tests whose stand-in line happened to be the same length shared a
            // path, so one was writing the file while the other was running it, and the kernel answered "Text file busy"
            // - a failure in the harness that read like a failure in the tunnel. (ci, 2027-01-01.)
            let path = std::env::temp_dir().join(format!(
                "bridge-tunnel-standin-{}-{}-{}.cmd",
                std::process::id(),
                next_stand_in(),
                line.map(|text| text.len()).unwrap_or(0)
            ));
            std::fs::write(&path, script).expect("a stand-in script");
            (path.to_string_lossy().to_string(), vec![])
        }
        #[cfg(not(windows))]
        {
            use std::os::unix::fs::PermissionsExt;
            let mut script = String::from("#!/bin/sh\n");
            if let Some(text) = line {
                script.push_str(&format!("echo '{}'\n", text));
            }
            if keep_running {
                script.push_str("sleep 20\n");
            }
            let path = std::env::temp_dir().join(format!(
                "bridge-tunnel-standin-{}-{}-{}-{}.sh",
                std::process::id(),
                next_stand_in(),
                line.map(|text| text.len()).unwrap_or(0),
                keep_running
            ));
            std::fs::write(&path, script).expect("a stand-in script");
            let mut permissions = std::fs::metadata(&path).expect("the script").permissions();
            permissions.set_mode(0o700);
            std::fs::set_permissions(&path, permissions).expect("an executable script");
            (path.to_string_lossy().to_string(), vec![])
        }
    }

    #[test]
    fn a_client_that_announces_an_address_is_a_running_tunnel() {
        let (client, arguments) = a_stand_in(Some(r#"{"msg":"started tunnel","url":"https://stand-in.ngrok-free.app"}"#), true);
        let mut running = start(
            Provider::Ngrok,
            &client,
            &arguments,
            std::time::Duration::from_secs(10),
            "2026-12-31T09:00:00Z",
        )
        .expect("a running tunnel");
        assert_eq!(running.url, "https://stand-in.ngrok-free.app");
        assert_eq!(running.started_at, "2026-12-31T09:00:00Z");
        // Nothing is left running: the tunnel is a public address, and a test that leaks one is a test that leaves a
        // machine reachable.
        running.kill().expect("the stand-in is stopped");
    }

    #[test]
    fn a_client_that_says_nothing_and_exits_is_a_failure_with_its_own_words() {
        let (client, arguments) = a_stand_in(Some(r#"{"err":"authentication failed: invalid authtoken"}"#), false);
        let error = start(Provider::Ngrok, &client, &arguments, std::time::Duration::from_secs(10), "now")
            .expect_err("a failed start");
        assert!(error.contains("exited before it reported a public address"), "{}", error);
        assert!(error.contains("invalid authtoken"), "{}", error);
    }

    #[test]
    fn a_client_that_never_speaks_times_out_instead_of_hanging_the_caller() {
        let (client, arguments) = a_stand_in(None, true);
        let error = start(Provider::Ngrok, &client, &arguments, std::time::Duration::from_millis(700), "now")
            .expect_err("a failed start");
        assert!(error.contains("did not report a public address within"), "{}", error);
    }

    #[test]
    fn only_the_bridges_own_health_payload_counts_as_reachable() {
        let answered = classify(200, r#"{"status":"ok","version":"1.20.0"}"#);
        assert!(answered.still_up());
        assert_eq!(answered.outcome, ProbeOutcome::BridgeAnswered);

        // A 200 that is not our payload is something else wearing the address.
        let impostor = classify(200, "<html>welcome</html>");
        assert!(!impostor.still_up());
        assert_eq!(impostor.outcome, ProbeOutcome::EdgeRefused);
    }

    #[test]
    fn an_edge_refusal_carries_the_code_that_says_quota_rather_than_broken() {
        let refused = classify(404, "<html>ERR_NGROK_4004 - your account is out of requests</html>");
        assert_eq!(refused.outcome, ProbeOutcome::EdgeRefused);
        assert_eq!(refused.edge_code.as_deref(), Some("ERR_NGROK_4004"));
        assert!(refused.detail.contains("ERR_NGROK_4004"), "{}", refused.detail);

        assert_eq!(classify(429, "").outcome, ProbeOutcome::EdgeRefused);
        assert_eq!(classify(402, "").outcome, ProbeOutcome::EdgeRefused);
    }

    #[test]
    fn a_server_error_is_nothing_answered_and_a_redirect_is_the_edge_talking() {
        assert_eq!(classify(502, "bad gateway").outcome, ProbeOutcome::Unreachable);
        assert_eq!(classify(301, "").outcome, ProbeOutcome::EdgeRefused);
    }

    #[test]
    fn the_edge_code_is_found_whatever_case_it_is_written_in() {
        assert_eq!(find_edge_code("see err_ngrok_1234 for details").as_deref(), Some("ERR_NGROK_1234"));
        assert_eq!(find_edge_code("ERR_NGROK_"), None);
        assert_eq!(find_edge_code("nothing here"), None);
    }

    #[test]
    fn a_stop_is_confirmed_only_when_nothing_of_ours_answers() {
        let still_up = classify(200, r#"{"status":"ok"}"#);
        assert!(confirm_stopped(&still_up).is_err());

        // The edge refusing is a confirmed stop: the machine is not reachable, and the address is only saying so.
        let refused = classify(404, "ERR_NGROK_4004");
        assert!(confirm_stopped(&refused).is_ok());

        let silent = classify(502, "bad gateway");
        assert!(confirm_stopped(&silent).is_ok());
    }

    #[test]
    fn a_refusal_at_the_edge_is_told_to_the_owner_as_a_limit_not_a_drop() {
        let refused = classify(404, "ERR_NGROK_4004");
        let sentence = describe(&refused);
        assert!(sentence.contains("ERR_NGROK_4004"), "{}", sentence);
        assert!(sentence.contains("limit"), "{}", sentence);

        let silent = classify(502, "bad gateway");
        assert!(describe(&silent).contains("stopped answering"), "{}", describe(&silent));
    }

    #[test]
    fn an_address_splits_into_what_a_request_needs() {
        assert_eq!(
            split("https://abc.ngrok-free.app/health").expect("an address"),
            ("abc.ngrok-free.app".to_string(), 443, "/health".to_string())
        );
        assert_eq!(
            split("https://127.0.0.1:8790").expect("an address"),
            ("127.0.0.1".to_string(), 8790, "/".to_string())
        );
        // Anything that is not https is refused rather than quietly downgraded: the question is whether the public
        // address answers, and a plaintext answer says nothing about that.
        assert!(split("http://abc.ngrok-free.app").is_err());
        assert!(split("https://").is_err());
    }

    /// One TLS server, serving one answer, with the certificate the test trusts. The client path is the real one: the
    /// same handshake, the same request, the same status-line reading - only the roots are the test's own.
    fn a_local_server(
        status_line: &'static str,
        body: &'static str,
    ) -> (u16, rustls::pki_types::CertificateDer<'static>) {
        use std::io::{Read, Write};
        use std::net::TcpListener;

        let certified = rcgen::generate_simple_self_signed(vec!["localhost".to_string()]).expect("a certificate");
        let identity = crate::tls::Identity::from_pem(certified.cert.pem().as_bytes(), certified.key_pair.serialize_pem().as_bytes())
            .expect("an identity");
        let config = identity.server_config().expect("a server config");
        let listener = TcpListener::bind("127.0.0.1:0").expect("a listener");
        let port = listener.local_addr().expect("an address").port();
        std::thread::spawn(move || {
            if let Ok((socket, _)) = listener.accept() {
                let mut connection = rustls::ServerConnection::new(config).expect("a connection");
                let mut socket = socket;
                let mut stream = rustls::Stream::new(&mut connection, &mut socket);
                let mut buffer = [0u8; 1024];
                let _ = stream.read(&mut buffer);
                let answer = format!("{}\r\nContent-Length: {}\r\nConnection: close\r\n\r\n{}", status_line, body.len(), body);
                let _ = stream.write_all(answer.as_bytes());
                let _ = stream.flush();
            }
        });
        (port, certified.cert.der().clone())
    }

    #[test]
    fn a_request_over_tls_reads_the_status_line_and_the_body() {
        let (port, certificate) = a_local_server("HTTP/1.1 200 OK", "{\"status\":\"ok\"}");
        let mut store = rustls::RootCertStore::empty();
        store.add(certificate).expect("the test root");
        let answer = get_with_store(
            &format!("https://localhost:{}/health", port),
            std::time::Duration::from_secs(5),
            &store,
        )
        .expect("an answer");
        assert_eq!(answer.status, 200);
        assert!(answer.body.contains("\"status\":\"ok\""), "{}", answer.body);
        assert!(classify(answer.status, &answer.body).still_up());
    }

    #[test]
    fn a_certificate_the_roots_do_not_know_is_refused() {
        let (port, _certificate) = a_local_server("HTTP/1.1 200 OK", "{\"status\":\"ok\"}");
        // The same server, trusted by nobody: an unknown certificate must fail rather than be accepted, which is the
        // whole reason the roots are a dependency.
        let error = get_with_store(
            &format!("https://localhost:{}/health", port),
            std::time::Duration::from_secs(5),
            &rustls::RootCertStore::empty(),
        )
        .expect_err("a refused certificate");
        assert!(!error.is_empty());
    }

    #[test]
    fn nothing_listening_is_an_unreachable_verdict_rather_than_an_error() {
        // A port nothing listens on: the verdict has to be a verdict, because the supervisor asks for one.
        let listener = std::net::TcpListener::bind("127.0.0.1:0").expect("a port");
        let port = listener.local_addr().expect("an address").port();
        drop(listener);
        let verdict = probe_health(&format!("https://127.0.0.1:{}", port), std::time::Duration::from_millis(700));
        assert_eq!(verdict.outcome, ProbeOutcome::Unreachable);
        assert!(!verdict.still_up());
        assert!(confirm_stopped(&verdict).is_ok());
    }

    #[cfg(not(windows))]
    #[test]
    fn the_guard_says_it_is_inactive_where_there_is_no_job_object() {
        let mut child = std::process::Command::new("sleep").arg("2").spawn().expect("a child");
        // False is the answer, and the caller is told: a stop elsewhere is the client's lifetime, not the kernel's.
        assert!(!guard::attach(&child));
        let _ = child.kill();
        let _ = child.wait();
    }

    #[cfg(windows)]
    #[test]
    fn the_job_object_holds_a_child_on_windows() {
        let mut child = std::process::Command::new("cmd")
            .args(["/c", "ping -n 10 127.0.0.1"])
            .spawn()
            .expect("a child");
        assert!(guard::attach(&child), "the job object could not take the child");
        let _ = child.kill();
        let _ = child.wait();
    }

    /// A server that keeps answering, for the case where a stop must not be called confirmed.
    fn a_persistent_server(body: &'static str) -> (u16, rustls::pki_types::CertificateDer<'static>) {
        use std::io::{Read, Write};
        use std::net::TcpListener;

        let certified = rcgen::generate_simple_self_signed(vec!["localhost".to_string()]).expect("a certificate");
        let identity = crate::tls::Identity::from_pem(
            certified.cert.pem().as_bytes(),
            certified.key_pair.serialize_pem().as_bytes(),
        )
        .expect("an identity");
        let config = identity.server_config().expect("a server config");
        let listener = TcpListener::bind("127.0.0.1:0").expect("a listener");
        let port = listener.local_addr().expect("an address").port();
        std::thread::spawn(move || {
            for socket in listener.incoming() {
                let Ok(socket) = socket else { continue };
                let config = config.clone();
                std::thread::spawn(move || {
                    let mut connection = rustls::ServerConnection::new(config).expect("a connection");
                    let mut socket = socket;
                    let mut stream = rustls::Stream::new(&mut connection, &mut socket);
                    let mut buffer = [0u8; 1024];
                    let _ = stream.read(&mut buffer);
                    let answer = format!(
                        "HTTP/1.1 200 OK\r\nContent-Length: {}\r\nConnection: close\r\n\r\n{}",
                        body.len(),
                        body
                    );
                    let _ = stream.write_all(answer.as_bytes());
                    let _ = stream.flush();
                });
            }
        });
        (port, certified.cert.der().clone())
    }

    #[test]
    fn a_supervisor_starts_reads_and_confirms_a_stop() {
        // One connection, then the port is closed: the watch asks and is answered, and by the time the stop asks, the
        // address is silent - which is exactly what a confirmed stop looks like from here.
        let (port, certificate) = a_local_server("HTTP/1.1 200 OK", "{\"status\":\"ok\"}");
        let mut roots = rustls::RootCertStore::empty();
        roots.add(certificate).expect("the test root");
        let url = format!("https://localhost:{}", port);
        let (client, arguments) = a_stand_in(Some(&format!("{{\"msg\":\"started tunnel\",\"url\":\"{}\"}}", url)), true);
        let supervisor = Supervisor::with_roots(Provider::Ngrok, client, arguments, roots);

        let started = supervisor
            .start(std::time::Duration::from_secs(10), "2026-12-31T09:00:00Z")
            .expect("a started tunnel");
        assert_eq!(started, url);
        assert!(supervisor.is_running());
        let status = supervisor.status();
        assert!(status.contains("\"running\":true"), "{}", status);
        assert!(status.contains(&format!("\"publicUrl\":\"{}\"", url)), "{}", status);

        let verdict = supervisor.watch(std::time::Duration::from_secs(5)).expect("a verdict");
        assert!(verdict.still_up(), "{:?}", verdict);

        supervisor.stop(std::time::Duration::from_secs(5)).expect("a confirmed stop");
        assert!(!supervisor.is_running());
        assert!(supervisor.status().contains("\"running\":false"), "{}", supervisor.status());
    }

    #[test]
    fn a_stop_that_cannot_be_confirmed_is_a_failure_and_says_so() {
        let (port, certificate) = a_persistent_server("{\"status\":\"ok\"}");
        let mut roots = rustls::RootCertStore::empty();
        roots.add(certificate).expect("the test root");
        let url = format!("https://localhost:{}", port);
        let (client, arguments) = a_stand_in(Some(&format!("{{\"msg\":\"started tunnel\",\"url\":\"{}\"}}", url)), true);
        let supervisor = Supervisor::with_roots(Provider::Ngrok, client, arguments, roots);
        supervisor
            .start(std::time::Duration::from_secs(10), "2026-12-31T09:00:00Z")
            .expect("a started tunnel");

        let error = supervisor
            .stop(std::time::Duration::from_secs(5))
            .expect_err("a stop that still answers");
        assert!(error.contains("still answers"), "{}", error);
        // The state says the same thing the answer did, so the window cannot disagree with the caller.
        assert!(supervisor.status().contains("still answers"), "{}", supervisor.status());
    }

    #[test]
    fn the_settings_come_out_of_the_hosts_file_with_the_hosts_defaults() {
        let config = r#"{
          "Server": { "Port": 8787 },
          "Tunnel": {
            "Provider": "ngrok",
            "PublicHostname": "owner.ngrok.app",
            "Enabled": false,
            "StartTimeoutSeconds": 45,
            "HealthCheckMinutes": 10,
            "OriginPort": 8790,
            "AutoCloseHours": 4
          }
        }"#;
        let settings = settings_from(config);
        assert_eq!(settings.provider, "ngrok");
        assert_eq!(settings.public_hostname, "owner.ngrok.app");
        assert_eq!(settings.origin_port, 8790);
        assert_eq!(settings.origin(), "https://127.0.0.1:8790");
        assert!(!settings.enabled);
        assert!(settings.validate(Some(8788)).is_ok());

        // A file with no tunnel section at all is the defaults, not an error: the host writes it that way on a fresh
        // install and the tunnel is simply off.
        let empty = settings_from("{}");
        assert_eq!(empty, Settings::default());
        assert!(!empty.enabled);
    }

    #[test]
    fn the_tunnel_port_may_not_be_the_phone_pages_port() {
        // 1.15.0 shipped with the two equal, and every agent-facing path answered 404 from outside.
        let mut settings = Settings::default();
        assert!(settings.validate(Some(8788)).is_ok());
        let error = settings.validate(Some(8790)).expect_err("a refused setting");
        assert!(error.contains("cannot be told apart"), "{}", error);

        settings.origin_port = 1234;
        settings.start_timeout_seconds = 2;
        assert!(settings.validate(None).is_err());
    }

    #[test]
    fn a_turn_of_the_watch_closes_a_tunnel_that_has_been_open_too_long() {
        let (port, certificate) = a_persistent_server("{\"status\":\"ok\"}");
        let mut roots = rustls::RootCertStore::empty();
        roots.add(certificate).expect("the test root");
        let url = format!("https://localhost:{}", port);
        let (client, arguments) = a_stand_in(Some(&format!("{{\"msg\":\"started tunnel\",\"url\":\"{}\"}}", url)), true);
        let supervisor = Supervisor::with_roots(Provider::Ngrok, client, arguments, roots);
        supervisor
            .start(std::time::Duration::from_secs(10), "2026-12-31T09:00:00Z")
            .expect("a started tunnel");

        // Nothing running means nothing to ask.
        let idle = Supervisor::new(Provider::Ngrok, String::new(), Vec::new());
        assert_eq!(idle.tick(None, std::time::Duration::from_millis(100)), Tick::Idle);

        // Long enough for a one-millisecond cap to have passed: the clock is the tunnel's own.
        std::thread::sleep(std::time::Duration::from_millis(5));
        // A cap already passed: the turn closes the tunnel, and says how that went. The stop cannot be confirmed here
        // because the address keeps answering, which is exactly the failure the caller must be able to see.
        let closed = supervisor.tick(Some(std::time::Duration::from_millis(1)), std::time::Duration::from_secs(5));
        match closed {
            Tick::Closed(Err(error)) => assert!(error.contains("still answers"), "{}", error),
            other => panic!("expected a closed tunnel, got {:?}", other),
        }
        assert!(!supervisor.is_running());
    }

    #[test]
    fn the_client_is_looked_for_where_the_host_looks_for_it() {
        let root = std::env::temp_dir().join(format!("bridge-tunnel-client-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&root);
        let exe_dir = root.join("app");
        let data_dir = root.join("data");
        let path_dir = root.join("bin");
        let local_app_data = root.join("local");
        for folder in [&exe_dir, &data_dir.join("agents"), &path_dir, &local_app_data.join("ngrok")] {
            std::fs::create_dir_all(folder).expect("a folder");
        }

        let mut settings = Settings::default();
        // Nothing anywhere: the caller is told there is no client rather than being handed a name to fail on later.
        assert_eq!(
            resolve_client(&settings, Provider::Ngrok, &exe_dir, &data_dir, None, Some(&local_app_data)),
            None
        );

        // The conventional install the agent's own installer makes is found last.
        std::fs::write(local_app_data.join("ngrok").join("ngrok.exe"), b"x").expect("a client");
        let found = resolve_client(&settings, Provider::Ngrok, &exe_dir, &data_dir, None, Some(&local_app_data))
            .expect("the conventional client");
        assert!(found.ends_with("ngrok.exe"));

        // The copy this product installed into its own data directory wins over the conventional one.
        std::fs::write(data_dir.join("agents").join("ngrok.exe"), b"x").expect("a client");
        let found = resolve_client(&settings, Provider::Ngrok, &exe_dir, &data_dir, None, Some(&local_app_data))
            .expect("the managed client");
        assert!(found.starts_with(&data_dir), "{}", found.display());

        // One on the PATH wins over both.
        let path_name = if cfg!(windows) { "ngrok.exe" } else { "ngrok" };
        std::fs::write(path_dir.join(path_name), b"x").expect("a client");
        let found = resolve_client(
            &settings,
            Provider::Ngrok,
            &exe_dir,
            &data_dir,
            Some(&path_dir.to_string_lossy()),
            Some(&local_app_data),
        )
        .expect("the client on the path");
        assert!(found.starts_with(&path_dir), "{}", found.display());

        // A copy beside the executable wins over everything, and an explicit path wins over that.
        std::fs::write(exe_dir.join(path_name), b"x").expect("a client");
        let found = resolve_client(
            &settings,
            Provider::Ngrok,
            &exe_dir,
            &data_dir,
            Some(&path_dir.to_string_lossy()),
            Some(&local_app_data),
        )
        .expect("the client beside the executable");
        assert!(found.starts_with(&exe_dir), "{}", found.display());

        let explicit = root.join("my-ngrok");
        std::fs::write(&explicit, b"x").expect("a client");
        settings.client_path = explicit.to_string_lossy().to_string();
        let found = resolve_client(
            &settings,
            Provider::Ngrok,
            &exe_dir,
            &data_dir,
            Some(&path_dir.to_string_lossy()),
            Some(&local_app_data),
        )
        .expect("the explicit client");
        assert_eq!(found, explicit);

        let _ = std::fs::remove_dir_all(&root);
    }

    #[test]
    fn a_started_tunnel_is_a_url_a_start_time_and_no_error() {
        let mut state = State::default();
        state.mark_error("an older failure");
        state.mark_started("https://abc.ngrok-free.app", "2026-12-31T08:00:00Z");
        assert!(state.running);
        assert!(state.reachable);
        assert_eq!(state.last_error, None);
        let json = state.to_json();
        assert!(json.contains("\"publicUrl\":\"https://abc.ngrok-free.app\""), "{}", json);
        assert!(json.contains("\"lastError\":null"), "{}", json);
    }

    #[test]
    fn a_stopped_tunnel_keeps_the_reason_it_stopped() {
        let mut state = State::default();
        state.mark_started("https://abc.ngrok-free.app", "2026-12-31T08:00:00Z");
        state.mark_stopped(Some("the public address still answers after the tunnel stopped"));
        assert!(!state.running);
        assert_eq!(state.url, None);
        assert_eq!(
            state.last_error.as_deref(),
            Some("the public address still answers after the tunnel stopped")
        );
    }
}
