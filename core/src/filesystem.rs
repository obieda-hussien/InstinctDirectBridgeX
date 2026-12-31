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

/// What a directory listing found.
#[derive(Debug, PartialEq, Eq)]
pub struct Entry {
    pub name: String,
    pub kind: String,
    pub bytes: u64,
    pub modified: u64,
}

/// List a directory inside the root. Recursive walks the tree, with a cap so a deep folder cannot answer with a
/// hundred thousand lines nobody will read.
pub fn list_directory(root: &Path, requested: &str, recursive: bool, cap: usize) -> Result<Vec<Entry>, String> {
    // An empty path means the root itself, which is the one listing that has no name of its own.
    let path = if requested.trim().is_empty() {
        root.canonicalize().unwrap_or_else(|_| root.to_path_buf())
    } else {
        resolve(root, requested)?
    };
    if !path.is_dir() {
        return Err("that is not a directory".to_string());
    }
    let mut found = Vec::new();
    walk(&path, recursive, cap, &mut found)?;
    found.sort_by(|a, b| a.name.cmp(&b.name));
    Ok(found)
}

fn walk(path: &Path, recursive: bool, cap: usize, found: &mut Vec<Entry>) -> Result<(), String> {
    if found.len() >= cap {
        return Ok(());
    }
    let listing = std::fs::read_dir(path).map_err(|error| format!("the folder could not be read: {}", error))?;
    for item in listing.flatten() {
        if found.len() >= cap {
            return Ok(());
        }
        let meta = item.metadata().map_err(|error| format!("a file could not be read: {}", error))?;
        let name = item.file_name().to_string_lossy().to_string();
        let modified = meta
            .modified()
            .ok()
            .and_then(|time| time.duration_since(std::time::UNIX_EPOCH).ok())
            .map(|d| d.as_secs())
            .unwrap_or(0);
        found.push(Entry {
            name,
            kind: if meta.is_dir() { "directory".to_string() } else { "file".to_string() },
            bytes: if meta.is_dir() { 0 } else { meta.len() },
            modified,
        });
        if recursive && meta.is_dir() {
            walk(&item.path(), recursive, cap, found)?;
        }
    }
    Ok(())
}

/// Read a text file inside the root, up to a byte limit, saying whether it was cut.
pub fn read_text(root: &Path, requested: &str, limit: usize) -> Result<(String, bool), String> {
    let path = resolve(root, requested)?;
    let bytes = std::fs::read(&path).map_err(|error| format!("the file could not be read: {}", error))?;
    let truncated = bytes.len() > limit;
    let slice = if truncated { &bytes[..limit] } else { &bytes[..] };
    Ok((String::from_utf8_lossy(slice).to_string(), truncated))
}

/// Make a directory inside the root.
pub fn create_directory(root: &Path, requested: &str) -> Result<String, String> {
    let path = resolve(root, requested)?;
    std::fs::create_dir_all(&path).map_err(|error| format!("the folder could not be made: {}", error))?;
    Ok(requested.to_string())
}

/// Delete a file, or a directory when it is empty - or with everything in it when `recursive` is true. The jail applies
/// to the target, so a delete can never reach outside the root.
pub fn delete(root: &Path, requested: &str, recursive: bool) -> Result<String, String> {
    let path = resolve(root, requested)?;
    if !path.exists() {
        return Err("there is nothing at that path".to_string());
    }
    let result = if path.is_dir() {
        if recursive {
            std::fs::remove_dir_all(&path)
        } else {
            std::fs::remove_dir(&path)
        }
    } else {
        std::fs::remove_file(&path)
    };
    result.map_err(|error| format!("it could not be deleted: {}", error))?;
    Ok(requested.to_string())
}

#[cfg(test)]
mod more_tests {
    use super::*;

    /// One root for the whole module, created once. It deliberately does not wipe on every call: a helper that deletes
    /// the folder it returns would delete the file the previous line just wrote, which is exactly how these tests failed
    /// the first time they ran.
    fn root() -> PathBuf {
        let mut path = std::env::temp_dir();
        path.push(format!("bridge-core-fs2-{}", std::process::id()));
        let _ = std::fs::create_dir_all(&path);
        path
    }

    #[test]
    fn reading_says_when_it_cut_the_file() {
        write_text(&root(), "long.txt", "0123456789", false).unwrap();
        let (text, truncated) = read_text(&root(), "long.txt", 4).unwrap();
        assert_eq!(text, "0123");
        assert!(truncated);
        let (whole, cut) = read_text(&root(), "long.txt", 100).unwrap();
        assert_eq!(whole, "0123456789");
        assert!(!cut);
    }

    #[test]
    fn a_listing_names_what_is_there_and_stops_at_the_cap() {
        write_text(&root(), "a.txt", "one", false).unwrap();
        write_text(&root(), "sub/b.txt", "two", false).unwrap();

        let flat = list_directory(&root(), "", false, 100).unwrap();
        let names: Vec<&str> = flat.iter().map(|entry| entry.name.as_str()).collect();
        assert!(names.contains(&"a.txt"));
        assert!(names.contains(&"sub"));

        let deep = list_directory(&root(), "", true, 100).unwrap();
        let deep_names: Vec<&str> = deep.iter().map(|entry| entry.name.as_str()).collect();
        assert!(deep_names.contains(&"b.txt"), "a recursive listing walks into the folder");

        let capped = list_directory(&root(), "", true, 1).unwrap();
        assert_eq!(capped.len(), 1);
    }

    #[test]
    fn a_delete_stays_inside_the_root() {
        write_text(&root(), "doomed.txt", "x", false).unwrap();
        delete(&root(), "doomed.txt", false).unwrap();
        assert!(!root().join("doomed.txt").exists());
        assert!(delete(&root(), "../outside.txt", false).is_err());
        assert!(delete(&root(), "not-there.txt", false).is_err());
    }

    #[test]
    fn a_folder_is_only_deleted_whole_when_it_is_asked_for() {
        write_text(&root(), "tree/one.txt", "x", false).unwrap();
        assert!(delete(&root(), "tree", false).is_err(), "a folder with something in it is not empty");
        delete(&root(), "tree", true).unwrap();
        assert!(!root().join("tree").exists());
    }

    #[test]
    fn a_folder_can_be_made_and_the_jail_still_applies() {
        create_directory(&root(), "made/inside").unwrap();
        assert!(root().join("made/inside").is_dir());
        assert!(create_directory(&root(), "../escape").is_err());
    }
}
