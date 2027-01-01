//! The Rust core's library half: the registry, the JSON it writes, and the tools ported so far.
//!
//! The binary is a door in front of this; the library is what a test can hold without opening a socket.

pub mod admin;
pub mod base64;
pub mod browser;
pub mod chat;
pub mod db;
pub mod filesystem;
pub mod gate;
pub mod journal;
pub mod json;
pub mod mcp;
// The OmniLink transport, folded in as a module and off by default: nothing in this file binds a socket until
// something asks it to.
pub mod omnilink;
pub mod notes;
pub mod oauth;
pub mod mobile;
pub mod mobilepage;
pub mod pending;
pub mod push;
pub mod queue;
pub mod pipe;
pub mod sha256;
pub mod shell;
pub mod state;
pub mod steer;
pub mod process;
pub mod random;
pub mod registry;
pub mod router;
pub mod status;
pub mod tasks;
pub mod time;
pub mod tunnel;
pub mod tls;
