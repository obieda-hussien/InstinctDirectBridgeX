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
    /// One root per test, not one per process.
    ///
    /// It used to be `bridge-core-fs2-<pid>`, shared by every test in this module, and cargo runs tests in parallel
    /// threads: one test wrote and deleted files in the folder another was enumerating, and Windows answered the
    /// listing with "Access is denied" (run 53135062729, job 164539161161, 208 passed and this one failed). The
    /// test was right and the fixture was wrong. Each test now gets its own folder, keyed by a counter that only
    /// moves once per thread - which is once per test - so no test can disturb another's files.
    fn root() -> PathBuf {
        thread_local! {
            static ROOT: PathBuf = {
                static NEXT: std::sync::atomic::AtomicUsize = std::sync::atomic::AtomicUsize::new(0);
                let index = NEXT.fetch_add(1, std::sync::atomic::Ordering::SeqCst);
                let mut path = std::env::temp_dir();
                path.push(format!("bridge-core-fs2-{}-{}", std::process::id(), index));
                let _ = std::fs::create_dir_all(&path);
                path
            };
        }
        ROOT.with(|path| path.clone())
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

/// What a path is, without following it into anything.
#[derive(Debug, PartialEq, Eq)]
pub struct Stat {
    pub kind: String,
    pub bytes: u64,
    pub modified: u64,
}

/// Describe a path inside the root.
pub fn stat(root: &Path, requested: &str) -> Result<Stat, String> {
    let path = resolve(root, requested)?;
    let meta = std::fs::metadata(&path).map_err(|error| format!("nothing could be read at that path: {}", error))?;
    Ok(Stat {
        kind: if meta.is_dir() { "directory".to_string() } else { "file".to_string() },
        bytes: if meta.is_dir() { 0 } else { meta.len() },
        modified: meta
            .modified()
            .ok()
            .and_then(|time| time.duration_since(std::time::UNIX_EPOCH).ok())
            .map(|d| d.as_secs())
            .unwrap_or(0),
    })
}

/// The last `lines` lines of a text file, read from the end rather than the whole file.
pub fn tail(root: &Path, requested: &str, lines: usize) -> Result<String, String> {
    let path = resolve(root, requested)?;
    let bytes = std::fs::read(&path).map_err(|error| format!("the file could not be read: {}", error))?;
    let text = String::from_utf8_lossy(&bytes);
    let all: Vec<&str> = text.lines().collect();
    let start = all.len().saturating_sub(lines.max(1));
    Ok(all[start..].join("\n"))
}

/// The SHA-256 of a file, as lowercase hex. Other algorithms are refused rather than quietly answered with this one:
/// a hash that is not the one somebody asked for is worse than a refusal.
pub fn hash(root: &Path, requested: &str, algorithm: &str) -> Result<String, String> {
    if !algorithm.is_empty() && !algorithm.eq_ignore_ascii_case("sha256") {
        return Err(format!("this core hashes with sha256; it cannot answer for {}", algorithm));
    }
    let path = resolve(root, requested)?;
    let bytes = std::fs::read(&path).map_err(|error| format!("the file could not be read: {}", error))?;
    Ok(crate::sha256::hex(&bytes))
}

/// Find files by name under the root. `*` matches anything, `?` one character; the match is on the file's own name,
/// not the whole path, and the walk stops at the cap.
pub fn search(root: &Path, pattern: &str, cap: usize) -> Result<Vec<String>, String> {
    if pattern.trim().is_empty() {
        return Err("no pattern was named".to_string());
    }
    let mut found = Vec::new();
    find_in(&root.canonicalize().unwrap_or_else(|_| root.to_path_buf()), pattern, cap, &mut found)?;
    found.sort();
    Ok(found)
}

fn find_in(directory: &Path, pattern: &str, cap: usize, found: &mut Vec<String>) -> Result<(), String> {
    if found.len() >= cap {
        return Ok(());
    }
    let listing = match std::fs::read_dir(directory) {
        Ok(listing) => listing,
        Err(_) => return Ok(()),
    };
    for item in listing.flatten() {
        if found.len() >= cap {
            return Ok(());
        }
        let name = item.file_name().to_string_lossy().to_string();
        if matches_pattern(&name, pattern) {
            found.push(item.path().to_string_lossy().to_string());
        }
        if item.path().is_dir() {
            find_in(&item.path(), pattern, cap, found)?;
        }
    }
    Ok(())
}

/// A wildcard match on one name: `*` is any run of characters, `?` is one. No regular expressions, no surprises.
fn matches_pattern(name: &str, pattern: &str) -> bool {
    let name: Vec<char> = name.chars().collect();
    let pattern: Vec<char> = pattern.chars().collect();
    let (mut n, mut p) = (0usize, 0usize);
    let (mut star, mut resume) = (usize::MAX, 0usize);
    while n < name.len() {
        if p < pattern.len() && (pattern[p] == '?' || pattern[p] == name[n]) {
            n += 1;
            p += 1;
        } else if p < pattern.len() && pattern[p] == '*' {
            star = p;
            resume = n;
            p += 1;
        } else if star != usize::MAX {
            p = star + 1;
            resume += 1;
            n = resume;
        } else {
            return false;
        }
    }
    while p < pattern.len() && pattern[p] == '*' {
        p += 1;
    }
    p == pattern.len()
}

#[cfg(test)]
mod tail_tests {
    use super::*;

    fn root() -> PathBuf {
        let mut path = std::env::temp_dir();
        path.push(format!("bridge-core-fs3-{}", std::process::id()));
        let _ = std::fs::create_dir_all(&path);
        path
    }

    #[test]
    fn stat_says_what_a_path_is() {
        write_text(&root(), "s.txt", "abc", false).unwrap();
        let info = stat(&root(), "s.txt").unwrap();
        assert_eq!(info.kind, "file");
        assert_eq!(info.bytes, 3);
        assert!(stat(&root(), "missing.txt").is_err());
        assert!(stat(&root(), "../outside").is_err());
    }

    #[test]
    fn tail_returns_the_end_of_the_file() {
        write_text(&root(), "t.txt", "one\ntwo\nthree\nfour\n", false).unwrap();
        assert_eq!(tail(&root(), "t.txt", 2).unwrap(), "three\nfour");
    }

    #[test]
    fn hash_is_sha256_and_refuses_to_pretend() {
        write_text(&root(), "h.txt", "abc", false).unwrap();
        assert_eq!(hash(&root(), "h.txt", "").unwrap(), "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad");
        assert!(hash(&root(), "h.txt", "md5").is_err(), "a hash that is not the one asked for is worse than a refusal");
    }

    #[test]
    fn search_matches_names_with_wildcards() {
        write_text(&root(), "find/one.log", "x", false).unwrap();
        write_text(&root(), "find/two.txt", "x", false).unwrap();
        let found = search(&root(), "*.log", 100).unwrap();
        assert_eq!(found.len(), 1);
        assert!(found[0].ends_with("one.log"));
        assert_eq!(search(&root(), "*.log", 0).unwrap().len(), 0);
    }

    #[test]
    fn the_wildcard_match_is_a_match_and_not_a_guess() {
        assert!(matches_pattern("report.txt", "*.txt"));
        assert!(matches_pattern("report.txt", "report.?xt"));
        assert!(matches_pattern("report.txt", "*"));
        assert!(!matches_pattern("report.txt", "*.log"));
        assert!(!matches_pattern("report.txt", "report"));
    }
}

/// Read a file as base64, for the small binary payloads an agent passes around - an image, a certificate. The limit is
/// the point: a base64 read of a 4 GB file is a 5 GB string in a conversation.
pub fn read_base64(root: &Path, requested: &str, limit: usize) -> Result<(String, bool), String> {
    let path = resolve(root, requested)?;
    let bytes = std::fs::read(&path).map_err(|error| format!("the file could not be read: {}", error))?;
    let truncated = bytes.len() > limit;
    let slice = if truncated { &bytes[..limit] } else { &bytes[..] };
    Ok((crate::base64::encode(slice), truncated))
}

/// Write base64 content to a file inside the root, decoding it here rather than trusting the caller's encoding.
pub fn write_base64(root: &Path, requested: &str, content: &str) -> Result<Written, String> {
    let bytes = crate::base64::decode(content)?;
    let path = resolve(root, requested)?;
    if let Some(parent) = path.parent() {
        std::fs::create_dir_all(parent).map_err(|error| format!("the folder could not be made: {}", error))?;
    }
    std::fs::write(&path, &bytes).map_err(|error| format!("the write failed: {}", error))?;
    Ok(Written { path: requested.to_string(), bytes: bytes.len() })
}

#[cfg(test)]
mod base64_tests {
    use super::*;

    fn root() -> PathBuf {
        let mut path = std::env::temp_dir();
        path.push(format!("bridge-core-fs4-{}", std::process::id()));
        let _ = std::fs::create_dir_all(&path);
        path
    }

    #[test]
    fn a_binary_file_goes_out_and_comes_back() {
        let written = write_base64(&root(), "bin/blob.bin", "AAECAwQ=").unwrap();
        assert_eq!(written.bytes, 5);
        let (encoded, truncated) = read_base64(&root(), "bin/blob.bin", 1024).unwrap();
        assert_eq!(encoded, "AAECAwQ=");
        assert!(!truncated);
    }

    #[test]
    fn a_base64_read_says_when_it_cut_the_file() {
        write_base64(&root(), "bin/big.bin", "AAECAwQ=").unwrap();
        let (encoded, truncated) = read_base64(&root(), "bin/big.bin", 2).unwrap();
        assert!(truncated);
        assert_eq!(crate::base64::decode(&encoded).unwrap().len(), 2);
    }

    #[test]
    fn content_that_is_not_base64_is_refused_before_anything_is_written() {
        assert!(write_base64(&root(), "bin/bad.bin", "not base64!").is_err());
        assert!(!root().join("bin/bad.bin").exists());
    }

    #[test]
    fn the_jail_applies_to_the_base64_pair() {
        assert!(write_base64(&root(), "../escaped.bin", "AAECAwQ=").is_err());
        assert!(read_base64(&root(), "../outside.bin", 1024).is_err());
    }
}
