//! The MCP surface: the same door an agent already speaks, answered by this core.
//!
//! A JSON-RPC request comes in on POST /mcp, a JSON-RPC response goes out. Three methods matter for an agent to be able
//! to tell this core from the .NET host only by asking: `initialize` (who are you, what can you do), `tools/list` (what
//! have you got, in the same schema shape), and `tools/call` (do it). `ping` answers because a client that pings and gets
//! silence concludes the server is gone.
//!
//! This is the stateless revision of the protocol: one request, one response, no session to keep. That is a smaller
//! surface than the host's stateful mode, and it is the one a client that opens a connection per call uses - which is
//! what an agent does.

use crate::json;

/// What this core calls itself in `initialize`.
pub const SERVER_NAME: &str = "bridge-core";

/// The protocol revision this surface answers for.
pub const PROTOCOL_VERSION: &str = "2026-07-28";

/// One answer: the JSON body and the HTTP status. JSON-RPC errors ride inside a 200, as the protocol says they should.
pub struct Answer {
    pub status: u16,
    pub body: String,
}

fn error(id: &str, code: i32, message: &str) -> Answer {
    Answer {
        status: 200,
        body: format!(
            "{{\"jsonrpc\":\"2.0\",\"id\":{},\"error\":{{\"code\":{},\"message\":{}}}}}",
            id,
            code,
            json::quote(message)
        ),
    }
}

/// Answer one JSON-RPC body. `call` is the same dispatch the HTTP door uses, so a tool has one implementation and two
/// ways in.
pub fn handle(body: &str, call: &dyn Fn(&str, &str) -> String) -> Answer {
    // The id comes back exactly as it arrived: a client matches its answer by that token, and a number echoed as a
    // string is an answer nobody is waiting for.
    let id_json = json::raw_field(body, "id").unwrap_or_else(|| "null".to_string());

    // No id means a notification: the client is telling us something and expects silence, whatever the method is.
    if id_json == "null" {
        return Answer { status: 202, body: String::new() };
    }
    let Some(method) = json::field(body, "method") else {
        return error(&id_json, -32600, "a request needs a method");
    };

    match method.as_str() {
        "initialize" => Answer {
            status: 200,
            body: format!(
                "{{\"jsonrpc\":\"2.0\",\"id\":{},\"result\":{{\"protocolVersion\":{},\"capabilities\":{{\"tools\":{{}}}},\"serverInfo\":{{\"name\":{},\"version\":{}}}}}}}",
                id_json,
                json::quote(PROTOCOL_VERSION),
                json::quote(SERVER_NAME),
                json::quote(env!("CARGO_PKG_VERSION"))
            ),
        },
        "ping" => Answer {
            status: 200,
            body: format!("{{\"jsonrpc\":\"2.0\",\"id\":{},\"result\":{{}}}}", id_json),
        },
        "tools/list" => Answer {
            status: 200,
            body: format!(
                "{{\"jsonrpc\":\"2.0\",\"id\":{},\"result\":{{\"tools\":{}}}}}",
                id_json,
                tools_list()
            ),
        },
        "tools/call" => {
            let tool = json::field(body, "name").unwrap_or_default();
            if crate::registry::Tool::find(&tool).is_none() {
                return error(&id_json, -32602, &format!("no tool named {}", tool));
            }
            let arguments = json::object_field(body, "arguments").unwrap_or_else(|| "{}".to_string());
            let result = call(&tool, &arguments);
            // The protocol's answer to a tool call is content, not the raw JSON: the text block carries what the tool
            // said, and `isError` says whether it worked, which is what a client renders.
            // A refusal is an error to a client, whatever shape it came in: a tool that says "waiting for the owner" and
            // is reported as a success is a call the agent will believe it made.
            let failed = result.contains("\"ok\":false") || result.contains("\"error\":");
            Answer {
                status: 200,
                body: format!(
                    "{{\"jsonrpc\":\"2.0\",\"id\":{},\"result\":{{\"content\":[{{\"type\":\"text\",\"text\":{}}}],\"isError\":{}}}}}",
                    id_json,
                    json::quote(&result),
                    failed
                ),
            }
        }
        other => error(&id_json, -32601, &format!("this core has no method {}", other)),
    }
}

/// The registry, in the schema shape an MCP client expects: `inputSchema`, not `input`.
pub fn tools_list() -> String {
    let tools: Vec<String> = crate::registry::Tool::all()
        .iter()
        .map(|tool| {
            format!(
                "{{\"name\":{},\"description\":{},\"inputSchema\":{}}}",
                json::quote(&tool.name),
                json::quote(&tool.summary),
                tool.input
            )
        })
        .collect();
    format!("[{}]", tools.join(","))
}

#[cfg(test)]
mod tests {
    use super::*;

    fn call(tool: &str, _arguments: &str) -> String {
        if tool == "bridge.status" {
            "{\"ok\":true,\"data\":{\"core\":\"rust\"}}".to_string()
        } else {
            "{\"ok\":false,\"error\":\"no\"}".to_string()
        }
    }

    #[test]
    fn initialize_says_who_this_is() {
        let answer = handle("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"initialize\",\"params\":{}}", &call);
        assert_eq!(answer.status, 200);
        assert!(answer.body.contains("\"serverInfo\":{\"name\":\"bridge-core\""));
        assert!(answer.body.contains("\"protocolVersion\""));
        assert!(answer.body.contains("\"tools\":{}"), "a client has to know there are tools to list");
        assert!(answer.body.contains("\"id\":1"), "a numeric id comes back as a number: {}", answer.body);
    }

    #[test]
    fn tools_list_carries_the_schema_not_a_description_of_it() {
        let answer = handle("{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"tools/list\"}", &call);
        assert!(answer.body.contains("\"inputSchema\""));
        assert!(answer.body.contains("\"name\":\"bridge.status\""));
        assert!(!answer.body.contains("\"input\":"));
    }

    #[test]
    fn a_tool_call_comes_back_as_content() {
        let answer = handle(
            "{\"jsonrpc\":\"2.0\",\"id\":3,\"method\":\"tools/call\",\"params\":{\"name\":\"bridge.status\",\"arguments\":{}}}",
            &call,
        );
        assert!(answer.body.contains("\"content\":[{\"type\":\"text\""));
        assert!(answer.body.contains("\"isError\":false"));
    }

    #[test]
    fn a_call_to_a_tool_this_core_does_not_have_is_an_error_not_an_empty_success() {
        // The name has to be one that will never be a tool. This test used `chat.post` while chat was unported, and the
        // night chat landed it started asserting the opposite of what it was written to assert: a test about the split
        // that quietly became a test about a tool that exists.
        let answer = handle(
            "{\"jsonrpc\":\"2.0\",\"id\":4,\"method\":\"tools/call\",\"params\":{\"name\":\"not.a.tool\",\"arguments\":{}}}",
            &call,
        );
        assert!(answer.body.contains("\"error\""));
        assert!(answer.body.contains("-32602"));
    }

    #[test]
    fn a_refused_call_is_an_error_to_the_client() {
        let answer = handle(
            "{\"jsonrpc\":\"2.0\",\"id\":6,\"method\":\"tools/call\",\"params\":{\"name\":\"bridge.status\",\"arguments\":{}}}",
            &|_: &str, _: &str| "{\"error\":\"waiting for the owner\",\"id\":\"ask-0001\"}".to_string(),
        );
        assert!(answer.body.contains("\"isError\":true"), "a refusal has to look like one: {}", answer.body);
    }

    #[test]
    fn an_unknown_method_is_refused_by_name() {
        let answer = handle("{\"jsonrpc\":\"2.0\",\"id\":5,\"method\":\"resources/list\"}", &call);
        assert!(answer.body.contains("-32601"));
    }

    #[test]
    fn a_notification_is_accepted_with_no_answer() {
        let answer = handle("{\"jsonrpc\":\"2.0\",\"method\":\"notifications/initialized\"}", &call);
        assert_eq!(answer.status, 202);
        assert!(answer.body.is_empty());
    }
}
