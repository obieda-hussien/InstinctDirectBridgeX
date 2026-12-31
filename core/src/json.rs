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

/// The value of a top-level string field, or None. Small and forgiving: this reads the fields this core asks for and
/// nothing else.
pub fn field<'a>(body: &'a str, name: &str) -> Option<String> {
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
                Some(other) => out.push(other),
                None => return None,
            },
            c => out.push(c),
        }
    }
    None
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
