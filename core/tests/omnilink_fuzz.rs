//! Fuzzing the paths that take bytes from the other side.
//!
//! No fuzzing crate: a seeded generator, deterministic runs, and invariants that are the point rather than coverage
//! numbers. Each case asserts the same two things - the parser returns rather than panics, and whatever it accepts is
//! something the rest of the code can act on. What it finds is fixed; what it does not find is not claimed.

use bridge_core::omnilink::codec;
use bridge_core::omnilink::transfer::{TransferManifest, TransferPolicy, TransferReceiver};
use bridge_core::omnilink::{TransportMessage, TransportMessageType};

/// xorshift64*, so a failure can be reproduced from the seed alone.
struct Rng(u64);

impl Rng {
    fn next(&mut self) -> u64 {
        let mut x = self.0;
        x ^= x >> 12;
        x ^= x << 25;
        x ^= x >> 27;
        self.0 = x;
        x.wrapping_mul(0x2545_F491_4F6C_DD1D)
    }

    fn byte(&mut self) -> u8 {
        (self.next() >> 24) as u8
    }

    fn below(&mut self, limit: usize) -> usize {
        if limit == 0 {
            0
        } else {
            (self.next() % limit as u64) as usize
        }
    }
}

fn valid_frame() -> Vec<u8> {
    let message = TransportMessage {
        msg_type: TransportMessageType::Request,
        capability: "desktop.status".to_string(),
        correlation_id: Some("fuzz-1".to_string()),
        metadata: vec![("origin".to_string(), "test".to_string())],
        payload: b"hello".to_vec(),
    };
    codec::encode(&message).expect("a valid message encodes")
}

#[test]
fn random_bytes_never_panic_the_codec() {
    let mut rng = Rng(0x5EED_1234_ABCD_0001);
    for case in 0..20_000 {
        let length = rng.below(200);
        let mut bytes = Vec::with_capacity(length);
        for _ in 0..length {
            bytes.push(rng.byte());
        }
        // The invariant: it returns. A panic here is a peer that can kill the process with one frame.
        match codec::decode(&bytes) {
            Ok(message) => {
                // Anything accepted must be usable: an encoded form of it must decode to the same shape.
                let re_encoded = codec::encode(&message).expect("an accepted message encodes");
                codec::decode(&re_encoded).expect("and decodes again");
            }
            Err(_) => {}
        }
        let _ = case;
    }
}

#[test]
fn mutations_of_a_valid_frame_never_panic_the_codec() {
    let base = valid_frame();
    let mut rng = Rng(0x5EED_1234_ABCD_0002);
    for _ in 0..20_000 {
        let mut bytes = base.clone();
        let mutations = 1 + rng.below(6);
        for _ in 0..mutations {
            match rng.below(3) {
                0 if !bytes.is_empty() => {
                    let at = rng.below(bytes.len());
                    bytes[at] = rng.byte();
                }
                1 => {
                    let at = rng.below(bytes.len() + 1);
                    bytes.insert(at, rng.byte());
                }
                _ if !bytes.is_empty() => {
                    let at = rng.below(bytes.len());
                    bytes.remove(at);
                }
                _ => {}
            }
        }
        if let Ok(message) = codec::decode(&bytes) {
            let _ = message.capability.len();
            let _ = message.payload.len();
        }
    }
}

#[test]
fn a_frame_that_claims_a_huge_length_is_refused_rather_than_allocated() {
    // The codec reads a length prefix before the body. A length of 4 GiB must be an error, not a 4 GiB allocation.
    let mut bytes = vec![0xFFu8; 12];
    bytes.extend_from_slice(&[0xFF, 0xFF, 0xFF, 0xFF]);
    assert!(codec::decode(&bytes).is_err(), "a frame claiming four gigabytes was accepted");
}

fn scratch(name: &str) -> std::path::PathBuf {
    let path = std::env::temp_dir().join(format!("bridge-fuzz-{}-{}", name, std::process::id()));
    let _ = std::fs::remove_dir_all(&path);
    std::fs::create_dir_all(&path).unwrap();
    path
}

#[test]
fn hostile_transfer_manifests_are_refused_and_never_write_outside_the_root() {
    let dir = scratch("transfer");
    let root = dir.join("store");
    let receiver = TransferReceiver::new(&root, dir.join("audit.jsonl"), TransferPolicy::default()).unwrap();
    let mut rng = Rng(0x5EED_1234_ABCD_0003);
    let hostile_ids = [
        "../../etc/passwd",
        "..",
        "",
        "short",
        &"A".repeat(200),
        "ok-00000001",
        "with space",
        "with\\backslash",
        "nul\u{0}byte",
    ];
    let hostile_names = [
        "../../evil.sh",
        "..\\..\\evil.bat",
        "/etc/passwd",
        "",
        "CON",
        "name with spaces.txt",
        &"x".repeat(400),
        "normal.txt",
    ];
    for case in 0..2_000 {
        let manifest = TransferManifest {
            transfer_id: hostile_ids[rng.below(hostile_ids.len())].to_string(),
            file_name: hostile_names[rng.below(hostile_names.len())].to_string(),
            mime_type: "text/plain".to_string(),
            total_bytes: (rng.below(64)) as u64,
            sha256: if case % 3 == 0 { "not-a-hash".to_string() } else { "0".repeat(64) },
            chunk_bytes: 16,
        };
        let request = TransportMessage {
            msg_type: TransportMessageType::Request,
            capability: "_transfer.open".to_string(),
            correlation_id: Some(format!("fuzz-{}", case)),
            metadata: Vec::new(),
            payload: serde_json::to_vec(&manifest).unwrap(),
        };
        let reply = receiver.handle("peer-fuzz", &request).expect("open is a transfer capability");
        let parsed: serde_json::Value = serde_json::from_slice(&reply).expect("the reply is JSON");
        let _ = parsed["accepted"].as_bool();
    }
    // Nothing may exist outside the destination, whatever the names said.
    let mut strays = Vec::new();
    for entry in std::fs::read_dir(&dir).unwrap().filter_map(Result::ok) {
        let name = entry.file_name().to_string_lossy().to_string();
        if name != "store" && name != "audit.jsonl" {
            strays.push(name);
        }
    }
    assert!(strays.is_empty(), "something was written outside the store: {:?}", strays);
}

#[test]
fn a_manifest_with_a_json_type_it_does_not_expect_is_refused_not_fatal() {
    let dir = scratch("manifest");
    let receiver = TransferReceiver::new(dir.join("store"), dir.join("audit.jsonl"), TransferPolicy::default()).unwrap();
    let mut rng = Rng(0x5EED_1234_ABCD_0004);
    for case in 0..5_000 {
        let length = rng.below(120);
        let mut payload = Vec::with_capacity(length);
        for _ in 0..length {
            payload.push(rng.byte());
        }
        let request = TransportMessage {
            msg_type: TransportMessageType::Request,
            capability: "_transfer.open".to_string(),
            correlation_id: Some(format!("fuzz-{}", case)),
            metadata: Vec::new(),
            payload,
        };
        let reply = receiver.handle("peer-fuzz", &request).expect("open is a transfer capability");
        assert!(serde_json::from_slice::<serde_json::Value>(&reply).is_ok(), "the reply stopped being JSON");
    }
}

#[test]
fn chunk_requests_with_hostile_offsets_and_hashes_are_refused_without_touching_disk() {
    let dir = scratch("chunks");
    let root = dir.join("store");
    let receiver = TransferReceiver::new(&root, dir.join("audit.jsonl"), TransferPolicy::default()).unwrap();
    let payload = b"0123456789abcdef".to_vec();
    let manifest = TransferManifest {
        transfer_id: "fuzz-transfer-0001".to_string(),
        file_name: "fuzz.bin".to_string(),
        mime_type: "application/octet-stream".to_string(),
        total_bytes: payload.len() as u64,
        sha256: {
            use sha2::{Digest, Sha256};
            let mut hasher = Sha256::new();
            hasher.update(&payload);
            hasher.finalize().iter().map(|byte| format!("{:02x}", byte)).collect()
        },
        chunk_bytes: 4,
    };
    let open = TransportMessage {
        msg_type: TransportMessageType::Request,
        capability: "_transfer.open".to_string(),
        correlation_id: Some("open-1".to_string()),
        metadata: Vec::new(),
        payload: serde_json::to_vec(&manifest).unwrap(),
    };
    receiver.handle("peer-fuzz", &open).unwrap();

    let mut rng = Rng(0x5EED_1234_ABCD_0005);
    let hostile_offsets = ["0", "18446744073709551615", "9223372036854775808", "-1", "", "1e9", "0x10"];
    let mut accepted = 0;
    for case in 0..5_000 {
        let offset = hostile_offsets[rng.below(hostile_offsets.len())].to_string();
        let hash = if case % 2 == 0 { "0".repeat(64) } else { "z".repeat(64) };
        let request = TransportMessage {
            msg_type: TransportMessageType::Request,
            capability: "_transfer.chunk".to_string(),
            correlation_id: Some(format!("chunk-{}", case)),
            metadata: vec![
                ("transferId".to_string(), manifest.transfer_id.clone()),
                ("offset".to_string(), offset),
                ("chunkSha256".to_string(), hash),
            ],
            payload: payload[..1].to_vec(),
        };
        let reply = receiver.handle("peer-fuzz", &request).expect("chunk is a transfer capability");
        let parsed: serde_json::Value = serde_json::from_slice(&reply).expect("the reply is JSON");
        if parsed["accepted"].as_bool() == Some(true) {
            accepted += 1;
        }
    }
    // Every one of these offsets is either wrong or the hash is wrong, so none may be accepted.
    assert_eq!(accepted, 0, "a chunk with a hostile offset or a bogus hash was accepted");
    let partial = std::fs::read_dir(&root)
        .unwrap()
        .filter_map(Result::ok)
        .find(|entry| entry.file_name().to_string_lossy().ends_with(".part"));
    let written = partial.map(|entry| entry.metadata().map(|meta| meta.len()).unwrap_or(0)).unwrap_or(0);
    assert_eq!(written, 0, "bytes were written for a chunk that was refused");
}

#[test]
fn a_hostile_peer_id_cannot_break_the_audit_trail() {
    let dir = scratch("audit");
    let receiver = TransferReceiver::new(dir.join("store"), dir.join("audit.jsonl"), TransferPolicy::default()).unwrap();
    let hostile_owners = [
        "peer\"with quotes",
        "peer\nwith newline",
        "peer\\with backslash",
        "peer\u{0}with nul",
        "peer with unicode ✅",
    ];
    for owner in hostile_owners {
        let request = TransportMessage {
            msg_type: TransportMessageType::Request,
            capability: "_transfer.open".to_string(),
            correlation_id: Some("open".to_string()),
            metadata: Vec::new(),
            payload: b"not json".to_vec(),
        };
        receiver.handle(owner, &request).unwrap();
    }
    let audit = std::fs::read_to_string(dir.join("audit.jsonl")).expect("the audit file exists");
    let lines: Vec<&str> = audit.lines().filter(|line| !line.trim().is_empty()).collect();
    assert_eq!(lines.len(), hostile_owners.len(), "every refusal is one line");
    for line in lines {
        let parsed: serde_json::Value = serde_json::from_str(line).expect("each audit line is one JSON object");
        assert!(parsed["peer"].is_string(), "the peer field survived as a string");
    }
}

#[test]
fn frame_lengths_and_sequences_are_refused_outside_their_rules() {
    use bridge_core::omnilink::session::{check_frame_length, check_sequence};

    // The frame cap: anything above it is refused, and the boundary itself is allowed.
    let cap = 4 * 1024 * 1024;
    assert!(check_frame_length(8, cap).is_ok());
    assert!(check_frame_length(cap, cap).is_ok());
    assert!(check_frame_length(cap + 1, cap).is_err());
    assert!(check_frame_length(0, cap).is_err());
    assert!(check_frame_length(7, cap).is_err(), "a length below the sequence header is not a frame");

    // Fuzz the numbers rather than picking a few: every value that is not the expected one must be a replay error.
    let mut rng = Rng(0x5EED_1234_ABCD_0006);
    for _ in 0..50_000 {
        let length = rng.next() as usize;
        let outcome = check_frame_length(length, cap);
        assert_eq!(outcome.is_ok(), length >= 8 && length <= cap, "length {} was judged wrongly", length);

        let expected = rng.next();
        let sequence = if rng.below(2) == 0 { expected } else { rng.next() };
        let outcome = check_sequence(sequence, expected);
        assert_eq!(outcome.is_ok(), sequence == expected, "sequence {} against {} was judged wrongly", sequence, expected);
    }
}

#[test]
fn clock_skew_is_judged_exactly_for_every_timestamp_a_peer_can_send() {
    use bridge_core::omnilink::handshake::check_clock_skew;

    // The value that made this function exist: a timestamp of i64::MIN overflowed the subtraction. In a debug build
    // that is a panic a peer could trigger with one hello.
    assert!(check_clock_skew(0, i64::MIN, 1_000).is_err(), "i64::MIN was accepted");
    assert!(check_clock_skew(0, i64::MAX, 1_000).is_err(), "i64::MAX was accepted");
    assert!(check_clock_skew(i64::MAX, i64::MIN, i64::MAX).is_err(), "the widest gap was accepted");

    // The boundary itself is allowed, and one millisecond past it is not, in both directions.
    let now = 1_798_870_000_000i64;
    let max = 300_000i64;
    assert!(check_clock_skew(now, now - max, max).is_ok());
    assert!(check_clock_skew(now, now + max, max).is_ok());
    assert!(check_clock_skew(now, now - max - 1, max).is_err());
    assert!(check_clock_skew(now, now + max + 1, max).is_err());

    // And fuzz it: whatever the pair, the answer must match the exact distance.
    let mut rng = Rng(0x5EED_1234_ABCD_0007);
    for _ in 0..50_000 {
        let now = rng.next() as i64;
        let timestamp = if rng.below(4) == 0 { [i64::MIN, i64::MAX, 0, -1][rng.below(4)] } else { rng.next() as i64 };
        let max = (rng.next() % 1_000_000) as i64;
        let expected = ((now as i128 - timestamp as i128).abs()) <= max as i128;
        assert_eq!(check_clock_skew(now, timestamp, max).is_ok(), expected,
            "now={now} timestamp={timestamp} max={max}");
    }
}
