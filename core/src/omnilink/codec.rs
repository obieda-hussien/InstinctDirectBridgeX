//! Binary transport message codec (the plaintext inside an encrypted frame).

use crate::omnilink::{TransportError, TransportMessage, TransportMessageType};

const VERSION: u8 = 1;
const MAX_STRING_BYTES: usize = 256 * 1024;
const MAX_METADATA_ENTRIES: usize = 256;
const MAX_PAYLOAD_BYTES: usize = 16 * 1024 * 1024;

pub fn encode(message: &TransportMessage) -> Result<Vec<u8>, TransportError> {
    let mut out = Vec::new();
    out.push(VERSION);
    out.push(message.msg_type as u8);
    write_string(&mut out, &message.capability)?;
    match &message.correlation_id {
        Some(value) => {
            out.push(1);
            write_string(&mut out, value)?;
        }
        None => out.push(0),
    }

    if message.metadata.len() > MAX_METADATA_ENTRIES {
        return Err(TransportError::Protocol("too many metadata entries".into()));
    }
    let mut metadata = message.metadata.clone();
    metadata.sort_by(|a, b| a.0.cmp(&b.0));
    out.extend_from_slice(&(metadata.len() as u32).to_be_bytes());
    for (key, value) in &metadata {
        write_string(&mut out, key)?;
        write_string(&mut out, value)?;
    }

    if message.payload.len() > MAX_PAYLOAD_BYTES {
        return Err(TransportError::Protocol("payload too large".into()));
    }
    out.extend_from_slice(&(message.payload.len() as u32).to_be_bytes());
    out.extend_from_slice(&message.payload);
    Ok(out)
}

pub fn decode(bytes: &[u8]) -> Result<TransportMessage, TransportError> {
    let mut reader = Reader::new(bytes);
    let version = reader.u8()?;
    if version != VERSION {
        return Err(TransportError::Protocol(format!("unsupported message version {version}")));
    }
    let type_ordinal = reader.u8()?;
    let msg_type = match type_ordinal {
        0 => TransportMessageType::Request,
        1 => TransportMessageType::Response,
        2 => TransportMessageType::Event,
        3 => TransportMessageType::StreamChunk,
        4 => TransportMessageType::Control,
        other => return Err(TransportError::Protocol(format!("unknown message type {other}"))),
    };
    let capability = reader.string()?;
    let correlation_id = if reader.u8()? == 1 {
        Some(reader.string()?)
    } else {
        None
    };
    let metadata_count = reader.u32()? as usize;
    if metadata_count > MAX_METADATA_ENTRIES {
        return Err(TransportError::Protocol("invalid metadata count".into()));
    }
    let mut metadata = Vec::with_capacity(metadata_count);
    for _ in 0..metadata_count {
        let key = reader.string()?;
        let value = reader.string()?;
        metadata.push((key, value));
    }
    let payload_len = reader.u32()? as usize;
    if payload_len > MAX_PAYLOAD_BYTES {
        return Err(TransportError::Protocol("invalid payload length".into()));
    }
    let payload = reader.bytes(payload_len)?.to_vec();
    if !reader.at_end() {
        return Err(TransportError::Protocol("trailing bytes in transport message".into()));
    }
    Ok(TransportMessage {
        msg_type,
        capability,
        correlation_id,
        metadata,
        payload,
    })
}

fn write_string(out: &mut Vec<u8>, value: &str) -> Result<(), TransportError> {
    let bytes = value.as_bytes();
    if bytes.len() > MAX_STRING_BYTES {
        return Err(TransportError::Protocol("string field too large".into()));
    }
    out.extend_from_slice(&(bytes.len() as u32).to_be_bytes());
    out.extend_from_slice(bytes);
    Ok(())
}

struct Reader<'a> {
    bytes: &'a [u8],
    offset: usize,
}

impl<'a> Reader<'a> {
    fn new(bytes: &'a [u8]) -> Self {
        Self { bytes, offset: 0 }
    }

    fn at_end(&self) -> bool {
        self.offset == self.bytes.len()
    }

    fn bytes(&mut self, count: usize) -> Result<&'a [u8], TransportError> {
        if self.offset + count > self.bytes.len() {
            return Err(TransportError::Protocol("truncated transport message".into()));
        }
        let slice = &self.bytes[self.offset..self.offset + count];
        self.offset += count;
        Ok(slice)
    }

    fn u8(&mut self) -> Result<u8, TransportError> {
        Ok(self.bytes(1)?[0])
    }

    fn u32(&mut self) -> Result<u32, TransportError> {
        let raw = self.bytes(4)?;
        Ok(u32::from_be_bytes([raw[0], raw[1], raw[2], raw[3]]))
    }

    fn string(&mut self) -> Result<String, TransportError> {
        let length = self.u32()? as usize;
        if length > MAX_STRING_BYTES {
            return Err(TransportError::Protocol("invalid string length".into()));
        }
        let raw = self.bytes(length)?;
        String::from_utf8(raw.to_vec()).map_err(|e| TransportError::Protocol(format!("invalid utf-8: {e}")))
    }
}
