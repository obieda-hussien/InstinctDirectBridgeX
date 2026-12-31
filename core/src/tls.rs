//! TLS for the doors a phone and the tunnel reach.
//!
//! The core's own door is loopback and plain HTTP, because the only client is the host on the same machine. The doors
//! phase 1 adds are different: the phone opens the page over HTTPS, and the tunnel origin is HTTPS by definition. So the
//! same request handler has to be reachable through a TLS stream, and this module is the part that wraps a socket.
//!
//! The certificate is not made here. The host already owns one (`certs/` in the data directory, self-signed and named for
//! the addresses a phone on this network opens), and a core that generated its own would be a second certificate the
//! owner's browser has to be taught to trust. This module reads the pair it is given and refuses to start without one.

use std::io::{self, Read, Write};
use std::net::TcpListener;
use std::sync::Arc;

/// A certificate chain and its private key, as the host already stores them.
pub struct Identity {
    certificates: Vec<rustls::pki_types::CertificateDer<'static>>,
    key: rustls::pki_types::PrivateKeyDer<'static>,
}

impl Identity {
    /// Reads a PEM certificate chain and a PEM private key. A file that is missing, empty or not PEM is a sentence: a
    /// door that silently falls back to plain HTTP is worse than one that does not open.
    pub fn from_pem_files(certificates: &std::path::Path, key: &std::path::Path) -> Result<Identity, String> {
        let chain = std::fs::read(certificates)
            .map_err(|error| format!("the certificate at {} could not be read: {}", certificates.display(), error))?;
        let secret = std::fs::read(key)
            .map_err(|error| format!("the key at {} could not be read: {}", key.display(), error))?;
        let parsed: Vec<_> = rustls_pemfile::certs(&mut &chain[..])
            .filter_map(|certificate| certificate.ok())
            .collect();
        if parsed.is_empty() {
            return Err(format!("{} holds no certificate", certificates.display()));
        }
        let parsed_key = rustls_pemfile::private_key(&mut &secret[..])
            .map_err(|error| format!("the key at {} is not a PEM key: {}", key.display(), error))?
            .ok_or_else(|| format!("{} holds no private key", key.display()))?;
        Ok(Identity { certificates: parsed, key: parsed_key })
    }

    /// The same identity from bytes, which is what a test has.
    pub fn from_pem(certificates: &[u8], key: &[u8]) -> Result<Identity, String> {
        let certificates: Vec<_> = rustls_pemfile::certs(&mut &certificates[..])
            .filter_map(|certificate| certificate.ok())
            .collect();
        if certificates.is_empty() {
            return Err("no certificate in the PEM".to_string());
        }
        let key = rustls_pemfile::private_key(&mut &key[..])
            .map_err(|error| format!("that is not a PEM key: {}", error))?
            .ok_or_else(|| "no private key in the PEM".to_string())?;
        Ok(Identity { certificates, key })
    }

    /// The server configuration, with no client certificates: the phone presents a token, not a certificate.
    pub fn server_config(&self) -> Result<Arc<rustls::ServerConfig>, String> {
        // The provider is named rather than defaulted: the default is the one that needs cmake and nasm to build, and
        // naming `ring` here is what keeps the Windows runner from needing a C toolchain to compile a Rust binary. It is
        // marked deprecated upstream for not offering post-quantum algorithms; the trade is deliberate and reversible -
        // when the other provider builds without a toolchain, this line changes and nothing else does.
        #[allow(deprecated)]
        let provider = Arc::new(rustls::crypto::ring::default_provider());
        let config = rustls::ServerConfig::builder_with_provider(provider)
            .with_safe_default_protocol_versions()
            .map_err(|error| format!("the TLS versions could not be set up: {}", error))?
            .with_no_client_auth()
            .with_single_cert(self.certificates.clone(), self.key.clone_key())
            .map_err(|error| format!("the certificate and key do not make a usable identity: {}", error))?;
        Ok(Arc::new(config))
    }
}

/// The two halves a handler needs, without caring whether the bytes arrived in the clear or inside TLS.
pub trait ReadWrite: Read + Write {}
impl<T: Read + Write> ReadWrite for T {}

/// Accepts connections and serves each one on its own thread. The closure is what the door does with a stream, and it is
/// the same closure the plain listener uses - one handler, two ways in, which is the point.
pub fn accept_loop<F>(listener: TcpListener, config: Arc<rustls::ServerConfig>, serve: F)
where
    F: Fn(&mut dyn ReadWrite) -> io::Result<()> + Send + Sync + 'static,
{
    let serve = Arc::new(serve);
    for socket in listener.incoming() {
        let Ok(socket) = socket else { continue };
        let config = Arc::clone(&config);
        let serve = Arc::clone(&serve);
        std::thread::spawn(move || {
            let mut connection = match rustls::ServerConnection::new(config) {
                Ok(connection) => connection,
                Err(error) => {
                    eprintln!("bridge-core: TLS could not start for a connection: {}", error);
                    return;
                }
            };
            let mut socket = socket;
            let mut stream = rustls::Stream::new(&mut connection, &mut socket);
            if let Err(error) = serve(&mut stream) {
                eprintln!("bridge-core: {}", error);
            }
        });
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::io::{Read, Write};
    use std::net::{TcpListener, TcpStream};

    fn a_certificate() -> (String, String) {
        let names = ["localhost".to_string()];
        let certified = rcgen::generate_simple_self_signed(names).expect("a test certificate");
        (certified.cert.pem(), certified.key_pair.serialize_pem())
    }

    #[test]
    fn an_identity_reads_from_the_pem_the_host_already_writes() {
        let (certificate, key) = a_certificate();
        let identity = Identity::from_pem(certificate.as_bytes(), key.as_bytes()).expect("an identity");
        assert!(identity.server_config().is_ok());
    }

    #[test]
    fn a_file_that_is_not_a_certificate_is_a_sentence() {
        let error = Identity::from_pem(b"not a certificate", b"not a key").err().expect("a refusal");
        assert!(error.contains("no certificate"), "{}", error);
    }

    #[test]
    fn a_request_arrives_over_tls_and_is_answered_over_tls() {
        // The whole point: a client that speaks TLS gets an answer from the same handler the plain door uses.
        let (certificate, key) = a_certificate();
        let identity = Identity::from_pem(certificate.as_bytes(), key.as_bytes()).expect("an identity");
        let config = identity.server_config().expect("a server config");

        let listener = TcpListener::bind("127.0.0.1:0").expect("a port");
        let port = listener.local_addr().unwrap().port();
        let server = std::thread::spawn(move || {
            let (socket, _) = listener.accept().expect("a connection");
            accept_one(&config, socket);
        });

        let mut roots = rustls::RootCertStore::empty();
        for certificate in rustls_pemfile::certs(&mut &certificate.as_bytes()[..]).flatten() {
            roots.add(certificate).expect("the test certificate is a root");
        }
        #[allow(deprecated)]
        let client_config = rustls::ClientConfig::builder_with_provider(Arc::new(
            rustls::crypto::ring::default_provider(),
        ))
        .with_safe_default_protocol_versions()
        .expect("the test's TLS versions")
        .with_root_certificates(roots)
        .with_no_client_auth();
        let mut client = rustls::ClientConnection::new(Arc::new(client_config), "localhost".try_into().unwrap()).expect("a client");
        let mut socket = TcpStream::connect(("127.0.0.1", port)).expect("a connection");
        let mut stream = rustls::Stream::new(&mut client, &mut socket);
        stream.write_all(b"hello over tls\n").expect("a request");
        let mut answer = [0u8; 64];
        let read = stream.read(&mut answer).expect("an answer");
        assert_eq!(&answer[..read], b"heard you");
        server.join().expect("the server thread");
    }

    /// One connection, served the way the accept loop serves it, so the test exercises the same path.
    fn accept_one(config: &Arc<rustls::ServerConfig>, socket: TcpStream) {
        let mut connection = rustls::ServerConnection::new(config.clone()).expect("a connection");
        let mut socket = socket;
        let mut stream = rustls::Stream::new(&mut connection, &mut socket);
        let mut buffer = [0u8; 64];
        let read = stream.read(&mut buffer).expect("a request");
        assert!(read > 0);
        stream.write_all(b"heard you").expect("an answer");
        let _ = stream.flush();
    }
}
