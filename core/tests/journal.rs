//! The journal: one line per thing that happened, chained so a line cannot be changed behind the others.

use bridge_core::journal::Journal;

fn temp(name: &str) -> std::path::PathBuf {
    let mut path = std::env::temp_dir();
    path.push(format!("bridge-core-journal-{}-{}", name, std::process::id()));
    let _ = std::fs::remove_file(&path);
    path
}

#[test]
fn each_entry_chains_to_the_one_before_it() {
    let path = temp("chain");
    let mut journal = Journal::open(&path).unwrap();

    let first = journal.append("2026-12-31T09:00:00Z", "tool", "chat.post", "posted", "main", "3 chars").unwrap();
    let second = journal.append("2026-12-31T09:00:01Z", "tool", "filesystem.write_text", "refused", "notes.txt", "asked the owner").unwrap();

    assert_eq!(first.seq, 1);
    assert_eq!(first.previous, "genesis");
    assert_eq!(second.seq, 2);
    assert_eq!(second.previous, first.hash, "the second entry chains to the first");
    assert_eq!(journal.head(), second.hash);
    assert_eq!(journal.len(), 2);
    assert_eq!(journal.verify().unwrap(), 2);
    let _ = std::fs::remove_file(&path);
}

#[test]
fn a_journal_reopened_continues_instead_of_restarting() {
    let path = temp("reopen");
    {
        let mut journal = Journal::open(&path).unwrap();
        journal.append("2026-12-31T09:00:00Z", "tool", "bridge.status", "allowed", "", "").unwrap();
    }
    let mut reopened = Journal::open(&path).unwrap();
    assert_eq!(reopened.len(), 1, "the count comes from the file, not from memory");
    let next = reopened.append("2026-12-31T09:00:02Z", "tool", "bridge.status", "allowed", "", "").unwrap();
    assert_eq!(next.seq, 2);
    assert_eq!(reopened.verify().unwrap(), 2);
    let _ = std::fs::remove_file(&path);
}

#[test]
fn an_edited_line_breaks_the_chain_and_says_where() {
    let path = temp("tamper");
    {
        let mut journal = Journal::open(&path).unwrap();
        journal.append("2026-12-31T09:00:00Z", "tool", "filesystem.write_text", "refused", "notes.txt", "asked").unwrap();
        journal.append("2026-12-31T09:00:01Z", "tool", "filesystem.write_text", "approved", "notes.txt", "owner said yes").unwrap();
    }

    // The shape a cover-up takes: the refusal becomes an approval, and nothing else moves.
    let text = std::fs::read_to_string(&path).unwrap();
    let edited = text.replacen("\"refused\"", "\"approved\"", 1);
    std::fs::write(&path, edited).unwrap();

    let journal = Journal::open(&path).unwrap();
    let (seq, reason) = journal.verify().unwrap_err();
    assert_eq!(seq, 1);
    assert!(reason.contains("hash"), "the reason names what failed: {}", reason);
    let _ = std::fs::remove_file(&path);
}

#[test]
fn a_journal_with_nothing_in_it_verifies_to_nothing() {
    let path = temp("empty");
    let journal = Journal::open(&path).unwrap();
    assert_eq!(journal.verify().unwrap(), 0);
    assert!(journal.is_empty());
    assert_eq!(journal.head(), "genesis");
}
