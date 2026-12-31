//! The phone page's state, read side: what is paired, what code is live, and what the owner has queued from his phone.
//!
//! Three files the host writes and this core only reads, each with the host's own rules: an unreadable file is no sessions
//! rather than an error (the owner pairs again, which is recoverable, while serving a session out of a half-written file is
//! not), an expired code is no code, and a queue that cannot be read is an empty queue with the count the window shows.
//!
//! The session token is deliberately not part of any type here. It is what a phone keeps for its whole life, and a reader
//! that can hand it out is a reader that can leak it; the dashboard has never shown it and this cannot.

use crate::json;
use crate::time;

/// What the host's config says about the phone page, read the way the host reads it.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Settings {
    pub enabled: bool,
    pub lan_enabled: bool,
    pub lan_port: u16,
    pub token_lifetime_hours: i64,
    /// The port the host serves the page on. The phone page is the host's, so a loopback address in an answer has to be
    /// the host's port and not this core's own door - they are different doors, and only one of them is a page.
    pub server_port: u16,
}

impl Default for Settings {
    fn default() -> Settings {
        Settings { enabled: false, lan_enabled: true, lan_port: 8788, token_lifetime_hours: 720, server_port: 8787 }
    }
}

/// The phone settings out of the host's config file.
pub fn settings_from(config: &str) -> Settings {
    let section = json::object_field(config, "Mobile")
        .or_else(|| json::object_field(config, "mobile"))
        .unwrap_or_default();
    let defaults = Settings::default();
    let server = json::object_field(config, "Server")
        .or_else(|| json::object_field(config, "server"))
        .unwrap_or_default();
    Settings {
        server_port: number(&server, &["Port"]).unwrap_or(defaults.server_port as u64) as u16,
        enabled: flag(&section, &["Enabled"]).unwrap_or(defaults.enabled),
        lan_enabled: flag(&section, &["LanEnabled"]).unwrap_or(defaults.lan_enabled),
        lan_port: number(&section, &["LanPort"]).unwrap_or(defaults.lan_port as u64) as u16,
        token_lifetime_hours: number(&section, &["TokenLifetimeHours"]).unwrap_or(defaults.token_lifetime_hours as u64)
            as i64,
    }
}

/// One phone that paired. No token, and no device id: the window shows a label, a time and an expiry, and nothing else is
/// needed to decide whether a session should be cut off.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Session {
    pub id: String,
    pub label: String,
    pub created_at: String,
    pub last_used_at: String,
    pub expires_at: String,
}

/// The live sessions, newest last, in the order the host keeps them.
pub fn sessions(data_dir: &std::path::Path, now: i64) -> Vec<Session> {
    let text = std::fs::read_to_string(data_dir.join("mobile.sessions.json")).unwrap_or_default();
    objects_in(&text)
        .into_iter()
        .filter(|entry| !time::has_passed(&text_field(entry, "ExpiresAt"), now))
        .map(|entry| Session {
            id: text_field(&entry, "Id"),
            label: text_field(&entry, "Label"),
            created_at: text_field(&entry, "CreatedAt"),
            last_used_at: text_field(&entry, "LastUsedAt"),
            expires_at: text_field(&entry, "ExpiresAt"),
        })
        .collect()
}

/// A live pairing code and when it stops working. Expired is no code: the owner asks for a new one.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct PairingCode {
    pub code: String,
    pub expires_at: String,
}

pub fn pairing_code(data_dir: &std::path::Path, now: i64) -> Option<PairingCode> {
    let text = std::fs::read_to_string(data_dir.join("mobile.pairing")).ok()?;
    let mut lines = text.lines();
    let code = lines.next()?.trim().to_string();
    let expires_at = lines.next()?.trim().to_string();
    if code.is_empty() || time::has_passed(&expires_at, now) {
        return None;
    }
    Some(PairingCode { code, expires_at })
}

/// Spend a code: true at most once per code.
///
/// A wrong or expired code leaves the file alone, so a typo does not burn the code the owner is looking at; a code that is
/// accepted is deleted before the caller is told yes, so a log line, a screenshot or a history entry that caught it later
/// is worth nothing. The comparison is over every byte and not up to the first difference.
pub fn redeem(data_dir: &std::path::Path, code: &str, now: i64) -> bool {
    let Some(current) = pairing_code(data_dir, now) else {
        return false;
    };
    let offered = code.trim().to_ascii_uppercase();
    if offered.is_empty() || !constant_time_eq(&current.code, &offered) {
        return false;
    }
    std::fs::remove_file(data_dir.join("mobile.pairing")).is_ok()
}

fn constant_time_eq(expected: &str, provided: &str) -> bool {
    let expected = expected.as_bytes();
    let provided = provided.as_bytes();
    if expected.len() != provided.len() {
        return false;
    }
    let mut difference = 0u8;
    for (left, right) in expected.iter().zip(provided.iter()) {
        difference |= left ^ right;
    }
    difference == 0
}

/// Mint a code and write it where the page reads it, with the host's own lifetime: ten minutes by default, clamped to an
/// hour, and eight characters from the readable alphabet.
///
/// The file is two lines - the code, then the moment it stops working - because that is the shape the host writes and the
/// phone page reads. Writing it here is the core taking over the one thing that used to make a code: a pairing code that
/// two processes could mint is a code with two owners, and the file would belong to whichever wrote last.
pub fn mint_pairing_code(
    data_dir: &std::path::Path,
    lifetime_minutes: i64,
) -> Result<PairingCode, String> {
    let minutes = lifetime_minutes.clamp(1, 60);
    let code = crate::random::code(8)?;
    let expires = std::time::SystemTime::now() + std::time::Duration::from_secs((minutes * 60) as u64);
    let expires_at = crate::chat::iso8601_utc(expires);

    std::fs::create_dir_all(data_dir).map_err(|error| format!("the code could not be written: {}", error))?;
    let path = data_dir.join("mobile.pairing");
    std::fs::write(&path, format!("{}\n{}\n", code, expires_at))
        .map_err(|error| format!("the code could not be written: {}", error))?;
    #[cfg(unix)]
    {
        use std::os::unix::fs::PermissionsExt;
        // The code is a secret for ten minutes; the file is not for anyone else on the machine.
        let _ = std::fs::set_permissions(&path, std::fs::Permissions::from_mode(0o600));
    }
    Ok(PairingCode { code, expires_at })
}

/// What the owner has queued and the agent has not answered: the count, and when the oldest one was asked.
pub fn waiting_commands(data_dir: &std::path::Path) -> (usize, Option<String>) {
    let text = std::fs::read_to_string(data_dir.join("mobile.commands.json")).unwrap_or_default();
    let waiting: Vec<String> = objects_in(&text)
        .into_iter()
        .filter(|entry| text_field(entry, "State").eq_ignore_ascii_case("pending"))
        .map(|entry| text_field(&entry, "CreatedAt"))
        .collect();
    let oldest = waiting
        .iter()
        .filter(|at| !at.is_empty())
        .min()
        .cloned();
    (waiting.len(), oldest)
}

/// The address to put in front of a phone, or None when this machine has none.
///
/// The route the kernel picks for the default gateway is the interface a phone on the same wifi can reach: an adapter that
/// is up but routes nowhere - a disconnected VPN, a Hyper-V switch - is not the one a packet to the outside world leaves
/// by, and showing its address would send the owner to a page that never answers. No packets are sent to find it out.
pub fn lan_origin(lan_port: u16) -> Option<String> {
    let socket = std::net::UdpSocket::bind("0.0.0.0:0").ok()?;
    // A connect on a UDP socket only sets the route; nothing leaves the machine.
    socket.connect("10.255.255.255:1").ok()?;
    let address = socket.local_addr().ok()?;
    let ip = address.ip();
    if ip.is_loopback() || ip.is_unspecified() {
        return None;
    }
    // Private ranges only, the host's rule: a public address here would be the wrong way round.
    let private = match ip {
        std::net::IpAddr::V4(v4) => v4.is_private() || v4.is_link_local(),
        std::net::IpAddr::V6(_) => false,
    };
    if !private {
        return None;
    }
    Some(format!("https://{}:{}", ip, lan_port))
}

/// The whole answer the dashboard's mobile route reads, in the host's field names, for the parts this core owns. The
/// addresses are passed in because they are the machine's - the LAN one from the host's network view, the tunnel's from
/// the supervisor - and this file has no business guessing either.
pub fn status_json(
    data_dir: &std::path::Path,
    now: i64,
    settings: &Settings,
    lan_origin: Option<&str>,
    tunnel_origin: Option<&str>,
    server_port: u16,
) -> String {
    let sessions = if settings.enabled { sessions(data_dir, now) } else { Vec::new() };
    let code = if settings.enabled { pairing_code(data_dir, now) } else { None };
    let (waiting, oldest) = if settings.enabled { waiting_commands(data_dir) } else { (0, None) };

    let lan_origin = if settings.enabled && settings.lan_enabled { lan_origin } else { None };
    let origin = lan_origin
        .map(|value| value.to_string())
        .or_else(|| tunnel_origin.map(|value| value.to_string()))
        .unwrap_or_else(|| format!("http://127.0.0.1:{}", server_port));
    let page = "/m";
    let expires_at = sessions.iter().map(|session| session.expires_at.clone()).min();

    let rows: Vec<String> = sessions
        .iter()
        .map(|session| {
            format!(
                "{{\"id\":{},\"label\":{},\"createdAt\":{},\"lastUsedAt\":{},\"expiresAt\":{}}}",
                json::quote(&session.id),
                json::quote(&session.label),
                json::quote(&session.created_at),
                json::quote(&session.last_used_at),
                json::quote(&session.expires_at)
            )
        })
        .collect();

    format!(
        "{{\"enabled\":{},\"origin\":{},\"pageUrl\":{},\"lanOrigin\":{},\"lanPageUrl\":{},\"lanPort\":{},\"lanEnabled\":{},\
\"tunnelOrigin\":{},\"lifetimeHours\":{},\"expiresAt\":{},\"pairingCode\":{},\"pairingExpiresAt\":{},\"commandsWaiting\":{},\
\"oldestCommandAt\":{},\"sessions\":[{}],\"url\":{}}}",
        settings.enabled,
        json::quote(&origin),
        json::quote(&format!("{}{}", origin, page)),
        optional(&lan_origin.map(|value| value.to_string())),
        optional(&lan_origin.map(|value| format!("{}{}", value, page))),
        settings.lan_port,
        settings.lan_enabled,
        optional(&tunnel_origin.map(|value| value.to_string())),
        settings.token_lifetime_hours,
        optional(&expires_at),
        optional(&code.as_ref().map(|pairing| pairing.code.clone())),
        optional(&code.as_ref().map(|pairing| pairing.expires_at.clone())),
        waiting,
        optional(&oldest),
        rows.join(","),
        optional(&code.map(|pairing| format!("{}{}/{}", origin, page, pairing.code)))
    )
}

fn optional(value: &Option<String>) -> String {
    match value {
        Some(text) => json::quote(text),
        None => "null".to_string(),
    }
}

/// One string field of an object, trying the host's capitalisation and the lower-case spelling a JSON writer might use.
fn text_field(entry: &str, name: &str) -> String {
    json::field(entry, name).unwrap_or_else(|| json::field(entry, &lower_first(name)).unwrap_or_default())
}

fn number(section: &str, names: &[&str]) -> Option<u64> {
    names.iter().find_map(|name| {
        json::number_field(section, name).or_else(|| json::number_field(section, &lower_first(name)))
    })
}

fn flag(section: &str, names: &[&str]) -> Option<bool> {
    names.iter().find_map(|name| {
        json::bool_field(section, name).or_else(|| json::bool_field(section, &lower_first(name)))
    })
}

fn lower_first(name: &str) -> String {
    let mut characters = name.chars();
    match characters.next() {
        Some(first) => first.to_lowercase().collect::<String>() + characters.as_str(),
        None => String::new(),
    }
}

/// The objects in a JSON array, as their own text. Hand-split rather than parsed into a tree, for the same reason the rest
/// of this crate writes JSON by hand: the shapes here are three known files, and a tree would be a dependency for them.
/// Nesting is counted so an object inside an object does not end the outer one early.
fn objects_in(text: &str) -> Vec<String> {
    let mut objects = Vec::new();
    let mut depth = 0usize;
    let mut start: Option<usize> = None;
    let mut in_string = false;
    let mut escaped = false;
    for (index, character) in text.char_indices() {
        if in_string {
            if escaped {
                escaped = false;
            } else if character == '\\' {
                escaped = true;
            } else if character == '"' {
                in_string = false;
            }
            continue;
        }
        match character {
            '"' => in_string = true,
            '{' => {
                if depth == 0 {
                    start = Some(index);
                }
                depth += 1;
            }
            '}' => {
                depth = depth.saturating_sub(1);
                if depth == 0 {
                    if let Some(from) = start.take() {
                        objects.push(text[from..=index].to_string());
                    }
                }
            }
            _ => {}
        }
    }
    objects
}

#[cfg(test)]
mod tests {
    use super::*;

    fn a_folder(name: &str) -> std::path::PathBuf {
        let folder = std::env::temp_dir().join(format!("bridge-mobile-{}-{}", std::process::id(), name));
        let _ = std::fs::remove_dir_all(&folder);
        std::fs::create_dir_all(&folder).expect("a folder");
        folder
    }

    #[test]
    fn the_settings_come_out_of_the_hosts_file() {
        let config = r#"{"Mobile":{"Enabled":true,"LanEnabled":false,"LanPort":8789,"TokenLifetimeHours":24}}"#;
        let settings = settings_from(config);
        assert!(settings.enabled);
        assert!(!settings.lan_enabled);
        assert_eq!(settings.lan_port, 8789);
        assert_eq!(settings.token_lifetime_hours, 24);
        // A file with no phone section is the defaults, and the page is off.
        assert_eq!(settings_from("{}"), Settings::default());
        assert!(!Settings::default().enabled);
    }

    #[test]
    fn a_session_is_live_until_its_own_expiry_and_carries_no_token() {
        let folder = a_folder("sessions");
        let now = time::parse_iso8601("2026-12-31T09:00:00Z").expect("a time");
        std::fs::write(
            folder.join("mobile.sessions.json"),
            r#"[{"Id":"ms-1","Token":"a-secret-that-must-not-appear","Label":"his phone",
                 "CreatedAt":"2026-12-30T09:00:00Z","LastUsedAt":"2026-12-31T08:00:00Z","ExpiresAt":"2027-01-01T09:00:00Z"},
                {"Id":"ms-2","Token":"another-secret","Label":"old phone",
                 "CreatedAt":"2026-12-01T09:00:00Z","LastUsedAt":"2026-12-02T08:00:00Z","ExpiresAt":"2026-12-02T09:00:00Z"}]"#,
        )
        .expect("a store");

        let live = sessions(&folder, now);
        assert_eq!(live.len(), 1, "the expired session is not offered");
        assert_eq!(live[0].id, "ms-1");
        assert_eq!(live[0].label, "his phone");

        let answer = status_json(&folder, now, &Settings { enabled: true, ..Settings::default() }, None, None, 8787);
        assert!(!answer.contains("a-secret-that-must-not-appear"), "a token never leaves the store: {}", answer);
        assert!(!answer.contains("another-secret"), "{}", answer);
        assert!(answer.contains("\"ms-1\""), "{}", answer);
        assert!(!answer.contains("\"ms-2\""), "{}", answer);
        let _ = std::fs::remove_dir_all(&folder);
    }

    #[test]
    fn an_expired_or_missing_code_is_no_code() {
        let folder = a_folder("pairing");
        let now = time::parse_iso8601("2026-12-31T09:00:00Z").expect("a time");
        assert!(pairing_code(&folder, now).is_none(), "no file is no code");

        std::fs::write(folder.join("mobile.pairing"), "WLYFY5L4\n2026-12-31T09:10:00Z\n").expect("a code");
        let live = pairing_code(&folder, now).expect("a live code");
        assert_eq!(live.code, "WLYFY5L4");

        std::fs::write(folder.join("mobile.pairing"), "WLYFY5L4\n2026-12-31T08:59:00Z\n").expect("a code");
        assert!(pairing_code(&folder, now).is_none(), "a code past its minute is not offered");
        let _ = std::fs::remove_dir_all(&folder);
    }

    #[test]
    fn a_minted_code_is_written_where_the_page_reads_it_and_dies_on_its_own() {
        let folder = a_folder("mint");
        let minted = mint_pairing_code(&folder, 10).expect("a code");
        assert_eq!(minted.code.len(), 8);
        let read_back = pairing_code(&folder, time::now()).expect("the code just written");
        assert_eq!(read_back.code, minted.code);
        assert_eq!(read_back.expires_at, minted.expires_at);
        // Ten minutes from now, give or take the second it took to write: an expiry that is not in the future is not an
        // expiry, and one an hour out would be a code that outlives the person reading it.
        let expires = time::parse_iso8601(&minted.expires_at).expect("a timestamp");
        let in_seconds = expires - time::now();
        assert!((540..=600).contains(&in_seconds), "expires in {} seconds", in_seconds);
        // The lifetime is clamped the way the host clamps it.
        let long = mint_pairing_code(&folder, 500).expect("a code");
        let long_expires = time::parse_iso8601(&long.expires_at).expect("a timestamp");
        assert!((3500..=3600).contains(&(long_expires - time::now())));
        let _ = std::fs::remove_dir_all(&folder);
    }

    #[test]
    fn the_queue_counts_what_is_waiting_and_names_the_oldest() {
        let folder = a_folder("commands");
        std::fs::write(
            folder.join("mobile.commands.json"),
            r#"[{"Id":"c1","Text":"check the build","State":"pending","CreatedAt":"2026-12-31T07:00:00Z"},
                {"Id":"c2","Text":"and the tests","State":"pending","CreatedAt":"2026-12-31T08:00:00Z"},
                {"Id":"c3","Text":"done already","State":"done","CreatedAt":"2026-12-31T06:00:00Z"}]"#,
        )
        .expect("a queue");
        let (count, oldest) = waiting_commands(&folder);
        assert_eq!(count, 2);
        assert_eq!(oldest.as_deref(), Some("2026-12-31T07:00:00Z"));
        let _ = std::fs::remove_dir_all(&folder);
    }

    #[test]
    fn the_answer_names_the_lan_address_first_and_falls_back_in_the_hosts_order() {
        let folder = a_folder("origin");
        let now = time::parse_iso8601("2026-12-31T09:00:00Z").expect("a time");
        let settings = Settings { enabled: true, lan_enabled: true, lan_port: 8788, token_lifetime_hours: 720, server_port: 8787 };

        let lan = status_json(&folder, now, &settings, Some("https://10.1.0.4:8788"), Some("https://abc.ngrok.app"), 8787);
        assert!(lan.contains("\"origin\":\"https://10.1.0.4:8788\""), "{}", lan);
        assert!(lan.contains("\"tunnelOrigin\":\"https://abc.ngrok.app\""), "{}", lan);

        // No LAN address: the tunnel is the way in.
        let tunnel_only = status_json(&folder, now, &settings, None, Some("https://abc.ngrok.app"), 8787);
        assert!(tunnel_only.contains("\"origin\":\"https://abc.ngrok.app\""), "{}", tunnel_only);

        // Neither: loopback, which is useless to a phone and is there so the window always has something true to show.
        let nothing = status_json(&folder, now, &settings, None, None, 8787);
        assert!(nothing.contains("\"origin\":\"http://127.0.0.1:8787\""), "{}", nothing);

        // Disabled: no sessions, no code, nothing waiting, whatever the files say.
        std::fs::write(folder.join("mobile.pairing"), "WLYFY5L4\n2027-01-01T09:00:00Z\n").expect("a code");
        let off = status_json(&folder, now, &Settings::default(), None, None, 8787);
        assert!(off.contains("\"pairingCode\":null"), "{}", off);
        assert!(off.contains("\"sessions\":[]"), "{}", off);
        let _ = std::fs::remove_dir_all(&folder);
    }

    #[test]
    fn an_unreadable_store_is_empty_rather_than_an_error() {
        let folder = a_folder("broken");
        let now = time::parse_iso8601("2026-12-31T09:00:00Z").expect("a time");
        std::fs::write(folder.join("mobile.sessions.json"), "{\"not\":\"an array\"}").expect("a broken store");
        assert!(sessions(&folder, now).is_empty());
        let _ = std::fs::remove_dir_all(&folder);
    }

    #[test]
    fn the_array_splitter_does_not_end_an_object_inside_another_one() {
        let objects = objects_in(r#"[{"a":{"b":1},"c":"}"},{"d":2}]"#);
        assert_eq!(objects.len(), 2);
        assert!(objects[0].contains("\"c\":\"}\""));
    }
}
