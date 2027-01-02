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
    for stream in listener.incoming() {
        match stream {
            Ok(stream) => {
                let trust = std::sync::Arc::clone(&trust);
                let identity = std::sync::Arc::clone(&identity);
                let transport = std::sync::Arc::clone(&transport);
                std::thread::spawn(move || {
                    match serve_one(stream, identity.as_ref(), trust.as_ref(), transport.as_ref()) {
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

/// One connection: the handshake, then the application exchange the proof established - answer a request, and ask one
/// of our own. That is the whole layer above the session here, and it is deliberately the same shape as the proof so
/// the harness's expectations are not being rewritten for the core.
fn serve_one(
    stream: std::net::TcpStream,
    identity: &Identity,
    trust: &dyn PeerTrustStore,
    config: &crate::omnilink::TransportConfig,
) -> Result<(), crate::omnilink::TransportError> {
    use crate::omnilink::{TransportMessage, TransportMessageType};

    let (mut session, info) = accept_connection(stream, identity, trust, config)?;
    println!(
        "HANDSHAKE ok peer={} role={:?} sessionId={} transcriptSha256={} pairingCode={}",
        info.client_peer_id, info.client_role, info.session_id, info.transcript_sha256, info.pairing_code
    );
    println!("HELLO client={}", info.client_hello_json);
    println!("HELLO server={}", info.server_hello_json);

    let mut asked_our_own = false;
    loop {
        let message = match session.receive() {
            Ok(message) => message,
            Err(error) => {
                println!("SESSION_END {}", error);
                break;
            }
        };
        println!(
            "RX type={:?} capability={} correlationId={} metadata={:?} payload={}",
            message.msg_type,
            message.capability,
            message.correlation_id.clone().unwrap_or_default(),
            message.metadata,
            String::from_utf8_lossy(&message.payload)
        );

        match message.msg_type {
            TransportMessageType::Request => {
                let reply = format!(
                    "{{\"server\":\"rust\",\"capability\":\"{}\",\"echo\":\"{}\"}}",
                    message.capability,
                    String::from_utf8_lossy(&message.payload).replace('"', "'")
                );
                let response = TransportMessage::response(
                    &message.capability,
                    message.correlation_id.as_deref(),
                    reply.into_bytes(),
                );
                session.send(&response)?;
                println!(
                    "TX type=RESPONSE capability={} correlationId={} payload={}",
                    response.capability,
                    response.correlation_id.clone().unwrap_or_default(),
                    String::from_utf8_lossy(&response.payload)
                );

                if !asked_our_own {
                    asked_our_own = true;
                    let mut request =
                        TransportMessage::request("chat.echo", Some("srv-1"), b"ping from rust server".to_vec());
                    request.metadata.push(("origin".into(), "rust".into()));
                    session.send(&request)?;
                    println!("TX type=REQUEST capability=chat.echo correlationId=srv-1 payload=ping from rust server");
                }
            }
            TransportMessageType::Response => {
                if message.correlation_id.as_deref() == Some("srv-1") {
                    println!("SERVER_REQUEST_ANSWERED");
                }
            }
            _ => {}
        }
    }

    println!(
        "SUMMARY txFrames={} rxFrames={} sessionId={}",
        session.frames_sent(),
        session.frames_received(),
        session.session_id
    );
    println!("SESSION_CLOSED");
    Ok(())
}
