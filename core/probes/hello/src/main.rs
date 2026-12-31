//! The floor: a release binary that does nothing, built with the core's own profile. Every dependency cost in
//! docs/MIGRATION.md is the difference between this and a binary that uses the dependency, and nothing else.

fn main() {
    println!("hello");
}
