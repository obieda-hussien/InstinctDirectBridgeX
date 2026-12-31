//! The conversation, on a file the host wrote before this core could read it.
//!
//! A fresh database would prove nothing: it would be this core talking to itself. The fixture beside this test was made
//! by the .NET host's own code - its migrations, its `ChatStore.Add` - and holds a message the owner wrote before the
//! port. If the core can read that, and write beside it without disturbing it, the port is a change of who serves the
//! tools rather than a change of where the messages live.

use bridge_core::chat::Store;
use std::path::PathBuf;

fn fixture() -> PathBuf {
    PathBuf::from(env!("CARGO_MANIFEST_DIR")).join("tests/fixtures/chat-before-the-port.db")
}

/// A copy, because a test that writes into the fixture would make the next run prove something else.
fn copy_of_the_fixture(name: &str) -> PathBuf {
    let folder = std::env::temp_dir().join(format!("bridge-chat-fixture-{}-{}", std::process::id(), name));
    let _ = std::fs::remove_dir_all(&folder);
    std::fs::create_dir_all(&folder).expect("a folder for the copy");
    let target = folder.join("bridge.db");
    std::fs::copy(fixture(), &target).expect("the fixture is copied");
    target
}

#[test]
fn a_message_written_before_the_port_reads_back_through_the_core() {
    let store = Store::at(fixture());
    let (thread, messages) = store.read(None, 30).expect("the host's conversation is readable");
    assert_eq!(thread, "main");
    assert_eq!(messages.len(), 1, "the fixture holds one message in the main thread");
    assert_eq!(messages[0].author, "owner");
    assert_eq!(messages[0].body, "a message the owner wrote before the core could read this file");
    assert_eq!(messages[0].at, "2026-12-30T21:14:00.0000000+00:00", "the host's timestamp reads as it was written");
    assert!(messages[0].id.starts_with("msg-"), "{}", messages[0].id);
}

#[test]
fn the_other_thread_is_there_too_and_the_listing_counts_both() {
    let store = Store::at(fixture());
    let (thread, messages) = store.read(Some("work"), 30).expect("the work thread is readable");
    assert_eq!(thread, "work");
    assert_eq!(messages.len(), 1);
    assert_eq!(messages[0].author, "agent");

    let threads = store.threads().expect("both threads are listed");
    assert_eq!(threads.len(), 2, "{:?}", threads.iter().map(|t| &t.thread).collect::<Vec<_>>());
    assert!(threads.iter().any(|t| t.thread == "main" && t.count == 1));
    assert!(threads.iter().any(|t| t.thread == "work" && t.count == 1));
}

#[test]
fn the_core_writes_beside_what_the_host_wrote_without_disturbing_it() {
    let store = Store::at(copy_of_the_fixture("write"));
    let posted = store.post(None, "agent", "a message from the core, in the host's file").expect("a post lands");
    let (_, messages) = store.read(None, 30).expect("the thread reads");
    assert_eq!(messages.len(), 2, "the old message and the new one");
    assert_eq!(messages[0].body, "a message the owner wrote before the core could read this file");
    assert_eq!(messages[1].id, posted.id);
    assert_eq!(messages[1].body, "a message from the core, in the host's file");
    // The shape the host wrote and the shape this core writes have to sort together, or the conversation reads in the
    // wrong order the first time the two are interleaved.
    assert!(messages[1].at > messages[0].at, "{} then {}", messages[0].at, messages[1].at);
    assert_eq!(messages[1].at.len(), messages[0].at.len(), "one fixed width, which is what makes the string sort");
}
