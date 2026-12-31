//! The Rust core's library half: the registry, the JSON it writes, and the tools ported so far.
//!
//! The binary is a door in front of this; the library is what a test can hold without opening a socket.

pub mod gate;
pub mod journal;
pub mod json;
pub mod sha256;
pub mod registry;
pub mod status;
