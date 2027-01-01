//! Just enough JSON to write a reply and read a small request.
//!
//! Written by hand rather than pulled in, for now: the surface is a health line, the registry and one call route, and
//! the request body this core accepts is an object with a tool name and an arguments object. When a tool needs to parse
//! arbitrary JSON, this module goes and a real crate arrives in the same commit with the reason.

/// Escape a string for a JSON value. The only characters that matter here are the ones a device name or a path can
/// carry: quotes, backslashes, and anything below a space.
pub fn quote(value: &str) -> String {
    let mut out = String::with_capacity(value.len() + 2);
    out.push('"');
    for c in value.chars() {
        match c {
            '"' => out.push_str("\\\""),
            '\\' => out.push_str("\\\\"),
            '\n' => out.push_str("\\n"),
            '\r' => out.push_str("\\r"),
            '\t' => out.push_str("\\t"),
            c if (c as u32) < 0x20 => out.push_str(&format!("\\u{:04x}", c as u32)),
            c => out.push(c),
        }
    }
    out.push('"');
    out
}

/// The same read, but only where the name is an object's key - the name, then a colon.
///
/// `field` finds the first place the quoted name appears, and that can be a *value*: a request whose action is
/// "checkpoint" beside a field called "checkpoint" made the reader hand back the next key's value instead. A caller that
/// cannot be sure its values never spell a field's name reads it with this.
/// The value of a top-level string field, or None. Small and forgiving: this reads the fields this core asks for and
/// nothing else.
///
/// A name that appears as a value before it appears as a key is read from the key. That is the whole point of this
/// being the read every caller gets: a tool's content can spell any field's name, and a body whose content says "path"
/// must not decide which file is written.
pub fn field(body: &str, name: &str) -> Option<String> {
    key_field(body, name).or_else(|| anywhere(body, name))
}

pub fn key_field(body: &str, name: &str) -> Option<String> {
    let key = format!("\"{}\"", name);
    let mut from = 0usize;
    while let Some(offset) = body[from..].find(&key) {
        let after = from + offset + key.len();
        let rest = body[after..].trim_start();
        if rest.starts_with(':') {
            let tail = rest[1..].trim_start();
            if tail.starts_with('"') {
                return anywhere(&body[after - key.len()..], name);
            }
        }
        from = after;
    }
    None
}

/// The first place the quoted name appears, whether it is a key or a value. The old read, kept as the fallback for a
/// body where the name really is only a value - which is a body this core does not send, but is not this reader's to
/// rule out.
fn anywhere(body: &str, name: &str) -> Option<String> {
    let key = format!("\"{}\"", name);
    let at = body.find(&key)? + key.len();
    let rest = &body[at..];
    let colon = rest.find(':')? + 1;
    let rest = rest[colon..].trim_start();
    if !rest.starts_with('"') {
        return None;
    }
    let mut out = String::new();
    let mut chars = rest[1..].chars();
    while let Some(c) = chars.next() {
        match c {
            '"' => return Some(out),
            '\\' => match chars.next() {
                Some('n') => out.push('\n'),
                Some('t') => out.push('\t'),
                Some('r') => out.push('\r'),
                Some('"') => out.push('"'),
                Some('\\') => out.push('\\'),
                Some('u') => {
                    // A `\uXXXX` escape. Every writer that is not told otherwise uses these: System.Text.Json escapes
                    // `<`, `>` and `&`, and escapes every non-ASCII character - so Arabic typed on a phone arrives as
                    // `\u0644\u064A...`. A reader that dropped the backslash and kept the letters handed back
                    // "u0644u064A" and wrote that into the conversation, which is what the owner found in the shipped
                    // build. A character outside the first plane arrives as a surrogate pair, and half a pair is not a
                    // character at all, so the two escapes are read together.
                    let first = hex4(&mut chars)?;
                    let code = if (0xD800..0xDC00).contains(&first) {
                        if chars.next()? != '\\' || chars.next()? != 'u' {
                            return None;
                        }
                        let second = hex4(&mut chars)?;
                        if !(0xDC00..0xE000).contains(&second) {
                            return None;
                        }
                        0x10000 + ((first - 0xD800) << 10) + (second - 0xDC00)
                    } else {
                        first
                    };
                    out.push(char::from_u32(code)?);
                }
                Some(other) => out.push(other),
                None => return None,
            },
            c => out.push(c),
        }
    }
    None
}

/// The four hex digits of a `\uXXXX` escape.
fn hex4(chars: &mut std::str::Chars) -> Option<u32> {
    let mut code = 0u32;
    for _ in 0..4 {
        code = code * 16 + chars.next()?.to_digit(16)?;
    }
    Some(code)
}

/// The value of a top-level number field, or None. Used by the journal to read back its own sequence numbers.
pub fn number_field(body: &str, name: &str) -> Option<u64> {
    let key = format!("\"{}\"", name);
    let at = body.find(&key)? + key.len();
    let rest = body[at..].trim_start();
    let rest = rest.strip_prefix(':')?.trim_start();
    let digits: String = rest.chars().take_while(|c| c.is_ascii_digit()).collect();
    digits.parse().ok()
}

/// The value of a top-level true/false field, or None.
pub fn bool_field(body: &str, name: &str) -> Option<bool> {
    let key = format!("\"{}\"", name);
    let at = body.find(&key)? + key.len();
    let rest = body[at..].trim_start().strip_prefix(':')?.trim_start();
    if rest.starts_with("true") {
        Some(true)
    } else if rest.starts_with("false") {
        Some(false)
    } else {
        None
    }
}

/// A top-level object field, as the text of the object. Used for JSON-RPC `params` and `arguments`, which are objects the
/// call itself carries rather than fields this file reads one by one.
pub fn object_field(body: &str, name: &str) -> Option<String> {
    let key = format!("\"{}\"", name);
    let at = body.find(&key)? + key.len();
    let rest = body[at..].trim_start().strip_prefix(':')?.trim_start();
    if !rest.starts_with('{') {
        return None;
    }
    let mut depth = 0usize;
    for (index, c) in rest.char_indices() {
        match c {
            '{' => depth += 1,
            '}' => {
                depth -= 1;
                if depth == 0 {
                    return Some(rest[..=index].to_string());
                }
            }
            _ => {}
        }
    }
    None
}

/// A top-level field as it appears in the JSON: a quoted string, a number, `true`/`false`, or an object. JSON-RPC ids
/// arrive as either a string or a number, and echoing the wrong one back is a client that cannot match its request to
/// its answer.
pub fn raw_field(body: &str, name: &str) -> Option<String> {
    let key = format!("\"{}\"", name);
    let at = body.find(&key)? + key.len();
    let rest = body[at..].trim_start().strip_prefix(':')?.trim_start();
    if rest.starts_with('"') {
        let end = rest[1..].find('"')? + 2;
        return Some(rest[..end].to_string());
    }
    if rest.starts_with('{') || rest.starts_with('[') {
        return object_field(body, name);
    }
    let token: String = rest.chars().take_while(|c| !c.is_whitespace() && *c != ',' && *c != '}').collect();
    if token.is_empty() {
        None
    } else {
        Some(token)
    }
}

#[cfg(test)]
mod key_tests {
    #[test]
    fn a_name_that_is_also_a_value_is_read_from_the_key_not_from_the_value() {
        // The bug this exists for: an action called "checkpoint" beside a field called "checkpoint". `field` found the
        // action's value first and handed back the next key's value - the task id - as the checkpoint.
        let body = r#"{"action":"checkpoint","id":"task-abc","checkpoint":"{\"phase\":\"started\"}"}"#;
        assert_eq!(super::anywhere(body, "checkpoint").as_deref(), Some("task-abc"), "the old read, for the record");
        assert_eq!(super::field(body, "checkpoint").as_deref(), Some("{\"phase\":\"started\"}"), "and the read every caller gets");

        // A tool's own content must not be able to decide which field is read: a write whose content mentions a path is
        // still a write to the path it named.
        let write = r#"{"path":"notes.txt","content":"{"path":"/etc/passwd"}"}"#;
        assert_eq!(super::field(write, "path").as_deref(), Some("notes.txt"));
        assert_eq!(super::key_field(body, "checkpoint").as_deref(), Some("{\"phase\":\"started\"}"));
        assert_eq!(super::key_field(body, "id").as_deref(), Some("task-abc"));
        assert_eq!(super::key_field(body, "action").as_deref(), Some("checkpoint"));
        assert_eq!(super::key_field(body, "nothing-here"), None);

        let create = r#"{"action":"create","tool":"shell.run","arguments_json":"{}","timeout_seconds":60}"#;
        assert_eq!(super::key_field(create, "tool").as_deref(), Some("shell.run"), "the tool of a create");
        assert_eq!(super::key_field(create, "arguments_json").as_deref(), Some("{}"));
    }
}

#[cfg(test)]
mod escape_tests {
    use super::*;

    #[test]
    fn arabic_written_as_escapes_reads_back_as_arabic() {
        // What the owner posted: "ليلى" through a writer that escapes every non-ASCII character.
        let body = "{\"text\":\"\\u0644\\u064A\\u0644\\u0649\"}";
        assert_eq!(field(body, "text").as_deref(), Some("ليلى"));
    }

    #[test]
    fn a_character_outside_the_first_plane_needs_both_halves() {
        let body = "{\"text\":\"a\\uD83D\\uDE00b\"}";
        assert_eq!(field(body, "text").as_deref(), Some("a\u{1F600}b"));
        // Half a pair is not a character: the field is refused rather than half-decoded.
        assert_eq!(field("{\"text\":\"\\uD83D\"}", "text"), None);
    }

    #[test]
    fn what_this_writer_writes_is_what_this_reader_reads() {
        for text in ["ليلى", "a\u{1F600}b", "quote \" and backslash \\", "tab\there"] {
            let body = format!("{{\"text\":{}}}", quote(text));
            assert_eq!(field(&body, "text").as_deref(), Some(text), "round trip of {}", text);
        }
    }
}
