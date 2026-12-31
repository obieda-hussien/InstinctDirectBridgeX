//! Base64, standard alphabet with padding, written here because the crate carries no dependencies.
//!
//! The tests check the published vectors and a round trip over every byte value, which is the part a hand-written
//! codec gets wrong: an off-by-one in the padding, or a decoder that accepts a length it should refuse.

const ALPHABET: &[u8; 64] = b"ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/";

/// Encode bytes as base64.
pub fn encode(bytes: &[u8]) -> String {
    let mut out = String::with_capacity((bytes.len() + 2) / 3 * 4);
    for chunk in bytes.chunks(3) {
        let b0 = chunk[0] as u32;
        let b1 = *chunk.get(1).unwrap_or(&0) as u32;
        let b2 = *chunk.get(2).unwrap_or(&0) as u32;
        let triple = (b0 << 16) | (b1 << 8) | b2;
        out.push(ALPHABET[((triple >> 18) & 0x3f) as usize] as char);
        out.push(ALPHABET[((triple >> 12) & 0x3f) as usize] as char);
        out.push(if chunk.len() > 1 { ALPHABET[((triple >> 6) & 0x3f) as usize] as char } else { '=' });
        out.push(if chunk.len() > 2 { ALPHABET[(triple & 0x3f) as usize] as char } else { '=' });
    }
    out
}

/// Decode base64. Refuses anything that is not base64 rather than guessing at it.
pub fn decode(text: &str) -> Result<Vec<u8>, String> {
    let cleaned: Vec<u8> = text.bytes().filter(|byte| !byte.is_ascii_whitespace()).collect();
    if cleaned.len() % 4 != 0 {
        return Err("base64 comes in groups of four characters".to_string());
    }
    let mut out = Vec::with_capacity(cleaned.len() / 4 * 3);
    let groups = cleaned.len() / 4;
    for (group_index, group) in cleaned.chunks(4).enumerate() {
        let mut values = [0u32; 4];
        let mut padding = 0usize;
        for (index, byte) in group.iter().enumerate() {
            values[index] = match byte {
                b'=' => {
                    // Padding is only ever at the end, and only in the last group. A '=' with a character after it, or
                    // padding in the middle of a stream, is not base64 - and a decoder that shrugs at it is how a
                    // truncated body becomes a file.
                    if index < 2 || group[index..].iter().any(|rest| *rest != b'=') {
                        return Err("the padding is in the wrong place".to_string());
                    }
                    if group_index + 1 != groups {
                        return Err("the padding is in the wrong place".to_string());
                    }
                    padding += 1;
                    0
                }
                _ => match ALPHABET.iter().position(|candidate| candidate == byte) {
                    Some(value) => value as u32,
                    None => return Err(format!("'{}' is not a base64 character", *byte as char)),
                },
            };
        }
        if padding > 2 {
            return Err("the padding is in the wrong place".to_string());
        }
        let triple = (values[0] << 18) | (values[1] << 12) | (values[2] << 6) | values[3];
        out.push((triple >> 16) as u8);
        if padding < 2 {
            out.push((triple >> 8) as u8);
        }
        if padding < 1 {
            out.push(triple as u8);
        }
    }
    Ok(out)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn the_published_vectors() {
        assert_eq!(encode(b""), "");
        assert_eq!(encode(b"f"), "Zg==");
        assert_eq!(encode(b"fo"), "Zm8=");
        assert_eq!(encode(b"foo"), "Zm9v");
        assert_eq!(encode(b"foob"), "Zm9vYg==");
        assert_eq!(encode(b"fooba"), "Zm9vYmE=");
        assert_eq!(encode(b"foobar"), "Zm9vYmFy");
        assert_eq!(decode("Zm9vYmFy").unwrap(), b"foobar");
    }

    #[test]
    fn every_byte_round_trips() {
        let all: Vec<u8> = (0u8..=255).collect();
        assert_eq!(decode(&encode(&all)).unwrap(), all);
    }

    #[test]
    fn something_that_is_not_base64_is_refused() {
        assert!(decode("not base64!").is_err());
        assert!(decode("abc").is_err(), "a length that cannot be a group of four is refused");
        assert!(decode("ab=c").is_err(), "padding in the middle is refused");
    }
}

/// base64url without padding, which is what a browser's WebCrypto exports and what the phone's envelope carries.
pub fn encode_url(bytes: &[u8]) -> String {
    encode(bytes).replace('+', "-").replace('/', "_").trim_end_matches('=').to_string()
}

/// The same, read back. None when the text is not base64url.
pub fn decode_url(text: &str) -> Option<Vec<u8>> {
    let standard: String = text.replace('-', "+").replace('_', "/");
    let padded = match standard.len() % 4 {
        0 => standard,
        2 => format!("{}==", standard),
        3 => format!("{}=", standard),
        _ => return None,
    };
    decode(&padded).ok()
}
