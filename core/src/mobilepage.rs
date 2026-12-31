//! The phone's own pages, answered here: the pairing page a phone opens before it has a session, and the files that make
//! the page an app on a phone screen.
//!
//! These are the host's bytes, captured from the running host and kept beside this module, because the page a phone shows
//! has to be the same page on the day this core answers it. The one thing that is computed rather than copied is the
//! policy header: a content security policy names the hash of every inline script it allows, so the hash of the pairing
//! script is taken here, from these bytes, and the other two are the host's inline scripts until they move with the page.
//!
//! Nothing here writes. A pairing page reads the code the owner minted and says whether it is still good; the page that
//! spends the code, and the session it leaves behind, are still the host's until that slice moves.

use crate::base64;
use crate::mobile;
use crate::sha256;
use std::path::Path;

/// The pairing page with its script already inlined, exactly as the host served it.
const PAIR_PAGE: &str = include_str!("../assets/mobile/pair.html");

/// The page that answers a code that has expired or was already spent.
const PAIR_SPENT: &str = include_str!("../assets/mobile/pair-spent.html");

/// The script behind the pairing page. It is also what the policy hashes, so it is here as its own bytes.
const PAIR_SCRIPT: &str = include_str!("../assets/mobile/pair.js");

/// The page a paired phone opens. The same bytes for every phone: it carries no device name, no session and no request,
/// which is what makes it safe to serve through a provider that terminates TLS. What it shows arrives afterwards, sealed
/// to the phone's key.
const PAGE: &str = include_str!("../assets/mobile/page.html");

/// The page's own script. It is also one of the two inline scripts the page carries, and the policy hashes both.
const PAGE_SCRIPT: &str = include_str!("../assets/mobile/app.js");

const MANIFEST: &str = include_str!("../assets/mobile/manifest.webmanifest");
const SERVICE_WORKER: &str = include_str!("../assets/mobile/sw.js");
const ICON_192: &[u8] = include_bytes!("../assets/mobile/icon-192.png");
const ICON_512: &[u8] = include_bytes!("../assets/mobile/icon-512.png");
const ICON_512_MASKABLE: &[u8] = include_bytes!("../assets/mobile/icon-512-maskable.png");
const ICON_180: &[u8] = include_bytes!("../assets/mobile/icon-180.png");

/// An answer that is a page or a file rather than JSON: the status, the type, and the bytes.
pub struct Answer {
    pub status: u16,
    pub content_type: &'static str,
    pub body: Vec<u8>,
}

/// The policy every mobile response carries. Same header the host sends, built the same way: `script-src` names the hash
/// of each inline script, and nothing else may run.
pub fn policy() -> String {
    // Every inline script the page carries, hashed from the document itself, in the order it appears - then the pairing
    // page's script, which is the third document. Nothing here is a number somebody typed: a script that changes and a
    // policy that does not is a page whose script the browser refuses, which is how the pairing page once sat on
    // "Reading the code you scanned" with its script present and never run.
    let mut hashes: Vec<String> = inline_scripts(PAGE).iter().map(|script| hash_of(script)).collect();
    hashes.push(pair_script_hash());
    format!(
        "default-src 'none'; script-src 'self' {}; style-src 'unsafe-inline'; img-src 'self'; \
         manifest-src 'self'; worker-src 'self'; connect-src 'self'; form-action 'self'; base-uri 'none'; \
         frame-ancestors 'none'",
        hashes.iter().map(|hash| format!("'{}'", hash)).collect::<Vec<String>>().join(" ")
    )
}

/// The text of every `<script>...</script>` in a document, in order. A document that inlines its scripts is a document
/// with nothing for a middlebox to replace, and this is how the policy names them.
fn inline_scripts(document: &str) -> Vec<String> {
    let mut scripts = Vec::new();
    let mut rest = document;
    while let Some(open) = rest.find("<script>") {
        let after = &rest[open + "<script>".len()..];
        let Some(close) = after.find("</script>") else { break };
        scripts.push(after[..close].to_string());
        rest = &after[close + "</script>".len()..];
    }
    scripts
}

/// The hash a browser computes for an inline script: sha256 over the text with every line ending a plain LF.
pub fn hash_of(script: &str) -> String {
    let text = script.replace("\r\n", "\n").replace('\r', "\n");
    format!("sha256-{}", base64::encode(&sha256::digest(text.as_bytes())))
}

/// The hash a browser computes for an inline script: sha256 over the text with every line ending a plain LF.
///
/// An HTML parser turns every newline into LF before it builds the script's text, so a hash taken over CRLF bytes never
/// matches on a checkout with Windows line endings - and the browser then refuses the script exactly as it would refuse
/// an injection. That is not hypothetical: it is how the pairing page once sat on "Reading the code you scanned" with the
/// script that spends the code present in the document and never run.
pub fn pair_script_hash() -> String {
    hash_of(PAIR_SCRIPT)
}

/// The one place a scanned code is spent.
///
/// The code travels in the body, never in the path, and a redeemed code is deleted before this answers. The refusals are
/// the host's own sentences, because a phone that cannot pair has to read the same thing it read before.
pub fn redeem(data_dir: &Path, body: &str, now: i64) -> Answer {
    let refusal = |status: u16, message: &str| Answer {
        status,
        content_type: "application/json; charset=utf-8",
        body: format!("{{\"error\":{}}}", crate::json::quote(message)).into_bytes(),
    };

    let trimmed = body.trim();
    if !trimmed.starts_with('{') || !trimmed.ends_with('}') {
        return refusal(400, "the code was not JSON");
    }
    let code = crate::json::field(trimmed, "code").unwrap_or_default();
    if !crate::mobile::redeem(data_dir, &code, now) {
        return refusal(401, "That code has expired or was already used. Ask the dashboard for a new one.");
    }
    Answer { status: 200, content_type: "application/json; charset=utf-8", body: b"{\"ok\":true}".to_vec() }
}

/// The fields of an `application/x-www-form-urlencoded` body, decoded. A phone posts a form, so this is what the note route
/// reads; anything malformed stays as it arrived and is then a note with that text in it, which is harmless.
pub fn form_fields(body: &str) -> Vec<(String, String)> {
    body.split('&')
        .filter(|pair| !pair.is_empty())
        .map(|pair| {
            let (key, value) = pair.split_once('=').unwrap_or((pair, ""));
            (decode_form(key), decode_form(value))
        })
        .collect()
}

fn decode_form(text: &str) -> String {
    let mut out: Vec<u8> = Vec::with_capacity(text.len());
    let bytes = text.as_bytes();
    let mut index = 0;
    while index < bytes.len() {
        match bytes[index] {
            b'+' => {
                out.push(b' ');
                index += 1;
            }
            b'%' if index + 2 < bytes.len() => {
                let high = (bytes[index + 1] as char).to_digit(16);
                let low = (bytes[index + 2] as char).to_digit(16);
                match (high, low) {
                    (Some(high), Some(low)) => {
                        out.push((high * 16 + low) as u8);
                        index += 3;
                    }
                    _ => {
                        out.push(bytes[index]);
                        index += 1;
                    }
                }
            }
            other => {
                out.push(other);
                index += 1;
            }
        }
    }
    String::from_utf8_lossy(&out).to_string()
}

/// The answer to a note: the note itself, or a refusal the host turns into the redirect it always sent.
pub fn note_answer(data_dir: &Path, task_id: &str, text: &str, now: i64) -> Answer {
    match crate::notes::add(data_dir, task_id, text, now) {
        Some(note) => Answer {
            status: 200,
            content_type: "application/json; charset=utf-8",
            body: format!(
                "{{\"id\":{},\"text\":{},\"task\":{}}}",
                crate::json::quote(&note.id),
                crate::json::quote(&note.text),
                crate::json::quote(&note.task_id)
            )
            .into_bytes(),
        },
        None => Answer {
            status: 200,
            content_type: "application/json; charset=utf-8",
            body: b"{\"id\":null}".to_vec(),
        },
    }
}

/// Answers one of the phone's page routes by name, or None when the name is not one of them.
pub fn answer(name: &str, parameter: Option<&str>, data_dir: &Path, now: i64) -> Option<Answer> {
    let page = |status: u16, body: String| Answer {
        status,
        content_type: "text/html; charset=utf-8",
        body: body.into_bytes(),
    };
    Some(match name {
        // The page a QR code opens, and the page a pasted link opens. The code is not in the address of the first one
        // at all, because a code in a path ends up in the tunnel provider's request log.
        "mobile.pair" => page(200, PAIR_PAGE.to_string()),
        // Opening the link does not spend the code: a browser prefetches a URL pasted into the address bar, so a GET that
        // redeemed it would be spent by a request the owner never saw. This page is served and the code is spent by the
        // POST it makes, which is still the host's.
        "mobile.pair.code" => {
            let offered = parameter.map(unescape).unwrap_or_default().trim().to_string();
            let live = mobile::pairing_code(data_dir, now);
            match live {
                Some(current) if current.code.eq_ignore_ascii_case(&offered) && !offered.is_empty() => {
                    page(200, with_code(&offered))
                }
                _ => page(401, PAIR_SPENT.to_string()),
            }
        }
        // The page itself. The host still decides who may see it - a phone with no session is a 401 there, before this is
        // ever asked - and the bytes are here.
        "mobile.page" => page(200, PAGE.to_string()),
        "mobile.script" => Answer {
            status: 200,
            content_type: "application/javascript; charset=utf-8",
            body: PAGE_SCRIPT.as_bytes().to_vec(),
        },
        "mobile.pair.script" => Answer {
            status: 200,
            content_type: "application/javascript; charset=utf-8",
            body: PAIR_SCRIPT.as_bytes().to_vec(),
        },
        "mobile.manifest" => Answer {
            status: 200,
            content_type: "application/manifest+json; charset=utf-8",
            body: MANIFEST.as_bytes().to_vec(),
        },
        "mobile.service_worker" => Answer {
            status: 200,
            content_type: "application/javascript; charset=utf-8",
            body: SERVICE_WORKER.as_bytes().to_vec(),
        },
        "mobile.icon.192" => icon(ICON_192),
        "mobile.icon.512" => icon(ICON_512),
        "mobile.icon.512.maskable" => icon(ICON_512_MASKABLE),
        "mobile.icon.180" => icon(ICON_180),
        _ => return None,
    })
}

fn icon(bytes: &[u8]) -> Answer {
    Answer { status: 200, content_type: "image/png", body: bytes.to_vec() }
}

/// The page with the code from the address in it, which is what the script reads when the code came in a link rather than
/// in a fragment. The host splices it into the body tag; this does the same, once.
fn with_code(code: &str) -> String {
    PAIR_PAGE.replacen("<body>", &format!("<body data-code=\"{}\">", escape(code)), 1)
}

/// The escaping the host's page uses: the five characters that can leave an attribute, and nothing else.
fn escape(text: &str) -> String {
    let mut out = String::with_capacity(text.len());
    for character in text.chars() {
        match character {
            '&' => out.push_str("&amp;"),
            '<' => out.push_str("&lt;"),
            '>' => out.push_str("&gt;"),
            '"' => out.push_str("&quot;"),
            '\'' => out.push_str("&#39;"),
            other => out.push(other),
        }
    }
    out
}

/// One path segment as the browser sent it. A code is eight characters from a readable alphabet, so this only has to
/// undo the percent-escapes a client may have applied; anything malformed stays as it was, which then fails to match a
/// code and answers the spent page rather than an error.
fn unescape(segment: &str) -> String {
    let bytes = segment.as_bytes();
    let mut out: Vec<u8> = Vec::with_capacity(bytes.len());
    let mut index = 0;
    while index < bytes.len() {
        if bytes[index] == b'%' && index + 2 < bytes.len() {
            let high = (bytes[index + 1] as char).to_digit(16);
            let low = (bytes[index + 2] as char).to_digit(16);
            if let (Some(high), Some(low)) = (high, low) {
                out.push((high * 16 + low) as u8);
                index += 3;
                continue;
            }
        }
        out.push(bytes[index]);
        index += 1;
    }
    String::from_utf8_lossy(&out).to_string()
}

#[cfg(test)]
mod tests {
    use super::*;

    /// The policy this core sends is the policy the host sent, character for character, for the same scripts. The string
    /// on the right was read off a running host's response headers.
    #[test]
    fn the_policy_is_the_hosts_policy() {
        assert_eq!(
            policy(),
            "default-src 'none'; script-src 'self' 'sha256-XLeKBTyWrvF+P3O0J90MtTCvUq+NjFNzWs+BFpSi9Tk=' \
             'sha256-XvBObthKEH5ywUQkw58npwJWF+4EmDPdJwEJnBBFQec=' 'sha256-kOa1U7LlG1VhlyQmRYO6pxuE3UyZD2RPspwD8olc4aQ='; \
             style-src 'unsafe-inline'; img-src 'self'; manifest-src 'self'; worker-src 'self'; connect-src 'self'; \
             form-action 'self'; base-uri 'none'; frame-ancestors 'none'"
        );
    }

    /// The hash is taken here from the bytes rather than copied, and it lands on the value the host's browser was already
    /// checking: sha256 over the script with LF endings.
    #[test]
    fn the_pairing_script_hashes_to_the_value_the_host_publishes() {
        assert_eq!(pair_script_hash(), "sha256-kOa1U7LlG1VhlyQmRYO6pxuE3UyZD2RPspwD8olc4aQ=");
    }

    /// A checkout with Windows line endings must hash the same as one with Unix ones, or the browser refuses the script
    /// on the machine that has the bug and runs it on the one that does not.
    #[test]
    fn a_crlf_checkout_hashes_the_same_as_an_lf_one() {
        let text = PAIR_SCRIPT.replace("\r\n", "\n").replace('\n', "\r\n");
        let normalized = text.replace("\r\n", "\n").replace('\r', "\n");
        assert_eq!(
            format!("sha256-{}", base64::encode(&sha256::digest(normalized.as_bytes()))),
            pair_script_hash()
        );
    }

    fn data_dir(name: &str) -> std::path::PathBuf {
        let path = std::env::temp_dir().join(format!("bridge-mobilepage-{}-{}", name, std::process::id()));
        let _ = std::fs::remove_dir_all(&path);
        std::fs::create_dir_all(&path).unwrap();
        path
    }

    fn write_code(dir: &Path, code: &str, expires_at: &str) {
        std::fs::write(dir.join("mobile.pairing"), format!("{}\n{}\n", code, expires_at)).unwrap();
    }

    #[test]
    fn the_pairing_page_carries_its_script_and_no_code() {
        let dir = data_dir("plain");
        let answer = answer("mobile.pair", None, &dir, 0).unwrap();
        let body = String::from_utf8(answer.body).unwrap();
        assert_eq!(answer.status, 200);
        assert!(body.contains("<script>"), "the script has to ride in the document");
        assert!(body.contains("Reading the code you scanned"));
        assert!(!body.contains("data-code=\""));
    }

    #[test]
    fn a_live_code_goes_into_the_page_and_a_spent_one_answers_401() {
        let dir = data_dir("code");
        write_code(&dir, "2RVQ9TEL", "2099-01-01T00:00:00Z");
        let now = 1_800_000_000;

        let good = answer("mobile.pair.code", Some("2RVQ9TEL"), &dir, now).unwrap();
        assert_eq!(good.status, 200);
        let body = String::from_utf8(good.body).unwrap();
        assert!(body.contains("<body data-code=\"2RVQ9TEL\">"), "the code goes in the body tag once");
        assert_eq!(body.matches("data-code=\"").count(), 1);

        // A code is typed by a person and compared without case, the way the host compares it.
        let lower = answer("mobile.pair.code", Some("2rvq9tel"), &dir, now).unwrap();
        assert_eq!(lower.status, 200);

        let wrong = answer("mobile.pair.code", Some("AAAAAAAA"), &dir, now).unwrap();
        assert_eq!(wrong.status, 401);
        assert!(String::from_utf8(wrong.body).unwrap().contains("That link is spent"));
    }

    #[test]
    fn a_code_that_has_expired_is_no_code_at_all() {
        let dir = data_dir("expired");
        write_code(&dir, "2RVQ9TEL", "2020-01-01T00:00:00Z");
        let answer = answer("mobile.pair.code", Some("2RVQ9TEL"), &dir, 1_800_000_000).unwrap();
        assert_eq!(answer.status, 401);
    }

    #[test]
    fn no_code_file_means_the_link_is_spent_rather_than_an_error() {
        let dir = data_dir("nocode");
        let answer = answer("mobile.pair.code", Some("2RVQ9TEL"), &dir, 1_800_000_000).unwrap();
        assert_eq!(answer.status, 401);
    }

    #[test]
    fn a_code_with_a_quote_in_it_cannot_leave_the_attribute() {
        let dir = data_dir("quote");
        write_code(&dir, "AB\"CD'EF", "2099-01-01T00:00:00Z");
        let answer = answer("mobile.pair.code", Some("AB\"CD'EF"), &dir, 1_800_000_000).unwrap();
        let body = String::from_utf8(answer.body).unwrap();
        assert!(body.contains("data-code=\"AB&quot;CD&#39;EF\""));
        assert!(!body.contains("AB\"CD"));
    }

    #[test]
    fn a_percent_escaped_code_is_read_as_the_code_it_stands_for() {
        let dir = data_dir("escaped");
        write_code(&dir, "2RVQ9TEL", "2099-01-01T00:00:00Z");
        let answer = answer("mobile.pair.code", Some("2RVQ9%54EL"), &dir, 1_800_000_000).unwrap();
        assert_eq!(answer.status, 200);
    }

    #[test]
    fn the_files_a_phone_installs_are_the_bytes_the_host_served() {
        let dir = data_dir("files");
        for (name, content_type) in [
            ("mobile.pair.script", "application/javascript; charset=utf-8"),
            ("mobile.manifest", "application/manifest+json; charset=utf-8"),
            ("mobile.service_worker", "application/javascript; charset=utf-8"),
            ("mobile.icon.192", "image/png"),
            ("mobile.icon.512", "image/png"),
            ("mobile.icon.512.maskable", "image/png"),
            ("mobile.icon.180", "image/png"),
        ] {
            let answer = answer(name, None, &dir, 0).unwrap_or_else(|| panic!("{} is not answered", name));
            assert_eq!(answer.content_type, content_type, "{}", name);
            assert!(!answer.body.is_empty(), "{} is empty", name);
        }
        assert_eq!(&ICON_192[..4], b"\x89PNG");
        assert_eq!(ICON_512.len(), 16_909);
    }

    /// What a phone needs to put this page on its home screen, asserted here because the bytes are here now. The manifest
    /// and the worker were checked in the host's tests until they moved.
    #[test]
    fn the_manifest_and_the_worker_say_what_an_installed_page_needs() {
        for expected in [
            "\"id\": \"/m\"",
            "\"start_url\": \"/m\"",
            // A worker at /m/sw.js may only claim /m/ - Chrome refuses the bare /m.
            "\"scope\": \"/m/\"",
            "\"display\": \"standalone\"",
            "\"lang\": \"en\"",
            "\"purpose\": \"any\"",
            "\"purpose\": \"maskable\"",
        ] {
            assert!(MANIFEST.contains(expected), "the manifest lost {}", expected);
        }
        // Two "any" icons and one maskable: Android crops a home-screen icon to its own shape.
        assert_eq!(MANIFEST.matches("\"purpose\"").count(), 3);

        // The worker exists to make the page installable and to name a notification. It caches nothing: a stored copy of
        // this page would show state that is no longer true and would outlive the session allowed to see it.
        assert!(SERVICE_WORKER.contains("addEventListener('fetch'"));
        assert!(!SERVICE_WORKER.contains("caches"));
        assert!(!SERVICE_WORKER.contains("cache.put"));
        assert!(!SERVICE_WORKER.contains("'readwrite'"));
        assert!(SERVICE_WORKER.contains("indexedDB"));
        assert!(SERVICE_WORKER.contains("'readonly'"));
        // Three sentences, one per case, and a tap that lands on the card that matters.
        for expected in [
            "Needs your approval",
            "The computer answered",
            "A task finished",
            "/m#waiting",
            "/m#commands",
        ] {
            assert!(SERVICE_WORKER.contains(expected), "the worker lost {}", expected);
        }
    }

    /// The pairing script reads the code out of the fragment and puts it nowhere a log or an address bar can keep it.
    #[test]
    fn the_pairing_script_keeps_the_code_out_of_the_url() {
        assert!(PAIR_SCRIPT.contains("location.hash"));
        assert!(PAIR_SCRIPT.contains("history.replaceState")); // the code leaves the address bar at once
        assert!(PAIR_SCRIPT.contains("method: 'POST'"));
        assert!(PAIR_SCRIPT.contains("/m/pair"));
        assert!(!PAIR_SCRIPT.contains("eval("));
        assert!(!PAIR_SCRIPT.contains("innerHTML"));
        assert!(!PAIR_SCRIPT.contains("http://"));
        assert!(!PAIR_SCRIPT.contains("https://"));
        // Nothing in the script puts the code into a URL: the only thing that leaves is the POST body.
        assert!(!PAIR_SCRIPT.contains("location.href"));
        assert!(!PAIR_SCRIPT.contains("location.assign"));
        assert!(!PAIR_SCRIPT.contains("fetch('/m/pair/' +"));

        // And the document it rides in is the only document a scanned code has: no subresource to replace, no handler
        // attribute, and the code in one attribute and nowhere a person reads.
        assert!(PAIR_PAGE.contains("<script>"));
        assert!(!PAIR_PAGE.contains("<script src="));
        assert!(!PAIR_PAGE.contains("<!--pair-script-->"));
        assert!(!PAIR_PAGE.contains("onclick"));
        assert!(!PAIR_PAGE.contains("onerror"));
    }

    /// The colour a browser reads before any style exists: the meta tag and the manifest are parsed before a stylesheet,
    /// so they cannot ask the palette. Every page and the manifest have to agree with the background the page draws.
    #[test]
    fn the_colour_a_browser_reads_before_any_style_is_the_page_background() {
        fn after<'a>(text: &'a str, marker: &str) -> Vec<&'a str> {
            let mut found = Vec::new();
            let mut rest = text;
            while let Some(index) = rest.find(marker) {
                let tail = &rest[index + marker.len()..];
                let tail = tail.strip_prefix('#').unwrap_or(tail);
                let colour = &tail[..6.min(tail.len())];
                if colour.len() == 6 && colour.chars().all(|c| c.is_ascii_hexdigit()) {
                    found.push(colour);
                }
                rest = &rest[index + marker.len() + 1..];
            }
            found
        }

        let background = after(PAIR_PAGE, "--bg:");
        assert_eq!(background.len(), 1, "the pairing page names one background");
        let background = background[0];

        for document in [PAIR_PAGE, PAIR_SPENT] {
            let own = after(document, "--bg:");
            assert_eq!(own.len(), 1);
            assert_eq!(own[0].to_lowercase(), background.to_lowercase());
            let metas = after(document, "name=\"theme-color\" content=\"");
            assert!(!metas.is_empty(), "a page has no theme colour");
            for colour in metas {
                assert_eq!(colour.to_lowercase(), own[0].to_lowercase(), "a splash and its page disagree");
            }
        }

        let manifest_colours = after(MANIFEST, "_color\": \"");
        assert_eq!(manifest_colours.len(), 2, "background and theme");
        for colour in manifest_colours {
            assert_eq!(colour.to_lowercase(), background.to_lowercase());
        }
    }

    #[test]
    fn a_code_is_spent_once_and_a_typo_does_not_burn_it() {
        let dir = data_dir("redeem");
        write_code(&dir, "2RVQ9TEL", "2099-01-01T00:00:00Z");
        let now = 1_800_000_000;

        let typo = redeem(&dir, "{\"code\":\"AAAAAAAA\"}", now);
        assert_eq!(typo.status, 401);
        assert!(String::from_utf8(typo.body).unwrap().contains("expired or was already used"));
        // The typo left the code where the owner can still read it off the dashboard.
        assert!(mobile::pairing_code(&dir, now).is_some());

        let good = redeem(&dir, "{\"code\":\"2RVQ9TEL\"}", now);
        assert_eq!(good.status, 200);
        assert_eq!(String::from_utf8(good.body).unwrap(), "{\"ok\":true}");
        // And the code is gone before the answer went out: a second press, or a replay of the same body, finds nothing.
        assert!(mobile::pairing_code(&dir, now).is_none());
        assert_eq!(redeem(&dir, "{\"code\":\"2RVQ9TEL\"}", now).status, 401);
    }

    #[test]
    fn a_body_that_is_not_json_is_refused_in_the_hosts_own_words() {
        let dir = data_dir("redeem-json");
        write_code(&dir, "2RVQ9TEL", "2099-01-01T00:00:00Z");
        let answer = redeem(&dir, "not json at all", 1_800_000_000);
        assert_eq!(answer.status, 400);
        assert!(String::from_utf8(answer.body).unwrap().contains("the code was not JSON"));
        // A body that is JSON but carries no code is a wrong code, not a malformed request.
        assert_eq!(redeem(&dir, "{}", 1_800_000_000).status, 401);
    }

    /// The two inline scripts the page carries are the watchdog and the page's own script, and the policy names both of
    /// them plus the pairing script - the same three hashes, in the same order, that the host's policy named.
    #[test]
    fn the_policy_names_every_script_the_page_carries() {
        let scripts = inline_scripts(PAGE);
        assert_eq!(scripts.len(), 2, "the page inlines its watchdog and its script");
        assert_eq!(hash_of(&scripts[0]), "sha256-XLeKBTyWrvF+P3O0J90MtTCvUq+NjFNzWs+BFpSi9Tk=");
        assert_eq!(hash_of(&scripts[1]), "sha256-XvBObthKEH5ywUQkw58npwJWF+4EmDPdJwEJnBBFQec=");
        // And the second one is the script served at /m/app.js, byte for byte: a page whose inline copy differs from the
        // file it also loads is two scripts where the policy allows one.
        assert_eq!(hash_of(PAGE_SCRIPT), hash_of(&scripts[1]));
        assert!(PAGE.contains("<script src=") == false, "the page has no script subresource to replace");
    }

    /// What a phone needs to put the page on its home screen, and what it must never carry. These were the host's tests
    /// until the shell became these bytes; the properties are the same and they are checked against the document now.
    #[test]
    fn the_page_says_what_a_phone_needs_to_put_it_on_the_home_screen() {
        for expected in [
            "rel=\"manifest\" href=\"/m/manifest.webmanifest\"",
            "apple-mobile-web-app-capable",
            "name=\"mobile-web-app-capable\"",
            "apple-touch-icon",
            "theme-color",
            "/m/icon-180.png",
            "data-loading=\"1\"",
            // A finger is not a mouse, and 16px is the size below which iOS zooms the page on focus.
            "min-height:44px",
            "font-size:16px",
        ] {
            assert!(PAGE.contains(expected), "the page lost {}", expected);
        }
        // The page carries no state: no device name, no session, no request.
        assert!(!PAGE.contains("data-session"));
        // And nothing a policy cannot save it from: a handler attribute or a javascript: URL.
        for forbidden in [" onclick", " onerror", "javascript:"] {
            assert!(!PAGE.to_lowercase().contains(forbidden), "the page carries {}", forbidden);
        }
    }

    /// The page's script writes markup exactly once, and it is the page the bridge rendered and escaped - not anything the
    /// phone built out of a response. It talks to this origin and to one outside address, the Telegram share link, and a
    /// second one cannot appear quietly.
    #[test]
    fn the_page_script_writes_markup_once_and_talks_to_one_place_outside() {
        assert!(!PAGE_SCRIPT.contains("eval("));
        assert!(!PAGE_SCRIPT.contains("new Function"));
        assert_eq!(PAGE_SCRIPT.matches("innerHTML").count(), 1, "one innerHTML, and it is the sealed page");
        assert!(PAGE_SCRIPT.contains("host.innerHTML = html;"));
        assert!(PAGE_SCRIPT.contains("open(envelope, keys.state).then(draw)"));
        // One outside address, the Telegram share link, and it carries the text the owner typed and nothing else.
        assert_eq!(PAGE_SCRIPT.matches("https://t.me/").count(), 1);
        assert!(PAGE_SCRIPT.contains("instinct_telegram_bot"));
        assert!(PAGE_SCRIPT.contains("encodeURIComponent"));
        // A long message is cut where its encoded form would overflow, on a code point so an emoji is never split.
        assert!(PAGE_SCRIPT.contains("Array.from(text)"));
        assert!(PAGE_SCRIPT.contains("TELEGRAM_URL_LIMIT"));
    }

    #[test]
    fn a_route_that_is_not_a_phone_page_is_not_answered_here() {
        let dir = data_dir("unknown");
        assert!(answer("admin.tunnel", None, &dir, 0).is_none());
    }
}
