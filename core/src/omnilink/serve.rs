//! The listener, and the switch in front of it.
//!
//! Nothing here runs unless a machine has asked for it. A bridge that opens a listening port because it was built with
//! the code for one is a bridge that widened the owner's surface without being asked, so the code exists and the port
//! stays closed: `enabled` is false for every value except the three that mean yes, and the address defaults to
//! loopback rather than to every interface.

use std::net::TcpListener;

use crate::omnilink::handshake::accept_connection;
use crate::omnilink::identity::Identity;
use crate::omnilink::trust::PeerTrustStore;
use crate::omnilink::{TransportConfig, DEFAULT_PORT};

/// The setting that turns the listener on. Absent, empty or anything that is not a yes leaves it off.
pub const ENABLED_VAR: &str = "BRIDGE_OMNILINK_ENABLED";
/// Where to listen. Loopback unless a machine says otherwise, because the tunnel is what publishes an address and this
/// is not the tunnel.
pub const BIND_VAR: &str = "BRIDGE_OMNILINK_BIND";
pub const PORT_VAR: &str = "BRIDGE_OMNILINK_PORT";
/// The identity this bridge presents: a PKCS#8 key in hex, in a file only this account can read. There is no
/// generated-on-first-use key on purpose - a key that changes at restart is a phone that has to be paired again every
/// time the machine reboots, and a pairing nobody can keep is a pairing that gets switched off.
pub const KEY_VAR: &str = "BRIDGE_OMNILINK_KEY";

/// Whether a setting value means yes. Three spellings, and everything else - including absent - means no.
pub fn enabled_from(value: Option<&str>) -> bool {
    match value {
        Some(text) => {
            let text = text.trim();
            text == "1" || text.eq_ignore_ascii_case("true") || text.eq_ignore_ascii_case("on")
        }
        None => false,
    }
}

/// Whether this machine has asked for the listener.
pub fn requested() -> bool {
    enabled_from(std::env::var(ENABLED_VAR).ok().as_deref())
}

/// Where it would listen, if it were asked to. Loopback and the protocol's own port unless the machine says otherwise.
pub fn address_from(bind: Option<&str>, port: Option<&str>) -> String {
    let bind = bind.map(str::trim).filter(|text| !text.is_empty()).unwrap_or("127.0.0.1");
    let port = port.and_then(|text| text.trim().parse::<u16>().ok()).unwrap_or(DEFAULT_PORT);
    format!("{}:{}", bind, port)
}

/// The address this machine asked for.
pub fn address() -> String {
    address_from(
        std::env::var(BIND_VAR).ok().as_deref(),
        std::env::var(PORT_VAR).ok().as_deref(),
    )
}

/// Runs the acceptor until the listener cannot be bound or a connection ends it. One connection at a time is what the
/// proof established; concurrency is a later question and this does not pretend to answer it.
pub fn serve(
    address: &str,
    identity: Identity,
    trust: &dyn PeerTrustStore,
    config: TransportConfig,
) -> std::io::Result<()> {
    let listener = TcpListener::bind(address)?;
    println!(
        "bridge-core: omnilink listening on {} as {} (protocol v{})",
        address,
        identity.peer_id,
        crate::omnilink::PROTOCOL_VERSION
    );
    for stream in listener.incoming() {
        match stream {
            Ok(stream) => match accept_connection(stream, &identity, trust, &config) {
                Ok((_session, info)) => println!(
                    "bridge-core: omnilink session {} with {} (pairing code {})",
                    info.session_id, info.client_peer_id, info.pairing_code
                ),
                Err(error) => println!("bridge-core: omnilink connection refused: {}", error),
            },
            Err(error) => println!("bridge-core: omnilink accept failed: {}", error),
        }
    }
    Ok(())
}

// ---------------------------------------------------------------------------------------------------------------
// The config-file path, which is how the proof's harness drives a server.
//
// It is the same listener and the same module; what differs is where the identity and the trusted peers come from and
// what it prints. The harness from the proof waits for `LISTENING <port>` on stdout and reads the handshake lines
// after it, so this path speaks that shape exactly - which is what lets the harness run against the core unmodified
// instead of against a copy of the crate.

use serde::Deserialize;
use std::io::Write;

/// The config the proof's harness writes: a bind address, a port (0 means "any"), an identity and the peers it will
/// admit. Same field names as the proof, so its fixtures load here without translation.
#[derive(Debug, Deserialize)]
pub struct ConfigFile {
    #[serde(default = "loopback")]
    pub bind: String,
    #[serde(default)]
    pub port: u16,
    pub identity: IdentityConfig,
    // camelCase on the wire, as the harness writes it: without this rename the list silently defaults to empty and
    // every client is refused as unknown, which is exactly what a working trust list looks like from the outside
    // until you read the field name.
    #[serde(default, rename = "trustedPeers")]
    pub trusted_peers: Vec<crate::omnilink::trust::PeerTrustRecord>,
    // Absent means no heartbeat, which is what the proof's fixtures have: a listener that pings a client which is not
    // expecting a ping would change the conversation the proof established. A machine that wants one asks for it.
    #[serde(default)]
    pub heartbeat: Option<HeartbeatConfig>,
    // Where an arriving file would go, and where the record of it goes. Absent means this bridge does not accept files
    // at all: the capability is answered with a sentence rather than by a receiver nobody asked for.
    #[serde(default)]
    pub transfers: Option<TransfersConfig>,
    // What this bridge will take at once. Both are caps with a defined refusal rather than a queue that grows until
    // the machine does, and both are visible to the client that hits them.
    #[serde(default)]
    pub limits: Option<LimitsConfig>,
    // A test hook, and named as one: how long the application takes to answer a request. With the default of zero the
    // responder answers as soon as it can, which is what every other harness wants; a test that needs to fill the
    // in-flight queue asks for a delay instead of racing the responder and hoping.
    #[serde(default, rename = "respondDelayMs")]
    pub respond_delay_ms: Option<u64>,
}

/// `maxSessions` bounds how many sessions run at once; `maxInFlight` bounds how many requests one session may have
/// waiting for the application before the next one is refused.
#[derive(Debug, Deserialize)]
pub struct LimitsConfig {
    #[serde(default = "default_max_sessions", rename = "maxSessions")]
    pub max_sessions: usize,
    #[serde(default = "default_max_in_flight", rename = "maxInFlight")]
    pub max_in_flight: usize,
}

fn default_max_sessions() -> usize {
    16
}

fn default_max_in_flight() -> usize {
    64
}

#[derive(Debug, Deserialize)]
pub struct TransfersConfig {
    pub root: String,
    pub audit: String,
}

/// `intervalMs` and `timeoutMs` on the wire, the same two numbers the SDK's `HeartbeatPolicy` takes.
#[derive(Debug, Deserialize)]
pub struct HeartbeatConfig {
    #[serde(default = "default_heartbeat_interval", rename = "intervalMs")]
    pub interval_ms: u64,
    #[serde(default = "default_heartbeat_timeout", rename = "timeoutMs")]
    pub timeout_ms: u64,
}

fn default_heartbeat_interval() -> u64 {
    15_000
}

fn default_heartbeat_timeout() -> u64 {
    5_000
}

fn loopback() -> String {
    "127.0.0.1".to_string()
}

#[derive(Debug, Deserialize)]
pub struct IdentityConfig {
    #[serde(rename = "peerId")]
    pub peer_id: String,
    pub role: crate::omnilink::PeerRole,
    #[serde(rename = "privateKeyPkcs8Hex")]
    pub private_key_pkcs8_hex: String,
    #[serde(default, rename = "platformSignerSha256")]
    pub platform_signer_sha256: Vec<String>,
}

/// Serves from a config file until the process is killed. This is the entry point a test drives, and it exists so the
/// proof's harness can talk to the core's own listener rather than to a stand-in.
pub fn serve_config(path: &str) -> Result<(), String> {
    let text = std::fs::read_to_string(path).map_err(|error| format!("{} cannot be read: {}", path, error))?;
    let config: ConfigFile = serde_json::from_str(&text).map_err(|error| format!("{} is not a server config: {}", path, error))?;
    let identity = Identity::from_pkcs8_hex(
        &config.identity.peer_id,
        config.identity.role,
        &config.identity.private_key_pkcs8_hex,
        config.identity.platform_signer_sha256.clone(),
    )
    .map_err(|error| format!("the identity was refused: {}", error))?;

    println!("IDENTITY_SHA256 {}", identity.fingerprint());
    println!("IDENTITY_PEER_ID {}", identity.peer_id);

    let trust = std::sync::Arc::new(crate::omnilink::trust::InMemoryPeerTrustStore::new(config.trusted_peers));
    let listener = TcpListener::bind((config.bind.as_str(), config.port))
        .map_err(|error| format!("cannot listen on {}:{}: {}", config.bind, config.port, error))?;
    let port = listener.local_addr().map_err(|error| format!("the bound address is unknown: {}", error))?.port();
    println!("LISTENING {}", port);
    std::io::stdout().flush().ok();

    let transport = std::sync::Arc::new(crate::omnilink::TransportConfig::default());
    let identity = std::sync::Arc::new(identity);
    let heartbeat = config.heartbeat.as_ref().map(|beat| crate::omnilink::reliable::HeartbeatPolicy {
        interval: std::time::Duration::from_millis(beat.interval_ms),
        timeout: std::time::Duration::from_millis(beat.timeout_ms),
    });
    if let Some(policy) = heartbeat {
        println!("HEARTBEAT enabled intervalMs={} timeoutMs={}", policy.interval.as_millis(), policy.timeout.as_millis());
    }
    let transfers = match config.transfers.as_ref() {
        Some(where_to) => match crate::omnilink::transfer::TransferReceiver::new(
            &where_to.root,
            &where_to.audit,
            crate::omnilink::transfer::TransferPolicy::default(),
        ) {
            Ok(receiver) => {
                println!("TRANSFERS enabled root={} audit={}", where_to.root, where_to.audit);
                Some(std::sync::Arc::new(receiver))
            }
            Err(error) => return Err(format!("the transfer directory cannot be used: {}", error)),
        },
        None => None,
    };
    let limits = config.limits.as_ref().map(|limits| (limits.max_sessions.max(1), limits.max_in_flight.max(1)))
        .unwrap_or((default_max_sessions(), default_max_in_flight()));
    println!("LIMITS maxSessions={} maxInFlight={}", limits.0, limits.1);
    let live = std::sync::Arc::new(std::sync::atomic::AtomicUsize::new(0));
    for stream in listener.incoming() {
        match stream {
            Ok(stream) => {
                let now = live.fetch_add(1, std::sync::atomic::Ordering::SeqCst) + 1;
                if now > limits.0 {
                    live.fetch_sub(1, std::sync::atomic::Ordering::SeqCst);
                    println!("OVERLOADED sessions={} limit={}; refusing a new connection", now - 1, limits.0);
                    // Refused in the protocol's own words rather than with a bare close: the client reads a rejection
                    // code it can act on. Bounded by a read timeout, so a peer that connects and says nothing cannot
                    // hold this thread.
                    refuse_handshake(stream, "server_overloaded", "this bridge is at its session limit; retry shortly");
                    continue;
                }
                let trust = std::sync::Arc::clone(&trust);
                let identity = std::sync::Arc::clone(&identity);
                let transport = std::sync::Arc::clone(&transport);
                let transfers = transfers.as_ref().map(std::sync::Arc::clone);
                let live = std::sync::Arc::clone(&live);
                let in_flight = limits.1;
                std::thread::spawn(move || {
                    let _counted = LiveSession(live);
                    match serve_one(stream, identity.as_ref(), trust, transport.as_ref(), heartbeat, transfers, in_flight, config.respond_delay_ms.unwrap_or(0)) {
                        Ok(()) => {}
                        Err(error) => println!("CONNECTION_ERROR {}", error),
                    }
                });
            }
            Err(error) => println!("ACCEPT_ERROR {}", error),
        }
    }
    Ok(())
}

/// Keeps the live-session count honest however the session thread ends.
struct LiveSession(std::sync::Arc<std::sync::atomic::AtomicUsize>);

impl Drop for LiveSession {
    fn drop(&mut self) {
        self.0.fetch_sub(1, std::sync::atomic::Ordering::SeqCst);
    }
}

/// Turns a connection away with the handshake's own rejection shape: read the ClientHello (bounded by a timeout and the
/// frame cap), answer with a code, close. A peer that connects and says nothing gets nothing, and costs a second.
fn refuse_handshake(mut stream: std::net::TcpStream, code: &str, message: &str) {
    use std::io::{Read, Write};
    let _ = stream.set_read_timeout(Some(std::time::Duration::from_secs(2)));
    let mut length_bytes = [0u8; 4];
    if stream.read_exact(&mut length_bytes).is_err() {
        return;
    }
    let length = u32::from_be_bytes(length_bytes) as usize;
    if length == 0 || length > crate::omnilink::MAX_HANDSHAKE_FRAME_BYTES {
        return;
    }
    let mut hello = vec![0u8; length];
    if stream.read_exact(&mut hello).is_err() {
        return;
    }
    let reply = serde_json::json!({
        "accepted": false,
        "rejectionCode": code,
        "rejectionMessage": message,
    })
    .to_string();
    let mut frame = (reply.len() as u32).to_be_bytes().to_vec();
    frame.extend_from_slice(reply.as_bytes());
    let _ = stream.write_all(&frame);
    let _ = stream.flush();
}

/// One connection: the handshake, then the multiplexed conversation.
///
/// The application exchange is the proof's shape - answer a request, ask one of our own - but it now runs through the
/// multiplexer rather than a single-threaded loop, so a second request can arrive while the first is still being
/// answered and a ping is answered by the transport rather than by this code.
fn serve_one(
    stream: std::net::TcpStream,
    identity: &Identity,
    trust: std::sync::Arc<crate::omnilink::trust::InMemoryPeerTrustStore>,
    config: &crate::omnilink::TransportConfig,
    heartbeat: Option<crate::omnilink::reliable::HeartbeatPolicy>,
    transfers: Option<std::sync::Arc<crate::omnilink::transfer::TransferReceiver>>,
    in_flight: usize,
    respond_delay_ms: u64,
) -> Result<(), crate::omnilink::TransportError> {
    use crate::omnilink::multiplex::Multiplexed;

    let (session, info) = accept_connection(stream, identity, trust.as_ref(), config)?;
    println!(
        "HANDSHAKE ok peer={} role={:?} sessionId={} transcriptSha256={} pairingCode={}",
        info.client_peer_id, info.client_role, info.session_id, info.transcript_sha256, info.pairing_code
    );
    println!("HELLO client={}", info.client_hello_json);
    println!("HELLO server={}", info.server_hello_json);

    let (link, incoming, _events) = Multiplexed::start(session, in_flight);
    // The heartbeat runs beside the responder, not inside it: a responder busy with one answer must not delay the ping
    // that notices the link died.
    let heartbeat_thread = heartbeat.map(|policy| crate::omnilink::reliable::spawn_heartbeat(std::sync::Arc::clone(&link), policy));
    let peer_id = info.client_peer_id.clone();
    let responder = {
        let link = std::sync::Arc::clone(&link);
        let transfers = transfers.clone();
        let trust = std::sync::Arc::clone(&trust);
        std::thread::spawn(move || {
            let mut asked_our_own = false;
            while let Ok(request) = incoming.recv() {
                if respond_delay_ms > 0 {
                    std::thread::sleep(std::time::Duration::from_millis(respond_delay_ms));
                }
                // A peer asking to be forgotten. The acknowledgement goes out first, while the record still authorises
                // this session to write, and only then is the record removed and the session closed - the same order
                // the SDK uses, so a peer that sends unpair sees the answer rather than a dropped connection.
                if request.capability == crate::omnilink::TRANSPORT_UNPAIR {
                    let answer = crate::omnilink::TransportMessage {
                        msg_type: crate::omnilink::TransportMessageType::Response,
                        capability: crate::omnilink::TRANSPORT_UNPAIRED.to_string(),
                        correlation_id: request.correlation_id.clone(),
                        metadata: Vec::new(),
                        payload: Vec::new(),
                    };
                    let answered = link.send(&answer).is_ok();
                    let removed = trust.forget(&peer_id);
                    println!("UNPAIRED peer={} answered={} recordRemoved={}", peer_id, answered, removed);
                    link.close();
                    return;
                }
                // A file transfer is answered by the receiver, which is the only part of this that writes to disk, and
                // only into its own directory. Everything else falls through to the echo below.
                if let Some(receiver) = transfers.as_ref() {
                    if let Some(reply) = receiver.handle(&peer_id, &request) {
                        let accepted = String::from_utf8_lossy(&reply).to_string();
                        println!(
                            "RX type=Request capability={} correlationId={} payload={} bytes",
                            request.capability,
                            request.correlation_id.clone().unwrap_or_default(),
                            request.payload.len()
                        );
                        match link.respond(&request, reply, Vec::new()) {
                            Ok(()) => println!(
                                "TX type=RESPONSE capability={} correlationId={} payload={}",
                                request.capability,
                                request.correlation_id.clone().unwrap_or_default(),
                                accepted
                            ),
                            Err(error) => {
                                println!("CONNECTION_ERROR {}", error);
                                return;
                            }
                        }
                        continue;
                    }
                }
                println!(
                    "RX type=Request capability={} correlationId={} metadata={:?} payload={}",
                    request.capability,
                    request.correlation_id.clone().unwrap_or_default(),
                    request.metadata,
                    String::from_utf8_lossy(&request.payload)
                );
                let reply = format!(
                    "{{\"server\":\"rust\",\"capability\":\"{}\",\"echo\":\"{}\"}}",
                    request.capability,
                    String::from_utf8_lossy(&request.payload).replace('"', "'")
                );
                match link.respond(&request, reply.clone().into_bytes(), Vec::new()) {
                    Ok(()) => println!(
                        "TX type=RESPONSE capability={} correlationId={} payload={}",
                        request.capability,
                        request.correlation_id.clone().unwrap_or_default(),
                        reply
                    ),
                    Err(error) => {
                        println!("CONNECTION_ERROR {}", error);
                        return;
                    }
                }

                if !asked_our_own {
                    asked_our_own = true;
                    // On its own thread, not in the responder. Asking from here and waiting for the answer is the exact
                    // anti-pattern the multiplexer exists to remove: a peer that does not answer our request would stop
                    // us answering theirs, and a client that only asks would deadlock the session in both directions.
                    let asker = std::sync::Arc::clone(&link);
                    std::thread::spawn(move || {
                        let mut metadata = Vec::new();
                        metadata.push(("origin".to_string(), "rust".to_string()));
                        println!("TX type=REQUEST capability=chat.echo correlationId=srv-1 payload=ping from rust server");
                        // Through the retry policy: three attempts with backoff, and a refusal from the peer is an
                        // answer, not a reason to ask again.
                        let breaker = std::sync::Mutex::new(crate::omnilink::reliable::CircuitBreaker::default());
                        match crate::omnilink::reliable::retry_request(
                            &asker,
                            &breaker,
                            &crate::omnilink::reliable::RetryPolicy::default(),
                            "chat.echo",
                            "srv-1",
                            b"ping from rust server".to_vec(),
                            metadata,
                            3,
                            std::time::Duration::from_secs(10),
                        ) {
                            Ok(retried) => {
                                let answer = retried.answer;
                                if retried.attempts > 1 {
                                    println!("SERVER_REQUEST_ATTEMPTS {}", retried.attempts);
                                }
                                println!(
                                    "RX type=Response capability={} correlationId={} payload={}",
                                    answer.capability,
                                    answer.correlation_id.clone().unwrap_or_default(),
                                    String::from_utf8_lossy(&answer.payload)
                                );
                                println!("SERVER_REQUEST_ANSWERED");
                            }
                            Err(error) => println!("CONNECTION_ERROR the peer did not answer our request: {}", error),
                        }
                    });
                }
            }
            // The queue closes when the reader stops, which is when the peer closed the session or the link failed.
            link.close();
        })
    };
    let _ = responder.join();
    // The session is closed by now, so the heartbeat ends on its next tick rather than at the end of its interval.
    if let Some(handle) = heartbeat_thread {
        let _ = handle.join();
    }

    println!(
        "SUMMARY txFrames={} rxFrames={} sessionId={}",
        link.frames_sent(),
        link.frames_received(),
        link.session_id()
    );
    println!("SESSION_CLOSED");
    Ok(())
}
