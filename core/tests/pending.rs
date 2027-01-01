//! The question, and the answer bound to it.

use bridge_core::pending::{Answer, Waiting};

#[test]
fn a_call_that_has_to_wait_is_a_question_with_a_name() {
    let mut waiting = Waiting::new();
    let pending = waiting.ask("filesystem.write_text", "notes.txt", &Waiting::args_hash("{}"), "writes a file", 1000);

    // A name that does not repeat after a restart: the counter starts again at one every time, and an id that names two
    // different questions is an id whose answer can land on the wrong one.
    assert!(pending.id.starts_with("ask-"), "{}", pending.id);
    assert_eq!(pending.id.len(), 16, "ask- and six bytes of hex: {}", pending.id);
    assert!(!pending.nonce.is_empty(), "a question a phone can answer carries the secret it signs");
    assert_eq!(pending.expires, 1000 + bridge_core::pending::LIFETIME_SECONDS);
    assert_eq!(waiting.list().len(), 1);
    assert_eq!(waiting.waiting(), 1);
}

#[test]
fn an_approval_runs_the_call_it_was_granted_for_exactly_once() {
    let mut waiting = Waiting::new();
    let hash = Waiting::args_hash("{\"path\":\"notes.txt\"}");
    let pending = waiting.ask("filesystem.write_text", "notes.txt", &hash, "writes a file", 1000);
    assert_eq!(waiting.answer(&pending.id, true, 1001), Answer::Allowed);

    assert!(waiting.take("filesystem.write_text", "notes.txt", &hash, 1002), "the same call runs");
    assert!(!waiting.take("filesystem.write_text", "notes.txt", &hash, 1003), "and only once");
}

#[test]
fn an_approval_does_not_transfer_to_another_file_or_another_argument() {
    let mut waiting = Waiting::new();
    let hash = Waiting::args_hash("{\"path\":\"notes.txt\"}");
    let pending = waiting.ask("filesystem.write_text", "notes.txt", &hash, "writes a file", 1000);
    waiting.answer(&pending.id, true, 1001);

    assert!(!waiting.take("filesystem.write_text", "secrets.txt", &hash, 1002), "another file is another question");
    assert!(!waiting.take("filesystem.write_text", "notes.txt", &Waiting::args_hash("{\"path\":\"notes.txt\",\"append\":true}"), 1003),
        "the same file with different arguments is another question");
    assert!(!waiting.take("filesystem.move", "notes.txt", &hash, 1004), "another tool is another question");
}

#[test]
fn a_denial_leaves_nothing_behind() {
    let mut waiting = Waiting::new();
    let hash = Waiting::args_hash("{}");
    let pending = waiting.ask("filesystem.write_text", "notes.txt", &hash, "writes a file", 1000);

    assert_eq!(waiting.answer(&pending.id, false, 1001), Answer::Denied);
    assert!(waiting.list().is_empty());
    assert!(!waiting.take("filesystem.write_text", "notes.txt", &hash, 1002));
}

#[test]
fn an_answer_to_a_question_that_expired_is_no_answer() {
    let mut waiting = Waiting::new();
    let pending = waiting.ask("filesystem.write_text", "notes.txt", &Waiting::args_hash("{}"), "writes a file", 1000);
    let late = 1000 + bridge_core::pending::LIFETIME_SECONDS + 1;

    assert_eq!(waiting.answer(&pending.id, true, late), Answer::Unknown);
    assert!(!waiting.take("filesystem.write_text", "notes.txt", &Waiting::args_hash("{}"), late));
}

#[test]
fn an_approval_that_outlives_its_question_is_not_spendable() {
    let mut waiting = Waiting::new();
    let hash = Waiting::args_hash("{}");
    let pending = waiting.ask("filesystem.write_text", "notes.txt", &hash, "writes a file", 1000);
    waiting.answer(&pending.id, true, 1001);

    let late = 1000 + bridge_core::pending::LIFETIME_SECONDS + 1;
    assert!(!waiting.take("filesystem.write_text", "notes.txt", &hash, late), "an old approval is not an approval");
}
