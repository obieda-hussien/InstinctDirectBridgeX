namespace Bridge.Core.Data;

/// <summary>Ordered, additive schema migrations. The applied version lives in PRAGMA user_version.</summary>
public static class Migrations
{
    public sealed record Migration(int Version, string Name, string Sql);

    public static readonly IReadOnlyList<Migration> All = new List<Migration>
    {
        new(1, "core", """
            CREATE TABLE IF NOT EXISTS device (
                id TEXT PRIMARY KEY,
                machine_guid TEXT NOT NULL,
                name TEXT NOT NULL,
                os TEXT NOT NULL,
                os_version TEXT NOT NULL,
                architecture TEXT NOT NULL,
                user_name TEXT NOT NULL,
                is_elevated INTEGER NOT NULL DEFAULT 0,
                first_seen TEXT NOT NULL,
                last_seen TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS settings (
                key TEXT PRIMARY KEY,
                value TEXT NOT NULL,
                updated_at TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS permission_profile (
                id TEXT PRIMARY KEY,
                name TEXT NOT NULL UNIQUE,
                level INTEGER NOT NULL,
                description TEXT NOT NULL DEFAULT '',
                created_at TEXT NOT NULL,
                updated_at TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS tool_authorization (
                tool_name TEXT PRIMARY KEY,
                profile_id TEXT NOT NULL,
                allowed INTEGER NOT NULL DEFAULT 0,
                requires_elevation INTEGER NOT NULL DEFAULT 0,
                updated_at TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS audit_event (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                ts TEXT NOT NULL,
                actor TEXT NOT NULL,
                action TEXT NOT NULL,
                tool_name TEXT,
                target TEXT,
                decision TEXT NOT NULL,
                detail TEXT NOT NULL DEFAULT '',
                correlation_id TEXT,
                args_hash TEXT
            );
            CREATE INDEX IF NOT EXISTS ix_audit_ts ON audit_event(ts DESC);
            CREATE INDEX IF NOT EXISTS ix_audit_tool ON audit_event(tool_name);

            CREATE TABLE IF NOT EXISTS connection_event (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                ts TEXT NOT NULL,
                client_id TEXT,
                kind TEXT NOT NULL,
                remote_address TEXT,
                user_agent TEXT,
                outcome TEXT NOT NULL,
                detail TEXT NOT NULL DEFAULT ''
            );
            CREATE INDEX IF NOT EXISTS ix_conn_ts ON connection_event(ts DESC);
            """),
        new(2, "durable-tasks", """
            CREATE TABLE IF NOT EXISTS task (
                id TEXT PRIMARY KEY,
                parent_id TEXT,
                created_at TEXT NOT NULL,
                updated_at TEXT NOT NULL,
                state TEXT NOT NULL,
                tool_name TEXT NOT NULL,
                arguments_json TEXT NOT NULL,
                idempotency_key TEXT,
                attempts INTEGER NOT NULL DEFAULT 0,
                max_attempts INTEGER NOT NULL DEFAULT 3,
                lease_owner TEXT,
                lease_expires_at TEXT,
                checkpoint_json TEXT,
                result_json TEXT,
                error TEXT,
                started_at TEXT,
                finished_at TEXT,
                timeout_seconds INTEGER NOT NULL DEFAULT 60
            );
            CREATE INDEX IF NOT EXISTS ix_task_state ON task(state);
            CREATE UNIQUE INDEX IF NOT EXISTS ix_task_idem ON task(idempotency_key) WHERE idempotency_key IS NOT NULL;

            CREATE TABLE IF NOT EXISTS task_step (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                task_id TEXT NOT NULL,
                seq INTEGER NOT NULL,
                name TEXT NOT NULL,
                state TEXT NOT NULL,
                started_at TEXT,
                finished_at TEXT,
                output_json TEXT,
                error TEXT,
                FOREIGN KEY(task_id) REFERENCES task(id) ON DELETE CASCADE
            );
            CREATE INDEX IF NOT EXISTS ix_step_task ON task_step(task_id, seq);

            CREATE TABLE IF NOT EXISTS task_artifact (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                task_id TEXT NOT NULL,
                name TEXT NOT NULL,
                mime_type TEXT NOT NULL,
                path TEXT NOT NULL,
                byte_size INTEGER NOT NULL,
                sha256 TEXT NOT NULL,
                created_at TEXT NOT NULL,
                FOREIGN KEY(task_id) REFERENCES task(id) ON DELETE CASCADE
            );
            """),
        new(3, "oauth", """
            CREATE TABLE IF NOT EXISTS oauth_client (
                client_id TEXT PRIMARY KEY,
                client_name TEXT NOT NULL,
                redirect_uris TEXT NOT NULL,
                created_at TEXT NOT NULL,
                last_used_at TEXT
            );

            CREATE TABLE IF NOT EXISTS oauth_auth_code (
                code TEXT PRIMARY KEY,
                client_id TEXT NOT NULL,
                redirect_uri TEXT NOT NULL,
                code_challenge TEXT NOT NULL,
                code_challenge_method TEXT NOT NULL DEFAULT 'S256',
                scope TEXT NOT NULL DEFAULT 'bridge',
                created_at TEXT NOT NULL,
                expires_at TEXT NOT NULL,
                used_at TEXT
            );

            CREATE TABLE IF NOT EXISTS oauth_token (
                token_hash TEXT PRIMARY KEY,
                kind TEXT NOT NULL,
                client_id TEXT NOT NULL,
                scope TEXT NOT NULL DEFAULT 'bridge',
                issued_at TEXT NOT NULL,
                expires_at TEXT NOT NULL,
                revoked_at TEXT,
                family_id TEXT
            );
            CREATE INDEX IF NOT EXISTS ix_token_client ON oauth_token(client_id);

            CREATE TABLE IF NOT EXISTS pairing_secret (
                id TEXT PRIMARY KEY,
                secret_hash TEXT NOT NULL,
                created_at TEXT NOT NULL,
                expires_at TEXT NOT NULL,
                used_at TEXT,
                client_name TEXT
            );
            """),
        new(4, "network", """
            CREATE TABLE IF NOT EXISTS network_diagnostic (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                ts TEXT NOT NULL,
                summary TEXT NOT NULL,
                classification TEXT NOT NULL,
                details_json TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS ix_netdiag_ts ON network_diagnostic(ts DESC);
            """),
        new(5, "per-tool-profile-authorization", """
            DROP TABLE IF EXISTS tool_authorization;
            CREATE TABLE tool_authorization (
                tool_name TEXT NOT NULL,
                profile_id TEXT NOT NULL,
                allowed INTEGER NOT NULL DEFAULT 0,
                requires_elevation INTEGER NOT NULL DEFAULT 0,
                updated_at TEXT NOT NULL,
                PRIMARY KEY (tool_name, profile_id)
            );
            """),
        new(6, "confirmation-requests", """
            -- A request waiting for the owner used to exist only in memory, so a restart forgot what it was
            -- asked and a page could not say "three things are waiting" after one. The row is the record;
            -- the arguments hash is what binds an approval to the exact call, and the nonce is what the
            -- phone signs over so an answer cannot be replayed onto a different request.
            CREATE TABLE IF NOT EXISTS confirmation_request (
                id TEXT PRIMARY KEY,
                tool TEXT NOT NULL,
                target TEXT,
                args_hash TEXT,
                client TEXT,
                state TEXT NOT NULL,
                created_at TEXT NOT NULL,
                expires_at TEXT NOT NULL,
                nonce TEXT NOT NULL DEFAULT ''
            );
            CREATE INDEX IF NOT EXISTS ix_conf_state ON confirmation_request(state, created_at DESC);
            """),
        new(7, "audit-chain", """
            -- Each row now carries the hash of the row before it and its own, so an edited row stops matching
            -- and a deleted row leaves a hole. Rows written before this migration have NULLs: the chain starts
            -- at the first row that has them, and verification says so rather than pretending they are linked.
            ALTER TABLE audit_event ADD COLUMN prev_hash TEXT;
            ALTER TABLE audit_event ADD COLUMN row_hash TEXT;
            """),
        new(8, "tool-groups", """
            -- Permissions one group at a time: files, shell, desktop, network and so on. A missing row means the
            -- group is on, which is what an install from before this table behaves like - and the per-tool table
            -- is still consulted first, so a group switch never re-enables a tool that was turned off.
            CREATE TABLE IF NOT EXISTS tool_group_permission (
                profile_id TEXT NOT NULL,
                group_name TEXT NOT NULL,
                allowed INTEGER NOT NULL DEFAULT 1,
                PRIMARY KEY (profile_id, group_name)
            );
            """),
        new(9, "chat", """
            -- The conversation the owner and an agent have on this machine, kept here rather than only in a
            -- client: an agent that speaks MCP, a script on the command line and the dashboard all read and
            -- write the same thread, and a message that only exists in one client's memory is a message the
            -- other doors cannot see.
            CREATE TABLE IF NOT EXISTS chat_message (
                id TEXT PRIMARY KEY,
                thread_id TEXT NOT NULL,
                author TEXT NOT NULL,
                body TEXT NOT NULL,
                created_at TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS ix_chat_thread ON chat_message(thread_id, created_at DESC);
            """),

        new(10, "chat-attachments", """
            -- A file that came with a message. The bytes live in the data directory addressed by their hash, so the
            -- same file attached twice is one file on disk, and the name a person sees is a column here rather than a
            -- path anybody can steer.
            CREATE TABLE IF NOT EXISTS chat_attachment (
                id TEXT PRIMARY KEY,
                message_id TEXT NOT NULL,
                filename TEXT NOT NULL,
                mime_type TEXT NOT NULL,
                byte_size INTEGER NOT NULL,
                sha256 TEXT NOT NULL,
                created_at TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS ix_chat_attachment_message ON chat_attachment(message_id);
            """),
        new(11, "client-record", """
            -- A client is a named thing that may act, not a token that happens to exist. These columns are what the
            -- dashboard's client card and the per-client revocation need, and they are additive so a database written
            -- by 1.21.1 opens unchanged.
            --
            -- kind: remote (a client that connected from somewhere else), local (the bridge's own long-lived client on
            -- this machine's loopback), owner (the one client an existing installation's token is migrated to).
            -- access: read-only, or ask - which is read plus a write that goes through the confirmation gate. There is no
            -- third value, because "writes without asking" is a widening of what a client may do and that is the owner's
            -- decision to make, not a default to inherit.
            ALTER TABLE oauth_client ADD COLUMN kind TEXT NOT NULL DEFAULT 'remote';
            ALTER TABLE oauth_client ADD COLUMN access TEXT NOT NULL DEFAULT 'ask';
            ALTER TABLE oauth_client ADD COLUMN revoked_at TEXT;
            ALTER TABLE oauth_client ADD COLUMN last_seen_at TEXT;
            CREATE INDEX IF NOT EXISTS ix_token_client_live ON oauth_token(client_id, revoked_at);

            -- Silent migration: a token this build can already validate belongs to a client id that was never written
            -- down as a client (pairing issued tokens that way). Rather than leave it unnameable on a card, one owner
            -- client is created and those tokens resolve to it. Nothing about the tokens themselves changes, so a
            -- connection that works today still works after the upgrade, and nothing is printed or asked of the owner.
            INSERT INTO oauth_client (client_id, client_name, redirect_uris, created_at, kind, access)
            SELECT 'bridge-owner', 'this machine', '', strftime('%Y-%m-%dT%H:%M:%fZ', 'now'), 'owner', 'ask'
            WHERE EXISTS (SELECT 1 FROM oauth_token WHERE client_id NOT IN (SELECT client_id FROM oauth_client));

            UPDATE oauth_token SET client_id = 'bridge-owner'
            WHERE client_id NOT IN (SELECT client_id FROM oauth_client);
            """)
    };

    public static int LatestVersion => All.Count == 0 ? 0 : All.Max(m => m.Version);
}
