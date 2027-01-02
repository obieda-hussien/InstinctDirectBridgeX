//! More than one thing at a time over one session.
//!
//! The session has exactly one reader. Everything that multiplexes rides on that: responses are matched to the request
//! that is waiting for them by correlation id, incoming requests go to the application through a bounded queue, events
//! and stream chunks go to whoever is listening for them, and the transport's own ping is answered here rather than by
//! the application.
//!
//! The rules are the SDK's, because a client built on them is what will talk to this:
//!
//! - A RESPONSE whose correlation id nobody is waiting for is an event, not an error. A late answer is not a protocol
//!   violation, and dropping it silently would hide a real bug on the other side.
//! - An incoming REQUEST that finds the queue full closes the connection rather than blocking the reader. A reader that
//!   waits on a slow consumer also stops delivering responses and pings, which turns one slow handler into a dead
//!   session.
//! - `_transport.ping` is answered with `_transport.pong` and the same correlation id, here, so a peer can measure the
//!   link without the application being involved.
//!
//! Nothing in this file makes a trust decision: it carries traffic that the session has already authorised in both
//! directions, and it asks the session for nothing else.

use std::collections::HashMap;
use std::sync::atomic::{AtomicBool, AtomicU64, Ordering};
use std::sync::mpsc::{sync_channel, Receiver, RecvTimeoutError, SyncSender, TrySendError};
use std::sync::{Arc, Mutex};
use std::time::{Duration, Instant};

use crate::omnilink::session::{SecureSession, SessionReader, SessionWriter};
use crate::omnilink::{TransportError, TransportMessage, TransportMessageType, TRANSPORT_PING, TRANSPORT_PONG};

/// The half every caller shares: it writes, and it remembers what is waiting for an answer.
struct Shared {
    writer: Mutex<SessionWriter>,
    pending: Mutex<HashMap<String, SyncSender<TransportMessage>>>,
    closed: AtomicBool,
    rx_frames: AtomicU64,
    session_id: String,
    remote_peer_id: String,
}

/// A live multiplexed connection. Dropping it closes the session.
///
/// The two receivers are handed back from `start` rather than kept here, because a receiver belongs to one consumer
/// and this type is shared by many: putting them in here would make the whole connection unsendable, which is exactly
/// the thing a multiplexer exists to avoid.
pub struct Multiplexed {
    shared: Arc<Shared>,
}

impl Multiplexed {
    /// Takes a finished handshake and starts the reader. `request_queue` is how many incoming requests may wait before
    /// the connection is treated as overloaded.
    pub fn start(
        session: SecureSession,
        request_queue: usize,
    ) -> (Arc<Multiplexed>, Receiver<TransportMessage>, Receiver<TransportMessage>) {
        let (reader_half, writer_half) = session.into_halves();
        let shared = Arc::new(Shared {
            session_id: writer_half.session_id.clone(),
            remote_peer_id: writer_half.remote_peer_id.clone(),
            writer: Mutex::new(writer_half),
            pending: Mutex::new(HashMap::new()),
            closed: AtomicBool::new(false),
            rx_frames: AtomicU64::new(0),
        });
        let (request_tx, incoming) = sync_channel(request_queue.max(1));
        let (event_tx, events) = sync_channel(256);
        let reader_shared = Arc::clone(&shared);
        let _reader = std::thread::spawn(move || read_loop(reader_half, reader_shared, request_tx, event_tx));
        (Arc::new(Self { shared }), incoming, events)
    }

    pub fn session_id(&self) -> &str {
        &self.shared.session_id
    }

    pub fn remote_peer_id(&self) -> &str {
        &self.shared.remote_peer_id
    }

    pub fn is_open(&self) -> bool {
        !self.shared.closed.load(Ordering::SeqCst)
    }

    pub fn frames_received(&self) -> u64 {
        self.shared.rx_frames.load(Ordering::SeqCst)
    }

    pub fn frames_sent(&self) -> u64 {
        self.shared.writer.lock().map(|writer| writer.frames_sent()).unwrap_or(0)
    }

    /// Sends a message. Every caller can do this at once; the lock is held only for the write itself.
    pub fn send(&self, message: &TransportMessage) -> Result<(), TransportError> {
        if !self.is_open() {
            return Err(TransportError::Io(std::io::Error::new(
                std::io::ErrorKind::NotConnected,
                "the connection is closed",
            )));
        }
        let mut writer = self
            .shared
            .writer
            .lock()
            .map_err(|_| TransportError::Protocol("the writer lock was poisoned".into()))?;
        writer.send(message)
    }

    /// Asks the peer something and waits for the answer. Two of these can be in flight at once: that is the point.
    pub fn request(
        &self,
        capability: &str,
        correlation_id: &str,
        payload: Vec<u8>,
        metadata: Vec<(String, String)>,
        timeout: Duration,
    ) -> Result<TransportMessage, TransportError> {
        let (tx, rx) = sync_channel(1);
        {
            let mut pending = self
                .shared
                .pending
                .lock()
                .map_err(|_| TransportError::Protocol("the pending map was poisoned".into()))?;
            if pending.contains_key(correlation_id) {
                return Err(TransportError::Protocol(format!(
                    "correlation id '{correlation_id}' is already waiting for an answer"
                )));
            }
            pending.insert(correlation_id.to_string(), tx);
        }
        let message = TransportMessage {
            msg_type: TransportMessageType::Request,
            capability: capability.to_string(),
            correlation_id: Some(correlation_id.to_string()),
            metadata,
            payload,
        };
        if let Err(error) = self.send(&message) {
            self.forget(correlation_id);
            return Err(error);
        }
        match rx.recv_timeout(timeout) {
            Ok(answer) => Ok(answer),
            Err(RecvTimeoutError::Timeout) => {
                self.forget(correlation_id);
                Err(TransportError::Protocol(format!(
                    "no answer to '{correlation_id}' within {} ms",
                    timeout.as_millis()
                )))
            }
            Err(RecvTimeoutError::Disconnected) => {
                self.forget(correlation_id);
                Err(TransportError::Io(std::io::Error::new(
                    std::io::ErrorKind::NotConnected,
                    "the connection closed while an answer was awaited",
                )))
            }
        }
    }

    /// Answers a request the peer sent.
    pub fn respond(&self, request: &TransportMessage, payload: Vec<u8>, metadata: Vec<(String, String)>) -> Result<(), TransportError> {
        let correlation_id = request.correlation_id.clone().ok_or_else(|| {
            TransportError::Protocol("a request without a correlation id cannot be answered".into())
        })?;
        self.send(&TransportMessage {
            msg_type: TransportMessageType::Response,
            capability: request.capability.clone(),
            correlation_id: Some(correlation_id),
            metadata,
            payload,
        })
    }

    pub fn emit_event(&self, capability: &str, payload: Vec<u8>, metadata: Vec<(String, String)>) -> Result<(), TransportError> {
        self.send(&TransportMessage {
            msg_type: TransportMessageType::Event,
            capability: capability.to_string(),
            correlation_id: None,
            metadata,
            payload,
        })
    }

    /// Measures the link. The answer is handled by the reader, so this is also the cheapest proof that the reader is
    /// alive and not stuck behind a slow consumer.
    pub fn ping(&self, timeout: Duration) -> Result<u64, TransportError> {
        let correlation_id = format!("ping-{}", next_ping_id());
        let started = Instant::now();
        let (tx, rx) = sync_channel(1);
        {
            let mut pending = self
                .shared
                .pending
                .lock()
                .map_err(|_| TransportError::Protocol("the pending map was poisoned".into()))?;
            pending.insert(correlation_id.clone(), tx);
        }
        let message = TransportMessage {
            msg_type: TransportMessageType::Control,
            capability: TRANSPORT_PING.to_string(),
            correlation_id: Some(correlation_id.clone()),
            metadata: Vec::new(),
            payload: Vec::new(),
        };
        if let Err(error) = self.send(&message) {
            self.forget(&correlation_id);
            return Err(error);
        }
        match rx.recv_timeout(timeout) {
            Ok(_) => Ok(started.elapsed().as_millis() as u64),
            Err(_) => {
                self.forget(&correlation_id);
                Err(TransportError::Protocol("the ping was not answered in time".into()))
            }
        }
    }

    fn forget(&self, correlation_id: &str) {
        if let Ok(mut pending) = self.shared.pending.lock() {
            pending.remove(correlation_id);
        }
    }

    pub fn close(&self) {
        if self.shared.closed.swap(true, Ordering::SeqCst) {
            return;
        }
        if let Ok(mut writer) = self.shared.writer.lock() {
            writer.shutdown();
        }
        if let Ok(mut pending) = self.shared.pending.lock() {
            pending.clear();
        }
    }
}

impl Drop for Multiplexed {
    fn drop(&mut self) {
        self.close();
    }
}

fn next_ping_id() -> u64 {
    use std::sync::atomic::AtomicU64;
    static COUNTER: AtomicU64 = AtomicU64::new(1);
    COUNTER.fetch_add(1, Ordering::SeqCst)
}

fn read_loop(
    mut reader: SessionReader,
    shared: Arc<Shared>,
    requests: SyncSender<TransportMessage>,
    events: SyncSender<TransportMessage>,
) {
    loop {
        if shared.closed.load(Ordering::SeqCst) {
            return;
        }
        let message = match reader.receive() {
            Ok(message) => message,
            Err(error) => {
                println!("SESSION_END {}", error);
                break;
            }
        };
        shared.rx_frames.fetch_add(1, Ordering::SeqCst);
        match message.msg_type {
            TransportMessageType::Response => match message.correlation_id.clone() {
                // A response nobody is waiting for is an event: a late answer is not a protocol violation, and
                // dropping it silently would hide a real bug on the other side.
                Some(id) => {
                    let waiting = shared.pending.lock().ok().and_then(|mut pending| pending.remove(&id));
                    match waiting {
                        Some(tx) => {
                            let _ = tx.send(message);
                        }
                        None => {
                            let _ = events.try_send(message);
                        }
                    }
                }
                None => {
                    let _ = events.try_send(message);
                }
            },
            TransportMessageType::Request => match requests.try_send(message) {
                Ok(()) => {}
                Err(TrySendError::Full(_)) => {
                    // The reader must never wait on a slow consumer: doing so also stops responses and pings, and
                    // turns one slow handler into a dead session.
                    println!("OVERLOADED the incoming request queue is full; closing the session");
                    break;
                }
                Err(TrySendError::Disconnected(_)) => break,
            },
            TransportMessageType::Control => {
                if !handle_control(&message, &shared, &events) {
                    // A control capability the transport does not answer itself is the application's, and the only
                    // one that exists today is `_transport.unpair`: the session cannot forget a peer, the store can.
                    if requests.try_send(message).is_err() {
                        println!("OVERLOADED the incoming request queue is full; closing the session");
                        break;
                    }
                }
            }
            TransportMessageType::Event | TransportMessageType::StreamChunk => {
                let _ = events.try_send(message);
            }
        }
    }
    shared.closed.store(true, Ordering::SeqCst);
    if let Ok(mut writer) = shared.writer.lock() {
        writer.shutdown();
    }
}

/// Answers the control capabilities the transport owns. Returns false for one it does not, so the caller can hand it
/// to the application rather than dropping it.
fn handle_control(message: &TransportMessage, shared: &Arc<Shared>, events: &SyncSender<TransportMessage>) -> bool {
    if message.capability == TRANSPORT_PING {
        let pong = TransportMessage {
            msg_type: TransportMessageType::Control,
            capability: TRANSPORT_PONG.to_string(),
            correlation_id: message.correlation_id.clone(),
            metadata: Vec::new(),
            payload: Vec::new(),
        };
        if let Ok(mut writer) = shared.writer.lock() {
            let _ = writer.send(&pong);
        }
        return true;
    }
    if message.capability == TRANSPORT_PONG {
        if let Some(id) = message.correlation_id.clone() {
            let waiting = shared.pending.lock().ok().and_then(|mut pending| pending.remove(&id));
            if let Some(tx) = waiting {
                let _ = tx.send(message.clone());
                return true;
            }
        }
    }
    let _ = events.try_send(message.clone());
    false
}
