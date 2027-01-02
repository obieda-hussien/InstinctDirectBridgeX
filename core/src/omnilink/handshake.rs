//! Server half of the OmniLink v2 handshake:
//! ClientHello -> signed ServerHello -> ClientProof -> HandshakeFinished.

use std::io::{Read, Write};
use std::net::TcpStream;
use std::time::Duration;

use p256::pkcs8::DecodePublicKey;
use p256::PublicKey;

use crate::omnilink::crypto;
use crate::omnilink::identity::{verify_der, Identity};
use crate::omnilink::session::{SecureSession, SessionKeys};
use crate::omnilink::trust::{now_epoch_ms, PeerCandidate, PeerTrustRecord, PeerTrustStore};
use crate::omnilink::{
    ClientHello, ClientProof, HandshakeFinished, PeerRole, ServerHandshakeResponse,
    ServerHelloUnsigned, TransportConfig, TransportError, MAX_HANDSHAKE_FRAME_BYTES,
    PROTOCOL_VERSION,
};

pub struct HandshakeInfo {
    pub session_id: String,
    pub client_peer_id: String,
    pub client_role: PeerRole,
    pub client_fingerprint: String,
    pub client_hello_json: String,
    pub server_hello_json: String,
    pub server_signature_hex: String,
    pub transcript_sha256: String,
    pub pairing_code: String,
}

pub fn accept_connection(
    mut stream: TcpStream,
    identity: &Identity,
    trust_store: &dyn PeerTrustStore,
    config: &TransportConfig,
) -> Result<(SecureSession, HandshakeInfo), TransportError> {
    stream.set_read_timeout(Some(Duration::from_millis(config.handshake_timeout_ms)))?;
    stream.set_write_timeout(Some(Duration::from_millis(config.handshake_timeout_ms)))?;

    // 1. ClientHello
    let client_hello_bytes = read_handshake_frame(&mut stream)?;
    let client_hello: ClientHello = serde_json::from_slice(&client_hello_bytes)
        .map_err(|e| TransportError::Protocol(format!("malformed ClientHello: {e}")))?;

    if let Err(reason) = validate_hello(client_hello.protocol_version, client_hello.timestamp_epoch_ms, config.max_clock_skew_ms) {
        let response = ServerHandshakeResponse {
            accepted: false,
            hello: None,
            signature_hex: None,
            rejection_code: Some("invalid_hello".into()),
            rejection_message: Some(reason.clone()),
        };
        write_handshake_frame(&mut stream, &serde_json::to_vec(&response).unwrap())?;
        return Err(TransportError::Rejected {
            code: "invalid_hello".into(),
            message: reason,
        });
    }

    // 2. ServerHello, signed over the transcript of both hellos.
    let ephemeral = p256::SecretKey::random(&mut rand::rngs::OsRng);
    let server_nonce = random_nonce();
    let server_hello = ServerHelloUnsigned {
        protocol_version: PROTOCOL_VERSION,
        peer_id: identity.peer_id.clone(),
        role: identity.role,
        identity_public_key_hex: identity.public_key_hex(),
        ephemeral_public_key_hex: hex::encode(crypto::spki_der(&ephemeral.public_key())),
        nonce_hex: hex::encode(server_nonce),
        timestamp_epoch_ms: now_epoch_ms(),
        platform_signer_sha256: identity.platform_signer_sha256.clone(),
        supported_features: crate::omnilink::default_supported_features(),
    };
    // Serialized with the same "omit defaults" rule the peer uses when it
    // re-encodes this object to rebuild the transcript.
    let server_hello_bytes = serde_json::to_vec(&server_hello).unwrap();
    let server_transcript = crypto::transcript_bytes(&client_hello_bytes, &server_hello_bytes, None);
    let server_signature = identity.sign(&server_transcript);

    let response = ServerHandshakeResponse {
        accepted: true,
        hello: Some(server_hello.clone()),
        signature_hex: Some(hex::encode(&server_signature)),
        rejection_code: None,
        rejection_message: None,
    };
    write_handshake_frame(&mut stream, &serde_json::to_vec(&response).unwrap())?;

    // 3. Resolve trust for the client's long-lived identity (pinned only).
    let client_identity_der = hex::decode(&client_hello.identity_public_key_hex)
        .map_err(|e| TransportError::Protocol(format!("bad identity key hex: {e}")))?;
    let client_fingerprint = crypto::sha256_hex(&client_identity_der);
    let candidate = PeerCandidate {
        peer_id: client_hello.peer_id.clone(),
        role: client_hello.role,
        public_key_sha256: client_fingerprint.clone(),
        platform_signer_sha256: client_hello.platform_signer_sha256.clone(),
        pairing_code: crypto::pairing_code(&client_fingerprint, &identity.fingerprint()),
    };

    let record: PeerTrustRecord = match trust_store.get(&candidate.peer_id) {
        Some(existing) => {
            if !existing.verify_candidate(&candidate, now_epoch_ms()) {
                let finished = HandshakeFinished {
                    accepted: false,
                    confirmation_signature_hex: None,
                    rejection_code: Some("untrusted_peer".into()),
                    rejection_message: Some(format!(
                        "Pinned identity mismatch for peer '{}'",
                        candidate.peer_id
                    )),
                };
                write_handshake_frame(&mut stream, &serde_json::to_vec(&finished).unwrap())?;
                return Err(TransportError::Authentication(format!(
                    "pinned identity mismatch for '{}'",
                    candidate.peer_id
                )));
            }
            existing
        }
        None => {
            let finished = HandshakeFinished {
                accepted: false,
                confirmation_signature_hex: None,
                rejection_code: Some("untrusted_peer".into()),
                rejection_message: Some(format!(
                    "Unknown peer '{}' rejected. Pairing code: {}",
                    candidate.peer_id, candidate.pairing_code
                )),
            };
            write_handshake_frame(&mut stream, &serde_json::to_vec(&finished).unwrap())?;
            return Err(TransportError::Authentication(format!(
                "unknown peer '{}' rejected",
                candidate.peer_id
            )));
        }
    };

    // 4. ClientProof over the transcript including the server signature.
    let proof_bytes = read_handshake_frame(&mut stream)?;
    let proof: ClientProof = serde_json::from_slice(&proof_bytes)
        .map_err(|e| TransportError::Protocol(format!("malformed ClientProof: {e}")))?;
    let proof_signature = hex::decode(&proof.signature_hex)
        .map_err(|e| TransportError::Protocol(format!("bad proof signature hex: {e}")))?;
    let proof_transcript = crypto::transcript_bytes(&client_hello_bytes, &server_hello_bytes, Some(&server_signature));

    if !verify_der(&client_identity_der, &proof_transcript, &proof_signature) {
        let finished = HandshakeFinished {
            accepted: false,
            confirmation_signature_hex: None,
            rejection_code: Some("bad_signature".into()),
            rejection_message: Some("Client handshake signature is invalid".into()),
        };
        write_handshake_frame(&mut stream, &serde_json::to_vec(&finished).unwrap())?;
        return Err(TransportError::Authentication(
            "client handshake signature is invalid".into(),
        ));
    }

    // 5. Key confirmation.
    let confirmation_digest = crypto::server_confirmation_digest(&proof_transcript, &proof_signature);
    let finished = HandshakeFinished {
        accepted: true,
        confirmation_signature_hex: Some(hex::encode(identity.sign(&confirmation_digest))),
        rejection_code: None,
        rejection_message: None,
    };
    write_handshake_frame(&mut stream, &serde_json::to_vec(&finished).unwrap())?;

    // 6. Session keys.
    let client_ephemeral_der = hex::decode(&client_hello.ephemeral_public_key_hex)
        .map_err(|e| TransportError::Protocol(format!("bad ephemeral key hex: {e}")))?;
    let client_ephemeral_public = PublicKey::from_public_key_der(&client_ephemeral_der)
        .map_err(|e| TransportError::Protocol(format!("bad ephemeral public key: {e}")))?;
    let client_nonce = hex::decode(&client_hello.nonce_hex)
        .map_err(|e| TransportError::Protocol(format!("bad client nonce: {e}")))?;
    let shared = crypto::shared_secret(&ephemeral, &client_ephemeral_public);
    let derived = crypto::derive_session_keys(&shared, &client_nonce, &server_nonce, &proof_transcript);

    let info = HandshakeInfo {
        session_id: derived.session_id.clone(),
        client_peer_id: client_hello.peer_id.clone(),
        client_role: client_hello.role,
        client_fingerprint: client_fingerprint.clone(),
        client_hello_json: String::from_utf8_lossy(&client_hello_bytes).to_string(),
        server_hello_json: String::from_utf8_lossy(&server_hello_bytes).to_string(),
        server_signature_hex: hex::encode(&server_signature),
        transcript_sha256: crypto::sha256_hex(&proof_transcript),
        pairing_code: candidate.pairing_code,
    };

    stream.set_read_timeout(None)?;
    stream.set_write_timeout(None)?;

    let session = SecureSession::new(
        stream,
        client_hello.peer_id,
        client_hello.role,
        record,
        SessionKeys {
            session_id: derived.session_id,
            tx_key: derived.server_to_client_key,
            rx_key: derived.client_to_server_key,
            tx_nonce_prefix: derived.server_nonce_prefix,
            rx_nonce_prefix: derived.client_nonce_prefix,
            max_encrypted_frame_bytes: config.max_encrypted_frame_bytes,
        },
    );
    Ok((session, info))
}

fn validate_hello(protocol_version: u32, timestamp_epoch_ms: i64, max_clock_skew_ms: i64) -> Result<(), String> {
    if protocol_version != PROTOCOL_VERSION {
        return Err(format!("Unsupported transport protocol {protocol_version}"));
    }
    check_clock_skew(now_epoch_ms(), timestamp_epoch_ms, max_clock_skew_ms)
}

/// The clock-skew rule, apart from the clock so it can be driven with hostile numbers.
///
/// The subtraction is done in i128 because `now - timestamp` overflows i64 for a timestamp of `i64::MIN`, which a peer
/// chooses: in a debug build that panics, and in a release build it wraps to a negative number whose absolute value is
/// meaningless. Widening makes the comparison exact for every input a peer can send, which is the whole point of the
/// check.
pub fn check_clock_skew(now_epoch_ms: i64, timestamp_epoch_ms: i64, max_clock_skew_ms: i64) -> Result<(), String> {
    let skew = (now_epoch_ms as i128 - timestamp_epoch_ms as i128).abs();
    if skew > max_clock_skew_ms as i128 {
        return Err(format!(
            "Handshake clock skew {skew} ms exceeds {max_clock_skew_ms} ms"
        ));
    }
    Ok(())
}

fn random_nonce() -> [u8; 32] {
    use rand::RngCore;
    let mut nonce = [0u8; 32];
    rand::rngs::OsRng.fill_bytes(&mut nonce);
    nonce
}

fn read_handshake_frame(stream: &mut TcpStream) -> Result<Vec<u8>, TransportError> {
    let mut length_bytes = [0u8; 4];
    stream.read_exact(&mut length_bytes)?;
    let length = u32::from_be_bytes(length_bytes) as usize;
    if length == 0 || length > MAX_HANDSHAKE_FRAME_BYTES {
        return Err(TransportError::FrameTooLarge(format!("invalid handshake frame length {length}")));
    }
    let mut frame = vec![0u8; length];
    stream.read_exact(&mut frame)?;
    Ok(frame)
}

fn write_handshake_frame(stream: &mut TcpStream, bytes: &[u8]) -> Result<(), TransportError> {
    if bytes.len() > MAX_HANDSHAKE_FRAME_BYTES {
        return Err(TransportError::FrameTooLarge(format!("handshake frame too large: {}", bytes.len())));
    }
    stream.write_all(&(bytes.len() as u32).to_be_bytes())?;
    stream.write_all(bytes)?;
    stream.flush()?;
    Ok(())
}
