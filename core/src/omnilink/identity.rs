//! Long-lived ECDSA P-256 transport identity (equivalent role to the SDK's
//! `JvmEcSigningIdentity`: PKCS#8 private key, X.509 SPKI public key, DER signatures).

use p256::ecdsa::signature::{Signer, Verifier};
use p256::ecdsa::{Signature, SigningKey, VerifyingKey};
use p256::pkcs8::{DecodePrivateKey, DecodePublicKey};
use p256::{PublicKey, SecretKey};

use crate::omnilink::crypto::{sha256_hex, spki_der};
use crate::omnilink::{PeerRole, TransportError};

pub struct Identity {
    pub peer_id: String,
    pub role: PeerRole,
    signing_key: SigningKey,
    public_key: PublicKey,
    public_der: Vec<u8>,
    pub platform_signer_sha256: Vec<String>,
}

impl Identity {
    pub fn from_pkcs8_hex(
        peer_id: &str,
        role: PeerRole,
        private_key_pkcs8_hex: &str,
        platform_signer_sha256: Vec<String>,
    ) -> Result<Self, TransportError> {
        let der = hex::decode(private_key_pkcs8_hex)
            .map_err(|e| TransportError::Protocol(format!("bad PKCS#8 hex: {e}")))?;
        let secret = SecretKey::from_pkcs8_der(&der)
            .map_err(|e| TransportError::Protocol(format!("bad PKCS#8 key: {e}")))?;
        Ok(Self::from_secret(peer_id, role, secret, platform_signer_sha256))
    }

    pub fn generate(peer_id: &str, role: PeerRole) -> Self {
        let secret = SecretKey::random(&mut rand::rngs::OsRng);
        Self::from_secret(peer_id, role, secret, Vec::new())
    }

    fn from_secret(peer_id: &str, role: PeerRole, secret: SecretKey, platform_signer_sha256: Vec<String>) -> Self {
        let public_key = secret.public_key();
        let signing_key = SigningKey::from(&secret);
        let public_der = spki_der(&public_key);
        Self {
            peer_id: peer_id.to_string(),
            role,
            signing_key,
            public_key,
            public_der,
            platform_signer_sha256,
        }
    }

    pub fn public_key_hex(&self) -> String {
        hex::encode(&self.public_der)
    }

    pub fn public_key(&self) -> &PublicKey {
        &self.public_key
    }

    pub fn fingerprint(&self) -> String {
        sha256_hex(&self.public_der)
    }

    /// SHA256withECDSA equivalent: ECDSA over SHA-256, DER (ASN.1) encoded.
    pub fn sign(&self, data: &[u8]) -> Vec<u8> {
        let signature: Signature = self.signing_key.sign(data);
        signature.to_der().as_bytes().to_vec()
    }
}

pub fn verify_der(public_key_der: &[u8], data: &[u8], signature_der: &[u8]) -> bool {
    let Ok(public_key) = PublicKey::from_public_key_der(public_key_der) else {
        return false;
    };
    let verifying_key = VerifyingKey::from(&public_key);
    let Ok(signature) = Signature::from_der(signature_der) else {
        return false;
    };
    verifying_key.verify(data, &signature).is_ok()
}
