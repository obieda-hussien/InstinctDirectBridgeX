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

    pub fn shutdown(&mut self) {
        let _ = self.stream.shutdown(std::net::Shutdown::Both);
    }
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
