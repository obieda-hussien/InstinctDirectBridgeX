//! What asking the public address a question costs in a Windows-sized release binary.
//!
//! The tunnel supervisor may only call a stop confirmed when the bridge is not answering at the public address, and a
//! tunnel that is up while the address refuses at the edge is a different sentence to the owner than one that dropped.
//! Both need a real request over TLS, which needs a client and a set of roots. This probe measures that pair the way
//! rustls and egui were measured: built with the core's own release profile, beside a hello-world, with the difference
//! reported before the dependency is taken.

use std::io::{Read, Write};
use std::net::TcpStream;
use std::sync::Arc;

fn main() {
    let host = std::env::args().nth(1).unwrap_or_else(|| "example.com".to_string());
    let path = std::env::args().nth(2).unwrap_or_else(|| "/".to_string());

    // ring on purpose, and deprecated in this version for a reason that does not apply here: the newer default adds
    // post-quantum key exchange and an aws-lc build, which is the C toolchain dependency the core chose ring to avoid.
    #[allow(deprecated)]
    let provider = rustls::crypto::ring::default_provider();
    let _ = provider.clone().install_default();
    let mut roots = rustls::RootCertStore::empty();
    roots.extend(webpki_roots::TLS_SERVER_ROOTS.iter().cloned());

    #[allow(deprecated)]
    let config = rustls::ClientConfig::builder_with_provider(std::sync::Arc::new(provider))
        .with_safe_default_protocol_versions()
        .expect("the provider's protocol versions")
        .with_root_certificates(roots)
        .with_no_client_auth();
    let name = match host.clone().try_into() {
        Ok(name) => name,
        Err(_) => {
            println!("that host is not a name a certificate can be checked against");
            return;
        }
    };
    let connection = match rustls::ClientConnection::new(Arc::new(config), name) {
        Ok(connection) => connection,
        Err(error) => {
            println!("the client could not be made: {}", error);
            return;
        }
    };
    let socket = match TcpStream::connect((host.as_str(), 443)) {
        Ok(socket) => socket,
        Err(error) => {
            println!("nothing answered on 443: {}", error);
            return;
        }
    };
    let mut stream = rustls::StreamOwned::new(connection, socket);
    let request = format!("GET {} HTTP/1.1\r\nHost: {}\r\nConnection: close\r\n\r\n", path, host);
    if let Err(error) = stream.write_all(request.as_bytes()) {
        println!("the request could not be sent: {}", error);
        return;
    }
    let mut answer = Vec::new();
    if let Err(error) = stream.read_to_end(&mut answer) {
        println!("the answer could not be read: {}", error);
        return;
    }
    let head = String::from_utf8_lossy(&answer);
    let first = head.lines().next().unwrap_or("");
    println!("{}", first);
}
