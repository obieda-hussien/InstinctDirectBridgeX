//! The SDK's own vectors, run against the Rust transport as a test.
//!
//! These are the bytes the real OmniLink SDK produced: 28 of them, covering the identity's SPKI and fingerprint, the
//! JSON wire shapes, the handshake transcripts, the ECDH secret, the four session keys, the binary codec, one complete
//! AEAD frame and the pairing code. The transport in `core/src/omnilink` is folded in unchanged, so this test is what
//! keeps it unchanged - and it is the part of the proof that can run on Windows, which is where the crate had never
//! been built.
//!
//! The vector file carries the proof's throwaway key material, because deriving the SPKI and the signatures needs it.
//! It is a fixture generated for this test and is not any identity the bridge uses.

use bridge_core::omnilink::crypto;
use bridge_core::omnilink::identity::{verify_der, Identity};
use bridge_core::omnilink::{
    codec, ClientHello, HandshakeFinished, PeerRole, ServerHandshakeResponse, ServerHelloUnsigned,
    TransportMessage, TransportMessageType,
};
use p256::pkcs8::DecodePrivateKey;
use p256::SecretKey;
use serde_json::Value;

const VECTORS: &str = include_str!("fixtures/omnilink-vectors.json");

/// The file says in its own first key what it is, and this is the check that keeps it saying so: the identities in it
/// are throwaway, they belong to no machine, and no runtime path may load this file. The core's identity comes only
/// from the file `BRIDGE_OMNILINK_KEY` names, with no fallback to a fixture.
const FIXTURE_NOTE: &str = "_fixture";

struct Checker {
    failures: usize,
    checks: usize,
}

impl Checker {
    fn new() -> Self {
        Self { failures: 0, checks: 0 }
    }

    fn bytes(&mut self, name: &str, actual: &[u8], expected_hex: &str) {
        self.checks += 1;
        let actual_hex = hex::encode(actual);
        let expected = expected_hex.to_lowercase().replace(':', "");
        if actual_hex == expected {
            println!("PASS {name} ({} bytes)", actual.len());
        } else {
            self.failures += 1;
            println!("FAIL {name}\n  expected {expected}\n  actual   {actual_hex}");
        }
    }

    fn text(&mut self, name: &str, actual: &str, expected: &str) {
        self.checks += 1;
        if actual == expected {
            println!("PASS {name} ({} bytes)", actual.len());
        } else {
            self.failures += 1;
            println!("FAIL {name}\n  expected {expected}\n  actual   {actual}");
        }
    }

    fn truth(&mut self, name: &str, condition: bool, detail: &str) {
        self.checks += 1;
        if condition {
            println!("PASS {name}");
        } else {
            self.failures += 1;
            println!("FAIL {name}: {detail}");
        }
    }
}

fn field<'a>(value: &'a Value, path: &str) -> &'a Value {
    let mut current = value;
    for part in path.split('.') {
        current = &current[part];
    }
    current
}

fn text_at(value: &Value, path: &str) -> String {
    field(value, path).as_str().unwrap_or_default().to_string()
}

fn role_from(value: &Value, path: &str) -> PeerRole {
    serde_json::from_value(field(value, path).clone()).expect("role parses")
}

#[test]
fn the_sdk_vectors_hold_on_this_machine() {
    let text = VECTORS;
    let v: Value = serde_json::from_str(text).expect("vectors file is valid JSON");
    let note = v[FIXTURE_NOTE].as_str().unwrap_or_default();
    assert!(
        note.contains("throwaway") && note.contains("not this bridge's identity"),
        "the vector file no longer says in its own shape that its identities are throwaway fixtures"
    );
    let mut c = Checker::new();

    // 1. Long-lived identity: PKCS#8 -> SPKI must equal the SDK's own encoding.
    let identity = Identity::from_pkcs8_hex(
        &text_at(&v, "identity.peerId"),
        role_from(&v, "identity.role"),
        &text_at(&v, "identity.privateKeyPkcs8Hex"),
        Vec::new(),
    )
    .expect("identity key parses");
    c.text("identity.spki_der", &identity.public_key_hex(), &text_at(&v, "identity.publicKeyX509Hex"));
    c.text("identity.fingerprint_sha256", &identity.fingerprint(), &text_at(&v, "identity.publicKeySha256"));

    // 2. JSON wire shapes: parse the SDK's bytes, re-serialize, compare.
    let client_hello_bytes = hex::decode(text_at(&v, "clientHello.jsonHex")).expect("client hello hex");
    let client_hello: ClientHello = serde_json::from_slice(&client_hello_bytes).expect("client hello parses");
    c.bytes("json.clientHello_roundtrip", &serde_json::to_vec(&client_hello).unwrap(), &text_at(&v, "clientHello.jsonHex"));
    c.text("json.clientHello_utf8", &String::from_utf8_lossy(&client_hello_bytes), &text_at(&v, "clientHello.json"));

    let server_hello = ServerHelloUnsigned {
        protocol_version: bridge_core::omnilink::PROTOCOL_VERSION,
        peer_id: text_at(&v, "serverHello.fields.peerId"),
        role: role_from(&v, "serverHello.fields.role"),
        identity_public_key_hex: text_at(&v, "serverHello.fields.identityPublicKeyHex"),
        ephemeral_public_key_hex: text_at(&v, "serverHello.fields.ephemeralPublicKeyHex"),
        nonce_hex: text_at(&v, "serverHello.fields.nonceHex"),
        timestamp_epoch_ms: field(&v, "serverHello.fields.timestampEpochMs").as_i64().unwrap(),
        platform_signer_sha256: Vec::new(),
        supported_features: bridge_core::omnilink::default_supported_features(),
    };
    let server_hello_bytes = serde_json::to_vec(&server_hello).unwrap();
    c.bytes("json.serverHello_bytes", &server_hello_bytes, &text_at(&v, "serverHello.jsonHex"));

    let response = ServerHandshakeResponse {
        accepted: true,
        hello: Some(server_hello.clone()),
        signature_hex: Some(text_at(&v, "handshakeResponse.signatureHex")),
        rejection_code: None,
        rejection_message: None,
    };
    c.bytes(
        "json.handshakeResponse_bytes",
        &serde_json::to_vec(&response).unwrap(),
        &text_at(&v, "handshakeResponse.jsonHex"),
    );

    let finished = HandshakeFinished {
        accepted: true,
        confirmation_signature_hex: Some(text_at(&v, "finished.confirmationSignatureHex")),
        rejection_code: None,
        rejection_message: None,
    };
    c.bytes("json.finished_bytes", &serde_json::to_vec(&finished).unwrap(), &text_at(&v, "finished.jsonHex"));

    let rejected = HandshakeFinished {
        accepted: false,
        confirmation_signature_hex: None,
        rejection_code: Some("untrusted_peer".into()),
        rejection_message: Some("Unknown peer 'x' rejected. Pairing code: 000000".into()),
    };
    c.bytes("json.finished_rejected_bytes", &serde_json::to_vec(&rejected).unwrap(), &text_at(&v, "finishedRejected.jsonHex"));

    // 3. Handshake transcripts.
    let server_signature = hex::decode(text_at(&v, "transcript.serverSignatureHex")).expect("signature hex");
    let round1 = crypto::transcript_bytes(&client_hello_bytes, &server_hello_bytes, None);
    c.bytes("transcript.round1_bytes", &round1, &text_at(&v, "transcript.round1Hex"));
    c.text("transcript.round1_sha256", &crypto::sha256_hex(&round1), &text_at(&v, "transcript.round1Sha256"));

    let proof_transcript = crypto::transcript_bytes(&client_hello_bytes, &server_hello_bytes, Some(&server_signature));
    c.bytes("transcript.proof_bytes", &proof_transcript, &text_at(&v, "transcript.proofHex"));

    let client_proof_signature = hex::decode(text_at(&v, "transcript.clientProofSignatureHex")).expect("proof sig hex");
    let confirmation = crypto::server_confirmation_digest(&proof_transcript, &client_proof_signature);
    c.bytes("transcript.server_confirmation_digest", &confirmation, &text_at(&v, "transcript.confirmationDigestHex"));

    // 4. ECDH + key schedule.
    let client_ephemeral = SecretKey::from_pkcs8_der(
        &hex::decode(text_at(&v, "ecdh.clientEphemeralPkcs8Hex")).expect("client ephemeral hex"),
    )
    .expect("client ephemeral key");
    let server_ephemeral = SecretKey::from_pkcs8_der(
        &hex::decode(text_at(&v, "ecdh.serverEphemeralPkcs8Hex")).expect("server ephemeral hex"),
    )
    .expect("server ephemeral key");
    c.text(
        "ecdh.server_ephemeral_spki",
        &hex::encode(crypto::spki_der(&server_ephemeral.public_key())),
        &text_at(&v, "ecdh.serverEphemeralX509Hex"),
    );

    let shared_from_client = crypto::shared_secret(&client_ephemeral, &server_ephemeral.public_key());
    let shared_from_server = crypto::shared_secret(&server_ephemeral, &client_ephemeral.public_key());
    c.bytes("ecdh.shared_secret", &shared_from_client, &text_at(&v, "ecdh.sharedSecretHex"));
    c.bytes("ecdh.shared_secret_symmetric", &shared_from_server, &text_at(&v, "ecdh.sharedSecretHex"));

    let client_nonce = hex::decode(text_at(&v, "keys.clientNonceHex")).expect("client nonce hex");
    let server_nonce = hex::decode(text_at(&v, "keys.serverNonceHex")).expect("server nonce hex");
    let derived = crypto::derive_session_keys(&shared_from_client, &client_nonce, &server_nonce, &proof_transcript);
    c.bytes("keys.client_to_server", &derived.client_to_server_key, &text_at(&v, "keys.clientToServerKeyHex"));
    c.bytes("keys.server_to_client", &derived.server_to_client_key, &text_at(&v, "keys.serverToClientKeyHex"));
    c.bytes("keys.client_nonce_prefix", &derived.client_nonce_prefix, &text_at(&v, "keys.clientNoncePrefixHex"));
    c.bytes("keys.server_nonce_prefix", &derived.server_nonce_prefix, &text_at(&v, "keys.serverNoncePrefixHex"));
    c.text("keys.session_id", &derived.session_id, &text_at(&v, "keys.sessionId"));

    // 5. Binary message codec.
    let message_type: TransportMessageType =
        serde_json::from_value(field(&v, "message.type").clone()).expect("message type parses");
    let mut metadata: Vec<(String, String)> = field(&v, "message.metadata")
        .as_object()
        .map(|map| map.iter().map(|(k, val)| (k.clone(), val.as_str().unwrap_or_default().to_string())).collect())
        .unwrap_or_default();
    metadata.sort_by(|a, b| a.0.cmp(&b.0));
    let message = TransportMessage {
        msg_type: message_type,
        capability: text_at(&v, "message.capability"),
        correlation_id: field(&v, "message.correlationId").as_str().map(|s| s.to_string()),
        metadata: metadata.clone(),
        payload: hex::decode(text_at(&v, "message.payloadHex")).expect("payload hex"),
    };
    let encoded = codec::encode(&message).expect("message encodes");
    c.bytes("codec.message_bytes", &encoded, &text_at(&v, "message.encodedHex"));
    let decoded = codec::decode(&encoded).expect("message decodes");
    c.truth(
        "codec.roundtrip",
        decoded == message,
        &format!("decoded {decoded:?} vs {message:?}"),
    );

    // 6. AEAD frame.
    let key_bytes = hex::decode(text_at(&v, "frame.keyHex")).expect("frame key hex");
    let mut key = [0u8; 32];
    key.copy_from_slice(&key_bytes);
    let prefix_bytes = hex::decode(text_at(&v, "frame.noncePrefixHex")).expect("frame prefix hex");
    let mut prefix = [0u8; 4];
    prefix.copy_from_slice(&prefix_bytes);
    let sequence = field(&v, "frame.sequence").as_u64().unwrap();
    let aad = crypto::frame_aad(
        &text_at(&v, "frame.sessionId"),
        &text_at(&v, "frame.direction"),
        sequence,
    );
    c.bytes("frame.aad", &aad, &text_at(&v, "frame.aadHex"));

    let plaintext = hex::decode(text_at(&v, "frame.plaintextHex")).expect("frame plaintext hex");
    let ciphertext = crypto::encrypt(&key, &prefix, sequence, &aad, &plaintext).expect("encrypt");
    c.bytes("frame.ciphertext", &ciphertext, &text_at(&v, "frame.ciphertextHex"));

    let mut frame = Vec::new();
    frame.extend_from_slice(&((8 + ciphertext.len()) as u32).to_be_bytes());
    frame.extend_from_slice(&sequence.to_be_bytes());
    frame.extend_from_slice(&ciphertext);
    c.bytes("frame.wire_bytes", &frame, &text_at(&v, "frame.frameHex"));

    let decrypted = crypto::decrypt(&key, &prefix, sequence, &aad, &ciphertext).expect("decrypt");
    c.bytes("frame.decrypt_roundtrip", &decrypted, &text_at(&v, "frame.plaintextHex"));

    // 7. Pairing code.
    c.text(
        "pairing.code",
        &crypto::pairing_code(
            &text_at(&v, "pairing.clientFingerprint"),
            &text_at(&v, "pairing.serverFingerprint"),
        ),
        &text_at(&v, "pairing.code"),
    );

    // 8. ECDSA interop: a signature produced by the SDK's JVM signer must verify here.
    let ecdsa_message = hex::decode(text_at(&v, "ecdsa.messageHex")).expect("ecdsa message hex");
    let ecdsa_signature = hex::decode(text_at(&v, "ecdsa.signatureDerHex")).expect("ecdsa signature hex");
    let identity_der = hex::decode(text_at(&v, "identity.publicKeyX509Hex")).expect("identity der hex");
    c.truth(
        "ecdsa.sdk_signature_verifies_in_rust",
        verify_der(&identity_der, &ecdsa_message, &ecdsa_signature),
        "SDK-produced DER signature did not verify",
    );

    println!("----");
    println!("CHECKS {} FAILURES {}", c.checks, c.failures);
    // The count is asserted as well as the failures: a vector that silently stopped running would otherwise look like
    // a pass, and a proof that quietly covers 27 of 28 is not the proof that was made.
    assert_eq!(c.checks, 28, "the vector file holds 28 checks and {} ran", c.checks);
    assert_eq!(c.failures, 0, "{} of {} SDK vectors did not hold", c.failures, c.checks);
}
