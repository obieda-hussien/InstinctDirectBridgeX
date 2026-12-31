//! `bridge.status`: what this machine is, and whether the bridge is answering.
//!
//! The first tool in the port, and the one that proves the shape rule: the keys here are the keys the registry says the
//! tool returns, and the .NET host's answer carries the same ones. A test on each side reads the registry and fails
//! when its own output is missing a key the registry promised.

use crate::chat;
use crate::json::quote;
use crate::notes;
use crate::queue;
use crate::registry::Tool;

/// When this process started, so uptime is measured rather than guessed.
fn started() -> std::time::Instant {
    static START: std::sync::OnceLock<std::time::Instant> = std::sync::OnceLock::new();
    *START.get_or_init(std::time::Instant::now)
}

/// The health line: cheap, no registry read, and it says which core answered.
pub fn health() -> String {
    format!(
        "{{\"ok\":true,\"core\":\"rust\",\"version\":{},\"uptime_seconds\":{}}}",
        quote(&version()),
        started().elapsed().as_secs()
    )
}

/// The product's version.
///
/// `CARGO_PKG_VERSION` is the version of this crate, which is not the same thing: the installer says 1.21.5 and the
/// crate says 0.1.0, and a tool that answers "which version is this bridge" must not answer with the second one. The
/// host passes the product's version in the environment it starts this process with, and the crate's version is the
/// answer only when there is no host - a hand-run core, which is exactly when it is the honest answer.
pub fn version() -> String {
    std::env::var("BRIDGE_CORE_VERSION")
        .ok()
        .map(|value| value.trim().to_string())
        .filter(|value| !value.is_empty())
        .unwrap_or_else(|| env!("CARGO_PKG_VERSION").to_string())
}

/// The name this machine calls itself. Two answers, because a Windows box sets one and a Linux one the other, and a
/// machine with neither still has a name worth answering with.
fn device() -> String {
    std::env::var("COMPUTERNAME")
        .or_else(|_| std::env::var("HOSTNAME"))
        .unwrap_or_else(|_| "this machine".to_string())
}

/// The tool's answer, in the shape the registry promises.
pub fn call() -> String {
    format!(
        "{{\"ok\":true,\"data\":{{\"core\":\"rust\",\"version\":{},\"device\":{},\"os\":{},\"uptime_seconds\":{},\"tools\":{}}}}}",
        quote(&version()),
        quote(&device()),
        quote(std::env::consts::OS),
        started().elapsed().as_secs(),
        Tool::all().len()
    )
}

/// `bridge.ping`: the first question a session asks, answered from this process alone. It reads no store on purpose -
/// a disk that is busy or full must not make a bridge that is answering look dead.
pub fn ping() -> String {
    format!(
        "{{\"ok\":true,\"data\":{{\"message\":\"pong\",\"server_time\":{},\"device\":{},\"version\":{},\"core\":\"rust\"}}}}",
        quote(&chat::iso8601_utc(std::time::SystemTime::now())),
        quote(&device()),
        quote(&version())
    )
}

/// `bridge.health`: the checks that can be made from here, each naming what it looked at.
///
/// Only what this core can see is checked, and each check says what it did. A check that reported a fact it never
/// looked at would be worse than no check: the point of asking is to find the thing that broke.
pub fn health_checks(data_dir: &std::path::Path) -> String {
    let mut checks: Vec<String> = Vec::new();
    let mut ok = true;

    checks.push("{\"name\":\"core\",\"ok\":true,\"detail\":\"this core is answering\"}".to_string());

    // The folder, not the free space: a bridge whose disk is nearly full still works, and std cannot ask how much is
    // left without a dependency this core does not carry. What it can say is whether the folder it writes into is there.
    let present = data_dir.is_dir();
    if !present {
        ok = false;
    }
    checks.push(format!(
        "{{\"name\":\"data_directory\",\"ok\":{},\"detail\":{}}}",
        present,
        quote(&data_dir.to_string_lossy())
    ));

    // Read back rather than assumed. A file that stopped parsing is the failure that looks healthy from outside: the
    // tools keep answering and every answer is empty.
    match queue::problem(data_dir) {
        None => checks.push(format!(
            "{{\"name\":\"command_queue\",\"ok\":true,\"detail\":\"{} command(s) read back\"}}",
            queue::read_all(data_dir).len()
        )),
        Some(problem) => {
            ok = false;
            checks.push(format!("{{\"name\":\"command_queue\",\"ok\":false,\"detail\":{}}}", quote(&problem)));
        }
    }

    checks.push(format!(
        "{{\"name\":\"notes\",\"ok\":true,\"detail\":\"{} note(s) read back\"}}",
        notes::read_all(data_dir).len()
    ));

    format!(
        "{{\"ok\":true,\"data\":{{\"healthy\":{},\"core\":\"rust\",\"checks\":[{}]}}}}",
        ok,
        checks.join(",")
    )
}
