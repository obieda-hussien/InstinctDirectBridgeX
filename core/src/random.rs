//! Random bytes, and the codes made from them.
//!
//! A pairing code is a short-lived secret: eight characters the owner reads off a laptop and types on a phone. The code is
//! only worth anything if it is unguessable, so the bytes come from the platform's own source - `/dev/urandom` here, and
//! the kernel's generator on Windows - rather than from a clock or a counter, which are the two things an attacker can
//! read as well as we can.
//!
//! The alphabet avoids 0/O/1/I: this is read off a screen and typed on a phone by a person, and a code that cannot be read
//! is a support call, not a secret.

/// Fill a buffer from the platform's generator.
pub fn bytes(count: usize) -> Result<Vec<u8>, String> {
    let mut buffer = vec![0u8; count];
    fill(&mut buffer)?;
    Ok(buffer)
}

#[cfg(unix)]
fn fill(buffer: &mut [u8]) -> Result<(), String> {
    use std::io::Read;
    let mut source = std::fs::File::open("/dev/urandom")
        .map_err(|error| format!("the system's random source could not be opened: {}", error))?;
    source
        .read_exact(buffer)
        .map_err(|error| format!("the system's random source did not answer: {}", error))
}

#[cfg(windows)]
fn fill(buffer: &mut [u8]) -> Result<(), String> {
    use windows_sys::Win32::Security::Cryptography::{BCryptGenRandom, BCRYPT_USE_SYSTEM_PREFERRED_RNG};
    let status = unsafe {
        BCryptGenRandom(
            std::ptr::null_mut(),
            buffer.as_mut_ptr(),
            buffer.len() as u32,
            BCRYPT_USE_SYSTEM_PREFERRED_RNG,
        )
    };
    if status != 0 {
        return Err(format!("the system's random source refused: status {}", status));
    }
    Ok(())
}

#[cfg(not(any(unix, windows)))]
fn fill(_buffer: &mut [u8]) -> Result<(), String> {
    Err("this platform has no random source this core knows how to read".to_string())
}

/// The alphabet a code is drawn from: no 0/O and no 1/I, because it is read by a person and typed on a phone.
pub const CODE_ALPHABET: &[u8] = b"23456789ABCDEFGHJKLMNPQRSTUVWXYZ";

/// A code of `length` characters from the alphabet, drawn from the system's generator.
pub fn code(length: usize) -> Result<String, String> {
    // One syscall per character would be eight syscalls for eight characters; a small buffer is filled and spent instead.
    // It lives in this call rather than in a static, so two threads drawing at once cannot read each other's bytes.
    let mut buffer = vec![0u8; 64];
    fill(&mut buffer)?;
    let mut at = buffer.len();
    let mut next = move || -> u8 {
        if at >= buffer.len() {
            let _ = fill(&mut buffer);
            at = 0;
        }
        let value = buffer[at];
        at += 1;
        value
    };
    code_from(CODE_ALPHABET, length, &mut next).ok_or_else(|| "a code could not be drawn".to_string())
}

/// The same drawing against a given source, so a test can be deterministic. None means the source never produced a byte
/// that could be used - which for a real generator is not a thing, and for a broken one is better than a code made of the
/// same character eight times.
fn code_from(alphabet: &[u8], length: usize, next: &mut dyn FnMut() -> u8) -> Option<String> {
    if alphabet.is_empty() || length == 0 {
        return None;
    }
    // Rejection sampling, because `byte % alphabet.len()` is biased whenever the alphabet does not divide 256 exactly, and
    // a biased code is a weaker code. 256 is a multiple of 32 and of 16, so the common alphabets never reject.
    let limit = 256 - (256 % alphabet.len());
    let mut out = String::with_capacity(length);
    let mut attempts = 0usize;
    while out.len() < length {
        attempts += 1;
        if attempts > length * 64 {
            return None;
        }
        let byte = next();
        if (byte as usize) >= limit {
            continue;
        }
        out.push(alphabet[(byte as usize) % alphabet.len()] as char);
    }
    Some(out)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn a_code_is_the_length_asked_for_and_inside_the_alphabet() {
        let code = code(8).expect("a code");
        assert_eq!(code.len(), 8);
        assert!(code.bytes().all(|byte| CODE_ALPHABET.contains(&byte)), "{}", code);
        // The alphabet is the readable one: no 0, O, 1 or I anywhere in it.
        for forbidden in [b'0', b'O', b'1', b'I'] {
            assert!(!CODE_ALPHABET.contains(&forbidden), "{} is not in the alphabet", forbidden as char);
        }
    }

    #[test]
    fn two_codes_are_not_the_same_code() {
        let first = code(8).expect("a code");
        let second = code(8).expect("a code");
        assert_ne!(first, second, "eight characters from the system's source twice in a row");
    }

    #[test]
    fn the_drawing_is_unbiased_enough_to_use_every_character() {
        // Not a statistics test: the rejection rule is checked directly. 256 is a multiple of 32, so no byte is rejected
        // for this alphabet, and every value maps to a different character.
        let mut seen = std::collections::HashSet::new();
        let mut value = 0u8;
        let mut next = move || {
            let current = value;
            value = value.wrapping_add(1);
            current
        };
        let drawn = code_from(CODE_ALPHABET, 256, &mut next).expect("a long code");
        for character in drawn.chars() {
            seen.insert(character);
        }
        assert_eq!(seen.len(), CODE_ALPHABET.len(), "every character of the alphabet is reachable");
    }

    #[test]
    fn a_source_that_only_produces_rejected_bytes_is_not_a_code() {
        // 256 divides by 32 exactly, so nothing is ever rejected for the real alphabet - every byte is usable, which is
        // why the drawing is unbiased for it. An alphabet that does not divide 256 does reject, and a source that only ever
        // produces a rejected byte must fail rather than loop for ever.
        let thirty = b"23456789ABCDEFGHJKLMNPQRSTUVWX";
        assert_eq!(thirty.len(), 30);
        let mut next = || 255u8;
        assert_eq!(code_from(thirty, 8, &mut next), None);
    }
}
