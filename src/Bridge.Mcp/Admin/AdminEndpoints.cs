using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using System.Text.Json;
using System.Text.Json.Nodes;
using Bridge.Core.Configuration;
using Bridge.Core.Contracts;
using Bridge.Core.Data;
using Bridge.Core.Domain;
using Bridge.Core.Logging;
using Bridge.Core.Security;
using Bridge.Mcp.Omni;
using Bridge.Mcp.Runtime;
using Bridge.Mcp.Security;

namespace Bridge.Mcp.Admin;

/// <summary>
/// The local admin API the WPF dashboard reads. Separate from the MCP endpoint, loopback only,
/// and gated by a per-install token that lives in the data directory.
/// </summary>
public static class AdminEndpoints
{
    /// <summary>Which tunnel client this build would run. The config decides; the core is the one that starts it.</summary>
    private static string ProviderName(BridgeOptions options) =>
        string.IsNullOrWhiteSpace(options.Tunnel.Provider) ? "ngrok" : options.Tunnel.Provider.Trim().ToLowerInvariant();

    /// <summary>Whether the authtoken is stored. The token itself never leaves the store.</summary>
    private static bool TokenConfigured(BridgeOptions options) =>
        Bridge.Core.Security.SecretStore.Exists(Path.Combine(options.DataDirectory, "secrets", "ngrok.authtoken"));

    /// <summary>
    /// The phone page's state. The core owns it now - it reads the same stores and it is what mints the code - so this
    /// asks the core and falls back to the host's own reading only when there is no core to ask.
    /// </summary>
    private static async Task<object> MobileStatusAsync(BridgeOptions options, TunnelState tunnel, Bridge.Mcp.Core.CoreAdmin? coreAdmin)
    {
        // Asked before the page is built, because whether the core answered is part of the page: the tunnel address is
        // offered only when it did (see TunnelState.TunnelOrigin), and a page built first and patched afterwards would
        // spend a moment offering an address nobody can vouch for.
        JsonObject? core = null;
        if (coreAdmin is { IsConfigured: true })
        {
            var answer = await coreAdmin.MobileStatusAsync();
            if (answer.Ok && answer.Data is JsonObject data) core = data;
        }
        var host = JsonSerializer.SerializeToNode(MobileStatusFromHost(options, tunnel, coreAnswered: core is not null))
                   as JsonObject ?? new JsonObject();
        if (core is not null)
        {
            // The stores and the addresses are the core's; the switch is the host's. The host owns the config and it is
                // the thing that turns the page on in memory when the button is pressed, so taking `enabled` from the file
                // instead would report a page that is answering as off - which is exactly what a Windows run showed while
                // the window was drawing a live pairing code.
                // Only the stores: the code, what is waiting, who is paired. The addresses stay the host's, because the host
                // is the process that serves the page and it builds them from its own live settings - a port taken from the
                // file while the host is running with another one is an address that answers nowhere.
            foreach (var key in new[] { "expiresAt", "pairingCode", "pairingExpiresAt", "commandsWaiting",
                                        "oldestCommandAt", "sessions" })
            {
                if (core[key] is JsonNode value) host[key] = value.DeepClone();
            }
        }
        return host;
    }

    private static object MobileStatusFromHost(BridgeOptions options, TunnelState tunnel, bool coreAnswered)
    {
        var now = DateTimeOffset.UtcNow;
        var sessions = options.Mobile.Enabled
            ? MobileSessionStore.ReadAll(options.DataDirectory).Where(s => !s.IsExpired(now)).ToList()
            : new List<MobileSessionState>();

        // The dashboard never shows the session token, only a one-time code: the token is what a phone
        // keeps for its whole lifetime, and this window is the one place it could be copied out of.
        var code = options.Mobile.Enabled ? MobilePairingCodeStore.Read(options.DataDirectory) : null;
        if (code is not null && code.IsExpired(now)) code = null;

        // The address the owner is told to open, and it is the local network first: a phone on the same
        // WiFi talks to this machine directly, with no public address and no third party in the path. The
        // tunnel is the way to reach the same page from outside, so it is offered as that - and only while
        // it is actually running. Loopback is the last resort, and it is useless to a phone: it is there so
        // the dashboard always has something true to show.
        var lanOrigin = options.Mobile.Enabled && options.Mobile.LanEnabled
            ? Bridge.Mcp.Security.LanNetwork.Url(options)
            : null;
        var tunnelOrigin = TunnelState.TunnelOrigin(coreAnswered, tunnel.IsRunning, tunnel.PublicUrl);
        var origin = lanOrigin ?? tunnelOrigin ?? ("http://127.0.0.1:" + options.Server.Port);

        string? url = null;
        if (code is not null)
            url = origin + Bridge.Mcp.Public.MobilePage.PairPath + "/" + code.Code;

        // Instructions the phone queued and the agent has not answered. A queue nobody can see is a queue that
        // gets forgotten, so the count belongs in this window's own state rather than somewhere to go looking.
        var waiting = Bridge.Core.Security.MobileCommandStore.Waiting(options.DataDirectory);

        return new
        {
            enabled = options.Mobile.Enabled,
            origin,
            pageUrl = origin + Bridge.Mcp.Public.MobilePage.Path,
            lanOrigin,
            lanPageUrl = lanOrigin is null ? null : lanOrigin + Bridge.Mcp.Public.MobilePage.Path,
            lanPort = options.Mobile.LanPort,
            lanEnabled = options.Mobile.LanEnabled,
            tunnelOrigin,
            // Said out loud so the page can explain the missing address rather than leaving the owner to wonder why the
            // tunnel he can see in the window is not offered on his phone.
            tunnelUnconfirmed = !coreAnswered,
            lifetimeDays = Math.Max(1, options.Mobile.TokenLifetimeHours / 24), lifetimeHours = options.Mobile.TokenLifetimeHours,
            expiresAt = sessions.Count == 0 ? null : sessions.Min(s => s.ExpiresAt).ToString("O"),
            pairingCode = code?.Code,
            pairingExpiresAt = code?.ExpiresAt.ToString("O"),
            commandsWaiting = waiting.Count,
            oldestCommandAt = waiting.Count == 0 ? null : waiting[0].CreatedAt.ToString("O"),
            sessions = sessions.Select(s => new
            {
                id = s.Id,
                label = s.Label,
                createdAt = s.CreatedAt.ToString("O"),
                lastUsedAt = s.LastUsedAt.ToString("O"),
                expiresAt = s.ExpiresAt.ToString("O")
            }),
            url
        };
    }

    public static void MapBridgeAdmin(this WebApplication app, BridgeOptions options, AdminTokenRing tokens,
        BridgeDatabase db, BridgeRuntime runtime, AuditJournal audit, Bridge.Mcp.Core.CoreDoor? core = null,
        Bridge.Mcp.Core.CoreAdmin? coreAdmin = null, Bridge.Mcp.Core.CoreOauth? coreOauth = null)
    {
        // Where the OAuth writes go for this installation: the core when it is running, the host when there is no core.
        Bridge.Mcp.Security.OAuthWrites Writes() => new(
            app.Services.GetRequiredService<OAuthService>(), coreOauth);
        var prefix = options.Server.AdminPath.TrimEnd('/');
        var group = app.MapGroup(prefix);

        group.AddEndpointFilter(async (context, next) =>
        {
            var provided = context.HttpContext.Request.Headers["X-Bridge-Admin-Token"].ToString();
            // The current token, or the one a rotation just replaced while its overlap lasts.
            if (!tokens.Accepts(provided))
                return Results.Json(new { error = "admin token missing or invalid" }, statusCode: StatusCodes.Status401Unauthorized);
            return await next(context);
        });

        // The conversation. The dashboard writes into it and reads it; every door sees the same threads, because
        // the messages live here and not in a client.
        group.MapGet("/chat", async (string? thread, int? limit) =>
        {
            // The core owns the messages, so it answers the read too when it came up with the host. A configured core that
            // will not answer is a sentence the dashboard shows; the local read below is for a machine with no core, where
            // the host is the only reader and writer there is.
            if (coreAdmin is { IsConfigured: true })
            {
                var answer = await coreAdmin.ChatAsync(thread, limit);
                if (!answer.Ok)
                    return Results.Json(new { error = answer.Error ?? "the conversation could not be read" }, statusCode: 503);
                return Results.Json(answer.Data);
            }
            var messages = Bridge.Core.Data.ChatStore.Read(db, thread, limit ?? 50);
            var files = Bridge.Core.Data.ChatAttachments.ForThread(db,
                string.IsNullOrWhiteSpace(thread) ? Bridge.Core.Data.ChatStore.DefaultThread : thread!.Trim().ToLowerInvariant());
            return Results.Json(new
            {
                thread = string.IsNullOrWhiteSpace(thread) ? Bridge.Core.Data.ChatStore.DefaultThread : thread,
                threads = Bridge.Core.Data.ChatStore.Threads(db).Select(t => new
                {
                    thread = t.Thread, messages = t.Count, at = t.At.ToString("O"),
                    unread = Bridge.Core.Data.ChatReads.Unread(db, Bridge.Core.Data.ChatReads.Owner, t.Thread)
                }),
                unread = Bridge.Core.Data.ChatReads.Unread(db, Bridge.Core.Data.ChatReads.Owner,
                    string.IsNullOrWhiteSpace(thread) ? Bridge.Core.Data.ChatStore.DefaultThread : thread!.Trim().ToLowerInvariant()),
                messages = messages.Select(m => new
                {
                    id = m.Id, author = m.Author, at = m.At.ToString("O"), text = m.Body, thread = m.Thread,
                    attachments = files.TryGetValue(m.Id, out var attached)
                        ? attached.Select(a => new { id = a.Id, name = a.Filename, size = a.ByteSize, mime = a.MimeType })
                        : Enumerable.Empty<object>()
                })
            });
        });

        group.MapPost("/chat", async (ChatPost request) =>
        {
            var text = (request?.Text ?? "").Trim();
            if (text.Length == 0) return Results.Json(new { error = "a message needs something in it" }, statusCode: 400);

            // One writer of the conversation. When the core is running it owns the messages, so the dashboard and the
            // phone ask it to write rather than writing beside it - and a core that cannot answer is a sentence the
            // person reads, with the text still in their box, instead of a message that went somewhere else.
            if (core is { IsConfigured: true })
            {
                var arguments = new System.Text.Json.Nodes.JsonObject
                {
                    ["text"] = text,
                    ["thread"] = request!.Thread,
                    ["author"] = string.IsNullOrWhiteSpace(request.Author) ? "owner" : request.Author,
                    ["file"] = request.File
                };
                var answer = await core.CallAsync("chat.post", arguments);
                if (!answer.Ok)
                {
                    audit.Record("dashboard", "chat.post", "core-refused", target: request.Thread, detail: answer.Error ?? "");
                    return Results.Json(new { error = answer.Error }, statusCode: StatusCodes.Status503ServiceUnavailable);
                }
                audit.Record("dashboard", "chat.post", "posted-through-core", target: request.Thread,
                    detail: answer.Data?["id"]?.ToString() ?? "");
                return Results.Json(answer.Data);
            }

            var message = Bridge.Core.Data.ChatStore.Add(db, request!.Thread,
                string.IsNullOrWhiteSpace(request.Author) ? "owner" : request.Author!, text, DateTimeOffset.UtcNow);
            audit.Record("dashboard", "chat.post", "posted", target: message.Thread, detail: message.Id);

            if (string.IsNullOrWhiteSpace(request.File))
                return Results.Json(new { id = message.Id, thread = message.Thread, at = message.At.ToString("O") });

            var (attachment, refusal) = Bridge.Core.Data.ChatAttachments.Attach(db,
                Bridge.Core.Data.ChatAttachments.DataDirectoryOf(db), message.Id, request.File!, message.At);
            if (attachment is null)
            {
                audit.Record("dashboard", "chat.post", "attachment-refused", target: message.Thread, detail: refusal);
                return Results.Json(new { id = message.Id, thread = message.Thread, at = message.At.ToString("O"), attachment_refused = refusal });
            }
            audit.Record("dashboard", "chat.post", "attached", target: message.Thread, detail: attachment.Id + ", " + attachment.ByteSize + " bytes");
            return Results.Json(new
            {
                id = message.Id, thread = message.Thread, at = message.At.ToString("O"),
                attachment = new { id = attachment.Id, name = attachment.Filename, size = attachment.ByteSize }
            });
        });

        // The owner has read a thread. Kept in the bridge, not in the window, so the count is still right after the
        // window is closed and opened again tomorrow.
        group.MapPost("/chat/read", async (ChatRead request) =>
        {
            // The watermark is the core's to write when it came up with the host, because the core is what measures the
            // unread count against it. A configured core that will not take it is a sentence; the local write below is for a
            // machine with no core, where the host is the only reader and writer there is.
            if (coreAdmin is { IsConfigured: true })
            {
                var answer = await coreAdmin.MarkChatReadAsync(request?.Thread);
                if (!answer.Ok)
                    return Results.Json(new { error = answer.Error ?? "the thread could not be marked read" }, statusCode: 503);
                return Results.Json(answer.Data);
            }
            var thread = string.IsNullOrWhiteSpace(request?.Thread)
                ? Bridge.Core.Data.ChatStore.DefaultThread
                : request!.Thread!.Trim().ToLowerInvariant();
            Bridge.Core.Data.ChatReads.MarkRead(db, Bridge.Core.Data.ChatReads.Owner, thread, DateTimeOffset.UtcNow);
            return Results.Json(new { thread, unread = 0 });
        });

        // One attachment, as bytes. The dashboard opens it; nothing on the tunnel origin can, because the phone page's
        // route list is a separate allow-list and this is not on it.
        group.MapGet("/chat/file/{id}", async (string id) =>
        {
            // The bytes are the core's to serve when it came up with the host: it owns the conversation and the rows that
            // name the files. A core that cannot answer is a sentence; a machine with no core keeps the local read.
            if (coreAdmin is { IsConfigured: true })
            {
                var file = await coreAdmin.ChatFileAsync(id);
                if (file.Error is not null)
                    return Results.Json(new { error = file.Error }, statusCode: 503);
                if (file.File is null) return Results.NotFound();
                return Results.File(file.File.Bytes, file.File.ContentType, file.File.FileName);
            }
            var attachment = Bridge.Core.Data.ChatAttachments.ById(db, id);
            if (attachment is null) return Results.NotFound();
            var path = Bridge.Core.Data.ChatAttachments.PathOf(Bridge.Core.Data.ChatAttachments.DataDirectoryOf(db), attachment);
            if (path.Length == 0) return Results.NotFound();
            return Results.File(path, attachment.MimeType, attachment.Filename);
        });

        // The browser half, as a state: whether a browser with the extension is attached right now, and where
        // the extension and its manifest live, so the card can name the folder to pick instead of describing it.
        // The connection is real - the extension says hello through the native host when Chrome starts it - and
        // "connected" is that hello seen recently, not a setting someone turned on.
        group.MapGet("/browser/status", (Bridge.Mcp.Browser.BrowserController browser) =>
        {
            var install = AppContext.BaseDirectory;
            var extension = Path.Combine(install, "browser-extension");
            return Results.Json(new
            {
                connected = browser.IsConnected,
                extensions = browser.Connected,
                requests = browser.Requests,
                extensionPath = extension,
                extensionInstalled = Directory.Exists(extension),
                manifestPath = Bridge.Mcp.Browser.BrowserHostRegistration.ManifestPath(install)
            });
        });

        // The OmniLink peer, as a state rather than a feature switch: unavailable carries the reason, so
        // the dashboard can say why instead of showing an empty panel.
        group.MapGet("/omni/status", (OmniSidecarHost omni) => Results.Json(omni.State));

        // Pairing a peer is a decision, so it is a route with two answers. The sidecar trusts only what it
        // has been told to trust; what it refused is listed here, and pressing approve is the only thing in
        // the product that writes a pin. A device that connects first is not trusted first.
        group.MapGet("/omni/peers", () =>
        {
            var directory = OmniPeerStore.DirectoryFor(options);
            return Results.Json(new
            {
                pinned = OmniPeerStore.PinnedPeers(directory).Select(p => new { fingerprint = p.Fingerprint, tier = p.TierName }),
                pending = OmniPeerStore.Pending(directory),
                rejected = OmniPeerStore.Rejected(directory)
            });
        });

        group.MapPost("/omni/peers/approve", (PeerDecision request) =>
        {
            var fingerprint = request?.Fingerprint ?? "";
            var tier = string.Equals(request?.Tier, "trusted_partner", StringComparison.OrdinalIgnoreCase)
                ? OmniPeerTier.TrustedPartner
                : OmniPeerTier.Paired;
            if (!OmniPeerStore.Approve(OmniPeerStore.DirectoryFor(options), fingerprint, out var error, tier))
                return Results.Json(new { error }, statusCode: StatusCodes.Status400BadRequest);
            var clean = fingerprint.Trim().ToLowerInvariant();
            audit.Record("dashboard", "omni.peer", "approved", target: clean,
                detail: "the owner pinned a peer key as " + (tier == OmniPeerTier.TrustedPartner ? "trusted partner" : "paired"));
            return Results.Json(new { approved = clean, tier = tier == OmniPeerTier.TrustedPartner ? "trusted_partner" : "paired" });
        });

        group.MapPost("/omni/peers/reject", (PeerDecision request) =>
        {
            var fingerprint = request?.Fingerprint ?? "";
            if (!OmniPeerStore.Reject(OmniPeerStore.DirectoryFor(options), fingerprint, out var error))
                return Results.Json(new { error }, statusCode: StatusCodes.Status400BadRequest);
            var clean = fingerprint.Trim().ToLowerInvariant();
            audit.Record("dashboard", "omni.peer", "rejected", target: clean,
                detail: "the owner refused a peer key");
            return Results.Json(new { rejected = clean });
        });

        group.MapGet("/status", (Bridge.Mcp.Browser.BrowserController browser) =>
        {
            var (running, pending) = CountTasks(db);
            var d = runtime.Device;
            var device = new DeviceDto(d.Id, d.Name, d.Os, d.OsVersion, d.Architecture, d.UserName, d.IsElevated,
                d.FirstSeen.ToString("O"), d.LastSeen.ToString("O"));

            var status = new BridgeStatusDto(
                BridgeVersion: runtime.BridgeVersion,
                ProductName: BridgePaths.ProductName,
                UptimeSeconds: runtime.UptimeSeconds,
                ListeningOn: runtime.ListeningOn,
                McpEndpoint: runtime.McpEndpoint,
                HttpsEnabled: options.Server.RequireHttps,
                OAuthEnabled: options.Security.RequireOAuth,
                ActiveProfile: runtime.ActiveProfile,
                ToolsTotal: runtime.ToolsTotal,
                TasksRunning: running,
                TasksPending: pending,
                ConnectionsActive: runtime.ConnectionsActive,
                LastAuditAt: audit.LastTimestamp(),
                Device: device,
                Network: LastNetwork(db),
                IdentityStore: OmniIdentityVault.StoreKind,
                BrowserConnected: browser.IsConnected,
                BrowserExtensions: browser.Connected.ToArray());
            return Results.Json(status);
        });

        group.MapGet("/connections", (int? limit) =>
        {
            // The client's name travels with the row. A connection card that shows only an identifier makes the reader
            // look it up somewhere else; the name is what makes "who is talking to my machine" answerable at a glance.
            var names = new Dictionary<string, string>(StringComparer.Ordinal);
            if (app.Services.GetService(typeof(OAuthService)) is OAuthService oauth)
            {
                foreach (var client in oauth.ListClients(500))
                    names[client.ClientId] = client.ClientName;
            }
            var rows = Sql.Query(db.Open(), """
                SELECT ts, client_id, kind, remote_address, outcome, detail
                FROM connection_event ORDER BY id DESC LIMIT $limit
                """, r => new ConnectionRowDto(
                    r.GetString(0), r.GetStringOrNull("client_id"), r.GetString(2), r.GetStringOrNull("remote_address"),
                    r.GetString(4), r.GetString(5),
                    r.GetStringOrNull("client_id") is { } id && names.TryGetValue(id, out var name) ? name : null),
                ("$limit", Math.Clamp(limit ?? 100, 1, 1000)));
            return Results.Json(rows);
        });

        // Who may act through this bridge, and what each of them may do. A card that names a client needs a list of
        // clients to name from, and revoking one is a decision the owner makes on this machine - never through the tunnel.
        group.MapGet("/clients", () =>
        {
            var oauth = app.Services.GetRequiredService<OAuthService>();
            var clients = oauth.ListClients();
            var live = new Dictionary<string, int>(StringComparer.Ordinal);
            using (var conn = db.Open())
            {
                foreach (var row in Sql.Query(conn, """
                    SELECT client_id, COUNT(*) FROM oauth_token
                    WHERE revoked_at IS NULL AND expires_at > $now
                    GROUP BY client_id
                    """, r => (Client: r.GetString(0), Count: (int)r.GetInt64(1)),
                    ("$now", DateTimeOffset.UtcNow.ToString("O"))))
                {
                    live[row.Client] = row.Count;
                }
            }
            return Results.Json(new
            {
                clients = clients.Select(c => new
                {
                    id = c.ClientId,
                    name = c.ClientName,
                    kind = c.Kind,
                    access = c.Access,
                    revoked = c.IsRevoked,
                    revokedAt = c.RevokedAt?.ToString("O"),
                    createdAt = c.CreatedAt.ToString("O"),
                    lastSeenAt = c.LastSeenAt?.ToString("O"),
                    liveTokens = live.TryGetValue(c.ClientId, out var count) ? count : 0
                })
            });
        });

        // The bridge's own machine gets one client that does not have to walk a browser round trip every month. The token
        // is written to a file only this account can read and never into a response body or a log: the dashboard shows
        // where it is, not what it says.
        group.MapPost("/clients/local", () =>
        {
            var oauth = app.Services.GetRequiredService<OAuthService>();
            var client = oauth.EnsureLocalClient("this machine");
            var issued = oauth.IssueLocalToken(client.ClientId, accessLifetimeSeconds: 30 * 24 * 3600,
                refreshLifetimeSeconds: 365 * 24 * 3600);
            if (issued is null) return Results.Json(new { error = "the local client could not be issued a token" }, statusCode: 409);

            var path = Path.Combine(options.DataDirectory, "local-client.json");
            Directory.CreateDirectory(options.DataDirectory);
            var expiresAt = DateTimeOffset.UtcNow.AddSeconds(issued.ExpiresIn);
            var body = JsonSerializer.Serialize(new
            {
                client_id = client.ClientId,
                client_name = client.ClientName,
                access_token = issued.AccessToken,
                refresh_token = issued.RefreshToken,
                expires_at = expiresAt.ToString("O"),
                note = "the bridge's own client on this machine; loopback only. Treat this file as a password."
            });
            File.WriteAllText(path, body);
            try
            {
                if (!OperatingSystem.IsWindows())
                    File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
            catch (Exception)
            {
                // The mode is a second lock, not the lock: the file lives in the data directory the account already owns.
            }

            audit.Record("clients", "client.local", "issued", target: client.ClientId,
                detail: "a long-lived token for this machine's own client was written to " + Path.GetFileName(path)
                        + ", valid until " + expiresAt.ToString("O"));
            return Results.Json(new
            {
                id = client.ClientId,
                name = client.ClientName,
                kind = client.Kind,
                access = client.Access,
                file = path,
                expiresAt = expiresAt.ToString("O")
            });
        });

        // Revoking a client is revoking one client: its record is marked, its tokens are revoked with it, and every other
        // client keeps working. The journal records the name so the owner can read back who was cut off.
        group.MapPost("/clients/{id}/revoke", async (string id) =>
        {
            var oauth = app.Services.GetRequiredService<OAuthService>();
            var revoked = oauth.GetClient(id);
            if (revoked is null) return Results.Json(new { error = "no such client" }, statusCode: 404);
            await Writes().RevokeClientAsync(id);
            revoked = oauth.GetClient(id);

            // Deleting the token does not stop work that is already inside a tool, so the calls this client has running
            // are cancelled here, and the requests of its still waiting for the owner are closed as revoked. Both counts
            // are journalled: "it was revoked" and "what that stopped" are different facts.
            var calls = (app.Services.GetService(typeof(Bridge.Mcp.Security.ClientCallRegistry))
                as Bridge.Mcp.Security.ClientCallRegistry)?.Cancel(revoked.ClientId) ?? 0;
            var waitingClosed = (app.Services.GetService(typeof(ConfirmationGate)) as ConfirmationGate)
                ?.CancelForClient(revoked.ClientId) ?? 0;

            audit.Record("clients", "client.revoked", "revoked", target: revoked.ClientId,
                detail: revoked.ClientName + " was revoked on this machine; its tokens stop working now"
                        + (calls > 0 ? "; " + calls + " call(s) in flight were stopped and their writes did not finish" : "")
                        + (waitingClosed > 0 ? "; " + waitingClosed + " waiting request(s) were closed" : ""));
            return Results.Json(new
            {
                id = revoked.ClientId,
                name = revoked.ClientName,
                revoked = revoked.IsRevoked,
                revokedAt = revoked.RevokedAt?.ToString("O"),
                stoppedCalls = calls,
                closedRequests = waitingClosed
            });
        });

        // What a client may do: read and ask, or read only. Anything else is refused with the sentence rather than
        // silently coerced, because a client whose reach was quietly changed is a client nobody can reason about.
        group.MapPost("/clients/{id}/access", async (string id, HttpRequest request) =>
        {
            var oauth = app.Services.GetRequiredService<OAuthService>();
            string access = "";
            try
            {
                using var document = await JsonDocument.ParseAsync(request.Body);
                if (document.RootElement.TryGetProperty("access", out var value) && value.ValueKind == JsonValueKind.String)
                    access = value.GetString() ?? "";
            }
            catch (JsonException)
            {
                return Results.Json(new { error = "the body was not JSON" }, statusCode: 400);
            }

            var (narrowed, known, refusal) = await Writes().SetClientAccessAsync(id, access);
            if (narrowed is null)
            {
                return known
                    ? Results.Json(new { error = refusal }, statusCode: 400)
                    : Results.Json(new { error = "no such client" }, statusCode: 404);
            }
            var record = oauth.GetClient(id);
            audit.Record("clients", "client.access", narrowed, target: id,
                detail: (record?.ClientName ?? id) + " is now " + narrowed);
            return Results.Json(new { id, name = record?.ClientName, access = narrowed });
        });

        group.MapGet("/permissions", () =>
        {
            using var conn = db.Open();
            var rows = Sql.Query(conn, """
                SELECT t.tool_name, t.allowed, t.requires_elevation, p.name AS profile_name
                FROM tool_authorization t
                JOIN permission_profile p ON p.id = t.profile_id
                WHERE p.name = $profile
                ORDER BY t.tool_name
                """, r => new PermissionRowDto(
                    r.GetString(0),
                    ToolCatalog.Find(r.GetString(0))?.Category.ToString() ?? "Unknown",
                    r.GetBool("allowed"),
                    r.GetBool("requires_elevation"),
                    r.GetString(3)), ("$profile", runtime.ActiveProfile));
            return Results.Json(rows);
        });

        group.MapGet("/tasks", (int? limit) =>
        {
            var rows = Sql.Query(db.Open(), """
                SELECT id, state, tool_name, attempts, max_attempts, created_at, updated_at, error
                FROM task ORDER BY created_at DESC LIMIT $limit
                """, r => new TaskRowDto(
                    r.GetString(0), r.GetString(1), r.GetString(2), r.GetIntOrZero("attempts"), r.GetIntOrZero("max_attempts"),
                    r.GetString(5), r.GetString(6), r.GetStringOrNull("error")), ("$limit", Math.Clamp(limit ?? 100, 1, 1000)));
            return Results.Json(rows);
        });

        // Files that arrived from a peer. Read back out of the journal rather than a second store: the journal
        // is already the record of what happened, and a file that landed without a row there is a file nobody
        // can review. The detail is the JSON the receiver wrote.
        group.MapGet("/transfers", (int? limit) =>
        {
            var rows = audit.Tail(Math.Clamp(limit ?? 200, 1, 1000))
                // Only the rows the receiver wrote: the approval for a transfer carries the same tool name, and
                // an approval is not a file that arrived.
                .Where(e => string.Equals(e.ToolName, OmniTransferApprovals.Tool, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(e.Action, "transfer", StringComparison.OrdinalIgnoreCase))
                .Select(e =>
                {
                    string peer = "", file = "", path = "";
                    long bytes = 0;
                    try
                    {
                        using var detail = JsonDocument.Parse(e.Detail);
                        var root = detail.RootElement;
                        if (root.TryGetProperty("peer", out var p)) peer = p.GetString() ?? "";
                        if (root.TryGetProperty("file", out var f)) file = f.GetString() ?? "";
                        if (root.TryGetProperty("path", out var pa)) path = pa.GetString() ?? "";
                        if (root.TryGetProperty("bytes", out var b) && b.TryGetInt64(out var value)) bytes = value;
                    }
                    catch (JsonException)
                    {
                        // An older row, or one written by hand: still worth showing, with what it says.
                        file = e.Detail;
                    }
                    return new FileTransferRowDto(e.Ts.ToString("O"), peer, file, bytes, path);
                })
                .ToList();
            return Results.Json(rows);
        });

        group.MapGet("/log", (int? limit) =>
        {
            var rows = audit.Tail(Math.Clamp(limit ?? 200, 1, 1000))
                .Select(e => new LogRowDto(e.Ts.ToString("O"), e.Actor, e.Action, e.ToolName, e.Decision, e.Detail))
                .ToList();
            return Results.Json(rows);
        });

        // How much the log above is a tail of. A separate route rather than a field on /log: the array shape is what
        // the WPF dashboard and the tests already read, and folding a number into it would break both readers for a
        // fact that is not about the rows themselves. Read-only and behind the same dashboard token as the rest.
        group.MapGet("/log/total", () => Results.Json(new { total = audit.Count() }));

        // What the tasks are doing right now: their steps and the last lines they wrote, sanitized for a
        // screen that is not the owner's own desk. Read-only, and loopback-only like the rest of this group.
        group.MapGet("/progress", () =>
        {
            var rows = ProgressProjection.Recent(db, audit);
            return Results.Json(rows);
        });

        group.MapGet("/network", () => Results.Json(LastNetwork(db)));

        // The read-only page a phone can open. The link carries its own token, and this is the one place
        // it is allowed to appear: the admin API is loopback-only and gated by the dashboard token, while
        // the page itself is mounted on the tunnel origin. Regenerating kills the old link at once.
        group.MapGet("/mobile", async (TunnelState tunnel) => Results.Json(await MobileStatusAsync(options, tunnel, coreAdmin)));

        // A code for the phone to type once. Short-lived and single use; asking for a new one replaces
        // whatever was there, so a code read out over someone's shoulder stops working the moment the
        // owner presses the button again.
        // The switch that used to be a hand edit and a restart. It writes the file the next start reads
        // and applies the value to the running options, so the page answers the moment it is pressed.
        group.MapPost("/mobile/enable", (MobileEnable request) =>
        {
            var wanted = request?.Enabled ?? true;
            var previous = options.Mobile.Enabled;
            var path = BridgeConfigWriter.SetMobileEnabled(options.DataDirectory, wanted);
            options.Mobile.Enabled = wanted;
            audit.Record("dashboard", "mobile.setting", "changed",
                detail: "the phone page was " + (wanted ? "enabled" : "disabled") +
                        " (was " + (previous ? "enabled" : "disabled") + "); written to " + path);
            return Results.Json(new { enabled = options.Mobile.Enabled, previous, config = path });
        });

        group.MapPost("/mobile/pairing", async (TunnelState tunnel) =>
        {
            // The core mints the code, because the core is what reads it back when the phone types it. One mint, one
            // writer: a code two processes could make is a code whose file belongs to whichever wrote last.
            if (coreAdmin is { IsConfigured: true })
            {
                var minted = await coreAdmin.MintPairingCodeAsync();
                if (!minted.Ok)
                    return Results.Json(new { error = minted.Error ?? "the code could not be issued" }, statusCode: 502);
                audit.Record("dashboard", "mobile.pairing", "issued", detail: "a one-time pairing code was issued for the mobile page");
                return Results.Json(minted.Data);
            }

            MobilePairingCodeStore.Mint(options.DataDirectory, DateTimeOffset.UtcNow);
            audit.Record("dashboard", "mobile.pairing", "issued", detail: "a one-time pairing code was issued for the mobile page");
            return Results.Json(await MobileStatusAsync(options, tunnel, coreAdmin));
        });

        // One press per phone: the owner sees a label and a time, and cuts off the one he does not recognise
        // without logging out the phone in his hand.
        group.MapPost("/mobile/session/{id}/revoke", async (string id, TunnelState tunnel) =>
        {
            var revoked = MobileSessionStore.Revoke(options.DataDirectory, id);
            audit.Record("dashboard", "mobile.session", revoked ? "revoked" : "not found",
                detail: revoked ? "one phone session was revoked" : "no session had that id");
            return Results.Json(await MobileStatusAsync(options, tunnel, coreAdmin), statusCode: revoked ? 200 : 404);
        });

        group.MapPost("/mobile/token", async (TunnelState tunnel) =>
        {
            var count = MobileSessionStore.RevokeAll(options.DataDirectory);
            audit.Record("dashboard", "mobile.token", "regenerated",
                detail: count + " phone session(s) revoked; a phone needs a new pairing code");
            return Results.Json(await MobileStatusAsync(options, tunnel, coreAdmin));
        });

        group.MapPost("/pairing", async () =>
        {
            var pairing = await Writes().CreatePairingAsync("dashboard pairing", options.Security.PairingWindowSeconds);
            var (code, expires) = (pairing.Code, pairing.Expires);
            if (code is null) return Results.Json(new { error = "the bridge could not issue a pairing code" }, statusCode: 503);
            // The plaintext copy the phone page shows, so the owner can hand one line to an agent instead of
            // assembling four. Same lifetime, and the redemption below deletes it.
            Bridge.Core.Security.ClientPairingCodeStore.Mint(options.DataDirectory, code, expires);
            audit.Record("dashboard", "pairing_code", "issued", detail: "expires " + expires.ToString("O"));
            return Results.Json(new
            {
                code,
                // camelCase like every other field on this API. It was expires_at, and the dashboard's
                // record - ExpiresAt - never bound it, so the pairing card printed "Valid until -" with a
                // dash where the time belongs and nobody could tell whether the code expired.
                expiresAt = expires.ToString("O"),
                note = "Paste this one-time code into the client to pair it without a browser flow."
            });
        });

        // The administrator switch, with the two facts that make it meaningful: how many tools it governs,
        // and when one of them last ran. A switch with no evidence behind it is a promise, not a control.
        group.MapGet("/elevation", (ElevationGate gate) =>
        {
            var governed = ToolCatalog.All.Where(t => t.RequiresElevation).Select(t => t.Name).ToArray();
            string? lastAt = null;
            string? lastTool = null;
            try
            {
                using var conn = db.Open();
                var rows = Sql.Query(conn, """
                    SELECT ts, tool_name FROM audit_event
                    WHERE decision = 'ok' AND tool_name IS NOT NULL
                    ORDER BY id DESC LIMIT 200
                    """, r => (Ts: r.GetString(0), Tool: r.GetString(1)));
                var match = rows.FirstOrDefault(r => governed.Contains(r.Tool));
                if (match.Tool is not null) { lastAt = match.Ts; lastTool = match.Tool; }
            }
            catch
            {
                // An unreadable journal must not hide the switch itself.
            }
            return Results.Json(new
            {
                enabled = gate.IsEnabled(),
                governedTools = governed,
                lastElevatedAt = lastAt,
                lastElevatedTool = lastTool
            });
        });

        group.MapPost("/elevation", async (ElevationGate gate, ElevationChange request) =>
        {
            var wanted = request?.Enabled ?? true;
            bool previous;
            bool enabled;
            // The row is the core's to write when the core came up with the host, exactly as the confirmation switch is. A
            // configured core that will not take the write is a sentence the dashboard shows rather than a quiet local
            // write beside the core's own; with no core on the machine the host is the only writer there is.
            if (coreAdmin is { IsConfigured: true })
            {
                var answer = await coreAdmin.SetElevationAsync(wanted);
                if (!answer.Ok)
                    return Results.Json(new { error = answer.Error ?? "the administrator switch could not be written" }, statusCode: 503);
                enabled = answer.Data?["enabled"]?.GetValue<bool>() ?? wanted;
                previous = answer.Data?["previous"]?.GetValue<bool>() ?? gate.IsEnabled();
            }
            else
            {
                previous = gate.Set(wanted);
                enabled = gate.IsEnabled();
            }
            audit.Record("dashboard", "elevation.setting", "changed",
                detail: "elevated actions " + (enabled ? "enabled" : "disabled") +
                        " (was " + (previous ? "enabled" : "disabled") + ")");
            return Results.Json(new { enabled, previous });
        });

        // The list the phone may start from. Written here, on the machine, and only here: a saved task is
        // the owner saying "this, again, without asking me", so it may never name a tool the phone cannot
        // answer for, and it may never need the gate - otherwise the phone would be asking itself.
        group.MapGet("/saved-tasks", () => Results.Json(new
        {
            tasks = SavedTaskStore.ReadAll(options.DataDirectory),
            limit = SavedTaskStore.MaxEntries
        }));

        group.MapPost("/saved-tasks", (SavedTaskRequest request) =>
        {
            var tool = request?.Tool ?? "";
            if (!ConfirmationGate.CanStartFromPhone(tool))
                return Results.Json(new { error = "that tool has to be run from the machine, or needs your confirmation each time, so it cannot be saved for the phone" },
                    statusCode: StatusCodes.Status400BadRequest);

            var entry = SavedTaskStore.Add(options.DataDirectory, request?.Name, tool, request?.Arguments, DateTimeOffset.UtcNow, out var error);
            if (entry is null) return Results.Json(new { error }, statusCode: StatusCodes.Status400BadRequest);
            audit.Record("dashboard", "saved_task", "created", toolName: entry.Tool, target: entry.Id,
                detail: "a phone may start " + entry.Name);
            return Results.Json(new { task = entry });
        });

        group.MapPost("/saved-tasks/{id}/remove", (string id) =>
        {
            if (!SavedTaskStore.Remove(options.DataDirectory, id))
                return Results.Json(new { error = "no saved task with that id" }, statusCode: StatusCodes.Status404NotFound);
            audit.Record("dashboard", "saved_task", "removed", target: id, detail: "a phone may no longer start it");
            return Results.Json(new { removed = id });
        });

        // Standing grants: the owner's answer to "do not ask me about this one again for the next hour".
        // Per-call stays the default; a grant is named, has an end, and every use is a journal row.
        // Ending a session, not a pairing: removing a pin stops the next connection, this stops the one that
        // is already open. Written down, because a connection that ended has to be explainable later.
        group.MapPost("/omni/disconnect", (DisconnectRequest request, OmniSidecarHost omni) =>
        {
            if (!omni.Disconnect(request?.Peer, out var error))
                return Results.Json(new { error }, statusCode: StatusCodes.Status400BadRequest);
            audit.Record("dashboard", "omni.session", "disconnected", target: request?.Peer ?? "",
                detail: "the owner ended a live peer session");
            return Results.Json(new { disconnected = request?.Peer });
        });

        group.MapGet("/grants", () => Results.Json(new
        {
            grants = GrantStore.ReadAll(options.DataDirectory)
                .Select(g => new { id = g.Id, tool = g.Tool, target = g.Target, createdAt = g.CreatedAt, expiresAt = g.ExpiresAt, uses = g.Uses }),
            maxMinutes = GrantStore.MaxMinutes,
            maxGrants = GrantStore.MaxGrants
        }));

        group.MapPost("/grants", (StandingGrantRequest request) =>
        {
            var grant = GrantStore.Add(options.DataDirectory, request?.Tool, request?.Target,
                request?.Minutes ?? 60, DateTimeOffset.UtcNow, out var error);
            if (grant is null) return Results.Json(new { error }, statusCode: StatusCodes.Status400BadRequest);
            audit.Record("dashboard", "grant", "created", toolName: grant.Tool, target: grant.Target ?? "",
                detail: "until " + grant.ExpiresAt.ToString("O"));
            return Results.Json(new { grant });
        });

        group.MapPost("/grants/{id}/revoke", (string id) =>
        {
            if (!GrantStore.Revoke(options.DataDirectory, id))
                return Results.Json(new { error = "no grant with that id" }, statusCode: StatusCodes.Status404NotFound);
            audit.Record("dashboard", "grant", "revoked", target: id, detail: "the owner ended it");
            return Results.Json(new { revoked = id });
        });

        // The confirmation gate, from the owner's side: what is waiting for him, and the two answers. A
        // change to the machine arrives here as a request with a tool and a target, not as a sentence the
        // dashboard has to interpret.
        group.MapGet("/confirmations", (ConfirmationGate gate) =>
        {
            // The card names the client, not its identifier: "a request is waiting" is not an answer to "who is asking".
            var oauth = app.Services.GetService(typeof(OAuthService)) as OAuthService;
            // Both lists: what this host is holding, and what the core asked and wrote down. A question the owner cannot
            // see is a write that waits for an answer he can never give.
            var held = gate.Waiting();
            var askedByTheCore = gate.FromStore();
            var everything = held.Concat(askedByTheCore).OrderBy(p => p.CreatedAt).ToList();
            return Results.Json(new
            {
                enabled = gate.IsEnabled(),
                waiting = everything.Select(p =>
                {
                    var record = string.IsNullOrWhiteSpace(p.Client) ? null : oauth?.GetClient(p.Client);
                    return new
                    {
                        id = p.Id,
                        tool = p.Tool,
                        target = p.Target,
                        client = p.Client,
                        clientName = record?.ClientName,
                        clientKind = record?.Kind,
                        clientRevoked = record?.IsRevoked ?? false,
                        state = p.State,
                        requestedAt = p.CreatedAt.ToString("O"),
                        expiresAt = p.ExpiresAt.ToString("O")
                    };
                }),
                covered = ConfirmationGate.CoveredTools()
            });
        });

        group.MapPost("/confirmation-switch", async (ConfirmationGate gate, ConfirmationDecision request) =>
        {
            var wanted = !string.Equals(request?.Decision, "off", StringComparison.OrdinalIgnoreCase);
            bool previous;
            bool enabled;
            // The row is the core's to write when the core came up with the host. The decision is made once, from whether
            // the core is configured - the same way the OAuth tables and the task store decide - and a configured core
            // that will not take the write is a sentence the dashboard shows, never a quiet local write beside the core's
            // own. Without a core on this machine the host is the only writer there is.
            if (coreAdmin is { IsConfigured: true })
            {
                var answer = await coreAdmin.SetConfirmationSwitchAsync(wanted);
                if (!answer.Ok)
                    return Results.Json(new { error = answer.Error ?? "the switch could not be written" }, statusCode: 503);
                enabled = answer.Data?["enabled"]?.GetValue<bool>() ?? wanted;
                previous = answer.Data?["previous"]?.GetValue<bool>() ?? gate.IsEnabled();
            }
            else
            {
                previous = gate.Set(wanted);
                enabled = gate.IsEnabled();
            }
            // One journal row, written by the side that owns the journal: the core writes the setting, the host records what
            // changed, and neither writes the other's store.
            audit.Record("dashboard", "confirmation.setting", "changed",
                detail: "confirmations " + (enabled ? "enabled" : "disabled") + " (was " + (previous ? "enabled" : "disabled") + ")");
            return Results.Json(new { enabled, previous });
        });

        group.MapPost("/confirmations/{id}", async (string id, ConfirmationGate gate, ConfirmationDecision request) =>
        {
            var approve = request?.Decision is null || string.Equals(request.Decision, "approve", StringComparison.OrdinalIgnoreCase);
            var entry = approve ? gate.Approve(id) : gate.Decline(id);
            if (entry is not null)
            {
                audit.Record("dashboard", "confirmation", approve ? "granted" : "denied",
                    toolName: entry.Tool, target: entry.Target,
                    detail: "owner " + (approve ? "approved" : "declined") + " " + entry.Tool +
                            (string.IsNullOrWhiteSpace(entry.Target) ? "" : " on " + entry.Target));
                return Results.Json(new { id = entry.Id, state = entry.State });
            }

            // Not this process's to answer. If the core asked it, the answer goes to the core - and the row it wrote is
            // what the card was drawn from, so the same words reach the same request.
            var asked = gate.FromStore().FirstOrDefault(p => p.Id == id);
            if (asked is not null && coreAdmin is { IsConfigured: true })
            {
                var answer = await coreAdmin.AnswerPendingAsync(id, approve);
                if (!answer.Ok)
                    return Results.Json(new { error = answer.Error ?? "the core did not take the answer" },
                        statusCode: StatusCodes.Status502BadGateway);
                audit.Record("dashboard", "confirmation", approve ? "granted" : "denied",
                    toolName: asked.Tool, target: asked.Target,
                    detail: "owner " + (approve ? "approved" : "declined") + " " + asked.Tool +
                            (string.IsNullOrWhiteSpace(asked.Target) ? "" : " on " + asked.Target) +
                            " (asked by the core)");
                return Results.Json(new { id, state = approve ? "approved" : "denied" });
            }
            if (asked is not null)
                return Results.Json(
                    new { error = "that request was asked by the Rust core, which is not running: start the bridge again" },
                    statusCode: StatusCodes.Status503ServiceUnavailable);

            return Results.Json(new { error = "no pending request with that id" }, statusCode: StatusCodes.Status404NotFound);
        });

        group.MapGet("/profile", () => Results.Json(new
        {
            active = runtime.ActiveProfile,
            available = ToolAuthorizer.Profiles,
            description = "Standard runs as the signed-in user. Elevated adds audited UAC elevation. OwnerFullTrust removes per-tool restrictions."
        }));

        group.MapPost("/profile", (ProfileChange request) =>
        {
            var normalized = ToolAuthorizer.Normalize(request?.Name);
            if (!ToolAuthorizer.Profiles.Contains(normalized))
                return Results.BadRequest(new { error = "unknown profile: " + request?.Name });

            using (var conn = db.Open())
            {
                Sql.Exec(conn, """
                    INSERT INTO settings (key, value, updated_at) VALUES ('permission.profile', $value, $ts)
                    ON CONFLICT(key) DO UPDATE SET value = $value, updated_at = $ts
                    """, ("$value", normalized), ("$ts", DateTimeOffset.UtcNow.ToString("O")));
            }

            var previous = runtime.ActiveProfile;
            runtime.ActiveProfile = normalized;
            audit.Record("dashboard", "profile_change", "accepted", target: normalized,
                detail: "permission profile changed from " + previous + " to " + normalized);
            return Results.Json(new { active = runtime.ActiveProfile, previous });
        });

        // ---- tunnel: the only switch that makes this machine reachable from the internet ----

        group.MapGet("/tunnel", async () =>
        {
            var state = app.Services.GetRequiredService<TunnelState>();
            // The tunnel's own state is the core's now: it holds the client, the guard and the health watch. The host keeps
            // this route and the twenty fields around it, because most of them describe the machine rather than the tunnel -
            // the stored token, the pinned agent version, the certificate, the configured hostname.
            string? stateError = null;
            bool running = state.IsRunning;
            string? publicUrl = state.PublicUrl;
            string? startedAt = state.StartedAt?.ToString("O");
            string? lastError = state.LastError;
            bool crashGuard = state.CrashGuardActive;
            bool answering = state.Reachable;
            // Which client, and where: the core resolves it now, so the host reads its answer rather than looking again in
            // its own order - two lookups is two answers to one question, and the one the tunnel actually starts is the
            // core's.
            bool clientFound = false;
            string? agentPath = null;
            if (coreAdmin is { IsConfigured: true })
            {
                var answer = await coreAdmin.StatusAsync();
                if (answer.Ok && answer.Data is JsonObject envelope)
                {
                    clientFound = envelope["clientFound"]?.GetValue<bool>() ?? false;
                    agentPath = envelope["clientPath"]?.GetValue<string>();
                }
                if (answer.Ok && answer.Data?["state"] is JsonObject tunnelState)
                {
                    running = tunnelState["running"]?.GetValue<bool>() ?? false;
                    publicUrl = tunnelState["publicUrl"]?.GetValue<string>();
                    startedAt = tunnelState["startedAt"]?.GetValue<string>();
                    lastError = tunnelState["lastError"]?.GetValue<string>();
                    crashGuard = tunnelState["crashGuard"]?.GetValue<bool>() ?? false;
                    answering = tunnelState["reachable"]?.GetValue<bool>() ?? false;
                    // The phone page offers the tunnel's address while the tunnel is up, so the host's cached view follows
                    // the core's answer here: this route is polled, and a cache that only moved on start and stop would
                    // be wrong after a restart of the host with the tunnel still running.
                    if (running && publicUrl is not null && (!state.IsRunning || state.PublicUrl != publicUrl))
                        state.MarkStarted(publicUrl!);
                    else if (!running && state.IsRunning)
                        state.MarkStopped();
                }
                else
                {
                    // A core that does not answer is not a tunnel that is down. The window shows this sentence beside a
                    // state it can no longer vouch for, rather than a stopped tunnel that reads as "your machine is off
                    // the internet" when nobody knows that.
                    stateError = answer.Error ?? "the core did not say what state the tunnel is in";
                }
            }
            var thumbprint = options.Server.RequireHttps
                ? CertificateStore.Thumbprint(BridgePaths.CertificateDirectory(options.DataDirectory))
                : null;
            return Results.Json(new
            {
                Running = running,
                PublicUrl = publicUrl,
                StartedAt = startedAt,
                LastError = lastError,
                CoreStateError = stateError,
                EnabledInConfig = options.Tunnel.Enabled,
                OriginPort = options.Tunnel.OriginPort,
                ClientFound = clientFound,
                AgentPath = agentPath,
                AutoConnect = TunnelAutoConnect.Read(options.DataDirectory),
                Provider = ProviderName(options),
                ConfiguredHostname = string.IsNullOrWhiteSpace(options.Tunnel.PublicHostname) ? null : options.Tunnel.PublicHostname,
                LastKnownAddress = Bridge.Mcp.Runtime.TunnelMemory.LastKnownAddress(options),
                AgentVersion = Bridge.Mcp.Runtime.Tunnels.NgrokAgentInstaller.PinnedVersion,
                TokenConfigured = TokenConfigured(options),
                ConfigurationHint = TokenConfigured(options) ? null : "No ngrok authtoken is stored. Paste one from your ngrok account (dashboard.ngrok.com, Your Authtoken) into the Internet Access tab. Without it the tunnel cannot start.",
                CertificateThumbprint = thumbprint,
                // Earned, not assumed. A tunnel process that is alive says nothing about whether the address it
                // reports answers: an agent that failed to open a session still prints a URL, and a screen that
                // reads "reachable from the internet" beside an address nobody answers is worse than no screen.
                // The core's own probe is the only thing that can say yes.
                ReachableFromInternet = running && publicUrl is not null && answering,
                CrashGuardActive = crashGuard,
                AddressAnswering = answering
            });
        });

        // The authtoken is a secret: it goes in once, is stored encrypted in the data directory, and is
        // never read back out to the dashboard, the audit journal or a log line.
        // Permissions one group at a time. A group that is off refuses its tools by name; the per-tool table is
        // still consulted first, so a group switch can only ever subtract.
        group.MapGet("/groups", () => Results.Json(new
        {
            groups = Bridge.Mcp.Security.ToolGroups.All.Select(name => new
            {
                name,
                allowed = Bridge.Mcp.Security.ToolGroups.IsAllowed(db, runtime.ActiveProfile, name),
                tools = Bridge.Mcp.Runtime.ToolCatalog.All
                    .Where(tool => Bridge.Mcp.Security.ToolGroups.GroupOf(tool.Name) == name)
                    .Select(tool => tool.Name)
                    .ToArray()
            })
        }));

        group.MapPost("/groups/{name}", (string name, GroupSwitchRequest request) =>
        {
            var group = (name ?? "").Trim().ToLowerInvariant();
            if (!Bridge.Mcp.Security.ToolGroups.All.Contains(group))
                return Results.BadRequest(new { error = "there is no group called " + name });
            var allowed = request?.Allowed ?? false;
            Bridge.Mcp.Security.ToolGroups.SetAllowed(db, runtime.ActiveProfile, group, allowed);
            audit.Record("dashboard", "tool_group", allowed ? "allowed" : "refused", target: group,
                detail: "the " + group + " group was turned " + (allowed ? "on" : "off") + " in the " + runtime.ActiveProfile + " profile");
            return Results.Json(new { group, allowed });
        });

        // The journal, checked rather than trusted: the dashboard shows this line, and a red one is the only
        // thing that makes a tampered row visible to the person it concerns.
        group.MapGet("/audit/verify", () =>
        {
            var report = audit.Verify();
            return Results.Json(new
            {
                ok = report.Ok,
                checkedRows = report.Checked,
                brokenAt = report.BrokenAt,
                reason = report.Reason
            });
        });

        // A new admin token, without a restart and without logging out the window that asks for it: the old
        // value stays answerable for a five minute overlap. The journal says a rotation happened, never a value.
        group.MapPost("/token/rotate", async () =>
        {
            tokens.Rotate();
            // The core is holding a snapshot of the old value. Tell it the new one now, over the door that never rotates,
            // or every admin call after the overlap would be refused - which on these routes reads as a tunnel that cannot
            // be read rather than a token that went stale.
            var pushed = coreAdmin is null || await coreAdmin.PushAdminTokenAsync(tokens.Current);
            audit.Record("dashboard", "admin_token", "rotated",
                detail: "a new admin token was written; the previous one is valid for five more minutes"
                        + (pushed ? "" : ", and the core did not take it"));
            return Results.Json(new { rotated = true, overlapMinutes = (int)tokens.Overlap.TotalMinutes, coreNotified = pushed });
        });

        group.MapPost("/tunnel/token", (TunnelTokenRequest request) =>
        {
            var token = request?.Token?.Trim();
            if (string.IsNullOrWhiteSpace(token) || token.Length < 16)
                return Results.BadRequest(new { error = "that does not look like an ngrok authtoken" });

            var path = Path.Combine(options.DataDirectory, "secrets", "ngrok.authtoken");
            Bridge.Core.Security.SecretStore.Write(path, token);
            audit.Record("dashboard", "tunnel_token", "accepted", detail: "an authtoken was stored, encrypted");
            return Results.Json(new { configured = true, provider = ProviderName(options) });
        });

        group.MapPost("/tunnel/token/clear", () =>
        {
            var path = Path.Combine(options.DataDirectory, "secrets", "ngrok.authtoken");
            Bridge.Core.Security.SecretStore.Delete(path);
            audit.Record("dashboard", "tunnel_token", "cleared", detail: "the stored authtoken was removed");
            return Results.Json(new { configured = false });
        });

        // The reserved domain is not a secret: it is the address the account owns, so it is written to the
        // config file in the clear and read back to the window. Saving it changes what the next start asks
        // the provider for; it does not touch a tunnel that is already running.
        group.MapPost("/tunnel/hostname", (TunnelHostnameRequest request) =>
        {
            var (hostname, error) = TunnelHostname.Normalize(request?.Hostname);
            if (error is not null) return Results.BadRequest(new { error });

            try
            {
                BridgeConfigWriter.SetTunnelPublicHostname(options.DataDirectory, hostname);
            }
            catch (InvalidOperationException ex)
            {
                return Results.Json(new { error = ex.Message }, statusCode: StatusCodes.Status409Conflict);
            }

            // The running options object is the one the provider reads when the tunnel starts, so the
            // change is live for the next connect without a restart.
            options.Tunnel.PublicHostname = hostname!;
            audit.Record("dashboard", "tunnel_hostname", "set", detail: "the reserved domain is now " + hostname);
            return Results.Json(new { configured = true, hostname });
        });

        group.MapPost("/tunnel/hostname/clear", () =>
        {
            try
            {
                BridgeConfigWriter.SetTunnelPublicHostname(options.DataDirectory, null);
            }
            catch (InvalidOperationException ex)
            {
                return Results.Json(new { error = ex.Message }, statusCode: StatusCodes.Status409Conflict);
            }

            options.Tunnel.PublicHostname = "";
            audit.Record("dashboard", "tunnel_hostname", "cleared", detail: "the reserved domain was removed");
            return Results.Json(new { configured = false, hostname = (string?)null });
        });

        // Fetches the ngrok agent once, on an explicit click, and refuses a file that does not match the
        // hash ngrok publishes for that release. The agent is not bundled: see NgrokAgentInstaller.
        group.MapPost("/tunnel/agent/download", async () =>
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(3) };
            var result = await Bridge.Mcp.Runtime.Tunnels.NgrokAgentInstaller.InstallAsync(
                options.DataDirectory, http, CancellationToken.None);
            audit.Record("dashboard", "tunnel_agent", result.Ok ? "installed" : "refused",
                detail: result.Ok ? "ngrok agent " + Bridge.Mcp.Runtime.Tunnels.NgrokAgentInstaller.PinnedVersion + " verified and installed" : result.Error);
            return Results.Json(new { ok = result.Ok, path = result.Path, error = result.Error },
                statusCode: result.Ok ? 200 : 502);
        });

        group.MapPost("/tunnel/start", async () =>
        {
            // The core owns the tunnel. The host asks it and relays the answer, including the sentence when it fails - a
            // start that says "ok" while nothing opened is the one thing this route must never do.
            if (coreAdmin is { IsConfigured: true })
            {
                var answer = await coreAdmin.StartAsync();
                if (!answer.Ok)
                    return Results.Json(new { Ok = false, PublicUrl = (string?)null, Error = answer.Error,
                        AutoConnect = TunnelAutoConnect.Read(options.DataDirectory) }, statusCode: 502);
                var url = answer.Data?["publicUrl"]?.GetValue<string>();
                var state = app.Services.GetRequiredService<TunnelState>();
                if (!string.IsNullOrWhiteSpace(url)) state.MarkStarted(url!);
                audit.Record("dashboard", "tunnel", "started", target: url,
                    detail: "the core opened the tunnel: the machine is reachable from the internet");
                return Results.Json(new { Ok = true, PublicUrl = url, Error = (string?)null,
                    AutoConnect = TunnelAutoConnect.Read(options.DataDirectory) });
            }

            return Results.Json(new
            {
                Ok = false,
                PublicUrl = (string?)null,
                Error = "the Rust core is not running, so the tunnel cannot be started: the tunnel is served by the core",
                AutoConnect = TunnelAutoConnect.Read(options.DataDirectory)
            }, statusCode: 503);
            // Connecting is one decision about one session of exposure. It used to also record "reconnect me
            // after a restart", which is how a public address came back with nobody at the keyboard; that
            // record is no longer written here, and nothing reads it to start anything.
            return Results.Json(new { Ok = false, PublicUrl = (string?)null, Error = "unreachable", AutoConnect = false }, statusCode: 503);
        });

        // Start with Windows: a per-user Run value, off until the owner ticks the box. It launches the
        // host at sign-in and nothing else - the tunnel keeps its own flag, so starting the bridge never
        // exposes the machine. The uninstaller deletes this value; see StartupRegistration for why it is
        // sign-in and not a service.
        group.MapGet("/startup", () => Results.Json(new
        {
            Supported = StartupRegistration.IsSupported,
            Enabled = StartupRegistration.IsSupported && StartupRegistration.IsEnabled()
        }));

        group.MapPost("/startup", (StartupRequest? request) =>
        {
            var wanted = request?.Enabled ?? false;
            if (!StartupRegistration.IsSupported)
                return Results.Json(new { enabled = false, supported = false,
                    detail = "this build only registers a start-up entry on Windows" });

            var host = Path.Combine(AppContext.BaseDirectory, "InstinctBridgeX.exe");
            var ok = wanted ? StartupRegistration.Enable(host) : StartupRegistration.Disable();
            audit.Record("dashboard", "startup", ok ? (wanted ? "enabled" : "disabled") : "failed",
                target: StartupRegistration.ValueName,
                detail: wanted
                    ? "the bridge will start when the owner signs in; the tunnel keeps its own flag"
                    : "the bridge will not start by itself at sign-in");
            return Results.Json(new { enabled = StartupRegistration.IsEnabled(), supported = true });
        });

        group.MapPost("/tunnel/auto-connect", (AutoConnectRequest? request) =>
        {
            var enabled = request?.Enabled ?? false;
            TunnelAutoConnect.Write(options.DataDirectory, enabled);
            audit.Record("dashboard", "tunnel", enabled ? "auto-connect-on" : "auto-connect-off",
                detail: enabled
                    ? "the tunnel will come back by itself after a restart"
                    : "the tunnel will stay down after a restart until it is connected by hand");
            return Results.Json(new { autoConnect = TunnelAutoConnect.Read(options.DataDirectory) });
        });

        group.MapPost("/tunnel/stop", async () =>
        {
            if (coreAdmin is { IsConfigured: true })
            {
                var answer = await coreAdmin.StopAsync();
                var stateNow = app.Services.GetRequiredService<TunnelState>();
                var okNow = answer.Ok;
                if (okNow) stateNow.MarkStopped();
                audit.Record("dashboard", "tunnel", okNow ? "stopped" : "stop-unconfirmed",
                    detail: okNow
                        ? "the core stopped the tunnel and the public address no longer answers"
                        : "the stop could not be confirmed: " + (answer.Error ?? "no answer from the core"));
                return Results.Json(new
                {
                    Ok = okNow,
                    Error = answer.Error,
                    Running = stateNow.IsRunning,
                    PublicUrl = stateNow.PublicUrl,
                    Note = okNow
                        ? "the tunnel client was killed and the public address no longer answers"
                        : "the stop could not be confirmed - treat this machine as still exposed"
                }, statusCode: okNow ? 200 : 500);
            }

            return Results.Json(new
            {
                Ok = false,
                Error = "the Rust core is not running, so the stop cannot be confirmed - treat this machine as still exposed",
                Running = (bool?)null,
                PublicUrl = (string?)null,
                Note = "the stop could not be confirmed - treat this machine as still exposed"
            }, statusCode: 503);
        });

        group.MapGet("/health", () =>
        {
            using var conn = db.Open();
            Sql.ScalarLong(conn, "SELECT 1;");
            return Results.Json(new { status = "ok", schema = runtime.SchemaVersion });
        });
    }

    public sealed record ProfileChange(string? Name);

    public sealed record TunnelTokenRequest(string? Token);

    public sealed record TunnelHostnameRequest(string? Hostname);

public sealed record AutoConnectRequest(bool Enabled);

record StartupRequest(bool Enabled);

    private static (int Running, int Pending) CountTasks(BridgeDatabase db)
    {
        try
        {
            using var conn = db.Open();
            var running = (int)Sql.ScalarLong(conn, "SELECT COUNT(*) FROM task WHERE state IN ('Running');");
            var pending = (int)Sql.ScalarLong(conn, "SELECT COUNT(*) FROM task WHERE state IN ('Pending','RecoveryRequired','Unknown');");
            return (running, pending);
        }
        catch { return (0, 0); }
    }

    private static NetworkSummaryDto? LastNetwork(BridgeDatabase db)
    {
        try
        {
            using var conn = db.Open();
            var rows = Sql.Query(conn, """
                SELECT ts, summary, classification, details_json FROM network_diagnostic ORDER BY id DESC LIMIT 1
                """, r => new { ts = r.GetString(0), summary = r.GetString(1), classification = r.GetString(2), details = r.GetString(3) });
            if (rows.Count == 0) return null;
            var row = rows[0];
            using var doc = JsonDocument.Parse(row.details);
            var root = doc.RootElement;
            string? Read(string name) => root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
            bool ReadBool(string name) => root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;
            return new NetworkSummaryDto(row.classification, Read("publicIpv4"), Read("publicIpv6"), Read("gateway"),
                Read("adapterSummary"), ReadBool("upnpAvailable"), ReadBool("mappedPort"), row.summary, row.ts);
        }
        catch { return null; }
    }
}

/// <summary>The body of POST /elevation. Absent means "turn it on", which matches the default.</summary>
public sealed record ElevationChange(bool? Enabled);

/// <summary>"approve" or "decline"; a missing decision is an approval, because the button said so.</summary>
public sealed record ConfirmationDecision(string? Decision);

/// <summary>Which peer key the owner is answering about.</summary>
public sealed record PeerDecision(string? Fingerprint, string? Tier);

/// <summary>Whether the phone page should be on.</summary>
public sealed record MobileEnable(bool? Enabled);

/// <summary>What the owner wants the phone to be able to start.</summary>
public sealed record SavedTaskRequest(string? Name, string? Tool, string? Arguments);

/// <summary>What the dashboard sends to make a standing grant: this tool, this target, for this long.</summary>
public sealed record StandingGrantRequest(string? Tool, string? Target, int? Minutes);

/// <summary>Which peer session to end. The fingerprint, or the peer id, as the dashboard shows it.</summary>
public sealed record DisconnectRequest(string? Peer);

/// <summary>One group switch. Absent means off: a request that does not say what it wants gets the safe answer.</summary>
public sealed record GroupSwitchRequest(bool? Allowed);

/// <summary>One message the owner is sending into the conversation.</summary>
public sealed record ChatPost(string? Text, string? Thread, string? Author, string? File = null);

public sealed record ChatRead(string? Thread);
