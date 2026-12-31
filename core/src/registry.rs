//! The tool registry: what this core serves, and what each tool is called, means and takes.
//!
//! The file `registry/tools.json` is the source of truth, not this module: the same file is what the .NET host checks
//! itself against, so a ported tool cannot drift into two shapes. This module only reads it and says what it means.

/// One tool, as the registry describes it.
pub struct Tool {
    pub name: String,
    pub summary: String,
    pub input: String,
    pub returns: Vec<String>,
}

/// The registry file, compiled in. A core that cannot read its own registry is a core that cannot start, so this is a
/// build-time fact rather than a file that might be missing on somebody's machine.
const REGISTRY: &str = include_str!("../registry/tools.json");

impl Tool {
    /// Every tool in the registry, in file order.
    pub fn all() -> Vec<Tool> {
        let mut tools = Vec::new();
        for block in REGISTRY.split("\"name\":").skip(1) {
            let name = first_string(block).unwrap_or_default();
            let summary = after(block, "\"summary\":").and_then(first_string).unwrap_or_default();
            let input = after(block, "\"input\":").and_then(object_text).unwrap_or_else(|| "{}".to_string());
            let returns = after(block, "\"returns\":").map(array_of_strings).unwrap_or_default();
            tools.push(Tool { name, summary, input, returns });
        }
        tools
    }

    /// One tool by name, or None when this core does not serve it. That distinction is the whole point of a port: a
    /// tool this core does not have is a tool the host answers instead, and the door says which.
    pub fn find(name: &str) -> Option<Tool> {
        Tool::all().into_iter().find(|tool| tool.name == name)
    }

    /// The registry as the door serves it.
    pub fn as_json() -> String {
        let tools: Vec<String> = Tool::all()
            .iter()
            .map(|tool| {
                format!(
                    "{{\"name\":{},\"summary\":{},\"input\":{},\"returns\":{}}}",
                    crate::json::quote(&tool.name),
                    crate::json::quote(&tool.summary),
                    tool.input,
                    serde_free_array(&tool.returns)
                )
            })
            .collect();
        format!("{{\"core\":\"rust\",\"version\":1,\"tools\":[{}]}}", tools.join(","))
    }
}

fn serde_free_array(values: &[String]) -> String {
    let items: Vec<String> = values.iter().map(|v| crate::json::quote(v)).collect();
    format!("[{}]", items.join(","))
}

/// A top-level array of strings from a registry file. Small and forgiving: the files are ours, and a test reads the
/// same arrays back to prove what was parsed.
pub fn json_array(document: &str, name: &str) -> Vec<String> {
    let marker = format!("\"{}\"", name);
    let Some(at) = document.find(&marker) else {
        return Vec::new();
    };
    let rest = &document[at + marker.len()..];
    let Some(open) = rest.find('[') else {
        return Vec::new();
    };
    let rest = &rest[open..];
    let Some(close) = rest.find(']') else {
        return Vec::new();
    };
    rest[1..close]
        .split(',')
        .map(|part| part.trim().trim_matches('"').to_string())
        .filter(|part| !part.is_empty())
        .collect()
}

fn after<'a>(text: &'a str, marker: &str) -> Option<&'a str> {
    let at = text.find(marker)? + marker.len();
    Some(text[at..].trim_start())
}

fn first_string(text: &str) -> Option<String> {
    let rest = text.trim_start();
    if !rest.starts_with('"') {
        return None;
    }
    let end = end_of_string(rest);
    if end < 2 {
        return None;
    }
    Some(unescape(&rest[1..end - 1]))
}

/// The escapes a registry file can carry: the ones a description in English or Arabic needs, and nothing fancier.
fn unescape(text: &str) -> String {
    let mut out = String::with_capacity(text.len());
    let mut chars = text.chars();
    while let Some(c) = chars.next() {
        if c != '\\' {
            out.push(c);
            continue;
        }
        match chars.next() {
            Some('n') => out.push('\n'),
            Some('t') => out.push('\t'),
            Some('r') => out.push('\r'),
            Some('"') => out.push('"'),
            Some('\\') => out.push('\\'),
            Some(other) => out.push(other),
            None => {}
        }
    }
    out
}

/// Where the string that starts at the beginning of `text` ends, counting the closing quote.
fn end_of_string(text: &str) -> usize {
    let mut escaped = false;
    for (i, c) in text.char_indices().skip(1) {
        if escaped {
            escaped = false;
            continue;
        }
        match c {
            '\\' => escaped = true,
            '"' => return i + 1,
            _ => {}
        }
    }
    text.len()
}

fn object_text(text: &str) -> Option<String> {
    let rest = text.trim_start();
    if !rest.starts_with('{') {
        return None;
    }
    let mut depth = 0usize;
    for (i, c) in rest.char_indices() {
        match c {
            '{' => depth += 1,
            '}' => {
                depth -= 1;
                if depth == 0 {
                    return Some(rest[..=i].to_string());
                }
            }
            _ => {}
        }
    }
    None
}

fn array_of_strings(text: &str) -> Vec<String> {
    let rest = text.trim_start();
    if !rest.starts_with('[') {
        return Vec::new();
    }
    let end = rest.find(']').unwrap_or(rest.len());
    rest[1..end]
        .split(',')
        .map(|part| part.trim().trim_matches('"').to_string())
        .filter(|part| !part.is_empty())
        .collect()
}
