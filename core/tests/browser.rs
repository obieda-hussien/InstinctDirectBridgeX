//! The browser, as this core sees it.
//!
//! Two halves. The first is the controller's own logic - a hello, a status, an action nobody implemented - which runs
//! anywhere and is the part a rule change lands in. The second is the pipe itself, which is a Windows named pipe and is
//! therefore only asserted about on Windows: the test connects to the same two names the native host connects to, so a
//! protocol change on this side fails here rather than in front of the owner's browser.

use bridge_core::browser::{missed, Browser};
use bridge_core::registry::Tool;

#[test]
fn a_hello_makes_the_bridge_say_the_browser_is_there() {
    let browser = Browser::new();
    let reply = browser.handle("hello", Some("{\"version\":\"0.1.0\"}"));
    assert!(reply.error.is_none(), "{:?}", reply.error);
    let data = reply.data.expect("a hello is answered with data");
    assert!(data.contains("\"connected\":true"), "{}", data);
    assert!(data.contains("\"version\":\"0.1.0\""), "{}", data);
    assert!(browser.is_connected());
    assert_eq!(browser.extensions(), vec!["0.1.0".to_string()]);
}

#[test]
fn an_action_nobody_implemented_is_refused_by_name() {
    let browser = Browser::new();
    let reply = browser.handle("teleport", None);
    let error = reply.error.expect("an unknown action is a refusal");
    assert!(error.contains("teleport"), "{}", error);
    assert!(error.contains("does not know"), "{}", error);
    assert!(!browser.is_connected(), "a refusal is not a hello");
}

#[test]
fn status_counts_the_requests_it_answered() {
    let browser = Browser::new();
    browser.handle("hello", Some("{\"version\":\"0.1.0\"}"));
    browser.handle("status", None);
    let status = browser.status_data();
    assert!(status.contains("\"connected\":true"), "{}", status);
    assert!(status.contains("\"extensions\":[\"0.1.0\"]"), "{}", status);
    assert!(status.contains("\"requests\":2"), "{}", status);
}

#[test]
fn a_browser_that_has_gone_stops_counting_as_connected() {
    let browser = Browser::new();
    browser.handle("hello", Some("{\"version\":\"0.1.0\"}"));
    browser.forget("0.1.0");
    assert!(!browser.is_connected(), "a browser that said goodbye is not there");
    assert!(browser.extensions().is_empty());
}

#[test]
fn a_selector_that_matched_nothing_is_an_error_not_a_success() {
    // The page's own reason is what the agent reads: "clicked" false with no reason is still a refusal.
    assert_eq!(
        missed("{\"clicked\":false,\"reason\":\"nothing matched that selector\"}", "clicked"),
        Some("nothing matched that selector".to_string())
    );
    assert_eq!(missed("{\"clicked\":false}", "clicked"), Some("nothing on the page matched".to_string()));
    assert_eq!(missed("{\"clicked\":true}", "clicked"), None);
    assert_eq!(missed("null", "clicked"), None);
}

#[test]
fn only_http_and_https_urls_can_be_opened() {
    let browser = Browser::new();
    for url in ["javascript:alert(1)", "file:///C:/Windows/win.ini", "not a url"] {
        let answer = browser.call("browser.open", &format!("{{\"url\":\"{}\"}}", url));
        let error = answer.expect_err("a URL that is not http or https is refused");
        assert!(error.contains("http and https"), "{} for {}", error, url);
    }
}

#[test]
fn a_tool_with_no_browser_connected_says_so() {
    let browser = Browser::new();
    let error = browser.call("browser.read", "{}").expect_err("nothing is connected");
    assert!(error.contains("no browser is connected"), "{}", error);
}

#[test]
fn a_click_needs_a_selector_before_it_needs_a_browser() {
    let browser = Browser::new();
    let error = browser.call("browser.click", "{\"tabId\":3}").expect_err("a click with no selector is refused");
    assert!(error.contains("needs a selector"), "{}", error);
}

#[test]
fn the_registry_serves_every_browser_tool_with_a_schema() {
    // The registry is the source of truth for what this core serves: a browser tool that exists here and not in the
    // file is a tool an agent cannot discover, and the reverse is a tool that answers "not in this core".
    for name in [
        "browser.status",
        "browser.open",
        "browser.read",
        "browser.tabs",
        "browser.click",
        "browser.type",
        "browser.download",
        "browser.scroll",
        "browser.hover",
    ] {
        let tool = Tool::find(name).unwrap_or_else(|| panic!("{} is in the registry", name));
        assert!(tool.input.contains("additionalProperties"), "{} has a closed schema: {}", name, tool.input);
        assert!(!tool.returns.is_empty(), "{} says what it returns", name);
        assert!(!tool.summary.is_empty(), "{} says what it is for", name);
    }
}

#[test]
fn a_page_that_is_not_a_browser_tool_is_not_answered_as_one() {
    let browser = Browser::new();
    let error = browser.call("browser.teleport", "{}").expect_err("an unknown browser tool is refused");
    assert!(error.contains("no browser tool named"), "{}", error);
}

/// The pipe itself. Windows only, because that is what a named pipe is: the same two names the native host connects to,
/// opened from this side as the host opens them, so the protocol is asserted rather than assumed.
#[cfg(windows)]
mod the_pipe {
    use super::*;
    use std::io::{BufRead, BufReader, Write};
    use std::sync::Arc;
    use std::time::Duration;

    fn unique(prefix: &str) -> String {
        static NEXT: std::sync::atomic::AtomicU64 = std::sync::atomic::AtomicU64::new(0);
        format!(
            "instinct-bridge-test-{}-{}-{}",
            prefix,
            std::process::id(),
            NEXT.fetch_add(1, std::sync::atomic::Ordering::Relaxed)
        )
    }

    fn connect(name: &str) -> std::fs::File {
        let path = format!("\\\\.\\pipe\\{}", name);
        std::fs::OpenOptions::new()
            .read(true)
            .write(true)
            .open(&path)
            .unwrap_or_else(|error| panic!("could not open {}: {}", path, error))
    }

    #[test]
    fn a_hello_over_the_pipe_registers_the_browser() {
        let inbound = unique("in");
        let commands = unique("cmd");
        let browser = Arc::new(Browser::new());
        browser.start_named(&inbound, &commands).expect("the two pipes listen");
        std::thread::sleep(Duration::from_millis(150));

        let mut client = connect(&inbound);
        client
            .write_all(b"{\"action\":\"hello\",\"arguments\":{\"version\":\"0.1.0\"}}\n")
            .expect("the request is written");

        let mut reader = BufReader::new(client);
        let mut line = String::new();
        reader.read_line(&mut line).expect("the bridge answers");
        assert!(line.contains("\"ok\":true"), "{}", line);
        assert!(line.contains("\"connected\":true"), "{}", line);
        assert!(browser.is_connected(), "the hello made the browser present");
        assert_eq!(browser.extensions(), vec!["0.1.0".to_string()]);
    }

    #[test]
    fn a_command_goes_out_on_the_command_pipe_and_its_answer_comes_back() {
        let inbound = unique("in");
        let commands = unique("cmd");
        let browser = Arc::new(Browser::new());
        browser.start_named(&inbound, &commands).expect("the two pipes listen");
        std::thread::sleep(Duration::from_millis(150));

        // The host's side: connected, waiting for a command, answering it.
        let mut host = connect(&commands);
        std::thread::sleep(Duration::from_millis(150));
        let asking = {
            let browser = Arc::clone(&browser);
            std::thread::spawn(move || browser.call("browser.read", "{\"tabId\":7}"))
        };

        let mut reader = BufReader::new(host.try_clone().expect("the host end can be cloned"));
        let mut command = String::new();
        reader.read_line(&mut command).expect("the command arrives");
        assert!(command.contains("\"action\":\"read\""), "{}", command);
        assert!(command.contains("\"tabId\":7"), "{}", command);

        // Answer with the id the bridge sent, the way the host does.
        let id_at = command.find("\"id\":").expect("a command carries an id") + 5;
        let id: String = command[id_at..].chars().take_while(|c| *c != ',').collect();
        let answer = format!("{{\"id\":{},\"ok\":true,\"data\":{{\"tabId\":7,\"title\":\"Example\"}}}}\n", id);
        host.write_all(answer.as_bytes()).expect("the answer is written");

        let data = asking.join().expect("the call thread finishes").expect("the browser answered");
        assert!(data.contains("\"title\":\"Example\""), "{}", data);
    }
}
