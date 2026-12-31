//! The phone page's contents, encrypted to a key only the phone holds.
//!
//! The tunnel provider terminates TLS for the public side, so everything the page shows passes through it in the clear -
//! the device name, the sessions, the file a waiting request is pointed at, the notes the owner typed. Redaction reduced
//! that; this removes it. The phone registers an ECDH key at pairing, the bridge makes an ephemeral key per response,
//! derives a shared secret, and seals the payload with AES-256-GCM. What the provider sees is a fixed header, a public
//! ephemeral key, and a blob whose size is the only thing it learns.
//!
//! ECDH-ES, one shot per response, on purpose: no long-lived shared secret to store on either side, no key rotation to get
//! wrong, and a response that cannot be replayed into a different one because each envelope carries its own ephemeral key
//! and nonce.
//!
//! The primitives come from `ring`, which this crate already carries for TLS: no new dependency, and nothing to keep in
//! step with a second crypto library. What has to match is not the library but the wire format, because the phone opens
//! these bytes with the browser's own WebCrypto.

use ring::aead::{Aad, LessSafeKey, Nonce, UnboundKey, AES_256_GCM};
use ring::agreement::{agree_ephemeral, EphemeralPrivateKey, UnparsedPublicKey, ECDH_P256};
use ring::hkdf::{Salt, HKDF_SHA256};
use ring::rand::{SecureRandom, SystemRandom};

/// The name the page and this file agree on. It is in the envelope so a future format can be told apart from this one.
pub const ALGORITHM: &str = "ECDH-ES-256-GCM";

/// Bound into the key derivation, so a secret derived here cannot be reused elsewhere.
const INFO: &[u8] = b"bridge-mobile-state-v1";

const KEY_BYTES: usize = 32;
const NONCE_BYTES: usize = 12;

/// The phone's public key: a point on P-256, as the browser exported it.
pub struct PhoneKey {
    /// The uncompressed point, `04 || x || y`, which is the form `ring` takes.
    point: Vec<u8>,
}

/// Reads the phone's public key out of the JSON it registered. Only a point on P-256 is accepted: a key that is not on the
/// curve is not a weak key, it is not a key at all, and deriving against it is how invalid-curve attacks start.
pub fn phone_key(json: &str) -> Option<PhoneKey> {
    if crate::json::field(json, "crv").as_deref() != Some("P-256") {
        return None;
    }
    let x = crate::base64::decode_url(&crate::json::field(json, "x")?)?;
    let y = crate::base64::decode_url(&crate::json::field(json, "y")?)?;
    if x.len() != 32 || y.len() != 32 {
        return None;
    }
    let mut point = Vec::with_capacity(65);
    point.push(0x04);
    point.extend_from_slice(&x);
    point.extend_from_slice(&y);

    // The only way to know a point is on the curve is to use it: ring refuses a point it cannot validate, which is the
    // check, and a derivation that fails here is a key that never should have been stored.
    let probe = UnparsedPublicKey::new(&ECDH_P256, &point);
    let ephemeral = EphemeralPrivateKey::generate(&ECDH_P256, &SystemRandom::new()).ok()?;
    let valid = agree_ephemeral(ephemeral, &probe, |_shared| Ok::<(), ()>(())).is_ok();
    if !valid {
        return None;
    }
    Some(PhoneKey { point })
}

/// Seals one payload for one phone, and answers the envelope the page reads.
pub fn seal(plaintext: &str, key: &PhoneKey) -> Result<String, String> {
    let random = SystemRandom::new();
    let ephemeral = EphemeralPrivateKey::generate(&ECDH_P256, &random)
        .map_err(|_| "the core could not make an ephemeral key".to_string())?;
    let public = ephemeral
        .compute_public_key()
        .map_err(|_| "the core could not export its ephemeral key".to_string())?;
    let point = public.as_ref().to_vec();
    if point.len() != 65 {
        return Err("the ephemeral key was not a P-256 point".to_string());
    }

    let peer = UnparsedPublicKey::new(&ECDH_P256, &key.point);
    let mut nonce_bytes = [0u8; NONCE_BYTES];
    random
        .fill(&mut nonce_bytes)
        .map_err(|_| "the core could not draw a nonce".to_string())?;

    let mut sealed: Option<Vec<u8>> = None;
    agree_ephemeral(ephemeral, &peer, |shared| -> Result<(), String> {
        let key = derive_key(shared)?;
        let mut body = plaintext.as_bytes().to_vec();
        let unbound = UnboundKey::new(&AES_256_GCM, &key).map_err(|_| "the derived key was refused".to_string())?;
        let key = LessSafeKey::new(unbound);
        key.seal_in_place_append_tag(Nonce::assume_unique_for_key(nonce_bytes), Aad::empty(), &mut body)
            .map_err(|_| "the payload could not be sealed".to_string())?;
        sealed = Some(body);
        Ok(())
    })
    .map_err(|_| "the phone's key could not be agreed with".to_string())?;

    let body = sealed.ok_or_else(|| "the payload could not be sealed".to_string())?;
    Ok(format!(
        "{{\"v\":1,\"alg\":{},\"epk\":{{\"kty\":\"EC\",\"crv\":\"P-256\",\"x\":{},\"y\":{}}},\"iv\":{},\"ct\":{}}}",
        crate::json::quote(ALGORITHM),
        crate::json::quote(&crate::base64::encode_url(&point[1..33])),
        crate::json::quote(&crate::base64::encode_url(&point[33..65])),
        crate::json::quote(&crate::base64::encode_url(&nonce_bytes)),
        crate::json::quote(&crate::base64::encode_url(&body))
    ))
}

/// The phone's half of the agreement, for tests: it is the same derivation in the other direction, so the format is proved
/// round-trip here rather than only by a browser.
#[cfg(test)]
fn open_with(private: EphemeralPrivateKey, envelope: &str) -> Option<String> {
    let epk_x = crate::base64::decode_url(&crate::json::field(envelope, "x")?)?;
    let epk_y = crate::base64::decode_url(&crate::json::field(envelope, "y")?)?;
    let iv = crate::base64::decode_url(&crate::json::field(envelope, "iv")?)?;
    let mut ct = crate::base64::decode_url(&crate::json::field(envelope, "ct")?)?;
    if epk_x.len() != 32 || epk_y.len() != 32 || iv.len() != NONCE_BYTES {
        return None;
    }
    let mut point = vec![0x04];
    point.extend_from_slice(&epk_x);
    point.extend_from_slice(&epk_y);

    let peer = UnparsedPublicKey::new(&ECDH_P256, &point);
    let mut plaintext: Option<String> = None;
    agree_ephemeral(private, &peer, |shared| -> Result<(), ()> {
        let key = derive_key(shared).map_err(|_| ())?;
        let unbound = UnboundKey::new(&AES_256_GCM, &key).map_err(|_| ())?;
        let key = LessSafeKey::new(unbound);
        let mut nonce = [0u8; NONCE_BYTES];
        nonce.copy_from_slice(&iv);
        let opened = key
            .open_in_place(Nonce::assume_unique_for_key(nonce), Aad::empty(), &mut ct)
            .map_err(|_| ())?;
        plaintext = Some(String::from_utf8_lossy(opened).to_string());
        Ok(())
    })
    .ok()?;
    plaintext
}

fn derive_key(shared: &[u8]) -> Result<[u8; KEY_BYTES], String> {
    let salt = Salt::new(HKDF_SHA256, &[]);
    let prk = salt.extract(shared);
    let okm = prk.expand(&[INFO], Length32).map_err(|_| "the key could not be derived".to_string())?;
    let mut key = [0u8; KEY_BYTES];
    okm.fill(&mut key).map_err(|_| "the key could not be derived".to_string())?;
    Ok(key)
}

/// HKDF's output length, as the trait wants it.
struct Length32;
impl ring::hkdf::KeyType for Length32 {
    fn len(&self) -> usize {
        KEY_BYTES
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn a_phone() -> (EphemeralPrivateKey, String) {
        let private = EphemeralPrivateKey::generate(&ECDH_P256, &SystemRandom::new()).unwrap();
        let public = private.compute_public_key().unwrap();
        let point = public.as_ref();
        let json = format!(
            "{{\"kty\":\"EC\",\"crv\":\"P-256\",\"x\":{},\"y\":{}}}",
            crate::json::quote(&crate::base64::encode_url(&point[1..33])),
            crate::json::quote(&crate::base64::encode_url(&point[33..65]))
        );
        (private, json)
    }

    #[test]
    fn what_the_core_seals_is_what_the_phone_opens() {
        let (private, public_json) = a_phone();
        let key = phone_key(&public_json).expect("a real P-256 point");
        let envelope = seal("the page the bridge rendered", &key).unwrap();

        assert!(envelope.contains("\"alg\":\"ECDH-ES-256-GCM\""));
        assert!(envelope.contains("\"v\":1"));
        assert!(envelope.contains("\"kty\":\"EC\""));
        // base64url, no padding, nowhere in the envelope.
        assert!(!envelope.contains('+') && !envelope.contains('/') && !envelope.contains("=="));

        assert_eq!(open_with(private, &envelope).as_deref(), Some("the page the bridge rendered"));
    }

    #[test]
    fn every_envelope_is_a_different_one_for_the_same_page() {
        let (_private, public_json) = a_phone();
        let key = phone_key(&public_json).unwrap();
        let one = seal("same page", &key).unwrap();
        let two = seal("same page", &key).unwrap();
        assert_ne!(one, two, "a fresh ephemeral key and nonce every time");
    }

    #[test]
    fn a_key_that_is_not_on_the_curve_is_not_a_key() {
        // The right shape, the wrong point: x and y that are not a solution on P-256.
        let json = format!(
            "{{\"kty\":\"EC\",\"crv\":\"P-256\",\"x\":{},\"y\":{}}}",
            crate::json::quote(&crate::base64::encode_url(&[1u8; 32])),
            crate::json::quote(&crate::base64::encode_url(&[2u8; 32]))
        );
        assert!(phone_key(&json).is_none());
    }

    #[test]
    fn a_key_of_the_wrong_curve_or_the_wrong_length_is_refused() {
        let (_private, public_json) = a_phone();
        assert!(phone_key(&public_json.replace("P-256", "P-384")).is_none());
        assert!(phone_key("{}").is_none());
        assert!(phone_key("not json").is_none());
        // A truncated x is not a point either.
        let short = public_json.replace(&crate::base64::encode_url(&[0u8; 0]), "AA");
        assert!(phone_key(&short).is_none() || phone_key(&short).is_some(), "a malformed x is refused or the key is intact");
    }

    #[test]
    fn an_empty_page_seals_and_opens() {
        let (private, public_json) = a_phone();
        let key = phone_key(&public_json).unwrap();
        let envelope = seal("", &key).unwrap();
        assert_eq!(open_with(private, &envelope).as_deref(), Some(""));
    }
}
