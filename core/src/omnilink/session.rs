//! Post-handshake encrypted session: 4-byte length, 8-byte sequence, AES-256-GCM
//! ciphertext, strictly monotonic per-direction sequence numbers.

use std::io::{Read, Write};
use std::net::TcpStream;

use crate::omnilink::codec;
use crate::omnilink::crypto;
use crate::omnilink::trust::{now_epoch_ms, PeerTrustRecord};
use crate::omnilink::{PeerRole, TransportError, TransportMessage};

const SEQUENCE_BYTES: usize = 8;

pub struct SecureSession {
    stream: TcpStream,
    pub session_id: String,
    pub remote_peer_id: String,
    pub remote_role: PeerRole,
    trust: PeerTrustRecord,
    tx_key: [u8; 32],
    rx_key: [u8; 32],
    tx_nonce_prefix: [u8; 4],
    rx_nonce_prefix: [u8; 4],
    tx_sequence: u64,
    rx_expected: u64,
    max_encrypted_frame_bytes: usize,
    tx_frames: u64,
    rx_frames: u64,
}

pub(crate) struct SessionKeys {
    pub session_id: String,
    pub tx_key: [u8; 32],
    pub rx_key: [u8; 32],
    pub tx_nonce_prefix: [u8; 4],
    pub rx_nonce_prefix: [u8; 4],
    pub max_encrypted_frame_bytes: usize,
}

impl SecureSession {
    pub(crate) fn new(
        stream: TcpStream,
        remote_peer_id: String,
        remote_role: PeerRole,
        trust: PeerTrustRecord,
        keys: SessionKeys,
    ) -> Self {
        Self {
            stream,
            session_id: keys.session_id,
            remote_peer_id,
            remote_role,
            trust,
            tx_key: keys.tx_key,
            rx_key: keys.rx_key,
            tx_nonce_prefix: keys.tx_nonce_prefix,
            rx_nonce_prefix: keys.rx_nonce_prefix,
            tx_sequence: 0,
            rx_expected: 1,
            max_encrypted_frame_bytes: keys.max_encrypted_frame_bytes,
            tx_frames: 0,
            rx_frames: 0,
        }
    }

    pub fn frames_sent(&self) -> u64 {
        self.tx_frames
    }

    pub fn frames_received(&self) -> u64 {
        self.rx_frames
    }

    pub fn send(&mut self, message: &TransportMessage) -> Result<(), TransportError> {
        if !self.trust.permits_outbound(&message.capability, now_epoch_ms()) {
            return Err(TransportError::Authorization(format!(
                "peer '{}' may not receive capability '{}'",
                self.remote_peer_id, message.capability
            )));
        }

        let plaintext = codec::encode(message)?;
        let sequence = self.tx_sequence + 1;
        if sequence == 0 {
            return Err(TransportError::Protocol("encrypted frame sequence exhausted".into()));
        }
        let aad = crypto::frame_aad(&self.session_id, "server-to-client", sequence);
        let ciphertext = crypto::encrypt(&self.tx_key, &self.tx_nonce_prefix, sequence, &aad, &plaintext)
            .map_err(TransportError::Authentication)?;

        let frame_length = SEQUENCE_BYTES + ciphertext.len();
        if frame_length > self.max_encrypted_frame_bytes {
            return Err(TransportError::FrameTooLarge(format!(
                "encrypted frame {frame_length} exceeds {} bytes",
                self.max_encrypted_frame_bytes
            )));
        }

        let mut frame = Vec::with_capacity(4 + frame_length);
        frame.extend_from_slice(&(frame_length as u32).to_be_bytes());
        frame.extend_from_slice(&sequence.to_be_bytes());
        frame.extend_from_slice(&ciphertext);
        self.stream.write_all(&frame)?;
        self.stream.flush()?;
        self.tx_sequence = sequence;
        self.tx_frames += 1;
        Ok(())
    }

    pub fn receive(&mut self) -> Result<TransportMessage, TransportError> {
        let mut length_bytes = [0u8; 4];
        if !read_exact_or_eof(&mut self.stream, &mut length_bytes)? {
            return Err(TransportError::Io(std::io::Error::new(
                std::io::ErrorKind::UnexpectedEof,
                "peer closed the session",
            )));
        }
        let frame_length = check_frame_length(u32::from_be_bytes(length_bytes) as usize, self.max_encrypted_frame_bytes)?;

        let mut sequence_bytes = [0u8; 8];
        read_exact_required(&mut self.stream, &mut sequence_bytes)?;
        let sequence = check_sequence(u64::from_be_bytes(sequence_bytes), self.rx_expected)?;

        let mut ciphertext = vec![0u8; frame_length - SEQUENCE_BYTES];
        read_exact_required(&mut self.stream, &mut ciphertext)?;

        let aad = crypto::frame_aad(&self.session_id, "client-to-server", sequence);
        let plaintext = crypto::decrypt(&self.rx_key, &self.rx_nonce_prefix, sequence, &aad, &ciphertext)
            .map_err(TransportError::Authentication)?;
        self.rx_expected += 1;
        self.rx_frames += 1;

        let message = codec::decode(&plaintext)?;
        if !self.trust.permits_inbound(&message.capability, now_epoch_ms()) {
            return Err(TransportError::Authorization(format!(
                "peer '{}' may not send capability '{}'",
                self.remote_peer_id, message.capability
            )));
        }
        Ok(message)
    }

    pub fn shutdown(&mut self) {
        let _ = self.stream.shutdown(std::net::Shutdown::Both);
    }
}

/// The frame-length rule, apart from the socket so it can be driven with hostile numbers: a length below the sequence
/// header is nonsense, and a length above the configured cap is the frame cap doing its job.
pub fn check_frame_length(frame_length: usize, max_encrypted_frame_bytes: usize) -> Result<usize, TransportError> {
    if frame_length < SEQUENCE_BYTES || frame_length > max_encrypted_frame_bytes {
        return Err(TransportError::FrameTooLarge(format!("invalid frame length {frame_length}")));
    }
    Ok(frame_length)
}

/// The monotonic sequence rule, apart from the socket. Strictly the next expected value: a repeat, a gap and a value
/// from the far future are all replays, and none of them may advance the counter.
pub fn check_sequence(sequence: u64, expected: u64) -> Result<u64, TransportError> {
    if sequence != expected {
        return Err(TransportError::Replay(format!(
            "expected sequence {expected} but received {sequence}"
        )));
    }
    Ok(sequence)
}

fn read_exact_required(stream: &mut TcpStream, buffer: &mut [u8]) -> Result<(), TransportError> {
    stream.read_exact(buffer).map_err(TransportError::Io)
}

/// Returns Ok(false) when the peer closed cleanly before the first byte.
fn read_exact_or_eof(stream: &mut TcpStream, buffer: &mut [u8]) -> Result<bool, TransportError> {
    let mut filled = 0;
    while filled < buffer.len() {
        match stream.read(&mut buffer[filled..]) {
            Ok(0) => {
                if filled == 0 {
                    return Ok(false);
                }
                return Err(TransportError::Io(std::io::Error::new(
                    std::io::ErrorKind::UnexpectedEof,
                    "peer closed mid-frame",
                )));
            }
            Ok(n) => filled += n,
            Err(e) if e.kind() == std::io::ErrorKind::Interrupted => continue,
            Err(e) => return Err(TransportError::Io(e)),
        }
    }
    Ok(true)
}

/// The two directions of a session, split so one thread can read while another writes.
///
/// The socket is cloned and each half keeps only its own direction's key, nonce prefix and sequence, so neither half
/// can read or write the other's traffic. The trust record is copied into both because both need it: a refusal on the
/// way out and a refusal on the way in are different decisions and each side makes its own.
pub struct SessionReader {
    stream: TcpStream,
    pub session_id: String,
    pub remote_peer_id: String,
    trust: PeerTrustRecord,
    rx_key: [u8; 32],
    rx_nonce_prefix: [u8; 4],
    rx_expected: u64,
    rx_frames: u64,
    max_encrypted_frame_bytes: usize,
}

pub struct SessionWriter {
    stream: TcpStream,
    pub session_id: String,
    pub remote_peer_id: String,
    trust: PeerTrustRecord,
    tx_key: [u8; 32],
    tx_nonce_prefix: [u8; 4],
    tx_sequence: u64,
    tx_frames: u64,
    max_encrypted_frame_bytes: usize,
}

impl SecureSession {
    /// Splits the session into a reader and a writer. Both keep working on the same socket; the split is about which
    /// thread owns which direction, not about two connections.
    pub fn into_halves(self) -> (SessionReader, SessionWriter) {
        let cloned = match self.stream.try_clone() {
            Ok(stream) => stream,
            Err(error) => {
                // A socket that cannot be cloned is still a working session; it just cannot be split. The caller gets
                // the error rather than a session that silently behaves like a single-threaded one.
                panic!("the session socket could not be cloned for the reader half: {error}");
            }
        };
        let reader = SessionReader {
            stream: cloned,
            session_id: self.session_id.clone(),
            remote_peer_id: self.remote_peer_id.clone(),
            trust: self.trust.clone(),
            rx_key: self.rx_key,
            rx_nonce_prefix: self.rx_nonce_prefix,
            rx_expected: self.rx_expected,
            rx_frames: self.rx_frames,
            max_encrypted_frame_bytes: self.max_encrypted_frame_bytes,
        };
        let writer = SessionWriter {
            stream: self.stream,
            session_id: self.session_id,
            remote_peer_id: self.remote_peer_id,
            trust: self.trust,
            tx_key: self.tx_key,
            tx_nonce_prefix: self.tx_nonce_prefix,
            tx_sequence: self.tx_sequence,
            tx_frames: self.tx_frames,
            max_encrypted_frame_bytes: self.max_encrypted_frame_bytes,
        };
        (reader, writer)
    }
}

impl SessionWriter {
    pub fn frames_sent(&self) -> u64 {
        self.tx_frames
    }

    pub fn send(&mut self, message: &TransportMessage) -> Result<(), TransportError> {
        if !self.trust.permits_outbound(&message.capability, now_epoch_ms()) {
            return Err(TransportError::Authorization(format!(
                "peer '{}' may not receive capability '{}'",
                self.remote_peer_id, message.capability
            )));
        }

        let plaintext = codec::encode(message)?;
        let sequence = self.tx_sequence + 1;
        if sequence == 0 {
            return Err(TransportError::Protocol("encrypted frame sequence exhausted".into()));
        }
        let aad = crypto::frame_aad(&self.session_id, "server-to-client", sequence);
        let ciphertext = crypto::encrypt(&self.tx_key, &self.tx_nonce_prefix, sequence, &aad, &plaintext)
            .map_err(TransportError::Authentication)?;

        let frame_length = SEQUENCE_BYTES + ciphertext.len();
        if frame_length > self.max_encrypted_frame_bytes {
            return Err(TransportError::FrameTooLarge(format!(
                "encrypted frame {frame_length} exceeds {} bytes",
                self.max_encrypted_frame_bytes
            )));
        }

        let mut frame = Vec::with_capacity(4 + frame_length);
        frame.extend_from_slice(&(frame_length as u32).to_be_bytes());
        frame.extend_from_slice(&sequence.to_be_bytes());
        frame.extend_from_slice(&ciphertext);
        self.stream.write_all(&frame)?;
        self.stream.flush()?;
        self.tx_sequence = sequence;
        self.tx_frames += 1;
        Ok(())
    }

    pub fn shutdown(&mut self) {
        let _ = self.stream.shutdown(std::net::Shutdown::Both);
    }
}

impl SessionReader {
    pub fn frames_received(&self) -> u64 {
        self.rx_frames
    }

    pub fn receive(&mut self) -> Result<TransportMessage, TransportError> {
        let mut length_bytes = [0u8; 4];
        if !read_exact_or_eof(&mut self.stream, &mut length_bytes)? {
            return Err(TransportError::Io(std::io::Error::new(
                std::io::ErrorKind::UnexpectedEof,
                "peer closed the session",
            )));
        }
        let frame_length = u32::from_be_bytes(length_bytes) as usize;
        if frame_length < SEQUENCE_BYTES || frame_length > self.max_encrypted_frame_bytes {
            return Err(TransportError::FrameTooLarge(format!("invalid frame length {frame_length}")));
        }

        let mut sequence_bytes = [0u8; 8];
        read_exact_required(&mut self.stream, &mut sequence_bytes)?;
        let sequence = u64::from_be_bytes(sequence_bytes);
        if sequence != self.rx_expected {
            return Err(TransportError::Replay(format!(
                "expected sequence {} but received {sequence}",
                self.rx_expected
            )));
        }

        let mut ciphertext = vec![0u8; frame_length - SEQUENCE_BYTES];
        read_exact_required(&mut self.stream, &mut ciphertext)?;

        let aad = crypto::frame_aad(&self.session_id, "client-to-server", sequence);
        let plaintext = crypto::decrypt(&self.rx_key, &self.rx_nonce_prefix, sequence, &aad, &ciphertext)
            .map_err(TransportError::Authentication)?;
        self.rx_expected += 1;
        self.rx_frames += 1;

        let message = codec::decode(&plaintext)?;
        if !self.trust.permits_inbound(&message.capability, now_epoch_ms()) {
            return Err(TransportError::Authorization(format!(
                "peer '{}' may not send capability '{}'",
                self.remote_peer_id, message.capability
            )));
        }
        Ok(message)
    }
}

#[cfg(test)]
mod tests {
    //! The encrypted session over a real socket, driven with bytes a peer chooses.
    //!
    //! The rules inside `receive` are fuzzed as functions elsewhere; this is the socket underneath them - truncated
    //! frames, a length that lies, a frame at the wrong position, a tag that is not the tag. The invariant is that
    //! `receive` returns an error rather than panicking, and that a frame which fails does not advance the counter.
    //!
    //! A positive control is here too, on purpose: a session that refused every frame would pass every hostile case in
    //! this file, so one test proves a correctly sealed frame opens and is decoded.

    use super::*;
    use crate::omnilink::trust::{PeerTrustRecord, TransportTrustLevel};
    use crate::omnilink::{TransportMessage, TransportMessageType};
    use std::io::Write;
    use std::net::{Shutdown, TcpListener, TcpStream};

    const MAX_FRAME: usize = 4 * 1024 * 1024;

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

    fn trust() -> PeerTrustRecord {
        PeerTrustRecord {
            peer_id: "fuzz-peer".to_string(),
            public_key_sha256: "00".repeat(32),
            trust_level: TransportTrustLevel::Core,
            inbound_capabilities: vec!["*".to_string()],
            outbound_capabilities: vec!["*".to_string()],
            expected_platform_signer_sha256: vec![],
            expires_at_epoch_ms: None,
            notes: None,
        }
    }

    fn keys() -> SessionKeys {
        SessionKeys {
            session_id: "fuzz-session".to_string(),
            tx_key: [1u8; 32],
            rx_key: [2u8; 32],
            tx_nonce_prefix: [3u8; 4],
            rx_nonce_prefix: [4u8; 4],
            max_encrypted_frame_bytes: MAX_FRAME,
        }
    }

    /// A session on one end of a loopback connection, and the peer's end of it.
    fn pair() -> (SecureSession, TcpStream) {
        let listener = TcpListener::bind("127.0.0.1:0").expect("a loopback listener");
        let address = listener.local_addr().expect("its address");
        let client = TcpStream::connect(address).expect("a loopback connection");
        let (server, _) = listener.accept().expect("the accepted end");
        // A read timeout so a case that would otherwise wait forever ends in an error instead of a hung test.
        server.set_read_timeout(Some(std::time::Duration::from_millis(2_000))).ok();
        let session = SecureSession::new(server, "fuzz-peer".to_string(), PeerRole::Android, trust(), keys());
        (session, client)
    }

    /// The peer writes these bytes, hangs up, and the session has to come back with an error.
    fn refused(bytes: Vec<u8>, what: &str) -> TransportError {
        let (mut session, mut client) = pair();
        let _ = client.write_all(&bytes);
        let _ = client.flush();
        let _ = client.shutdown(Shutdown::Write);
        match session.receive() {
            Ok(message) => panic!("{what}: a hostile frame was accepted as {}", message.capability),
            Err(error) => error,
        }
    }

    #[test]
    fn a_correctly_sealed_frame_opens_and_decodes() {
        // The control: without this, every refusal below could be a session that refuses everything.
        let (mut session, mut client) = pair();
        let message = TransportMessage {
            msg_type: TransportMessageType::Request,
            capability: "desktop.status".to_string(),
            correlation_id: Some("fuzz-1".to_string()),
            metadata: vec![],
            payload: b"hello".to_vec(),
        };
        let plaintext = codec::encode(&message).expect("a message encodes");
        let aad = crypto::frame_aad("fuzz-session", "client-to-server", 1);
        let ciphertext = crypto::encrypt(&[2u8; 32], &[4u8; 4], 1, &aad, &plaintext).expect("it seals");
        let mut frame = ((SEQUENCE_BYTES + ciphertext.len()) as u32).to_be_bytes().to_vec();
        frame.extend_from_slice(&1u64.to_be_bytes());
        frame.extend_from_slice(&ciphertext);
        client.write_all(&frame).expect("the frame goes out");
        client.flush().ok();

        let received = session.receive().expect("a correctly sealed frame opens");
        assert_eq!(received.capability, "desktop.status");
        assert_eq!(received.payload, b"hello");
        assert_eq!(session.frames_received(), 1);
    }

    #[test]
    fn random_bytes_on_the_wire_never_panic_the_session() {
        let mut rng = Rng(0x5EED_1234_ABCD_000E);
        for case in 0..300 {
            let bytes: Vec<u8> = (0..rng.below(600)).map(|_| rng.byte()).collect();
            refused(bytes, &format!("random bytes, case {case}"));
        }
    }

    #[test]
    fn a_length_that_lies_is_refused_before_anything_is_allocated() {
        // 4 GiB, one byte over the cap, and a length that is only the sequence header with no ciphertext behind it.
        let error = refused(u32::MAX.to_be_bytes().to_vec(), "a 4 GiB frame");
        assert!(matches!(error, TransportError::FrameTooLarge(_)), "{error:?}");
        let over = ((MAX_FRAME + 1) as u32).to_be_bytes().to_vec();
        let error = refused(over, "a frame one byte over the cap");
        assert!(matches!(error, TransportError::FrameTooLarge(_)), "{error:?}");
        let zero = 0u32.to_be_bytes().to_vec();
        let error = refused(zero, "a zero-length frame");
        assert!(matches!(error, TransportError::FrameTooLarge(_)), "{error:?}");
        // The header alone is the smallest length the rule allows, and it still has no ciphertext to open.
        let mut header_only = (SEQUENCE_BYTES as u32).to_be_bytes().to_vec();
        header_only.extend_from_slice(&1u64.to_be_bytes());
        let error = refused(header_only, "a header with no ciphertext");
        assert!(matches!(error, TransportError::Authentication(_)), "{error:?}");
    }

    #[test]
    fn a_frame_at_the_wrong_position_is_a_replay_and_does_not_advance_the_counter() {
        for sequence in [0u64, 2, u64::MAX] {
            let mut frame = (32u32).to_be_bytes().to_vec();
            frame.extend_from_slice(&sequence.to_be_bytes());
            let (mut session, mut client) = pair();
            client.write_all(&frame).expect("the frame goes out");
            client.flush().ok();
            let error = session.receive().expect_err("a frame out of order is refused");
            assert!(matches!(error, TransportError::Replay(_)), "{error:?}");
            assert_eq!(session.frames_received(), 0, "a refused frame counted as received");
        }
    }

    #[test]
    fn a_frame_with_the_right_shape_and_the_wrong_tag_is_refused() {
        // The length and the position are right; the ciphertext is not what the key seals.
        let mut frame = (32u32).to_be_bytes().to_vec();
        frame.extend_from_slice(&1u64.to_be_bytes());
        frame.extend_from_slice(&[0u8; 24]);
        let error = refused(frame, "a frame with a wrong tag");
        assert!(matches!(error, TransportError::Authentication(_)), "{error:?}");
    }

    #[test]
    fn a_frame_cut_short_ends_in_an_error_at_every_offset() {
        // The same frame truncated at every point a peer could hang up: a length with no body, a sequence with no
        // ciphertext, half a tag. Each has to end in an error rather than a wait or a panic.
        let mut whole = (32u32).to_be_bytes().to_vec();
        whole.extend_from_slice(&1u64.to_be_bytes());
        whole.extend_from_slice(&[7u8; 24]);
        for cut in 0..whole.len() {
            let (mut session, mut client) = pair();
            client.write_all(&whole[..cut]).ok();
            client.flush().ok();
            client.shutdown(Shutdown::Write).ok();
            assert!(session.receive().is_err(), "a frame cut at {cut} bytes was accepted");
        }
    }
}
