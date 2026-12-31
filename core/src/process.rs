//! `process.list`, `process.info` and `process.kill`: what is running on this machine, and stopping one of it.
//!
//! Listing reads the platform's own table rather than a copy: /proc on Linux, `tasklist` on Windows. There is no
//! dependency here, and the alternative - a hand-written syscall layer per platform - is a lot of unsafe code for a tool
//! that answers "what is running".
//!
//! Killing is the one destructive call in this group, and its name says so, so the gate has already asked the owner by
//! the time this file is reached. The pid is parsed as a number before anything is done with it: a kill whose target is a
//! string is a kill somebody can point anywhere.

use std::process::Command;

/// One process, as much as the platform will say without a syscall layer.
#[derive(Debug, PartialEq, Eq)]
pub struct Process {
    pub pid: u32,
    pub name: String,
}

/// Everything running, up to a cap, sorted by pid.
pub fn list(cap: usize) -> Result<Vec<Process>, String> {
    let mut found = platform_list()?;
    found.sort_by_key(|process| process.pid);
    found.truncate(cap);
    Ok(found)
}

/// One process by pid, or None when it is not running.
pub fn info(pid: u32) -> Result<Option<Process>, String> {
    Ok(platform_list()?.into_iter().find(|process| process.pid == pid))
}

/// Stop one process. Refuses the pids that would stop the machine or this core rather than the caller's target.
pub fn kill(pid: u32) -> Result<(), String> {
    if pid == 0 {
        return Err("pid 0 is not a process; it means every process, and this will not do that".to_string());
    }
    if pid == 1 {
        return Err("pid 1 is the machine's own init; stopping it stops the machine".to_string());
    }
    if pid == std::process::id() {
        return Err("that is this core's own pid".to_string());
    }
    platform_kill(pid)
}

#[cfg(not(windows))]
fn platform_list() -> Result<Vec<Process>, String> {
    let mut found = Vec::new();
    let entries = std::fs::read_dir("/proc").map_err(|error| format!("the process table could not be read: {}", error))?;
    for entry in entries.flatten() {
        let name = entry.file_name().to_string_lossy().to_string();
        let Ok(pid) = name.parse::<u32>() else { continue };
        let comm = std::fs::read_to_string(entry.path().join("comm")).unwrap_or_default();
        found.push(Process { pid, name: comm.trim().to_string() });
    }
    Ok(found)
}

#[cfg(not(windows))]
fn platform_kill(pid: u32) -> Result<(), String> {
    // SIGTERM first: a process that can close its own files should be allowed to.
    let status = Command::new("kill")
        .arg("-TERM")
        .arg(pid.to_string())
        .status()
        .map_err(|error| format!("the signal could not be sent: {}", error))?;
    if status.success() {
        Ok(())
    } else {
        Err(format!("no process {} could be signalled", pid))
    }
}

#[cfg(windows)]
fn platform_list() -> Result<Vec<Process>, String> {
    let output = Command::new("tasklist")
        .args(["/FO", "CSV", "/NH"])
        .output()
        .map_err(|error| format!("the process table could not be read: {}", error))?;
    let text = String::from_utf8_lossy(&output.stdout);
    let mut found = Vec::new();
    for line in text.lines() {
        let fields: Vec<&str> = line.split("\",\"").collect();
        if fields.len() < 2 {
            continue;
        }
        let name = fields[0].trim_matches('"').to_string();
        let pid = fields[1].trim_matches('"').parse::<u32>().unwrap_or(0);
        if pid > 0 {
            found.push(Process { pid, name });
        }
    }
    Ok(found)
}

#[cfg(windows)]
fn platform_kill(pid: u32) -> Result<(), String> {
    // /F on Windows: taskkill without it asks a console process to close, and a console process that is not listening
    // for that never closes. The tool's contract is "stop it", so the force is the honest flag - the .NET host's
    // process tool kills outright too.
    let status = Command::new("taskkill")
        .args(["/PID", &pid.to_string(), "/F"])
        .status()
        .map_err(|error| format!("the process could not be stopped: {}", error))?;
    if status.success() {
        Ok(())
    } else {
        Err(format!("no process {} could be stopped", pid))
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn the_list_includes_this_process() {
        let found = list(5000).unwrap();
        assert!(found.iter().any(|process| process.pid == std::process::id()), "a listing that cannot see itself is not a listing");
        assert!(found.len() > 1, "something else is running too");
    }

    #[test]
    fn info_finds_a_pid_and_says_nothing_about_one_that_is_not_there() {
        let me = info(std::process::id()).unwrap();
        assert!(me.is_some());
        assert!(info(4_000_000).unwrap().is_none());
    }

    #[test]
    fn the_pids_that_would_stop_the_machine_are_refused() {
        assert!(kill(0).is_err());
        assert!(kill(1).is_err());
        assert!(kill(std::process::id()).is_err(), "the core does not stop itself on a tool call");
    }

    #[test]
    fn a_process_this_test_started_can_be_stopped() {
        #[cfg(windows)]
        let mut child = Command::new("ping").args(["-n", "30", "127.0.0.1"]).spawn().unwrap();
        #[cfg(not(windows))]
        let mut child = Command::new("sleep").arg("30").spawn().unwrap();

        let pid = child.id();
        kill(pid).unwrap();
        std::thread::sleep(std::time::Duration::from_millis(300));
        // Either the process is gone from the table, or it has already been reaped and try_wait says so.
        let still_running = info(pid).unwrap().is_some() && child.try_wait().unwrap().is_none();
        assert!(!still_running, "the kill did not stop the process");
        let _ = child.kill();
    }
}
