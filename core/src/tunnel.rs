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
                find(line, "https://").and_then(|start| trim_url(line, start))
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

    /// The arguments the client is started with. The origin is the loopback URL of the tunnel-origin listener, which
    /// refuses the admin API outright: a public visitor cannot reach the dashboard's token surface at all.
    pub fn arguments(
        &self,
        origin: &str,
        public_hostname: Option<&str>,
        config_path: Option<&str>,
        extra: Option<&str>,
        ca_pem: Option<&str>,
    ) -> String {
        let mut arguments = match self {
            Provider::Ngrok => {
                // --upstream-tls-verify with the bridge's own CA is the point of the hop being verified rather than
                // accepted blindly; ngrok does not verify its upstream by default, and that flag is what stops the
                // origin being the weak link.
                let mut text = format!("http {} --log stdout --log-format json --log-level info", origin);
                text.push_str(" --upstream-tls-verify");
                if let Some(pem) = ca_pem {
                    text.push_str(&format!(" --upstream-tls-verify-cas \"{}\"", pem));
                }
                text
            }
            // Funnel only listens on 443, 8443 or 10000, so it targets the origin port rather than the URL.
            Provider::Tailscale => format!("funnel --bg {}", origin.trim_end_matches('/')),
        };
        if let Some(host) = public_hostname {
            let host = host.trim().trim_end_matches('/');
            if !host.is_empty() && matches!(self, Provider::Ngrok) {
                arguments.push_str(&format!(" --url https://{}", host));
            }
        }
        if let Some(path) = config_path {
            if !path.trim().is_empty() {
                arguments.push_str(&format!(" --config \"{}\"", path));
            }
        }
        if let Some(extra) = extra {
            if !extra.trim().is_empty() {
                arguments.push(' ');
                arguments.push_str(extra.trim());
            }
        }
        arguments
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
        let arguments = Provider::Ngrok.arguments(
            "https://127.0.0.1:8790",
            Some("owner.ngrok.app"),
            Some("/data/tunnel/ngrok.yml"),
            Some("--region eu"),
            Some("/data/certs/ca.pem"),
        );
        assert!(arguments.contains("--upstream-tls-verify"), "{}", arguments);
        assert!(arguments.contains("--upstream-tls-verify-cas \"/data/certs/ca.pem\""), "{}", arguments);
        assert!(arguments.contains("--url https://owner.ngrok.app"), "{}", arguments);
        assert!(arguments.contains("--config \"/data/tunnel/ngrok.yml\""), "{}", arguments);
        assert!(arguments.ends_with("--region eu"), "{}", arguments);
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
