//! The list of phones that agreed to be woken.
//!
//! A push subscription is a URL the bridge will POST to, which makes it the one place in this product where a
//! caller-supplied string becomes an outbound request: a subscription pointing at `http://127.0.0.1:8787/admin/...`
//! would be a request from the bridge to itself, with the bridge's own trust. So an endpoint is only accepted when it
//! is https and its host is one of the push services browsers actually hand out - a list of exact hosts, because a
//! prefix match is a bypass - and the rest of the fields are shape-checked before they are stored.
//!
//! The file has one writer and it is here: the sender reads it, the page registers through the core, and a
//! registration that a host restart swallowed is a phone that silently stops being woken.
//!
//! Nothing secret is kept here: the endpoint is the phone's own subscription URL, and the two keys are the public
//! halves the browser handed over for encrypting to it.

use crate::json;
use crate::random;

pub const MAX_PER_DEVICE: usize = 4;
pub const MAX_TOTAL: usize = 32;

/// The push services a browser hands out. Exact hosts, plus the Windows notification subdomains.
const ALLOWED_HOSTS: [&str; 6] = [
    "fcm.googleapis.com",
    "android.googleapis.com",
    "updates.push.services.mozilla.com",
    "web.push.apple.com",
    "wns2-par02p.notify.windows.com",
    "notify.windows.com",
];

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Subscription {
    pub id: String,
    pub device_id: String,
    pub endpoint: String,
    pub p256dh: String,
    pub auth: String,
    pub created_at: String,
}

pub fn path(data_dir: &std::path::Path) -> std::path::PathBuf {
    data_dir.join("push-subscriptions.json")
}

pub fn read_all(data_dir: &std::path::Path) -> Vec<Subscription> {
    let text = std::fs::read_to_string(path(data_dir)).unwrap_or_default();
    if text.trim().is_empty() {
        return Vec::new();
    }
    objects_in(&text).into_iter().map(|entry| subscription_in(&entry)).collect()
}

/// Why an endpoint is refused, or None when it is acceptable. Pure, so a test pins every refusal with no network.
pub fn refusal_for(endpoint: &str) -> Option<&'static str> {
    let endpoint = endpoint.trim();
    if endpoint.is_empty() {
        return Some("an endpoint is required");
    }
    let (scheme, rest) = match endpoint.split_once("://") {
        Some(pair) => pair,
        None => return Some("the endpoint is not a URL"),
    };
    if !scheme.eq_ignore_ascii_case("https") {
        return Some("a push endpoint has to be https");
    }
    // No credentials, no fragments: a URL with a user part is not a push service and is a classic host-confusion trick.
    if rest.contains('@') {
        return Some("the endpoint is not a URL");
    }
    let authority = rest.split(['/', '?', '#']).next().unwrap_or("");
    if authority.is_empty() {
        return Some("the endpoint is not a URL");
    }
    let (host, port) = match authority.rsplit_once(':') {
        Some((host, port)) => (host, Some(port)),
        None => (authority, None),
    };
    if let Some(port) = port {
        if port != "443" {
            return Some("a push endpoint does not use a custom port");
        }
    }
    let host = host.to_lowercase();
    let known = ALLOWED_HOSTS.contains(&host.as_str()) || host.ends_with(".notify.windows.com");
    if !known {
        return Some("that host is not a push service");
    }
    None
}

/// Adds one subscription, or the sentence saying why it was refused.
pub fn add(
    data_dir: &std::path::Path,
    device_id: &str,
    endpoint: &str,
    p256dh: &str,
    auth: &str,
    now: i64,
) -> Result<Subscription, &'static str> {
    if let Some(refusal) = refusal_for(endpoint) {
        return Err(refusal);
    }
    let device = device_id.trim();
    if device.is_empty() {
        return Err("a subscription belongs to a device");
    }
    let key = p256dh.trim();
    let secret = auth.trim();
    if key.len() < 40 || key.len() > 200 {
        return Err("the browser's public key is not the right shape");
    }
    if secret.len() < 8 || secret.len() > 64 {
        return Err("the browser's auth secret is not the right shape");
    }

    let entry = Subscription {
        id: format!("push-{}", hex(&random::bytes(6).unwrap_or_default())),
        device_id: device.to_string(),
        endpoint: endpoint.trim().to_string(),
        p256dh: key.to_string(),
        auth: secret.to_string(),
        created_at: iso(now),
    };

    let mut all = read_all(data_dir);
    // The same endpoint registered twice is one subscription: a browser re-subscribing is not a second phone.
    all.retain(|item| item.endpoint != entry.endpoint);
    if all.iter().filter(|item| item.device_id == device).count() >= MAX_PER_DEVICE {
        return Err("this device already has as many subscriptions as it may have");
    }
    if all.len() >= MAX_TOTAL {
        return Err("the list is full");
    }
    all.push(entry.clone());
    write(data_dir, &all).map_err(|_| "the subscription could not be stored")?;
    Ok(entry)
}

pub fn remove(data_dir: &std::path::Path, id: &str) -> bool {
    let id = id.trim();
    if id.is_empty() {
        return false;
    }
    let mut all = read_all(data_dir);
    let before = all.len();
    all.retain(|item| item.id != id);
    if all.len() == before {
        return false;
    }
    write(data_dir, &all).is_ok()
}

pub fn remove_for_device(data_dir: &std::path::Path, device_id: &str) -> usize {
    let mut all = read_all(data_dir);
    let before = all.len();
    all.retain(|item| item.device_id != device_id);
    let removed = before - all.len();
    if removed > 0 {
        let _ = write(data_dir, &all);
    }
    removed
}

fn write(data_dir: &std::path::Path, items: &[Subscription]) -> std::io::Result<()> {
    std::fs::create_dir_all(data_dir)?;
    let destination = path(data_dir);
    let temporary = destination.with_extension("json.tmp");
    let body: Vec<String> = items.iter().map(json_of).collect();
    std::fs::write(&temporary, format!("[{}]", body.join(",")))?;
    std::fs::rename(&temporary, &destination)?;
    #[cfg(unix)]
    {
        use std::os::unix::fs::PermissionsExt;
        let _ = std::fs::set_permissions(&destination, std::fs::Permissions::from_mode(0o600));
    }
    Ok(())
}

fn json_of(item: &Subscription) -> String {
    format!(
        "{{\"Id\":{},\"DeviceId\":{},\"Endpoint\":{},\"P256dh\":{},\"Auth\":{},\"CreatedAt\":{}}}",
        json::quote(&item.id),
        json::quote(&item.device_id),
        json::quote(&item.endpoint),
        json::quote(&item.p256dh),
        json::quote(&item.auth),
        json::quote(&item.created_at)
    )
}

fn subscription_in(entry: &str) -> Subscription {
    Subscription {
        id: json::field(entry, "Id").unwrap_or_default(),
        device_id: json::field(entry, "DeviceId").unwrap_or_default(),
        endpoint: json::field(entry, "Endpoint").unwrap_or_default(),
        p256dh: json::field(entry, "P256dh").unwrap_or_default(),
        auth: json::field(entry, "Auth").unwrap_or_default(),
        created_at: json::field(entry, "CreatedAt").unwrap_or_default(),
    }
}

fn objects_in(text: &str) -> Vec<String> {
    let mut objects = Vec::new();
    let mut depth = 0usize;
    let mut start: Option<usize> = None;
    let mut in_string = false;
    let mut escaped = false;
    for (index, byte) in text.bytes().enumerate() {
        if in_string {
            if escaped {
                escaped = false;
            } else if byte == b'\\' {
                escaped = true;
            } else if byte == b'"' {
                in_string = false;
            }
            continue;
        }
        match byte {
            b'"' => in_string = true,
            b'{' => {
                if depth == 0 {
                    start = Some(index);
                }
                depth += 1;
            }
            b'}' => {
                depth = depth.saturating_sub(1);
                if depth == 0 {
                    if let Some(begin) = start.take() {
                        objects.push(text[begin..=index].to_string());
                    }
                }
            }
            _ => {}
        }
    }
    objects
}

fn hex(bytes: &[u8]) -> String {
    let mut out = String::with_capacity(bytes.len() * 2);
    for byte in bytes {
        out.push_str(&format!("{:02x}", byte));
    }
    out
}

fn iso(now: i64) -> String {
    let days = now.div_euclid(86_400);
    let seconds = now.rem_euclid(86_400);
    let z = days + 719_468;
    let era = if z >= 0 { z } else { z - 146_096 } / 146_097;
    let doe = z - era * 146_097;
    let yoe = (doe - doe / 1_460 + doe / 36_524 - doe / 146_096) / 365;
    let y = yoe + era * 400;
    let doy = doe - (365 * yoe + yoe / 4 - yoe / 100);
    let mp = (5 * doy + 2) / 153;
    let d = doy - (153 * mp + 2) / 5 + 1;
    let m = if mp < 10 { mp + 3 } else { mp - 9 };
    let year = if m <= 2 { y + 1 } else { y };
    format!(
        "{:04}-{:02}-{:02}T{:02}:{:02}:{:02}Z",
        year,
        m,
        d,
        seconds / 3600,
        (seconds % 3600) / 60,
        seconds % 60
    )
}

#[cfg(test)]
mod tests {
    use super::*;

    const KEY: &str = "BOr2n3Vw0Kd6y9bT1m4c8f2h5j7l9n1p3r5t7v9x1z3B5D7F9H1J3L5N7P9R1T3V5X7Z9a1c3e5g7i9k";
    const AUTH: &str = "3Q4w5E6r7T8y";

    fn dir() -> std::path::PathBuf {
        let path = std::env::temp_dir().join(format!("push-{}", hex(&random::bytes(6).unwrap())));
        std::fs::create_dir_all(&path).unwrap();
        path
    }

    #[test]
    fn an_endpoint_must_be_https_and_on_a_real_push_service() {
        assert!(refusal_for("").is_some());
        assert!(refusal_for("http://fcm.googleapis.com/send").is_some());
        assert!(refusal_for("https://127.0.0.1:8787/admin/clients").is_some());
        assert!(refusal_for("https://fcm.googleapis.com.evil.test/send").is_some());
        assert!(refusal_for("https://fcm.googleapis.com:8443/send").is_some());
        assert!(refusal_for("https://user@fcm.googleapis.com/send").is_some());
        assert!(refusal_for("https://fcm.googleapis.com/send/abc").is_none());
        assert!(refusal_for("https://wns2-par02p.notify.windows.com/w/?token=x").is_none());
        assert!(refusal_for("https://x.notify.windows.com/w/").is_none());
    }

    #[test]
    fn the_keys_have_to_be_the_shape_a_browser_hands_over() {
        let data = dir();
        assert_eq!(
            add(&data, "device-1", "https://fcm.googleapis.com/send/a", "short", AUTH, 1_000).unwrap_err(),
            "the browser's public key is not the right shape"
        );
        assert_eq!(
            add(&data, "device-1", "https://fcm.googleapis.com/send/a", KEY, "tiny", 1_000).unwrap_err(),
            "the browser's auth secret is not the right shape"
        );
        assert_eq!(
            add(&data, "", "https://fcm.googleapis.com/send/a", KEY, AUTH, 1_000).unwrap_err(),
            "a subscription belongs to a device"
        );
    }

    #[test]
    fn the_same_endpoint_twice_is_one_phone() {
        let data = dir();
        add(&data, "device-1", "https://fcm.googleapis.com/send/a", KEY, AUTH, 1_000).unwrap();
        add(&data, "device-1", "https://fcm.googleapis.com/send/a", KEY, AUTH, 1_001).unwrap();
        assert_eq!(read_all(&data).len(), 1);
    }

    #[test]
    fn a_device_has_a_ceiling_and_the_list_has_one() {
        let data = dir();
        for index in 0..MAX_PER_DEVICE {
            add(&data, "device-1", &format!("https://fcm.googleapis.com/send/{}", index), KEY, AUTH, 1_000).unwrap();
        }
        assert_eq!(
            add(&data, "device-1", "https://fcm.googleapis.com/send/extra", KEY, AUTH, 1_000).unwrap_err(),
            "this device already has as many subscriptions as it may have"
        );
    }

    #[test]
    fn a_subscription_can_be_forgotten_by_id_or_with_its_device() {
        let data = dir();
        let first = add(&data, "device-1", "https://fcm.googleapis.com/send/a", KEY, AUTH, 1_000).unwrap();
        add(&data, "device-2", "https://fcm.googleapis.com/send/b", KEY, AUTH, 1_000).unwrap();
        assert!(remove(&data, &first.id));
        assert!(!remove(&data, &first.id));
        assert_eq!(remove_for_device(&data, "device-2"), 1);
        assert!(read_all(&data).is_empty());
    }

    #[test]
    fn the_file_shape_is_the_one_the_sender_reads() {
        let data = dir();
        add(&data, "device-1", "https://fcm.googleapis.com/send/a", KEY, AUTH, 1_000).unwrap();
        let text = std::fs::read_to_string(path(&data)).unwrap();
        for field in ["\"Id\"", "\"DeviceId\"", "\"Endpoint\"", "\"P256dh\"", "\"Auth\"", "\"CreatedAt\""] {
            assert!(text.contains(field), "missing {}", field);
        }
    }
}
