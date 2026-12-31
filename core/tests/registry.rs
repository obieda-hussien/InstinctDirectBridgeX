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
fn every_tool_says_what_it_takes_in_a_schema_a_client_can_read() {
    // The queue's three tools were written as a shorthand - {"id":"string"} - which is not a schema. The core served it
    // as the tool's input in tools/list, so an MCP client reading the surface saw an argument list it could not parse
    // and a call written from it had nothing to go on. A tool with no arguments still says so, as an empty object schema.
    for tool in Tool::all() {
        // The file is written for a person to read, so the schema arrives with newlines and spaces in it; the question
        // here is about the keys, not the layout.
        let flat: String = tool.input.split_whitespace().collect::<Vec<_>>().join(" ");
        assert!(
            flat.contains("\"type\": \"object\""),
            "{} does not say it takes an object: {}",
            tool.name,
            flat
        );
        assert!(
            flat.contains("\"additionalProperties\": false"),
            "{} accepts arguments it never names: {}",
            tool.name,
            flat
        );
    }
}

#[test]
fn the_machine_questions_answer_with_the_keys_the_registry_promised() {
    for name in ["bridge.ping", "bridge.health"] {
        let tool = Tool::find(name).expect("the registry names it");
        let answer = if name == "bridge.ping" {
            bridge_core::status::ping()
        } else {
            bridge_core::status::health_checks(&std::env::temp_dir())
        };
        for key in &tool.returns {
            assert!(
                answer.contains(&format!("\"{}\":", key)),
                "{} is missing the key the registry promised: {} in {}",
                name,
                key,
                answer
            );
        }
        assert!(answer.contains("\"ok\":true"), "{} answers ok: {}", name, answer);
    }
}

#[test]
fn a_health_check_names_what_it_looked_at_and_a_missing_folder_is_not_healthy() {
    // The one thing a health check must never do is report a fact it did not look at. A folder that is not there is the
    // easiest failure to fake, so it is the one the test uses.
    let missing = std::env::temp_dir().join("bridge-core-no-such-folder-for-health");
    let answer = bridge_core::status::health_checks(&missing);
    assert!(answer.contains("\"name\":\"data_directory\",\"ok\":false"), "{}", answer);
    assert!(answer.contains("\"healthy\":false"), "{}", answer);

    let present = std::env::temp_dir();
    let fine = bridge_core::status::health_checks(&present);
    assert!(fine.contains("\"name\":\"data_directory\",\"ok\":true"), "{}", fine);
    assert!(fine.contains("\"name\":\"command_queue\""), "the queue is read, not assumed: {}", fine);
    assert!(fine.contains("\"name\":\"notes\""), "the notes are read, not assumed: {}", fine);
}

#[test]
fn the_notes_the_owner_left_are_the_ones_a_read_answers_with() {
    // The tool's own dispatch is in the binary; the reading and the marking are here, and they are the two things that
    // decide whether a note is seen once or on every call.
    let dir = std::env::temp_dir().join(format!("bridge-core-notes-{}", std::process::id()));
    let _ = std::fs::remove_dir_all(&dir);
    std::fs::create_dir_all(&dir).unwrap();
    let note = bridge_core::notes::add(&dir, "", "the build is red", 1_800_000_000).unwrap();
    let unread: Vec<_> = bridge_core::notes::read_all(&dir)
        .into_iter()
        .filter(|note| note.read_at.is_none())
        .collect();
    assert_eq!(unread.len(), 1);
    assert_eq!(unread[0].text, "the build is red");
    assert!(bridge_core::notes::mark_read(&dir, &note.id, 1_800_000_060));
    let after: Vec<_> = bridge_core::notes::read_all(&dir)
        .into_iter()
        .filter(|note| note.read_at.is_none())
        .collect();
    assert!(after.is_empty(), "a note that was read does not come back");
}

#[test]
fn the_health_line_says_which_core_answered() {
    let health = bridge_core::status::health();
    assert!(health.contains("\"core\":\"rust\""));
    assert!(health.contains("\"ok\":true"));
}
