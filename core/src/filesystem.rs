//! `filesystem.write_text`: writing a file, inside one root, with no way out of it.
//!
//! The jail is the whole design. A path is joined to the root, the result is normalised, and it is refused unless it is
//! still under the root - so `..`, an absolute path, a symlink out, or a Windows drive letter all end at the same
//! answer. A write tool that can be talked into touching anything is the tool this product exists to make unnecessary.

use std::io::Write;
use std::path::{Component, Path, PathBuf};

/// What a write did.
#[derive(Debug, PartialEq, Eq)]
pub struct Written {
    pub path: String,
    pub bytes: usize,
}

/// The root every write lands under, or a refusal saying why the path is not inside it.
pub fn resolve(root: &Path, requested: &str) -> Result<PathBuf, String> {
    if requested.trim().is_empty() {
        return Err("no path was named".to_string());
    }
    let candidate = Path::new(requested);
    let mut resolved = PathBuf::new();
    for part in candidate.components() {
        match part {
            Component::Prefix(_) | Component::RootDir => {
                return Err("a write goes to a path inside the root, not an absolute one".to_string())
            }
            Component::ParentDir => return Err("a write may not climb out with ..".to_string()),
            Component::CurDir => {}
            Component::Normal(name) => resolved.push(name),
        }
    }
    // Canonicalise the root first and build everything from that answer. On Windows a canonical path carries the
    // extended-length prefix (\?\) that a plain join does not, so comparing a canonical root against a non-canonical
    // parent refuses every path on that platform - which is exactly what the Windows runner found.
    let real_root = root.canonicalize().unwrap_or_else(|_| root.to_path_buf());
    let full = real_root.join(resolved);
    // Canonicalise what exists, so a symlink inside the root that points outside is caught here rather than trusted.
    let parent = full.parent().unwrap_or(&real_root);
    let real_parent = parent.canonicalize().unwrap_or_else(|_| parent.to_path_buf());
    if !real_parent.starts_with(&real_root) {
        return Err("that path is outside the root this core writes in".to_string());
    }
    Ok(full)
}

/// Write the text, creating the folders under the root that it needs.
pub fn write_text(root: &Path, requested: &str, text: &str, append: bool) -> Result<Written, String> {
    let path = resolve(root, requested)?;
    if let Some(parent) = path.parent() {
        std::fs::create_dir_all(parent).map_err(|error| format!("the folder could not be made: {}", error))?;
    }
    let mut file = std::fs::OpenOptions::new()
        .create(true)
        .write(true)
        .append(append)
        .truncate(!append)
        .open(&path)
        .map_err(|error| format!("the file could not be opened: {}", error))?;
    file.write_all(text.as_bytes()).map_err(|error| format!("the write failed: {}", error))?;
    file.flush().map_err(|error| format!("the write could not be flushed: {}", error))?;
    Ok(Written { path: requested.to_string(), bytes: text.len() })
}

#[cfg(test)]
mod tests {
    use super::*;

    fn root() -> PathBuf {
        let mut path = std::env::temp_dir();
        path.push(format!("bridge-core-fs-{}", std::process::id()));
        let _ = std::fs::create_dir_all(&path);
        path
    }

    #[test]
    fn a_plain_name_writes_under_the_root() {
        let written = write_text(&root(), "notes/today.txt", "hello", false).unwrap();
        assert_eq!(written.bytes, 5);
        let content = std::fs::read_to_string(root().join("notes/today.txt")).unwrap();
        assert_eq!(content, "hello");
    }

    #[test]
    fn a_path_that_climbs_out_is_refused() {
        assert!(write_text(&root(), "../escaped.txt", "x", false).is_err());
        assert!(write_text(&root(), "notes/../../escaped.txt", "x", false).is_err());
    }

    #[test]
    fn an_absolute_path_is_refused() {
        assert!(write_text(&root(), "/etc/passwd", "x", false).is_err());
    }

    /// A drive letter is only an absolute path where drives exist. On Linux "C:\Windows\system.ini" is a file name
    /// with a colon in it, and a test that expects a refusal there would be testing the wrong platform.
    #[test]
    #[cfg(windows)]
    fn a_windows_drive_path_is_refused() {
        assert!(write_text(&root(), "C:\\Windows\\system.ini", "x", false).is_err());
    }

    #[test]
    fn appending_keeps_what_was_there() {
        write_text(&root(), "log.txt", "one", false).unwrap();
        write_text(&root(), "log.txt", "-two", true).unwrap();
        assert_eq!(std::fs::read_to_string(root().join("log.txt")).unwrap(), "one-two");
    }
}
