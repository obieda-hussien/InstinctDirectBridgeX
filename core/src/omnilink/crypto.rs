//! Handshake transcript, key schedule and AEAD framing for OmniLink transport v2.

use aes_gcm::aead::{Aead, KeyInit, Payload};
use aes_gcm::{Aes256Gcm, Nonce};
use hmac::{Hmac, Mac};
use p256::ecdh::diffie_hellman;
use p256::elliptic_curve::sec1::ToEncodedPoint;
use p256::{PublicKey, SecretKey};
use sha2::{Digest, Sha256};

type HmacSha256 = Hmac<Sha256>;

pub fn sha256(data: &[u8]) -> [u8; 32] {
    let mut hasher = Sha256::new();
    hasher.update(data);
    hasher.finalize().into()
}

pub fn sha256_hex(data: &[u8]) -> String {
    hex::encode(sha256(data))
}

fn int_bytes(value: usize) -> [u8; 4] {
    (value as u32).to_be_bytes()
}

fn concat(parts: &[&[u8]]) -> Vec<u8> {
    let mut out = Vec::with_capacity(parts.iter().map(|p| p.len()).sum());
    for part in parts {
        out.extend_from_slice(part);
    }
    out
}

fn length_prefixed(parts: &[&[u8]]) -> Vec<u8> {
    let mut out = Vec::new();
    for part in parts {
        out.extend_from_slice(&int_bytes(part.len()));
        out.extend_from_slice(part);
    }
    out
}

/// The signed transcript of the first handshake round.
///
/// Domain-separated and length-prefixed: domain, client hello, server hello,
/// and (for the second round) the server signature.
pub fn transcript_bytes(
    client_hello_bytes: &[u8],
    server_hello_bytes: &[u8],
    server_signature: Option<&[u8]>,
) -> Vec<u8> {
    let domain = b"OMNILINK-TRANSPORT-HANDSHAKE-v1";
    let signature: &[u8] = server_signature.unwrap_or(&[]);
    length_prefixed(&[domain, client_hello_bytes, server_hello_bytes, signature])
}

/// Digest the server signs to confirm the client's proof of possession.
pub fn server_confirmation_digest(proof_transcript: &[u8], client_proof_signature: &[u8]) -> [u8; 32] {
    let domain = b"OMNILINK-SERVER-CONFIRM-v1";
    sha256(&length_prefixed(&[domain, proof_transcript, client_proof_signature]))
}

/// Six digit out-of-band pairing code derived from both long-lived fingerprints.
pub fn pairing_code(client_fingerprint: &str, server_fingerprint: &str) -> String {
    let mut fingerprints = vec![
        normalize_fingerprint(client_fingerprint),
        normalize_fingerprint(server_fingerprint),
    ];
    fingerprints.sort();
    let digest = sha256(fingerprints.join("|").as_bytes());
    let value = u32::from_be_bytes([digest[0], digest[1], digest[2], digest[3]]) as u64;
    format!("{:06}", value % 1_000_000)
}

pub fn normalize_fingerprint(value: &str) -> String {
    value.to_lowercase().replace(':', "").replace(' ', "")
}

pub fn hmac_sha256(key: &[u8], data: &[u8]) -> Vec<u8> {
    let mut mac = <HmacSha256 as Mac>::new_from_slice(key).expect("hmac accepts any key length");
    mac.update(data);
    mac.finalize().into_bytes().to_vec()
}

fn hkdf_expand(prk: &[u8], info: &[u8], length: usize) -> Vec<u8> {
    let mut output = Vec::with_capacity(length);
    let mut previous: Vec<u8> = Vec::new();
    let mut counter: u8 = 1;
    while output.len() < length {
        let mut input = Vec::with_capacity(previous.len() + info.len() + 1);
        input.extend_from_slice(&previous);
        input.extend_from_slice(info);
        input.push(counter);
        previous = hmac_sha256(prk, &input);
        let take = std::cmp::min(previous.len(), length - output.len());
        output.extend_from_slice(&previous[..take]);
        counter = counter.wrapping_add(1);
    }
    output
}

#[derive(Debug, Clone)]
pub struct DerivedSessionKeys {
    pub client_to_server_key: [u8; 32],
    pub server_to_client_key: [u8; 32],
    pub client_nonce_prefix: [u8; 4],
    pub server_nonce_prefix: [u8; 4],
    pub session_id: String,
}

/// Shared ECDH secret, as the raw x-coordinate (32 bytes for P-256).
pub fn shared_secret(local_ephemeral: &SecretKey, remote_ephemeral_public: &PublicKey) -> [u8; 32] {
    let shared = diffie_hellman(local_ephemeral.to_nonzero_scalar(), remote_ephemeral_public.as_affine());
    let mut out = [0u8; 32];
    out.copy_from_slice(shared.raw_secret_bytes().as_slice());
    out
}

pub fn derive_session_keys(
    shared_secret: &[u8],
    client_nonce: &[u8],
    server_nonce: &[u8],
    transcript: &[u8],
) -> DerivedSessionKeys {
    let transcript_hash = sha256(transcript);
    let salt = sha256(&concat(&[client_nonce, server_nonce, &transcript_hash]));
    let prk = hmac_sha256(&salt, shared_secret);
    let okm = hkdf_expand(&prk, b"omnilink-session-v1", 72);

    let mut c2s = [0u8; 32];
    let mut s2c = [0u8; 32];
    let mut c_prefix = [0u8; 4];
    let mut s_prefix = [0u8; 4];
    c2s.copy_from_slice(&okm[0..32]);
    s2c.copy_from_slice(&okm[32..64]);
    c_prefix.copy_from_slice(&okm[64..68]);
    s_prefix.copy_from_slice(&okm[68..72]);

    DerivedSessionKeys {
        client_to_server_key: c2s,
        server_to_client_key: s2c,
        client_nonce_prefix: c_prefix,
        server_nonce_prefix: s_prefix,
        session_id: hex::encode(&transcript_hash[0..16]),
    }
}

pub fn nonce(prefix: &[u8; 4], sequence: u64) -> [u8; 12] {
    let mut out = [0u8; 12];
    out[0..4].copy_from_slice(prefix);
    out[4..12].copy_from_slice(&sequence.to_be_bytes());
    out
}

/// Associated data binding a frame to its session, direction and position.
pub fn frame_aad(session_id: &str, direction: &str, sequence: u64) -> Vec<u8> {
    format!("OMNILINK|{session_id}|{direction}|{sequence}").into_bytes()
}

pub fn encrypt(key: &[u8; 32], nonce_prefix: &[u8; 4], sequence: u64, aad: &[u8], plaintext: &[u8]) -> Result<Vec<u8>, String> {
    let cipher = Aes256Gcm::new_from_slice(key).map_err(|e| format!("bad key: {e}"))?;
    let nonce_bytes = nonce(nonce_prefix, sequence);
    cipher
        .encrypt(Nonce::from_slice(&nonce_bytes), Payload { msg: plaintext, aad })
        .map_err(|e| format!("encrypt failed: {e}"))
}

pub fn decrypt(key: &[u8; 32], nonce_prefix: &[u8; 4], sequence: u64, aad: &[u8], ciphertext: &[u8]) -> Result<Vec<u8>, String> {
    let cipher = Aes256Gcm::new_from_slice(key).map_err(|e| format!("bad key: {e}"))?;
    let nonce_bytes = nonce(nonce_prefix, sequence);
    cipher
        .decrypt(Nonce::from_slice(&nonce_bytes), Payload { msg: ciphertext, aad })
        .map_err(|e| format!("decrypt failed: {e}"))
}

/// SPKI (X.509 SubjectPublicKeyInfo) encoding of a P-256 public key, which is
/// what OmniLink carries in `identityPublicKeyHex` / `ephemeralPublicKeyHex`.
pub fn spki_der(public_key: &PublicKey) -> Vec<u8> {
    use p256::pkcs8::EncodePublicKey;
    public_key
        .to_public_key_der()
        .expect("P-256 public key always encodes")
        .as_bytes()
        .to_vec()
}

pub fn sec1_uncompressed(public_key: &PublicKey) -> Vec<u8> {
    public_key.to_encoded_point(false).as_bytes().to_vec()
}

/// A peer's public key, from the DER it sent - the rule the handshake applies to `identityPublicKeyHex` and
/// `ephemeralPublicKeyHex`, apart from the socket so it can be driven with hostile bytes.
///
/// The input is entirely the other side's: a point that is not on the curve, a key that claims a different curve, a
/// truncated DER or a length field that lies all arrive here. The rule is that every one of them comes back as an error
/// rather than a panic, because a panic in a handshake is a peer that kills the process with one frame.
pub fn check_peer_public_key(der: &[u8]) -> Result<PublicKey, String> {
    use p256::pkcs8::DecodePublicKey;
    PublicKey::from_public_key_der(der).map_err(|e| format!("bad public key: {e}"))
}
