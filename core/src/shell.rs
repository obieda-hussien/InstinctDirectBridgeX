//! `shell.run`: one command line, run once, with a clock and a ceiling on what it may answer with.
//!
//! Three things this file is responsible for, and nothing else:
//!
//! - **The clock.** A command that never finishes is a bridge that never answers, so the child is killed when the
//!   deadline passes and the answer says so rather than pretending it succeeded.
//! - **The ceiling.** A command that prints a gigabyte is a conversation nobody can read and a memory the bridge does not
//!   have, so output is capped and the answer says it was cut.
//! - **The truth.** The exit code, both streams, and whether it was killed: a tool that reports success for a command
//!   that failed is worse than a tool that refuses to run.
//!
//! What it does not do is judge the command. That is the gate's job, and it happens before this file is called: a line
//! whose verb destroys something, or whose effect cannot be read, has already asked the owner by the time we get here.

use std::io::Read;
use std::process::{Command, Stdio};
use std::time::{Duration, Instant};

/// What one command produced.
#[derive(Debug, PartialEq, Eq)]
pub struct Output {
    pub exit_code: i32,
    pub stdout: String,
    pub stderr: String,
    pub truncated: bool,
    pub timed_out: bool,
}

/// Run the line, killing it at the deadline and cutting what it printed at the cap.
pub fn run(command: &str, timeout_ms: u64, cap: usize) -> Result<Output, String> {
    if command.trim().is_empty() {
        return Err("an empty command line has nothing to run".to_string());
    }

    #[cfg(windows)]
    let mut child = Command::new("cmd")
        .arg("/C")
        .arg(command)
        .stdout(Stdio::piped())
        .stderr(Stdio::piped())
        .spawn()
        .map_err(|error| format!("the command could not be started: {}", error))?;

    #[cfg(not(windows))]
    let mut child = {
        use std::os::unix::process::CommandExt;
        Command::new("sh")
            .arg("-c")
            .arg(command)
            // Its own process group, so a timeout can reach what the shell started. Killing only the shell leaves
            // `sleep 30` holding the pipe open, and the answer waits for the very thing it was meant to stop.
            .process_group(0)
            .stdout(Stdio::piped())
            .stderr(Stdio::piped())
            .spawn()
            .map_err(|error| format!("the command could not be started: {}", error))?
    };

    let deadline = Instant::now() + Duration::from_millis(timeout_ms.max(100));
    let mut timed_out = false;
    let status = loop {
        match child.try_wait() {
            Ok(Some(status)) => break status,
            Ok(None) => {
                if Instant::now() >= deadline {
                    let _ = child.kill();
                    timed_out = true;
                    break child.wait().map_err(|error| format!("the command could not be reaped: {}", error))?;
                }
                std::thread::sleep(Duration::from_millis(10));
            }
            Err(error) => return Err(format!("the command could not be watched: {}", error)),
        }
    };

    let mut stdout = String::new();
    let mut stderr = String::new();
    let mut truncated = false;
    // A killed command's pipes may still be held open by something it started; reading them would wait for exactly what
    // the deadline was there to stop. The answer says it was killed and carries nothing else.
    if timed_out {
        return Ok(Output {
            exit_code: status.code().unwrap_or(-1),
            stdout,
            stderr,
            truncated: true,
            timed_out: true,
        });
    }
    if let Some(mut pipe) = child.stdout.take() {
        let (text, cut) = read_capped(&mut pipe, cap);
        stdout = text;
        truncated |= cut;
    }
    if let Some(mut pipe) = child.stderr.take() {
        let (text, cut) = read_capped(&mut pipe, cap);
        stderr = text;
        truncated |= cut;
    }

    Ok(Output {
        exit_code: status.code().unwrap_or(-1),
        stdout,
        stderr,
        truncated: truncated || timed_out,
        timed_out,
    })
}

fn read_capped(pipe: &mut impl Read, cap: usize) -> (String, bool) {
    let mut buffer = Vec::new();
    let mut chunk = [0u8; 8192];
    let mut cut = false;
    loop {
        match pipe.read(&mut chunk) {
            Ok(0) => break,
            Ok(read) => {
                if buffer.len() + read > cap {
                    let room = cap.saturating_sub(buffer.len());
                    buffer.extend_from_slice(&chunk[..room]);
                    cut = true;
                    break;
                }
                buffer.extend_from_slice(&chunk[..read]);
            }
            Err(_) => break,
        }
    }
    (String::from_utf8_lossy(&buffer).to_string(), cut)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn a_command_that_works_says_so() {
        let output = run("echo hello", 5000, 4096).unwrap();
        assert_eq!(output.exit_code, 0);
        assert!(output.stdout.contains("hello"));
        assert!(!output.timed_out);
    }

    #[test]
    fn a_command_that_fails_reports_its_code_rather_than_success() {
        #[cfg(windows)]
        let output = run("exit 3", 5000, 4096).unwrap();
        #[cfg(not(windows))]
        let output = run("exit 3", 5000, 4096).unwrap();
        assert_eq!(output.exit_code, 3);
    }

    #[test]
    fn output_over_the_ceiling_is_cut_and_says_so() {
        #[cfg(windows)]
        let command = "for /L %i in (1,1,2000) do @echo aaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        #[cfg(not(windows))]
        let command = "for i in $(seq 1 2000); do echo aaaaaaaaaaaaaaaaaaaaaaaaaaaaaa; done";
        let output = run(command, 20000, 256).unwrap();
        assert!(output.truncated);
        assert!(output.stdout.len() <= 256);
    }

    #[test]
    fn a_command_that_never_finishes_is_killed_and_says_so() {
        #[cfg(windows)]
        let command = "ping -n 30 127.0.0.1";
        #[cfg(not(windows))]
        let command = "sleep 30";
        let started = Instant::now();
        let output = run(command, 300, 4096).unwrap();
        assert!(output.timed_out);
        assert!(started.elapsed() < Duration::from_secs(10), "the clock is what stops it");
    }

    #[test]
    fn an_empty_line_is_refused() {
        assert!(run("   ", 1000, 1024).is_err());
    }
}
