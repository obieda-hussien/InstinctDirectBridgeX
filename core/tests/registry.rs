//! The registry and the shape rule.
//!
//! The registry file is the source of truth for a ported tool. These tests hold the two things that matter: the core
//! serves exactly what the file says it serves, and a tool's answer carries every key the file promises. The second one
//! is what lets the .NET host and this core be swapped without an agent noticing.

use bridge_core::registry::Tool;

#[test]
fn the_registry_names_the_first_tool_in_the_port() {
    let tool = Tool::find("bridge.status").expect("bridge.status is the first tool the port carries");
    assert_eq!(
        tool.returns,
        vec!["core", "version", "device", "os", "uptime_seconds", "tools"]
    );
    assert!(tool.input.contains("object"), "the input schema is served, not described: {}", tool.input);
    assert!(tool.input.contains("additionalProperties"), "a schema that accepts anything is not a schema");
}

#[test]
fn the_registry_is_served_as_json_a_caller_can_read() {
    let served = Tool::as_json();
    assert!(served.starts_with("{\"core\":\"rust\""));
    assert!(served.contains("\"name\":\"bridge.status\""));
    assert!(served.contains("\"returns\":[\"core\",\"version\""));
    // Braces balance, which is the one thing a hand-written writer can get wrong without noticing.
    let opens = served.matches('{').count();
    let closes = served.matches('}').count();
    assert_eq!(opens, closes, "unbalanced braces in the served registry");
}

#[test]
fn an_answer_carries_every_key_the_registry_promised() {
    let tool = Tool::find("bridge.status").unwrap();
    let answer = bridge_core::status::call();
    for key in &tool.returns {
        assert!(
            answer.contains(&format!("\"{}\":", key)),
            "the answer is missing the key the registry promised: {} in {}",
            key,
            answer
        );
    }
}

#[test]
fn the_health_line_says_which_core_answered() {
    let health = bridge_core::status::health();
    assert!(health.contains("\"core\":\"rust\""));
    assert!(health.contains("\"ok\":true"));
}
