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
                Some('u') => {
                    // A `\uXXXX` escape, which a JSON writer uses for `<`, `>` and `&` by default. A reader that dropped
                    // the escape would hand back a document with `u003C` where its tag should be, and the page would be
                    // sealed corrupt - which is exactly what happened once.
                    let mut code = 0u32;
                    for _ in 0..4 {
                        let digit = chars.next()?.to_digit(16)?;
                        code = code * 16 + digit;
                    }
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
