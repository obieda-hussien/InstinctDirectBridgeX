//! The gate's decisions, from the file both cores read.
//!
//! What has to hold: a write asks, a read does not, a delete asks wherever it appears, a line whose effect cannot be
//! read asks, and an ordinary command does not - because a prompt that fires on ordinary work is a prompt the owner
//! learns to click through, and then the ones that matter go through with it.

use bridge_core::gate::{decide, Decision};

fn asks(tool: &str, command: Option<&str>) -> bool {
    matches!(decide(tool, command), Decision::Ask(_))
}

#[test]
fn a_change_to_the_machine_asks() {
    assert!(asks("filesystem.write_text", None));
    assert!(asks("filesystem.write_base64", None), "a base64 body is still a file appearing");
    assert!(asks("browser.click", None), "a click can buy something");
    assert!(asks("network.port_map_add", None));
}

#[test]
fn a_read_never_asks() {
    assert!(!asks("filesystem.read", None));
    assert!(!asks("bridge.status", None));
    assert!(!asks("network.firewall", None), "a read in the ask list spends the owner's attention for nothing");
}

#[test]
fn an_ordinary_command_does_not_ask() {
    assert!(!asks("shell.run", Some("ls -la")));
    assert!(!asks("shell.run", Some("git status")));
    assert!(!asks("shell.run", Some("Get-Date -Format yyyy")));
    assert!(!asks("shell.run", Some("cargo test --release")));
}

#[test]
fn a_delete_asks_wherever_it_appears() {
    assert!(asks("shell.run", Some("rm -rf build")));
    assert!(asks("shell.run", Some("find . -delete")));
    assert!(asks("shell.run", Some("cmd /c del important.txt")));
    assert!(asks("shell.run", Some("powershell -Command Remove-Item -Recurse C:\\temp")));
}

#[test]
fn a_line_whose_effect_cannot_be_read_asks() {
    assert!(asks("shell.run", Some("$cmd")));
    assert!(asks("shell.run", Some("& $env:TEMP\\thing.exe")));
    assert!(asks("shell.run", Some("")));
}

#[test]
fn a_launcher_is_looked_through_to_the_verb_behind_it() {
    assert!(!asks("shell.run", Some("cmd /c dir")));
    assert!(!asks("shell.run", Some("powershell -Command Get-ChildItem")));
}

#[test]
fn a_name_that_says_it_destroys_asks() {
    // The gate file's own list did not name filesystem.delete - the rule reads names instead, which is why this test
    // exists: a delete is a delete whatever list somebody remembered to update.
    assert!(asks("filesystem.delete", None));
    assert!(asks("process.kill", None));
    assert!(asks("network.port_map_remove", None));
    // A compound that contains a destructive verb but names a safety feature is not a destruction.
    assert!(!asks("network.kill_switch", None));
}

#[test]
fn every_verb_in_the_shared_file_makes_a_name_destructive() {
    for verb in bridge_core::registry::json_array(bridge_core::gate::the_file(), "destructive_verbs") {
        assert!(bridge_core::gate::destructive_name(&format!("filesystem.{}", verb)), "{} should ask", verb);
        assert!(bridge_core::gate::destructive_name(&format!("filesystem.{}_thing", verb)));
    }
}

#[test]
fn the_two_lists_never_name_the_same_tool() {
    let always = bridge_core::gate::always_confirm();
    let never = bridge_core::gate::never_confirm();
    assert!(always.len() > 8, "the ask list is the product's safety story, not an empty list");
    for tool in &always {
        assert!(!never.contains(tool), "{} is in both lists, so the answer depends on the order of a test", tool);
    }
}
