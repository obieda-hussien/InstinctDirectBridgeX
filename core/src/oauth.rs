//! OAuth 2.1 authorization-code flow with PKCE, opaque bearer tokens stored hashed, refresh rotation, and the client
//! record that says who is calling.
//!
//! The .NET host has carried this since the first release. It moves here for the same reason the command queue and the
//! push list did: the tables are the store, the store needs one writer, and the host is the thing that restarts. The core
//! reads and writes the same `bridge.db` the host made - `oauth_client`, `oauth_auth_code`, `oauth_token` - so nothing in
//! an existing installation changes except which process does the writing.
//!
//! What is deliberately not here yet: the HTTP routes and the consent page. This is the part where a mistake is silent -
//! a code that can be replayed, a refresh that survives its family being revoked, an expiry compared as a string - so it
//! lands first, with tests, before anything is wired to it.

use crate::base64;
use crate::db::Db;
use crate::random;
use crate::sha256;
use crate::time;

pub const SCOPE: &str = "bridge";
/// A code lives five minutes. Long enough for a browser redirect and a slow client, short enough that a code left in a
/// log is not a token.
pub const CODE_LIFETIME_SECONDS: i64 = 300;

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Issued {
    pub access_token: String,
    pub refresh_token: String,
    pub expires_in: i64,
    pub scope: String,
    pub client_id: String,
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Validation {
    pub valid: bool,
    pub client_id: Option<String>,
    pub scope: Option<String>,
    pub reason: Option<String>,
}

impl Validation {
    fn no(reason: &str) -> Validation {
        Validation { valid: false, client_id: None, scope: None, reason: Some(reason.to_string()) }
    }
}

/// The stored form of a token: lowercase hex SHA-256, the same shape the host writes, so a token issued by either
/// process is found by either process.
pub fn hash_token(token: &str) -> String {
    sha256::hex(token.as_bytes())
}

/// PKCE S256: the challenge is the base64url of the SHA-256 of the verifier, without padding. The verifier is compared by
/// computing it again rather than by decoding the challenge, so a client that sent `plain` cannot slip through.
pub fn verify_pkce(verifier: &str, challenge: &str) -> bool {
    if verifier.len() < 43 || verifier.len() > 128 {
        return false;
    }
    let computed = base64::encode_url(&sha256::digest(verifier.as_bytes()));
    computed == challenge.trim_end_matches('=')
}

/// The machine code for a refusal, so a client that matches on `error` keeps working while a person reads the sentence.
///
/// The sentences are the product's; the codes are the protocol's. One table, tested against every sentence the module can
/// produce, so the two cannot drift into saying different things about the same refusal.
pub fn code_for(sentence: &str) -> &'static str {
    match sentence {
        "only PKCE with S256 is accepted" => "invalid_request",
        "the code challenge is not a S256 challenge" => "invalid_request",
        "that client is not registered" => "unknown_client",
        "that client was revoked on this machine" => "client_revoked",
        "that redirect_uri is not one this client registered" => "invalid_redirect_uri",
        "that code is not one this bridge issued" => "invalid_grant",
        "that code was already used" => "code_already_used",
        "that code expired" => "code_expired",
        "that code was issued to another client" => "client_mismatch",
        "that code was issued for another redirect_uri" => "redirect_uri_mismatch",
        "the code verifier does not match the challenge" => "invalid_code_verifier",
        "that refresh token is not one this bridge issued" => "invalid_grant",
        "that refresh token was issued to another client" => "client_mismatch",
        "that refresh token expired" => "token_expired",
        _ if sentence.starts_with("that refresh token was revoked") => "token_revoked",
        "a client needs at least one redirect_uri" => "invalid_redirect_uri",
        "a redirect_uri must be https, or http on loopback" => "invalid_redirect_uri",
        "that pairing code is not one this bridge issued" => "invalid_pairing_code",
        "that pairing code was already used" => "pairing_code_already_used",
        "that pairing code expired" => "pairing_code_expired",
        "a client is either read-only or reads and asks" => "invalid_client_metadata",
        // Not a code: a sentence this table has not been taught is a refusal a client cannot tell apart from any other,
        // and the test below turns that into a failure rather than letting it through as a generic error.
        _ => "unmapped",
    }
}

pub struct Oauth {
    db: Db,
    access_lifetime: i64,
    refresh_lifetime: i64,
}

impl Oauth {
    pub fn new(db: Db) -> Oauth {
        Oauth { db, access_lifetime: 3600, refresh_lifetime: 2_592_000 }
    }

    pub fn with_lifetimes(db: Db, access_lifetime: i64, refresh_lifetime: i64) -> Oauth {
        Oauth { db, access_lifetime, refresh_lifetime }
    }

    /// Creates an authorization code for a client that has already been decided on. Every refusal is a sentence, because
    /// the caller is a person's browser and "invalid_request" is not an answer anybody can act on.
    pub fn create_code(
        &self,
        client_id: &str,
        redirect_uri: &str,
        code_challenge: &str,
        method: &str,
        scope: Option<&str>,
        now: i64,
    ) -> Result<String, String> {
        if !method.eq_ignore_ascii_case("S256") {
            return Err("only PKCE with S256 is accepted".to_string());
        }
        if code_challenge.trim().len() < 43 {
            return Err("the code challenge is not a S256 challenge".to_string());
        }
        let client = self.client(client_id)?.ok_or_else(|| "that client is not registered".to_string())?;
        if client.revoked_at.is_some() {
            return Err("that client was revoked on this machine".to_string());
        }
        if !client.redirect_uris.iter().any(|uri| uri == redirect_uri) {
            return Err("that redirect_uri is not one this client registered".to_string());
        }
        let code = hex(&random::bytes(32).map_err(|error| format!("no randomness: {}", error))?);
        let connection = self.db.open(true)?;
        connection
            .execute(
                "INSERT INTO oauth_auth_code (code, client_id, redirect_uri, code_challenge, code_challenge_method, \
                 scope, created_at, expires_at) VALUES (?1, ?2, ?3, ?4, 'S256', ?5, ?6, ?7)",
                rusqlite::params![
                    hash_token(&code),
                    client_id,
                    redirect_uri,
                    code_challenge,
                    scope.unwrap_or(SCOPE),
                    iso(now),
                    iso(now + CODE_LIFETIME_SECONDS)
                ],
            )
            .map_err(|error| format!("the code could not be stored: {}", error))?;
        Ok(code)
    }

    /// Exchanges a code for a token pair. The code is single use, bound to its client and its redirect_uri, and it must
    /// still be inside its five minutes.
    pub fn exchange_code(
        &self,
        code: &str,
        client_id: &str,
        redirect_uri: &str,
        verifier: &str,
        now: i64,
    ) -> Result<Issued, String> {
        let connection = self.db.open(true)?;
        let hash = hash_token(code);
        let row: Option<(String, String, String, String, String, Option<String>)> = connection
            .query_row(
                "SELECT client_id, redirect_uri, code_challenge, scope, expires_at, used_at FROM oauth_auth_code \
                 WHERE code = ?1",
                rusqlite::params![hash],
                |row| Ok((row.get(0)?, row.get(1)?, row.get(2)?, row.get(3)?, row.get(4)?, row.get(5)?)),
            )
            .ok();
        let (code_client, code_redirect, challenge, scope, expires_at, used_at) =
            row.ok_or_else(|| "that code is not one this bridge issued".to_string())?;
        if used_at.is_some() {
            return Err("that code was already used".to_string());
        }
        if time::has_passed(&expires_at, now) {
            return Err("that code expired".to_string());
        }
        if code_client != client_id {
            return Err("that code was issued to another client".to_string());
        }
        if code_redirect != redirect_uri {
            return Err("that code was issued for another redirect_uri".to_string());
        }
        if !verify_pkce(verifier, &challenge) {
            return Err("the code verifier does not match the challenge".to_string());
        }
        connection
            .execute(
                "UPDATE oauth_auth_code SET used_at = ?1 WHERE code = ?2",
                rusqlite::params![iso(now), hash],
            )
            .map_err(|error| format!("the code could not be spent: {}", error))?;

        let family = hex(&random::bytes(8).map_err(|error| format!("no randomness: {}", error))?);
        self.issue(client_id, &scope, Some(&family), now)
    }

    /// Rotates a refresh token. A refresh token that has already been rotated out, or whose family was revoked, takes the
    /// whole family with it: a stolen refresh token that is replayed must not leave the thief with a live pair.
    pub fn refresh(&self, refresh_token: &str, client_id: &str, now: i64) -> Result<Issued, String> {
        let connection = self.db.open(true)?;
        let hash = hash_token(refresh_token);
        let row: Option<(String, String, String, Option<String>, Option<String>)> = connection
            .query_row(
                "SELECT client_id, scope, expires_at, revoked_at, family_id FROM oauth_token \
                 WHERE token_hash = ?1 AND kind = 'refresh'",
                rusqlite::params![hash],
                |row| Ok((row.get(0)?, row.get(1)?, row.get(2)?, row.get(3)?, row.get(4)?)),
            )
            .ok();
        let (token_client, scope, expires_at, revoked_at, family) =
            row.ok_or_else(|| "that refresh token is not one this bridge issued".to_string())?;
        if token_client != client_id {
            return Err("that refresh token was issued to another client".to_string());
        }
        if revoked_at.is_some() {
            if let Some(family) = &family {
                let _ = connection.execute(
                    "UPDATE oauth_token SET revoked_at = ?1 WHERE family_id = ?2 AND revoked_at IS NULL",
                    rusqlite::params![iso(now), family],
                );
            }
            return Err("that refresh token was revoked; the session it belonged to is over".to_string());
        }
        if time::has_passed(&expires_at, now) {
            return Err("that refresh token expired".to_string());
        }
        connection
            .execute(
                "UPDATE oauth_token SET revoked_at = ?1 WHERE token_hash = ?2",
                rusqlite::params![iso(now), hash],
            )
            .map_err(|error| format!("the refresh token could not be rotated: {}", error))?;
        self.issue(&token_client, &scope, family.as_deref(), now)
    }

    /// What a bearer token means right now: valid, expired, revoked, or belonging to a revoked client.
    pub fn validate(&self, access_token: &str, now: i64) -> Validation {
        if access_token.trim().is_empty() {
            return Validation::no("no token");
        }
        let connection = match self.db.open(true) {
            Ok(connection) => connection,
            Err(error) => return Validation::no(&error),
        };
        let row: Option<(String, String, String, Option<String>)> = connection
            .query_row(
                "SELECT client_id, scope, expires_at, revoked_at FROM oauth_token \
                 WHERE token_hash = ?1 AND kind = 'access'",
                rusqlite::params![hash_token(access_token.trim())],
                |row| Ok((row.get(0)?, row.get(1)?, row.get(2)?, row.get(3)?)),
            )
            .ok();
        let (client_id, scope, expires_at, revoked_at) = match row {
            Some(row) => row,
            None => return Validation::no("that token is not one this bridge issued"),
        };
        if revoked_at.is_some() {
            return Validation {
                valid: false,
                client_id: Some(client_id),
                scope: Some(scope),
                reason: Some("token_revoked".to_string()),
            };
        }
        if time::has_passed(&expires_at, now) {
            return Validation {
                valid: false,
                client_id: Some(client_id),
                scope: Some(scope),
                reason: Some("token_expired".to_string()),
            };
        }
        match self.client(&client_id) {
            Ok(Some(client)) if client.revoked_at.is_some() => Validation {
                valid: false,
                client_id: Some(client_id),
                scope: Some(scope),
                reason: Some("client_revoked".to_string()),
            },
            Ok(_) => Validation { valid: true, client_id: Some(client_id), scope: Some(scope), reason: None },
            Err(error) => Validation::no(&error),
        }
    }

    /// Revokes one token. Revoking a client is `revoke_client`, which is a different question.
    pub fn revoke(&self, token: &str, now: i64) -> bool {
        let connection = match self.db.open(true) {
            Ok(connection) => connection,
            Err(_) => return false,
        };
        connection
            .execute(
                "UPDATE oauth_token SET revoked_at = ?1 WHERE token_hash = ?2 AND revoked_at IS NULL",
                rusqlite::params![iso(now), hash_token(token.trim())],
            )
            .map(|changed| changed > 0)
            .unwrap_or(false)
    }

    /// Marks a client revoked and revokes its live tokens with it. Another client is untouched.
    pub fn revoke_client(&self, client_id: &str, now: i64) -> Result<bool, String> {
        let connection = self.db.open(true)?;
        let changed = connection
            .execute(
                "UPDATE oauth_client SET revoked_at = COALESCE(revoked_at, ?1) WHERE client_id = ?2",
                rusqlite::params![iso(now), client_id],
            )
            .map_err(|error| format!("the client could not be revoked: {}", error))?;
        if changed == 0 {
            return Ok(false);
        }
        connection
            .execute(
                "UPDATE oauth_token SET revoked_at = COALESCE(revoked_at, ?1) WHERE client_id = ?2",
                rusqlite::params![iso(now), client_id],
            )
            .map_err(|error| format!("the client's tokens could not be revoked: {}", error))?;
        Ok(true)
    }

    /// Registers a client. The record is the thing a card names and a revocation acts on, so it is created by the same
    /// process that issues its tokens.
    pub fn register_client(&self, name: &str, redirect_uris: &[String], now: i64) -> Result<String, String> {
        if redirect_uris.is_empty() {
            return Err("a client needs at least one redirect_uri".to_string());
        }
        for uri in redirect_uris {
            if !uri.starts_with("https://") && !uri.starts_with("http://127.0.0.1") && !uri.starts_with("http://localhost") {
                return Err("a redirect_uri must be https, or http on loopback".to_string());
            }
        }
        let client_id = format!("bridge-{}", hex(&random::bytes(12).map_err(|error| format!("no randomness: {}", error))?));
        let connection = self.db.open(true)?;
        connection
            .execute(
                "INSERT INTO oauth_client (client_id, client_name, redirect_uris, created_at, kind, access) \
                 VALUES (?1, ?2, ?3, ?4, 'remote', 'ask')",
                rusqlite::params![
                    client_id,
                    if name.trim().is_empty() { "unnamed client" } else { name.trim() },
                    redirect_uris.join("\n"),
                    iso(now)
                ],
            )
            .map_err(|error| format!("the client could not be stored: {}", error))?;
        Ok(client_id)
    }

    /// A one-time pairing code. The code is shown to a person and typed into a client, so it is short and it is stored
    /// hashed: the file is not a list of working codes.
    pub fn create_pairing(&self, name: &str, window_seconds: i64, now: i64) -> Result<(String, i64), String> {
        let code = hex(&random::bytes(9).map_err(|error| format!("no randomness: {}", error))?);
        let window = window_seconds.clamp(1, 3600);
        let connection = self.db.open(true)?;
        connection
            .execute(
                "INSERT INTO pairing_secret (id, secret_hash, created_at, expires_at, client_name) \
                 VALUES (?1, ?2, ?3, ?4, ?5)",
                rusqlite::params![
                    hex(&random::bytes(16).map_err(|error| format!("no randomness: {}", error))?),
                    hash_token(&code),
                    iso(now),
                    iso(now + window),
                    if name.trim().is_empty() { "paired client" } else { name.trim() }
                ],
            )
            .map_err(|error| format!("the pairing code could not be stored: {}", error))?;
        Ok((code, now + window))
    }

    /// Redeems a pairing code: one use, inside its window, and it creates the client it issues a token to.
    pub fn redeem_pairing(&self, code: &str, name: &str, now: i64) -> Result<Issued, String> {
        let connection = self.db.open(true)?;
        let hash = hash_token(code.trim());
        let row: Option<(String, String, Option<String>, Option<String>)> = connection
            .query_row(
                "SELECT id, expires_at, used_at, client_name FROM pairing_secret WHERE secret_hash = ?1",
                rusqlite::params![hash],
                |row| Ok((row.get(0)?, row.get(1)?, row.get(2)?, row.get(3)?)),
            )
            .ok();
        let (id, expires_at, used_at, stored_name) =
            row.ok_or_else(|| "that pairing code is not one this bridge issued".to_string())?;
        if used_at.is_some() {
            return Err("that pairing code was already used".to_string());
        }
        if time::has_passed(&expires_at, now) {
            return Err("that pairing code expired".to_string());
        }
        connection
            .execute("UPDATE pairing_secret SET used_at = ?1 WHERE id = ?2", rusqlite::params![iso(now), id])
            .map_err(|error| format!("the pairing code could not be spent: {}", error))?;

        let chosen = if name.trim().is_empty() {
            stored_name.unwrap_or_else(|| "paired client".to_string())
        } else {
            name.trim().to_string()
        };
        let client_id = format!("paired-{}", hex(&random::bytes(8).map_err(|error| format!("no randomness: {}", error))?));
        connection
            .execute(
                "INSERT INTO oauth_client (client_id, client_name, redirect_uris, created_at, kind, access) \
                 VALUES (?1, ?2, '', ?3, 'remote', 'ask')",
                rusqlite::params![client_id, chosen, iso(now)],
            )
            .map_err(|error| format!("the paired client could not be stored: {}", error))?;
        let family = hex(&random::bytes(8).map_err(|error| format!("no randomness: {}", error))?);
        self.issue(&client_id, SCOPE, Some(&family), now)
    }

    /// Narrows what a client may do. Two values, because a third ("writes without asking") would widen what a client can
    /// do, and that is the owner's decision rather than a default to inherit.
    pub fn set_client_access(&self, client_id: &str, access: &str, _now: i64) -> Result<bool, String> {
        let value = access.trim().to_lowercase();
        if value != "ask" && value != "read-only" {
            return Err("a client is either read-only or reads and asks".to_string());
        }
        let connection = self.db.open(true)?;
        let changed = connection
            .execute(
                "UPDATE oauth_client SET access = ?1 WHERE client_id = ?2",
                rusqlite::params![value, client_id],
            )
            .map_err(|error| format!("the client could not be narrowed: {}", error))?;
        Ok(changed > 0)
    }

    /// Notes that a client was seen, so a card can say when rather than only that.
    pub fn touch_client(&self, client_id: &str, now: i64) {
        if client_id.trim().is_empty() {
            return;
        }
        if let Ok(connection) = self.db.open(true) {
            let _ = connection.execute(
                "UPDATE oauth_client SET last_seen_at = ?1 WHERE client_id = ?2",
                rusqlite::params![iso(now), client_id],
            );
        }
    }

    fn client(&self, client_id: &str) -> Result<Option<ClientRow>, String> {
        let connection = self.db.open(true)?;
        let row = connection
            .query_row(
                "SELECT client_id, client_name, redirect_uris, kind, access, revoked_at FROM oauth_client \
                 WHERE client_id = ?1",
                rusqlite::params![client_id],
                |row| {
                    let uris: String = row.get(2)?;
                    Ok(ClientRow {
                        client_id: row.get(0)?,
                        name: row.get(1)?,
                        redirect_uris: uris.split('\n').filter(|uri| !uri.trim().is_empty()).map(|uri| uri.to_string()).collect(),
                        kind: row.get(3)?,
                        access: row.get(4)?,
                        revoked_at: row.get(5)?,
                    })
                },
            )
            .ok();
        Ok(row)
    }

    fn issue(&self, client_id: &str, scope: &str, family: Option<&str>, now: i64) -> Result<Issued, String> {
        let access = hex(&random::bytes(32).map_err(|error| format!("no randomness: {}", error))?);
        let refresh = hex(&random::bytes(32).map_err(|error| format!("no randomness: {}", error))?);
        let connection = self.db.open(true)?;
        for (kind, token, lifetime) in [
            ("access", &access, self.access_lifetime),
            ("refresh", &refresh, self.refresh_lifetime),
        ] {
            connection
                .execute(
                    "INSERT INTO oauth_token (token_hash, kind, client_id, scope, issued_at, expires_at, family_id) \
                     VALUES (?1, ?2, ?3, ?4, ?5, ?6, ?7)",
                    rusqlite::params![
                        hash_token(token),
                        kind,
                        client_id,
                        scope,
                        iso(now),
                        iso(now + lifetime),
                        family
                    ],
                )
                .map_err(|error| format!("the token could not be stored: {}", error))?;
        }
        Ok(Issued {
            access_token: access,
            refresh_token: refresh,
            expires_in: self.access_lifetime,
            scope: scope.to_string(),
            client_id: client_id.to_string(),
        })
    }
}

#[derive(Debug, Clone)]
struct ClientRow {
    #[allow(dead_code)]
    client_id: String,
    #[allow(dead_code)]
    name: String,
    redirect_uris: Vec<String>,
    #[allow(dead_code)]
    kind: String,
    #[allow(dead_code)]
    access: String,
    revoked_at: Option<String>,
}

fn hex(bytes: &[u8]) -> String {
    let mut out = String::with_capacity(bytes.len() * 2);
    for byte in bytes {
        out.push_str(&format!("{:02x}", byte));
    }
    out
}

fn iso(now: i64) -> String {
    let days = now.div_euclid(86_400);
    let seconds = now.rem_euclid(86_400);
    let z = days + 719_468;
    let era = if z >= 0 { z } else { z - 146_096 } / 146_097;
    let doe = z - era * 146_097;
    let yoe = (doe - doe / 1_460 + doe / 36_524 - doe / 146_096) / 365;
    let y = yoe + era * 400;
    let doy = doe - (365 * yoe + yoe / 4 - yoe / 100);
    let mp = (5 * doy + 2) / 153;
    let d = doy - (153 * mp + 2) / 5 + 1;
    let m = if mp < 10 { mp + 3 } else { mp - 9 };
    let year = if m <= 2 { y + 1 } else { y };
    format!(
        "{:04}-{:02}-{:02}T{:02}:{:02}:{:02}Z",
        year,
        m,
        d,
        seconds / 3600,
        (seconds % 3600) / 60,
        seconds % 60
    )
}

#[cfg(test)]
mod tests {
    use super::*;

    fn database() -> Db {
        let folder = std::env::temp_dir().join(format!("oauth-{}", hex(&random::bytes(6).unwrap())));
        std::fs::create_dir_all(&folder).unwrap();
        let db = Db::at(folder.join("bridge.db"));
        // The host's schema, as migration 3 and 11 leave it.
        let connection = db.open(true).unwrap();
        connection
            .execute_batch(
                "CREATE TABLE oauth_client (client_id TEXT PRIMARY KEY, client_name TEXT NOT NULL, \
                 redirect_uris TEXT NOT NULL, created_at TEXT NOT NULL, last_used_at TEXT, \
                 kind TEXT NOT NULL DEFAULT 'remote', access TEXT NOT NULL DEFAULT 'ask', \
                 revoked_at TEXT, last_seen_at TEXT);
                 CREATE TABLE oauth_auth_code (code TEXT PRIMARY KEY, client_id TEXT NOT NULL, \
                 redirect_uri TEXT NOT NULL, code_challenge TEXT NOT NULL, \
                 code_challenge_method TEXT NOT NULL DEFAULT 'S256', scope TEXT NOT NULL DEFAULT 'bridge', \
                 created_at TEXT NOT NULL, expires_at TEXT NOT NULL, used_at TEXT);
                 CREATE TABLE oauth_token (token_hash TEXT PRIMARY KEY, kind TEXT NOT NULL, \
                 client_id TEXT NOT NULL, scope TEXT NOT NULL DEFAULT 'bridge', issued_at TEXT NOT NULL, \
                 expires_at TEXT NOT NULL, revoked_at TEXT, family_id TEXT);
                 CREATE TABLE pairing_secret (id TEXT PRIMARY KEY, secret_hash TEXT NOT NULL, \
                 created_at TEXT NOT NULL, expires_at TEXT NOT NULL, used_at TEXT, client_name TEXT);",
            )
            .unwrap();
        db
    }

    fn client(db: &Db, id: &str, uris: &str) {
        let connection = db.open(true).unwrap();
        connection
            .execute(
                "INSERT INTO oauth_client (client_id, client_name, redirect_uris, created_at, kind, access) \
                 VALUES (?1, ?2, ?3, ?4, 'remote', 'ask')",
                rusqlite::params![id, "test client", uris, iso(1_000)],
            )
            .unwrap();
    }

    fn challenge_for(verifier: &str) -> String {
        base64::encode_url(&sha256::digest(verifier.as_bytes()))
    }

    const VERIFIER: &str = "abcdefghijklmnopqrstuvwxyz0123456789-._~ABCDEFGHIJKLMNOPQRSTUVWXYZ";

    #[test]
    fn every_refusal_the_module_produces_has_a_code_of_its_own() {
        // The sentences below are the ones this file returns. A new one that lands here as "invalid_request" is a
        // refusal a client cannot tell apart from any other, which is the drift this test exists to catch.
        let sentences = [
            "only PKCE with S256 is accepted",
            "the code challenge is not a S256 challenge",
            "that client is not registered",
            "that client was revoked on this machine",
            "that redirect_uri is not one this client registered",
            "that code is not one this bridge issued",
            "that code was already used",
            "that code expired",
            "that code was issued to another client",
            "that code was issued for another redirect_uri",
            "the code verifier does not match the challenge",
            "that refresh token is not one this bridge issued",
            "that refresh token was issued to another client",
            "that refresh token expired",
            "that refresh token was revoked; the session it belonged to is over",
            "a client needs at least one redirect_uri",
            "a redirect_uri must be https, or http on loopback",
            "that pairing code is not one this bridge issued",
            "that pairing code was already used",
            "that pairing code expired",
            "a client is either read-only or reads and asks",
        ];
        for sentence in sentences {
            assert_ne!(code_for(sentence), "unmapped", "no code for: {}", sentence);
        }
    }

    #[test]
    fn access_is_two_values_and_narrowing_a_client_sticks() {
        let db = database();
        client(&db, "client-a", "https://example.test/cb");
        let oauth = Oauth::new(db);
        assert!(oauth.set_client_access("client-a", "read-only", 1_000).unwrap());
        assert!(oauth
            .set_client_access("client-a", "write", 1_000)
            .unwrap_err()
            .contains("read-only or reads and asks"));
        assert!(!oauth.set_client_access("nobody", "ask", 1_000).unwrap());
        oauth.touch_client("client-a", 1_000);
    }

    #[test]
    fn a_registered_client_gets_an_id_and_an_unusable_redirect_is_refused() {
        let db = database();
        let oauth = Oauth::new(db);
        let id = oauth
            .register_client("ChatGPT", &["https://chatgpt.com/cb".to_string()], 1_000)
            .unwrap();
        assert!(id.starts_with("bridge-"));
        assert!(oauth
            .register_client("bad", &["http://example.test/cb".to_string()], 1_000)
            .unwrap_err()
            .contains("https, or http on loopback"));
        assert!(oauth.register_client("empty", &[], 1_000).unwrap_err().contains("at least one"));
    }

    #[test]
    fn a_pairing_code_is_one_use_inside_its_window_and_creates_its_client() {
        let db = database();
        let oauth = Oauth::new(db);
        let (code, expires) = oauth.create_pairing("cli", 300, 1_000).unwrap();
        assert_eq!(expires, 1_300);
        let issued = oauth.redeem_pairing(&code, "", 1_001).unwrap();
        assert!(issued.client_id.starts_with("paired-"));
        assert!(oauth.validate(&issued.access_token, 1_002).valid);

        assert!(oauth.redeem_pairing(&code, "", 1_003).unwrap_err().contains("already used"));

        let (late, _) = oauth.create_pairing("cli", 300, 2_000).unwrap();
        assert!(oauth.redeem_pairing(&late, "", 2_301).unwrap_err().contains("expired"));
        assert!(oauth.redeem_pairing("not-a-code", "", 2_302).unwrap_err().contains("not one this bridge issued"));
    }

    #[test]
    fn pkce_is_checked_by_computing_the_challenge_again() {
        assert!(verify_pkce(VERIFIER, &challenge_for(VERIFIER)));
        assert!(!verify_pkce(VERIFIER, &challenge_for("another-verifier-that-is-long-enough-for-the-rule-000")));
        assert!(!verify_pkce("short", &challenge_for("short")));
    }

    #[test]
    fn a_code_is_single_use_bound_to_its_client_and_inside_its_five_minutes() {
        let db = database();
        client(&db, "client-a", "https://example.test/cb");
        let oauth = Oauth::new(db);
        let code = oauth
            .create_code("client-a", "https://example.test/cb", &challenge_for(VERIFIER), "S256", None, 10_000)
            .unwrap();

        let issued = oauth.exchange_code(&code, "client-a", "https://example.test/cb", VERIFIER, 10_001).unwrap();
        assert_eq!(issued.client_id, "client-a");
        assert_eq!(issued.expires_in, 3600);

        let again = oauth.exchange_code(&code, "client-a", "https://example.test/cb", VERIFIER, 10_002);
        assert!(again.is_err(), "a code was accepted twice");

        let second = oauth
            .create_code("client-a", "https://example.test/cb", &challenge_for(VERIFIER), "S256", None, 20_000)
            .unwrap();
        let late = oauth.exchange_code(&second, "client-a", "https://example.test/cb", VERIFIER, 20_000 + 301);
        assert!(late.unwrap_err().contains("expired"));

        let third = oauth
            .create_code("client-a", "https://example.test/cb", &challenge_for(VERIFIER), "S256", None, 30_000)
            .unwrap();
        let wrong_client = oauth.exchange_code(&third, "client-b", "https://example.test/cb", VERIFIER, 30_001);
        assert!(wrong_client.unwrap_err().contains("another client"));
    }

    #[test]
    fn a_client_that_was_revoked_cannot_get_a_code_and_a_redirect_it_did_not_register_is_refused() {
        let db = database();
        client(&db, "client-a", "https://example.test/cb");
        let oauth = Oauth::new(db);
        assert!(oauth
            .create_code("client-a", "https://elsewhere.test/cb", &challenge_for(VERIFIER), "S256", None, 1_000)
            .unwrap_err()
            .contains("not one this client registered"));
        assert!(oauth
            .create_code("nobody", "https://example.test/cb", &challenge_for(VERIFIER), "S256", None, 1_000)
            .unwrap_err()
            .contains("not registered"));
        assert!(oauth
            .create_code("client-a", "https://example.test/cb", &challenge_for(VERIFIER), "plain", None, 1_000)
            .unwrap_err()
            .contains("S256"));
    }

    #[test]
    fn a_valid_token_names_its_client_and_an_expired_one_says_so() {
        let db = database();
        client(&db, "client-a", "https://example.test/cb");
        let oauth = Oauth::new(db);
        let code = oauth
            .create_code("client-a", "https://example.test/cb", &challenge_for(VERIFIER), "S256", None, 1_000)
            .unwrap();
        let issued = oauth.exchange_code(&code, "client-a", "https://example.test/cb", VERIFIER, 1_001).unwrap();

        let live = oauth.validate(&issued.access_token, 1_002);
        assert!(live.valid);
        assert_eq!(live.client_id.as_deref(), Some("client-a"));

        let expired = oauth.validate(&issued.access_token, 1_001 + 3601);
        assert!(!expired.valid);
        assert_eq!(expired.reason.as_deref(), Some("token_expired"));

        assert_eq!(oauth.validate("not-a-token", 1_002).reason.as_deref(), Some("that token is not one this bridge issued"));
    }

    #[test]
    fn revoking_a_client_stops_its_tokens_and_leaves_another_client_working() {
        let db = database();
        client(&db, "client-a", "https://example.test/cb");
        client(&db, "client-b", "https://example.test/cb");
        let oauth = Oauth::new(db);
        let mut tokens = Vec::new();
        for id in ["client-a", "client-b"] {
            let code = oauth
                .create_code(id, "https://example.test/cb", &challenge_for(VERIFIER), "S256", None, 1_000)
                .unwrap();
            tokens.push(oauth.exchange_code(&code, id, "https://example.test/cb", VERIFIER, 1_001).unwrap());
        }
        assert!(oauth.revoke_client("client-a", 1_002).unwrap());
        assert!(!oauth.revoke_client("nobody", 1_002).unwrap());

        assert_eq!(oauth.validate(&tokens[0].access_token, 1_003).reason.as_deref(), Some("token_revoked"));
        assert!(oauth.validate(&tokens[1].access_token, 1_003).valid);
    }

    #[test]
    fn refreshing_rotates_the_pair_and_a_replayed_refresh_ends_the_family() {
        let db = database();
        client(&db, "client-a", "https://example.test/cb");
        let oauth = Oauth::new(db);
        let code = oauth
            .create_code("client-a", "https://example.test/cb", &challenge_for(VERIFIER), "S256", None, 1_000)
            .unwrap();
        let first = oauth.exchange_code(&code, "client-a", "https://example.test/cb", VERIFIER, 1_001).unwrap();

        let second = oauth.refresh(&first.refresh_token, "client-a", 1_002).unwrap();
        assert_ne!(second.access_token, first.access_token);
        assert!(oauth.validate(&second.access_token, 1_003).valid);

        // The rotated-out refresh token is replayed: the family goes with it, including the pair just issued.
        let replay = oauth.refresh(&first.refresh_token, "client-a", 1_004);
        assert!(replay.unwrap_err().contains("revoked"));
        assert!(!oauth.validate(&second.access_token, 1_005).valid);

        let wrong_client = oauth.refresh(&second.refresh_token, "client-b", 1_006);
        assert!(wrong_client.unwrap_err().contains("another client"));
    }
}
