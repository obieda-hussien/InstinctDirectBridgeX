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
