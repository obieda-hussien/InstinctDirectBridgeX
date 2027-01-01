//! The listener is off unless a machine asks for it, and it does not listen on every interface when it is on.
//!
//! This is the part of folding the transport in that is about the owner rather than the protocol: code that can open a
//! port is not permission to open one. Everything else in this file is about the two defaults that decide whether a
//! bridge that ships this code is reachable.

use bridge_core::omnilink::serve::{address_from, enabled_from, BIND_VAR, ENABLED_VAR, PORT_VAR};

#[test]
fn nothing_is_enabled_until_a_setting_says_yes() {
    // Absent is the case that matters: it is what every machine has until somebody decides otherwise.
    assert!(!enabled_from(None));
    for no in ["", " ", "0", "false", "no", "off", "enabled", "yes please"] {
        assert!(!enabled_from(Some(no)), "{:?} must not enable the listener", no);
    }
    for yes in ["1", "true", "TRUE", "on", " On "] {
        assert!(enabled_from(Some(yes)), "{:?} should enable the listener", yes);
    }
}

#[test]
fn the_listener_stays_on_loopback_unless_a_machine_names_another_address() {
    // The protocol's own port, and loopback: publishing an address is the tunnel's job, not this listener's.
    assert_eq!(address_from(None, None), "127.0.0.1:49371");
    assert_eq!(address_from(Some(""), Some("")), "127.0.0.1:49371");
    assert_eq!(address_from(Some("127.0.0.1"), Some("50000")), "127.0.0.1:50000");
    // A port that is not a port falls back rather than binding something surprising.
    assert_eq!(address_from(None, Some("not-a-port")), "127.0.0.1:49371");
    // And the names are the ones documented, because a setting nobody can spell is a setting nobody turns on.
    assert_eq!(ENABLED_VAR, "BRIDGE_OMNILINK_ENABLED");
    assert_eq!(BIND_VAR, "BRIDGE_OMNILINK_BIND");
    assert_eq!(PORT_VAR, "BRIDGE_OMNILINK_PORT");
}
