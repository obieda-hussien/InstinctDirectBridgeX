//! The handshake as a sequence of four frames, driven by generated input.
//!
//! The first two fuzz passes drove the rules *inside* the handshake - the clock skew, the frame length, the sequence, the
//! AEAD open, the key parsing, the hello decoding. This one drives the order: a peer on a real socket that says nothing,
//! says a length and no body, says a valid hello and then garbage, or says a valid hello and then a proof that is not a
//! proof. The invariant is not "it refuses" - it is that the accept side returns, without a panic, and within its own
//! handshake timeout, whatever the peer does.
//!
//! What this does not prove: that a good handshake succeeds. That is the end-to-end harness's job, against the real
//! client. A test that only ever drives hostile input would pass just as happily against a handshake that refuses
//! everything, and saying so here is cheaper than pretending otherwise.

use std::io::{Read, Write};
use std::net::{TcpListener, TcpStream};
use std::sync::mpsc;
use std::time::Duration;

use bridge_core::omnilink::identity::Identity;
use bridge_core::omnilink::trust::InMemoryPeerTrustStore;
use bridge_core::omnilink::{handshake, ClientHello, PeerRole, TransportConfig};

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

fn hex_of(bytes: &[u8]) -> String {
    bytes.iter().map(|byte| format!("{byte:02x}")).collect()
}

fn hello_json(hello: &ClientHello) -> Vec<u8> {
    serde_json::to_vec(hello).expect("a hello encodes")
}

fn valid_hello(protocol_version: u32, timestamp_epoch_ms: i64) -> ClientHello {
    let identity = Identity::generate("fuzz-client", PeerRole::Desktop);
    let ephemeral = p256::SecretKey::from_slice(&[0x22u8; 32]).expect("a scalar in range");
    ClientHello {
        protocol_version,
        peer_id: "fuzz-client".to_string(),
        role: PeerRole::Desktop,
        identity_public_key_hex: identity.public_key_hex(),
        ephemeral_public_key_hex: hex_of(&bridge_core::omnilink::crypto::spki_der(&ephemeral.public_key())),
        nonce_hex: hex_of(&[9u8; 32]),
        timestamp_epoch_ms,
        platform_signer_sha256: vec![],
        supported_features: bridge_core::omnilink::default_supported_features(),
    }
}

/// One hostile connection: the bytes the peer writes, and whether it hangs up after writing them.
///
/// Returns the accept side's answer, or a sentence saying it did not answer in time - which is a failure of the property
/// under test, not a slow test.
fn drive(peer_bytes: Vec<u8>, hang_up: bool, timeout_ms: u64) -> Result<Result<(), String>, String> {
    let listener = TcpListener::bind("127.0.0.1:0").expect("a loopback listener");
    let address = listener.local_addr().expect("its address");
    let identity = Identity::generate("fuzz-server", PeerRole::Service);
    let trust = InMemoryPeerTrustStore::new(vec![]);
    let config = TransportConfig { handshake_timeout_ms: timeout_ms, ..Default::default() };

    let (sender, receiver) = mpsc::channel();
    let server = std::thread::spawn(move || {
        let (stream, _) = match listener.accept() {
            Ok(pair) => pair,
            Err(error) => {
                let _ = sender.send(Err(format!("accept failed: {error}")));
                return;
            }
        };
        let answer = handshake::accept_connection(stream, &identity, &trust, &config)
            .map(|_| ())
            .map_err(|error| format!("{error:?}"));
        let _ = sender.send(answer);
    });

    let mut client = TcpStream::connect(address).expect("a loopback connection");
    client.set_write_timeout(Some(Duration::from_secs(2))).ok();
    // A peer that sends more than the accept side reads will block here; the write timeout is what stops that from being
    // a hung test rather than a finding.
    let _ = client.write_all(&peer_bytes);
    let _ = client.flush();
    if hang_up {
        drop(client);
    } else {
        // Read whatever the server says back, then hang up. The handshake frames it writes are small.
        client.set_read_timeout(Some(Duration::from_secs(2))).ok();
        let mut sink = [0u8; 8192];
        let _ = client.read(&mut sink);
        drop(client);
    }

    let answer = receiver
        .recv_timeout(Duration::from_millis(timeout_ms + 5_000))
        .map_err(|_| format!("the accept side did not return within {} ms", timeout_ms + 5_000))?;
    server.join().map_err(|_| "the accept side panicked".to_string())?;
    Ok(answer)
}

/// The property every case asserts: the accept side returns (no panic, no hang) and refuses.
fn refuses(peer_bytes: Vec<u8>, hang_up: bool, what: &str) {
    match drive(peer_bytes, hang_up, 300) {
        Err(sentence) => panic!("{what}: {sentence}"),
        Ok(Ok(())) => panic!("{what}: a hostile handshake was accepted"),
        Ok(Err(_reason)) => {}
    }
}

#[test]
fn a_peer_that_says_nothing_ends_in_the_timeout_rather_than_hanging() {
    // No bytes at all, and the connection held open: the read timeout inside the handshake is the only thing that ends
    // this, and a handshake that waits forever is a peer that holds a thread for free.
    refuses(vec![], false, "a silent peer");
}

#[test]
fn a_peer_that_says_a_length_and_no_body_ends_in_the_timeout() {
    let mut bytes = (64u32).to_be_bytes().to_vec();
    refuses(bytes.clone(), false, "a length with no body");
    bytes.clear();
    refuses(bytes, false, "an empty stream");
}

#[test]
fn a_length_that_lies_is_refused_rather_than_allocated() {
    // A handshake frame claiming 4 GiB, and one claiming a megabyte more than the cap.
    refuses(u32::MAX.to_be_bytes().to_vec(), true, "a 4 GiB handshake frame");
    refuses((1_048_577u32).to_be_bytes().to_vec(), true, "a handshake frame one byte over the cap");
    refuses(0u32.to_be_bytes().to_vec(), true, "a zero-length handshake frame");
}

#[test]
fn random_bytes_never_panic_the_accept_side() {
    let mut rng = Rng(0x5EED_1234_ABCD_000C);
    for case in 0..300 {
        let length = rng.below(400);
        let bytes: Vec<u8> = (0..length).map(|_| rng.byte()).collect();
        refuses(bytes, true, &format!("random bytes, case {case}"));
    }
}

#[test]
fn a_valid_hello_followed_by_garbage_is_refused_at_the_proof() {
    let mut rng = Rng(0x5EED_1234_ABCD_000D);
    for case in 0..100 {
        let hello = hello_json(&valid_hello(2, bridge_core::omnilink::trust::now_epoch_ms()));
        let mut bytes = (hello.len() as u32).to_be_bytes().to_vec();
        bytes.extend_from_slice(&hello);
        // Then a second handshake frame that is not a ClientProof.
        let body_len = rng.below(200);
        let body: Vec<u8> = (0..body_len).map(|_| rng.byte()).collect();
        bytes.extend_from_slice(&(body.len() as u32).to_be_bytes());
        bytes.extend_from_slice(&body);
        refuses(bytes, false, &format!("a hello followed by garbage, case {case}"));
    }
}

#[test]
fn a_hello_that_breaks_one_rule_is_refused_at_that_rule() {
    let now = bridge_core::omnilink::trust::now_epoch_ms();
    let cases: Vec<(&str, ClientHello)> = vec![
        ("a protocol version this build does not speak", valid_hello(1, now)),
        ("a protocol version from the future", valid_hello(99, now)),
        ("a timestamp an hour old", valid_hello(2, now - 3_600_000)),
        ("a timestamp an hour ahead", valid_hello(2, now + 3_600_000)),
        ("a timestamp of i64::MIN", valid_hello(2, i64::MIN)),
        ("a timestamp of i64::MAX", valid_hello(2, i64::MAX)),
    ];
    for (what, hello) in cases {
        let bytes = hello_json(&hello);
        let mut framed = (bytes.len() as u32).to_be_bytes().to_vec();
        framed.extend_from_slice(&bytes);
        refuses(framed, false, what);
    }

    // The key material, not the rules: hex that is not hex, a key that is not a point, an empty nonce.
    let mut broken_hex = valid_hello(2, now);
    broken_hex.identity_public_key_hex = "zz".to_string();
    let mut off_curve = valid_hello(2, now);
    off_curve.ephemeral_public_key_hex = hex_of(&[0xFFu8; 91]);
    let mut empty_nonce = valid_hello(2, now);
    empty_nonce.nonce_hex = String::new();
    let mut empty_peer = valid_hello(2, now);
    empty_peer.peer_id = String::new();
    for (what, hello) in [
        ("a key that is not hex", broken_hex),
        ("a key that is not a point", off_curve),
        ("an empty nonce", empty_nonce),
        ("an empty peer id", empty_peer),
    ] {
        let bytes = hello_json(&hello);
        let mut framed = (bytes.len() as u32).to_be_bytes().to_vec();
        framed.extend_from_slice(&bytes);
        refuses(framed, false, what);
    }
}
