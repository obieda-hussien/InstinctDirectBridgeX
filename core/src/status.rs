//! `bridge.status`: what this machine is, and whether the bridge is answering.
//!
//! The first tool in the port, and the one that proves the shape rule: the keys here are the keys the registry says the
//! tool returns, and the .NET host's answer carries the same ones. A test on each side reads the registry and fails
//! when its own output is missing a key the registry promised.

use crate::json::quote;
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
        quote(env!("CARGO_PKG_VERSION")),
        started().elapsed().as_secs()
    )
}

/// The tool's answer, in the shape the registry promises.
pub fn call() -> String {
    let device = std::env::var("COMPUTERNAME")
        .or_else(|_| std::env::var("HOSTNAME"))
        .unwrap_or_else(|_| "this machine".to_string());
    format!(
        "{{\"ok\":true,\"data\":{{\"core\":\"rust\",\"version\":{},\"device\":{},\"os\":{},\"uptime_seconds\":{},\"tools\":{}}}}}",
        quote(env!("CARGO_PKG_VERSION")),
        quote(&device),
        quote(std::env::consts::OS),
        started().elapsed().as_secs(),
        Tool::all().len()
    )
}
