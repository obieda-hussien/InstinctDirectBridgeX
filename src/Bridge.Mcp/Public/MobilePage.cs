using System.Net;
using System.Text;
using Bridge.Core.Configuration;
using Bridge.Core.Data;
using Bridge.Core.Logging;
using Bridge.Core.Security;
using Bridge.Mcp.Omni;
using Bridge.Mcp.Runtime;
using Bridge.Mcp.Security;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace Bridge.Mcp.Public;

public sealed record MobileDevice(string Name, string Kind, string Remote, string When);

public sealed record MobileAction(string When, string Actor, string Action, string Tool, string Decision, string Detail);

/// <summary>One session, as a phone needs it: what it is, where it got to, and how long ago that was.</summary>
public sealed record MobileSession(string Id, string State, string Tool, string Age, string Note);

/// <summary>A call waiting for the owner, as the phone shows it: what it is, and what he has to sign.</summary>
public sealed record MobileApprovalRow(string Id, string Tool, string Target, string Age, string Nonce);

/// <summary>Everything the page shows. Built from the live services, never from the admin API over HTTP.</summary>
public sealed record MobileView(
    string DeviceName,
    string Version,
    long UptimeSeconds,
    string ListeningOn,
    string Profile,
    int ToolsTotal,
    bool TunnelUp,
    string TunnelUrl,
    string OmniLine,
    string LastAudit,
    int Waiting,
    /// <summary>True when this page was reached through the tunnel: what it shows is narrowed for a
    /// provider that terminates TLS and reads the traffic. On loopback nothing is hidden from the owner.</summary>
    bool ThroughTunnel,
    IReadOnlyList<MobileNote> Notes,
    IReadOnlyList<MobileApprovalRow> Approvals,
    IReadOnlyList<MobileSession> Sessions,
    IReadOnlyList<MobileDevice> Devices,
    IReadOnlyList<MobileAction> Actions,
    /// <summary>What the tasks are actually doing: their steps and the last lines they wrote, sanitized.
    /// Null means the caller did not ask for it, which keeps the record usable from a test that only cares
    /// about the rest of the page.</summary>
    IReadOnlyList<Bridge.Mcp.Admin.TaskProgress>? Progress = null);

/// <summary>
/// The page a phone can open: bridge state, paired devices, the last actions, and how many requests are
/// waiting for the owner - plus the answer to one of them. It has four POSTs and no more: a note, a
/// public signing key, an answer to a request that is already waiting, and the redemption of a scanned
/// code. It cannot start, stop, switch or create anything: an answer can only approve or deny a request
/// that exists, and only with a signature from the key the phone made.
///
/// It is off unless the owner turns it on (<c>Mobile.Enabled</c>), and while it is off no route is
/// mapped: the path answers 404 like any other unknown path, which is what the test asserts. When it is
/// on it is mounted on the tunnel origin, the only address a phone can reach, and it follows the rule the
/// rest of that surface follows: nothing here is reconnaissance beyond what the owner needs, and the only
/// secret is the token in the link.
///
/// The session is its own: expiring, revocable from the dashboard, and scoped to this page. The
/// dashboard token can change anything and is never on a phone; a link on a phone is the easiest thing in
/// this product to leave lying around in a browser history.
/// </summary>
public static class MobilePage
{
    public const string Path = "/m";
    /// <summary>Nothing on this page needs a large body: a key is a few hundred bytes and an answer is
    /// smaller still. Anything bigger is refused before it is read.</summary>
    public const long MaxBodyBytes = 8 * 1024;

    /// <summary>Where a pairing code is redeemed. Under Path, so the allow-list covers it with one entry.</summary>
    public const string PairPath = Path + "/pair";

    /// <summary>
    /// The script behind the QR page. It is its own file for the same reason the page's script is: the
    /// policy allows script from this origin and nothing else, and an inline block would be refused.
    /// </summary>
    public const string PairScanScriptPath = PairPath + ".js";

    /// <summary>Where the page fetches its contents: sealed to the phone's key, never in the clear.</summary>
    public const string StatePath = Path + "/state.json";

    /// <summary>Where the phone registers the key its page is encrypted to. Under Path, so one allow-list entry.</summary>
    public const string StateKeyPath = Path + "/statekey";

    /// <summary>The page's own script. Served from here so the policy can say 'self' and nothing else.</summary>
    public const string ScriptPath = Path + "/app.js";

    // Installed on a phone screen, the page is a PWA: a manifest, two icons, and a service worker that
    // exists only because a browser will not offer "install" without one. It caches nothing - a page that
    // shows live bridge state must never serve a stored copy of it, and a cached session page would be a
    // session left on the device after it was revoked.
    public const string ManifestPath = Path + "/manifest.webmanifest";
    public const string ServiceWorkerPath = Path + "/sw.js";
    public const string Icon192Path = Path + "/icon-192.png";
    public const string Icon512Path = Path + "/icon-512.png";

    internal const string Icon192 = "iVBORw0KGgoAAAANSUhEUgAAAMAAAADACAIAAADdvvtQAAABkElEQVR42u3ZsQnAIBBAUQ0uIFg4Too0mThNioyWHUQOhfcWiByfS3G5tp5g1GEECAgBISAEBAJCQAgIAYGAEBACQkAgIASEgBAQCAgBISAEhIBAQAgIASEgEBACQkAICASEgBAQAgIBISAEhIAQEAgIASEgBAQCQkAICAGBgBAQAkJAICAEhIAQEAgIASEgBISAQEAICAEhIBAQAkJACAgEhIAQEAICASEgBISAEBAICAGxlxLzmft7zTrYc142EH5hCAgEhIAQEAICASEgBISAEBAMKwu+KeYKmOadeMMenNY7S9tACAgBISAEBAJCQAgIAYGAEBACQkAgIASEgBAQCAgBISAEhIBAQAgIASEgEBACQkAICASEgBAQAgIBISAEhIAQEAgIASEgBAQCQkBsIdfWTQEbCAEhIAQEAkJACAgBgYAQEAJCQCAgBISAEBAICAEhIASEgEBACAgBISAQEAJCQAgIBISAEBACAgEhIASEgBAQCAgBISAEBAJCQAgIAYGAEBACQkAgIATEEn6/qAr92O8zGAAAAABJRU5ErkJggg==";
    internal const string Icon512 = "iVBORw0KGgoAAAANSUhEUgAAAgAAAAIACAIAAAB7GkOtAAAFw0lEQVR42u3XsQ2AIBRFUTEsQELBOBQ0TExDwWgOYKKlCZ4zwvvFzQ8plwOA/zlNACAAAAgAAAIAgAAAIAAACAAAAgCAAAAgAAAIAAACAIAAACAAAAgAAAIAgAAAIAAACAAAAgCAAAAgAAAIAAACACAAAAgAAAIAgAAAIAAACAAAAgCAAAAgAAAIAAACAIAAACAAAAgAAAIAgAAAIAAACAAAAgCAAAAgAAAIAAACACAAAAgAAAIAgAAAIAAACAAAAgCAAAAgAAAIAAACAIAAACAAAAgAAAIAgAAAIAAACAAAAgCAAAAgAAAIAAACAIAAAAgAAAIAgAAAIAAACAAAAgCAAAAgAAAIAAACAIAAACAAAAgAAAIAgAAAIAAACAAAAgCAAAAgAAAIAAACAIAAAAgAAAIAgAAAIAAACAAAAgCAAAAgAAAIAAACAIAAACAAAAgAAAIAgAAAIAAACAAAAgCAAAAgAAAIAAACAIAAACAAAAIAgAAAIAAACAAAAgCAAAAgAAAIAAACAIAAACAAAAgAAAIAgAAAIAAACAAAAgCAAAAgAAAIAAACAIAAACAAAAIAgAAAIAAACAAAAgCAAAAgAAAIAAACAIAAACAAAAgAAAIAgAAAIAAACAAAAgCAAAAgAAAIAAACAIAAACAAAAgAgAAAIAAACAAAAgCAAAAgAAAIAAACAIAAACAAAAgAAAIAgAAAIAAACAAAAgCAAAAgAAAIAAACAIAAACAAAAgAgAAAIAAACAAAAgCAAAAgAAAIAAACAIAAACAAAAgAAAIAgAAAIAAACAAAAgCAAAAgAAAIAAACAIAAACAAAAgAAAIAIAAACAAA24smuOtrGgE2M2ozgg8AAAEAEAAABAAAAQBAAAAQAAAEAAABAEAAABAAAAQAAAEAQAAAEAAABAAAAQBAAAAQAAAEAAABAEAAABAAAAQAAAEAEAAABAAAAQBAAAAQAAC2EU3wuVGbER70NV3WcfEBACAAAAgAAAIAgAAAIAAACAAAAgAgAAAIAAACAIAAACAAAAgAAAIAgAAAIAAACAAAAgCAAAAgAAAIAAACAIAAACAAAAgAAAIAgAAAIAAACAAAAgCAAAAIAAACAIAAACAAAAgAAAIAgAAAIAAACAAAAgCAAAAgAAAIAAACAIAAACAAAAgAAAIAgAAAIAAACAAAAgCAAAAIAAACAIAAACAAAAgAAAIAgAAAIAAACAAAAgCAAAAgAAAIAAACAIAAACAAAAgAAAIAgAAAIAAACAAAAgCAAAAgAAACAIAAACAAAAgAAAIAgAAAIAAACAAAAgCAAAAgAAAIAAACAIAAACAAAAgAAAIAgAAAIAAACAAAAgCAAAAgAAACAIAAACAAAAgAAAIAgAAAIAAACAAAAgCAAAAgAAAIAAACAIAAACAAAAgAAAIAgAAAIAAACAAAb0LKxQoAPgAABAAAAQBAAAAQAAAEAAABAEAAABAAAAQAAAEAQAAAEAAABAAAAQBAAAAQAAAEAAABAEAAABAAAAQAAAEAEAAABAAAAQBAAAAQAAAEAAABAEAAABAAAAQAAAEAQAAAEAAABAAAAQBAAAAQAAAEAAABAEAAABAAAAQAAAEAEAAABAAAAQBAAAAQAAAEAAABAEAAABAAAAQAAAEAQAAAEAAABAAAAQBAAAAQAAAEAAABAEAAABAAAAQAAAEAQAAABAAAAQBAAAAQAAAEAAABAEAAABAAAAQAAAEAQAAAEAAABAAAAQBAAAAQAAAEAAABAEAAABAAAAQAAAEAQAAABAAAAQBAAAAQAAAEAAABAEAAABAAAAQAAAEAQAAAEAAABAAAAQBAAAAQAAAEAAABAEAAABAAAAQAAAEAQAAABMAEAAIAgAAAIAAACAAAAgCAAAAgAAAIAAACAIAAACAAAAgAAAIAgAAAIAAACAAAAgCAAAAgAAAIAAACAIAAACAAAAIAgAAA8AsXNWMNfQ5DoksAAAAASUVORK5CYII=";

    public const string Manifest = """
        {
          "name": "Instinct Bridge",
          "short_name": "Bridge",
          "description": "The bridge on this machine: state, sessions and what is waiting for you.",
          "start_url": "/m",
          "scope": "/m/",
          "display": "standalone",
          "orientation": "portrait",
          "background_color": "#111418",
          "theme_color": "#111418",
          "icons": [
            { "src": "/m/icon-192.png", "sizes": "192x192", "type": "image/png", "purpose": "any" },
            { "src": "/m/icon-512.png", "sizes": "512x512", "type": "image/png", "purpose": "any" }
          ]
        }
        """;

    /// <summary>
    /// A service worker with a fetch handler and no cache. Chrome will not offer to install a page without
    /// one; this one answers every request by letting it go to the network, which is the only correct
    /// behaviour for a page whose whole job is to show what is true right now.
    /// </summary>
    public const string ServiceWorker = """
        'use strict';
        self.addEventListener('install', function () { self.skipWaiting(); });
        self.addEventListener('activate', function (event) { event.waitUntil(self.clients.claim()); });
        self.addEventListener('fetch', function () {
          // Nothing is cached, ever: this page shows live state, and a stored copy would outlive the
          // session that was allowed to see it.
        });
        """;
    /// <summary>
    /// The page a QR code opens. It carries no code in the path on purpose: the code rides in the URL
    /// fragment, which a browser never sends to a server, so it is in no request log here and none at the
    /// tunnel provider. The script reads it, strips it from the address bar, and posts it once.
    /// </summary>
    public const string PairScanPage = """
        <!doctype html><html lang="en"><head><meta charset="utf-8">
        <meta name="viewport" content="width=device-width,initial-scale=1,viewport-fit=cover">
        <meta name="theme-color" content="#111418">
        <title>Pair this phone</title><style>
        body{font:16px/1.45 -apple-system,system-ui,sans-serif;margin:0;padding:18px;background:#111;color:#e8e8e8;-webkit-text-size-adjust:100%}
        h1{font-size:18px;margin:0 0 10px}p{color:#b9b9b9}
        a{color:#8ab4f8;display:inline-block;min-height:44px;line-height:44px}
        .bad{color:#e5645c}
        </style></head><body>
        <h1>Pairing this phone</h1>
        <p id="state">Reading the code you scanned...</p>
        <p><a id="retry" href="/m" hidden>Open the bridge page</a></p>
        <script src="/m/pair.js" defer></script>
        </body></html>
        """;

    /// <summary>
    /// The whole script behind the QR page. It reads the code out of the fragment, clears the fragment from
    /// the address bar before it does anything else, posts the code once, and leaves for the page. It reads
    /// no other value and talks to nothing but this origin.
    /// </summary>
    public const string PairScanScript = """
        (function () {
          'use strict';
          var state = document.getElementById('state');
          var retry = document.getElementById('retry');
          function say(text, bad) {
            if (!state) { return; }
            state.textContent = text;
            if (bad) { state.className = 'bad'; }
          }

          // The code is in the fragment, which the browser never sends to a server. It is taken out of the
          // address bar first, so it cannot be read off the screen afterwards and the history entry that
          // keeps this page does not keep the code.
          var hash = window.location.hash || '';
          var match = /(?:^#|&)p=([A-Za-z0-9]+)/.exec(hash);
          var code = match ? match[1].toUpperCase() : '';
          if (hash) {
            try { window.history.replaceState(null, '', window.location.pathname); }
            catch (error) { window.location.hash = ''; }
          }

          if (!code) {
            say('That link carried no code. Scan the code in the dashboard again.', true);
            return;
          }

          say('Pairing...');
          window.fetch('/m/pair', {
            method: 'POST',
            headers: { 'content-type': 'application/json' },
            credentials: 'same-origin',
            body: JSON.stringify({ code: code })
          }).then(function (response) {
            return response.json().then(function (body) { return { ok: response.ok, body: body }; });
          }).then(function (result) {
            if (!result.ok) {
              say((result.body && result.body.error) || 'That code was not accepted.', true);
              if (retry) { retry.hidden = false; }
              return;
            }
            window.location.replace('/m');
          }).catch(function () {
            say('The bridge did not answer. Scan the code again.', true);
          });
        })();
        """;

    public const string CookieName = "bridge_mobile";

    /// <summary>The cookie that carries the device half of a session. A request needs both.</summary>
    public const string DeviceCookieName = "bridge_device";

    /// <summary>
    /// The names a browser will actually store. <c>__Host-</c> is the strongest prefix a cookie can carry:
    /// it promises the browser that this cookie is Secure, has no Domain and has Path=/, which is exactly
    /// what stops a subdomain, or a plain-http page on the same host, from setting or overwriting it. It
    /// also means the browser refuses it over plain http, so the unprefixed name is used there - which is
    /// the owner's own loopback page and nothing else.
    /// </summary>
    public static string CookieNameFor(bool secure) => secure ? "__Host-" + CookieName : CookieName;

    public static string DeviceCookieNameFor(bool secure) => secure ? "__Host-" + DeviceCookieName : DeviceCookieName;

    /// <summary>
    /// The policy every mobile response carries. It is a constant so a test can read it and pin it:
    /// script comes from this origin and only from this origin, there is no inline script and no eval,
    /// nothing is framed, nothing loads from anywhere else. The script file is <see cref="ScriptPath"/>,
    /// which is under the page path so the tunnel origin's allow-list covers it with the page's entry.
    /// </summary>
    public const string ContentSecurityPolicy =
        "default-src 'none'; script-src 'self'; style-src 'unsafe-inline'; img-src 'self'; " +
        "manifest-src 'self'; worker-src 'self'; connect-src 'self'; form-action 'self'; " +
        "base-uri 'none'; frame-ancestors 'none'";

    /// <summary>Headers that make a page on a phone a page and not a document: no framing, no sniffing, no leak.</summary>
    public static void Harden(HttpResponse response)
    {
        response.Headers["Content-Security-Policy"] = ContentSecurityPolicy;
        response.Headers["X-Content-Type-Options"] = "nosniff";
        response.Headers["Referrer-Policy"] = "no-referrer";
        response.Headers["X-Frame-Options"] = "DENY";
        response.Headers.CacheControl = "no-store";
    }

    public static void MapMobilePage(this WebApplication app, BridgeOptions options, BridgeDatabase db,
        BridgeRuntime runtime, AuditJournal audit, OmniSidecarHost omni, TunnelState tunnel, ConfirmationGate confirmations)
    {
        // The link the dashboard hands over carries a short one-time code, never the session token: a URL
        // ends up in the tunnel provider's request log, in a screenshot and in a chat, and the token in it
        // would be good for its whole lifetime. A code that dies on first use costs nothing when it leaks.
        app.MapGet(PairPath + "/{code}", (HttpContext context, string code) =>
        {
            Harden(context.Response);
            var now = DateTimeOffset.UtcNow;
            if (!MobilePairingCodeStore.Redeem(options.DataDirectory, code, now))
                return Results.Text("That code has expired or was already used. Ask the dashboard for a new one.",
                    "text/plain; charset=utf-8", statusCode: StatusCodes.Status401Unauthorized);

            // Each phone gets its own session, so the dashboard can name it and cut it off without
            // touching the phone in the owner's hand.
            IssueSession(context, options, now);
            return Results.Redirect(Path);
        });

        // The page a QR code opens. No code in the path, so nothing here lands in a request log: the code
        // is in the fragment the browser keeps to itself. The page is public because it has to be - a phone
        // that has not paired yet has no session - and it says nothing about this bridge except that it can
        // be paired with.
        app.MapGet(PairPath, (HttpContext context) =>
        {
            Harden(context.Response);
            return Results.Content(PairScanPage, "text/html; charset=utf-8");
        });

        app.MapGet(PairScanScriptPath, (HttpContext context) =>
        {
            Harden(context.Response);
            return Results.Content(PairScanScript, "application/javascript; charset=utf-8");
        });

        // The one place a scanned code is redeemed. The code travels in the body, never in the path, and a
        // redeemed code is deleted before this answers: a log line, a screenshot or a history entry that
        // caught it later is worth nothing.
        app.MapPost(PairPath, async (HttpContext context) =>
        {
            Harden(context.Response);
            var now = DateTimeOffset.UtcNow;

            var origin = context.Request.Headers.Origin.ToString();
            if (origin.Length > 0 && !string.Equals(origin.TrimEnd('/'), context.Request.Scheme + "://" + context.Request.Host, StringComparison.OrdinalIgnoreCase))
                return Results.Json(new { error = "that request came from another site" }, statusCode: 403);

            if (context.Request.ContentLength is > MaxBodyBytes)
                return Results.Json(new { error = "that body is too large" }, statusCode: 413);

            string? code = null;
            try
            {
                using var document = await System.Text.Json.JsonDocument.ParseAsync(context.Request.Body);
                if (document.RootElement.TryGetProperty("code", out var c)) code = c.GetString();
            }
            catch (System.Text.Json.JsonException)
            {
                return Results.Json(new { error = "the code was not JSON" }, statusCode: 400);
            }

            if (!MobilePairingCodeStore.Redeem(options.DataDirectory, code, now))
                return Results.Json(new { error = "That code has expired or was already used. Ask the dashboard for a new one." }, statusCode: 401);

            IssueSession(context, options, now);
            // The code is not in this line and never will be: an audit trail that records it is a log of a
            // secret, and the whole point of a one-time code is that it leaves no usable trace.
            audit.Record("mobile", "mobile.pair", "paired", detail: "a phone paired by scanning the code");
            return Results.Json(new { ok = true });
        });

        // The page's script, served from this origin so the policy can name 'self' and refuse everything
        // else. No build step, no bundler, no third-party code: what is in this string is what runs.
        app.MapGet(ScriptPath, (HttpContext context) =>
        {
            Harden(context.Response);
            context.Response.Headers["X-Content-Type-Options"] = "nosniff";
            return Results.Content(Script, "application/javascript; charset=utf-8");
        });

        // The phone registers the public half of a key it made and will never export. This route cannot
        // approve anything: it records a key against the session, and the key only matters when a signature
        // arrives with an approval.
        app.MapPost(Path + "/key", async (HttpContext context) =>
        {
            Harden(context.Response);
            var now = DateTimeOffset.UtcNow;
            var session = SessionFor(context, options, now);
            if (session is null)
                return Results.Json(new { error = "open the pairing code the dashboard showed you" }, statusCode: 401);

            var origin = context.Request.Headers.Origin.ToString();
            if (origin.Length > 0 && !string.Equals(origin.TrimEnd('/'), context.Request.Scheme + "://" + context.Request.Host, StringComparison.OrdinalIgnoreCase))
                return Results.Json(new { error = "that request came from another site" }, statusCode: 403);

            // A key is a few hundred bytes. Reading an unbounded body to then reject it is the kind of
            // detail that turns one request into a memory problem.
            if (context.Request.ContentLength is > MaxBodyBytes)
                return Results.Json(new { error = "that body is too large" }, statusCode: 413);

            string? body;
            using (var reader = new StreamReader(context.Request.Body))
                body = await reader.ReadToEndAsync();

            var (key, error) = MobileKey.Normalize(body);
            if (key is null) return Results.Json(new { error }, statusCode: 400);

            if (!MobileSessionStore.SetPublicKey(options.DataDirectory, session.Token, key))
                return Results.Json(new { error = "no session to attach the key to" }, statusCode: 401);

            audit.Record("mobile", "mobile.key", "registered",
                detail: "a signing key was registered by " + session.Label);
            return Results.Json(new { ok = true });
        });

        // An answer to a request that is already waiting. It cannot create work: the id has to name a
        // pending request, the decision has to be one of two words, and the signature has to verify against
        // the key this session registered. Nothing here trusts the cookie for the answer itself.
        app.MapPost(Path + "/approve/{id}", async (HttpContext context, string id) =>
        {
            Harden(context.Response);
            var now = DateTimeOffset.UtcNow;
            var session = SessionFor(context, options, now);
            if (session is null)
                return Results.Json(new { error = "open the pairing code the dashboard showed you" }, statusCode: 401);

            var origin = context.Request.Headers.Origin.ToString();
            if (origin.Length > 0 && !string.Equals(origin.TrimEnd('/'), context.Request.Scheme + "://" + context.Request.Host, StringComparison.OrdinalIgnoreCase))
                return Results.Json(new { error = "that request came from another site" }, statusCode: 403);

            if (string.IsNullOrWhiteSpace(session.PublicKey))
                return Results.Json(new { error = "this phone has no signing key registered" }, statusCode: 400);

            var pending = confirmations.Find(id);
            if (pending is null || pending.State != "pending")
                return Results.Json(new { error = "that request is not waiting any more" }, statusCode: 404);

            if (context.Request.ContentLength is > MaxBodyBytes)
                return Results.Json(new { error = "that body is too large" }, statusCode: 413);

            string? decision = null, signature = null;
            try
            {
                using var document = await System.Text.Json.JsonDocument.ParseAsync(context.Request.Body);
                if (document.RootElement.TryGetProperty("decision", out var d)) decision = d.GetString();
                if (document.RootElement.TryGetProperty("signature", out var s)) signature = s.GetString();
            }
            catch (System.Text.Json.JsonException)
            {
                return Results.Json(new { error = "the answer was not JSON" }, statusCode: 400);
            }

            if (!MobileApproval.Verify(session.PublicKey, pending.Id, pending.Nonce, decision, signature))
            {
                audit.Record("mobile", "mobile.approval", "refused",
                    detail: "a signature from " + session.Label + " did not verify for " + pending.Id);
                return Results.Json(new { error = "the signature did not verify" }, statusCode: 403);
            }

            var answered = decision == MobileApproval.Approve
                ? confirmations.Approve(pending.Id)
                : confirmations.Decline(pending.Id);
            if (answered is null)
                return Results.Json(new { error = "that request is not waiting any more" }, statusCode: 404);

            audit.Record("mobile", "mobile.approval", answered.State,
                toolName: answered.Tool, target: answered.Target,
                detail: session.Label + " answered " + answered.Id + " with " + decision);
            return Results.Json(new { ok = true, state = answered.State });
        });

        app.MapGet(ManifestPath, (HttpContext context) =>
        {
            Harden(context.Response);
            return Results.Content(Manifest, "application/manifest+json; charset=utf-8");
        });

        app.MapGet(ServiceWorkerPath, (HttpContext context) =>
        {
            Harden(context.Response);
            return Results.Content(ServiceWorker, "application/javascript; charset=utf-8");
        });

        app.MapGet(Icon192Path, (HttpContext context) =>
        {
            Harden(context.Response);
            return Results.Bytes(Convert.FromBase64String(Icon192), "image/png");
        });

        app.MapGet(Icon512Path, (HttpContext context) =>
        {
            Harden(context.Response);
            return Results.Bytes(Convert.FromBase64String(Icon512), "image/png");
        });

        // The same data the page renders, for anything that is not a browser: a native app, a widget, or a
        // watch. Read-only, same cookie, same rule - no token in the URL, and nothing here can act.
        // What the page shows, sealed to the phone's key. There is no plaintext variant: a cookie that
        // has not registered a key gets 409 and nothing else, because a fallback is exactly the door an
        // attacker holding a stolen cookie would use to read the page the way it used to be served.
        app.MapGet(StatePath, (HttpContext context) =>
        {
            Harden(context.Response);
            var now = DateTimeOffset.UtcNow;
            var token = context.Request.Cookies[CookieName];
            var session = SessionFor(context, options, now);
            if (session is null)
                return Results.Json(new { error = "open the pairing code the dashboard showed you" }, statusCode: 401);

            if (!MobileStateEnvelope.TryReadPublicKey(session.StateKey, out var phoneKey))
                return Results.Json(new { error = "register a state key first", key = StateKeyPath }, statusCode: 409);

            MobileSessionStore.Touch(options.DataDirectory, token, now);
            context.Response.Headers.CacheControl = "no-store";
            var throughTunnel = context.Connection.LocalPort == options.Tunnel.OriginPort;
            var view = Build(options, db, runtime, audit, omni, tunnel, confirmations, throughTunnel);
            var html = Render(view);
            return Results.Content(MobileStateEnvelope.Seal(html, phoneKey), "application/json; charset=utf-8");
        });

        // The phone's key-agreement key, made in the browser and never exported. It cannot approve
        // anything: it is what the page's own contents are encrypted to, and it is recorded against this
        // session only, so one phone cannot read another phone's page.
        app.MapPost(StateKeyPath, async (HttpContext context) =>
        {
            Harden(context.Response);
            var now = DateTimeOffset.UtcNow;
            var token = context.Request.Cookies[CookieName];
            if (SessionFor(context, options, now) is null)
                return Results.Json(new { error = "open the pairing code the dashboard showed you" }, statusCode: 401);

            var origin = context.Request.Headers.Origin.ToString();
            if (origin.Length > 0 && !string.Equals(origin.TrimEnd('/'), context.Request.Scheme + "://" + context.Request.Host, StringComparison.OrdinalIgnoreCase))
                return Results.Json(new { error = "that request came from another site" }, statusCode: 403);

            if (context.Request.ContentLength is > MaxBodyBytes)
                return Results.Json(new { error = "that body is too large" }, statusCode: 413);

            string body;
            using (var reader = new StreamReader(context.Request.Body))
                body = await reader.ReadToEndAsync();

            if (!MobileStateEnvelope.TryReadPublicKey(body, out _))
                return Results.Json(new { error = "that is not a P-256 public key" }, statusCode: 400);

            if (!MobileSessionStore.SetStateKey(options.DataDirectory, token, body))
                return Results.Json(new { error = "no session to attach the key to" }, statusCode: 401);

            audit.Record("mobile", "mobile.statekey", "registered",
                detail: "a state key was registered by " + LabelFrom(context));
            return Results.Json(new { ok = true });
        });

        // The page's one write: a line for a running session. It cannot start work, change a switch or
        // approve anything - it appends text a session may read on its next step.
        //
        // Two guards beyond the session cookie: SameSite=Strict keeps the cookie off cross-site requests,
        // and an Origin header that names another site is refused outright, so a form on some other page
        // cannot leave a note here even if a browser decides to send the cookie.
        app.MapPost(Path + "/note", async (HttpContext context) =>
        {
            Harden(context.Response);
            var now = DateTimeOffset.UtcNow;
            var session = SessionFor(context, options, now);
            if (session is null)
                return Results.Text("Open the pairing code the dashboard showed you.", "text/plain; charset=utf-8", statusCode: 401);

            var origin = context.Request.Headers.Origin.ToString();
            if (origin.Length > 0 && !string.Equals(origin.TrimEnd('/'), context.Request.Scheme + "://" + context.Request.Host, StringComparison.OrdinalIgnoreCase))
                return Results.Text("That request came from another site.", "text/plain; charset=utf-8", statusCode: 403);

            var form = await context.Request.ReadFormAsync();
            var note = MobileNoteStore.Add(options.DataDirectory, form["task"], form["text"], now);
            if (note is null)
                return Results.Redirect(Path, permanent: false);

            MobileSessionStore.Touch(options.DataDirectory, session.Token, now);
            audit.Record("mobile", "mobile.note", "queued",
                detail: "a note from " + session.Label + " for " + (note.TaskId.Length == 0 ? "any session" : note.TaskId));
            return Results.Redirect(Path, permanent: false);
        });

        app.MapGet(Path, (HttpContext context) =>
        {
            Harden(context.Response);
            var now = DateTimeOffset.UtcNow;
            var token = context.Request.Cookies[CookieName];
            var session = SessionFor(context, options, now);
            if (session is null)
                return Results.Text("Open the pairing code the dashboard showed you.", "text/plain; charset=utf-8", statusCode: 401);
            MobileSessionStore.Touch(options.DataDirectory, token, now);
            // A shell, and only a shell: the contents arrive sealed on the next request. Serving them
            // here would put them in the clear through a provider that terminates TLS.
            return Results.Content(Shell(), "text/html; charset=utf-8");
        });
    }

    public static MobileView Build(BridgeOptions options, BridgeDatabase db, BridgeRuntime runtime, AuditJournal audit,
        OmniSidecarHost omni, TunnelState tunnel, ConfirmationGate confirmations, bool throughTunnel = false)
    {
        var devices = new List<MobileDevice>();
        try
        {
            devices.AddRange(Sql.Query(db.Open(), """
                SELECT ts, kind, remote_address, outcome FROM connection_event ORDER BY id DESC LIMIT 20
                """, r => new MobileDevice(
                    r.GetStringOrNull("remote_address") ?? "unknown",
                    r.GetString(1) + " " + r.GetString(3),
                    r.GetStringOrNull("remote_address") ?? "",
                    r.GetString(0))));
        }
        catch (Exception)
        {
            // A page that fails to render because one table is unreadable is worse than a page that says
            // less: the owner opens this to find out whether the bridge is alive.
        }

        var actions = new List<MobileAction>();
        try
        {
            actions.AddRange(audit.Tail(30).Select(e => new MobileAction(
                e.Ts.ToString("HH:mm:ss"), e.Actor, e.Action, e.ToolName ?? "", e.Decision,
                OneLine(e.Detail))));
        }
        catch (Exception) { }

        int waiting = 0;
        try { waiting = confirmations.Waiting().Count; } catch (Exception) { }

        // What the tasks are doing, read from the task's own steps and the journal, and sanitized on the
        // way out. Read-only: nothing here can start, stop or change a task.
        IReadOnlyList<Bridge.Mcp.Admin.TaskProgress> progress = Array.Empty<Bridge.Mcp.Admin.TaskProgress>();
        try { progress = Bridge.Mcp.Admin.ProgressProjection.Recent(db, audit); } catch (Exception) { }

        // The calls waiting for an answer. The nonce travels with them because the phone has to sign over
        // it: it is not a secret from this page, it is what makes the signature belong to this one request.
        var approvals = new List<MobileApprovalRow>();
        try
        {
            approvals.AddRange(confirmations.Waiting().Select(p => new MobileApprovalRow(
                p.Id, p.Tool,
                p.Target ?? "",
                Ago(p.CreatedAt.ToString("O"), DateTimeOffset.UtcNow), p.Nonce)));
        }
        catch (Exception) { }

        // Notes the owner left from this page, newest first: what he said to a session, and whether it
        // has been picked up yet.
        var notes = new List<MobileNote>();
        try
        {
            notes.AddRange(MobileNoteStore.ReadAll(options.DataDirectory)
                .Where(n => n.ReadAt is null)
                .OrderByDescending(n => n.CreatedAt)
                .Take(10));
        }
        catch (Exception) { }

        // Sessions are the tasks the bridge is running or has just run. The phone gets the state, the tool
        // and how long ago it moved, because that is the difference between "working" and "stuck".
        var sessions = new List<MobileSession>();
        try
        {
            var now = DateTimeOffset.UtcNow;
            sessions.AddRange(Sql.Query(db.Open(), """
                SELECT id, state, tool_name, updated_at, error FROM task ORDER BY updated_at DESC LIMIT 12
                """, r => new MobileSession(
                    r.GetString(0),
                    r.GetString(1),
                    r.GetString(2),
                    Ago(r.GetString(3), now),
                    OneLine(r.GetStringOrNull("error") ?? ""))));
        }
        catch (Exception)
        {
            // Same rule as the other tables: a page that says less beats a page that fails.
        }

        var state = omni.State;
        var omniLine = state.Status == "running"
            ? "listening on port " + state.Port + " as " + state.PeerId
            : state.Status + (string.IsNullOrWhiteSpace(state.Reason) ? "" : ": " + state.Reason);

        return new MobileView(
            DeviceName: runtime.Device?.Name ?? "",
            Version: runtime.BridgeVersion ?? "",
            UptimeSeconds: runtime.UptimeSeconds,
            ListeningOn: runtime.ListeningOn ?? "",
            Profile: runtime.ActiveProfile ?? "",
            ToolsTotal: runtime.ToolsTotal,
            TunnelUp: tunnel.IsRunning,
            TunnelUrl: tunnel.PublicUrl ?? "",
            OmniLine: omniLine,
            LastAudit: audit.LastTimestamp() ?? "never",
            Waiting: waiting,
            ThroughTunnel: throughTunnel,
            Notes: notes,
            Approvals: approvals,
            Sessions: sessions,
            Devices: devices,
            Actions: actions,
            Progress: progress);
    }

    /// <summary>How long ago a stored timestamp was, in the units a phone screen has room for.</summary>
    private static string Ago(string? timestamp, DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(timestamp)) return "";
        if (!DateTimeOffset.TryParse(timestamp, null, System.Globalization.DateTimeStyles.RoundtripKind, out var at)) return "";
        var delta = now - at;
        if (delta < TimeSpan.Zero) delta = TimeSpan.Zero;
        if (delta.TotalMinutes < 1) return "just now";
        if (delta.TotalHours < 1) return (int)delta.TotalMinutes + "m ago";
        if (delta.TotalDays < 1) return (int)delta.TotalHours + "h ago";
        return (int)delta.TotalDays + "d ago";
    }

    /// <summary>A label the owner will recognise in the dashboard, taken from what the phone says it is.</summary>
    /// <summary>
    /// Sets the session cookie for a phone that has just proved it holds a live code. One place, so the
    /// typed link and the scanned code cannot issue sessions under different rules.
    /// </summary>
    private static void IssueSession(HttpContext context, BridgeOptions options, DateTimeOffset now)
    {
        var session = MobileSessionStore.Create(options.DataDirectory, LabelFrom(context), options.Mobile.TokenLifetimeHours, now);
        var secure = SecureCookie(context, options);
        // __Host- requires Path=/, so the session cookie is visible to every path on this origin. That is
        // the price of the prefix, and it buys the one guarantee a prefix can give: nothing but this
        // origin, over https, can set it. No other route reads it.
        var path = secure ? "/" : Path;
        context.Response.Cookies.Append(CookieNameFor(secure), session.Token, new CookieOptions
        {
            HttpOnly = true,
            SameSite = SameSiteMode.Strict,
            Secure = secure,
            Path = path,
            Expires = session.ExpiresAt
        });
        if (!string.IsNullOrEmpty(session.DeviceId))
        {
            context.Response.Cookies.Append(DeviceCookieNameFor(secure), session.DeviceId, new CookieOptions
            {
                HttpOnly = true,
                SameSite = SameSiteMode.Strict,
                Secure = secure,
                Path = path,
                Expires = session.ExpiresAt
            });
        }
    }

    /// <summary>
    /// The live session this request belongs to, or null.
    ///
    /// Two things have to agree: the session token, and the device cookie that was issued with it. A token
    /// copied out of a log, a screenshot or another browser is not a session on its own. When the token is
    /// old enough it is rotated here, and the new one is set on this response - so a token that leaked
    /// stops working the next time the real phone opens the page.
    /// </summary>
    internal static MobileSessionState? SessionFor(HttpContext context, BridgeOptions options, DateTimeOffset now)
    {
        var secure = SecureCookie(context, options);
        var token = context.Request.Cookies[CookieNameFor(secure)];
        var session = MobileSessionStore.Find(options.DataDirectory, token, now);
        if (session is null) return null;

        if (!string.IsNullOrEmpty(session.DeviceId))
        {
            var device = context.Request.Cookies[DeviceCookieNameFor(secure)];
            if (!string.Equals(device, session.DeviceId, StringComparison.Ordinal)) return null;
        }

        var rotated = MobileSessionStore.Rotate(options.DataDirectory, token, now);
        if (rotated is null) return null;
        if (!string.Equals(rotated.Token, token, StringComparison.Ordinal))
        {
            context.Response.Cookies.Append(CookieNameFor(secure), rotated.Token, new CookieOptions
            {
                HttpOnly = true,
                SameSite = SameSiteMode.Strict,
                Secure = secure,
                Path = secure ? "/" : Path,
                Expires = rotated.ExpiresAt
            });
        }
        return rotated;
    }

    /// <summary>
    /// Whether the session cookie carries <c>Secure</c>.
    ///
    /// True when the browser reached us over TLS - and true when the request arrived on the tunnel origin
    /// port, because there the provider terminates TLS for the public side and hands this process plain
    /// loopback: <c>Request.IsHttps</c> is false while the phone is on https. Reading only IsHttps meant
    /// every phone that paired through the tunnel got a cookie the browser would happily send over plain
    /// http to the same host.
    /// </summary>
    internal static bool SecureCookie(HttpContext context, BridgeOptions options)
        => context.Request.IsHttps || context.Connection.LocalPort == options.Tunnel.OriginPort;

    /// <summary>
    /// What the owner is being asked to allow, in one sentence, in the language he reads first.
    ///
    /// A tool name and a path are how the bridge refers to things; they are not what is about to happen to
    /// his machine. So the row says "هيتمسح ملف: notes.txt" instead of "filesystem.delete" over a full path:
    /// the file is named without its directory because the question is about the file, not about where it
    /// lives, and an unreadable path is one more thing to decode before answering.
    /// </summary>
    internal static string PlainWhat(string tool, string target)
    {
        var name = FileName(target);
        var named = name.Length > 0;
        return tool switch
        {
            "filesystem.write_text" => named ? "هيتكتب ملف: " + name : "هيتكتب ملف جديد",
            "filesystem.copy" => named ? "هيتنسخ ملف: " + name : "هيتنسخ ملف",
            "filesystem.move" => named ? "هيتنقل ملف: " + name : "هيتنقل ملف",
            "filesystem.delete" => named ? "هيتمسح ملف: " + name : "هيتمسح ملف",
            "filesystem.create_directory" => named ? "هيتعمل فولدر: " + name : "هيتعمل فولدر جديد",
            "shell.run" => "هيتنفّذ أمر على الجهاز",
            "shell.run_elevated" => "هيتنفّذ أمر على الجهاز بصلاحيات مدير",
            "process.start" => named ? "هيبدأ تشغيل: " + name : "هيبدأ تشغيل برنامج",
            "process.start_elevated" => named ? "هيبدأ تشغيل بصلاحيات مدير: " + name : "هيبدأ تشغيل برنامج بصلاحيات مدير",
            "process.kill" => named ? "هيتم إغلاق عملية: " + name : "هيتم إغلاق عملية",
            "system.env_set" or "system.env_set_machine" => "هيتغيّر إعداد في الجهاز",
            "registry.write" => "هيتغيّر إعداد في الريجستري",
            "service.start" => "هيبدأ تشغيل خدمة على الجهاز",
            "service.stop" => "هيتم إيقاف خدمة على الجهاز",
            "desktop.screenshot" or "desktop.screenshot_window" => "هتتصوّر الشاشة",
            "desktop.window" => "هيتم التحكم في نافذة على الشاشة",
            "browser.open" => "هيتفتح متصفح على الجهاز",
            _ => named ? "طلب على " + name + " محتاج موافقتك" : "طلب محتاج موافقتك"
        };
    }

    private static string LabelFrom(HttpContext context)
    {
        var agent = context.Request.Headers.UserAgent.ToString();
        if (agent.Contains("iPhone", StringComparison.OrdinalIgnoreCase)) return "iPhone";
        if (agent.Contains("iPad", StringComparison.OrdinalIgnoreCase)) return "iPad";
        if (agent.Contains("Android", StringComparison.OrdinalIgnoreCase)) return "Android";
        if (agent.Length == 0) return "a phone";
        return agent.Length > 24 ? agent[..24] : agent;
    }

    /// <summary>
    /// The same view with the things a tunnel provider must not read taken out. One function, so the page
    /// and the JSON cannot drift: a field hidden in the HTML and printed in the JSON is the same leak with
    /// a different content type.
    /// </summary>
    public static MobileView Redact(MobileView view) => view with
    {
        Approvals = view.Approvals.Select(a => a with { Target = FileName(a.Target) }).ToList(),
        Devices = view.Devices.Select(d => d with { Remote = "hidden over the tunnel" }).ToList(),
        Actions = view.Actions.Select(a => a with { Detail = "" }).ToList()
    };

    /// <summary>The last part of a path, with no directory and no user name in it.</summary>
    private static string FileName(string? target)
    {
        var text = (target ?? "").Trim();
        if (text.Length == 0) return "";
        var cut = text.LastIndexOfAny(new[] { '\\', '/' });
        var name = cut >= 0 ? text[(cut + 1)..] : text;
        return name.Length == 0 ? "(a folder)" : name;
    }

    private static string Short(string id) => id.Length <= 10 ? id : id[..10];

    /// <summary>
    /// The whole script. It has one job: make a key that never leaves this browser, and register the public
    /// half so an approval can be signed here instead of trusted from a cookie. Nothing in it reads a page
    /// value, builds HTML or talks to anything but this origin.
    /// </summary>
    public const string Script = """
        (function () {
          'use strict';

          // Installing this page on a phone needs a service worker; the one served here caches nothing.
          if ('serviceWorker' in navigator) {
            navigator.serviceWorker.register('/m/sw.js', { scope: '/m/' }).catch(function (error) {
              // Kept where a test can read it: a registration that fails silently means no install prompt
              // and nobody knows why.
              window.__swError = String(error && error.message ? error.message : error);
            });
          }

          function say(text) {
            var status = document.getElementById('key-state');
            if (status) { status.textContent = text; }
          }

          if (!window.crypto || !window.crypto.subtle || !window.indexedDB) {
            var app = document.getElementById('app');
            if (app) { app.textContent = 'This browser cannot decrypt this page, so it cannot show it. Use a current browser.'; }
            return;
          }

          var INFO = new window.TextEncoder().encode('bridge-mobile-state-v1');

          function openDb() {
            return new Promise(function (resolve, reject) {
              var request = window.indexedDB.open('bridge-mobile', 1);
              request.onupgradeneeded = function () { request.result.createObjectStore('keys'); };
              request.onsuccess = function () { resolve(request.result); };
              request.onerror = function () { reject(request.error); };
            });
          }

          function readKey(db, name) {
            return new Promise(function (resolve, reject) {
              var request = db.transaction('keys', 'readonly').objectStore('keys').get(name);
              request.onsuccess = function () { resolve(request.result || null); };
              request.onerror = function () { reject(request.error); };
            });
          }

          function writeKey(db, name, value) {
            return new Promise(function (resolve, reject) {
              var request = db.transaction('keys', 'readwrite').objectStore('keys').put(value, name);
              request.onsuccess = function () { resolve(value); };
              request.onerror = function () { reject(request.error); };
            });
          }

          function toBase64Url(bytes) {
            var binary = '';
            for (var i = 0; i < bytes.length; i++) { binary += String.fromCharCode(bytes[i]); }
            return window.btoa(binary).replace(/\+/g, '-').replace(/\//g, '_').replace(/=+$/, '');
          }

          function fromBase64Url(text) {
            var normal = String(text).replace(/-/g, '+').replace(/_/g, '/');
            while (normal.length % 4) { normal += '='; }
            var binary = window.atob(normal);
            var bytes = new Uint8Array(binary.length);
            for (var i = 0; i < binary.length; i++) { bytes[i] = binary.charCodeAt(i); }
            return bytes;
          }

          // Two keys, on purpose. One signs approvals and is ECDSA; the other is what this page's own
          // contents are encrypted to, and it is ECDH because a signing key cannot derive a secret. Both
          // are made in this browser with extractable:false, so neither private half can leave it.
          function ensureSigningKey(db) {
            return readKey(db, 'signing').then(function (stored) {
              if (stored && stored.pair && stored.pair.privateKey) { return stored; }
              return window.crypto.subtle
                .generateKey({ name: 'ECDSA', namedCurve: 'P-256' }, false, ['sign', 'verify'])
                .then(function (pair) {
                  return window.crypto.subtle.exportKey('jwk', pair.publicKey).then(function (jwk) {
                    var record = { pair: pair, jwk: { kty: jwk.kty, crv: jwk.crv, x: jwk.x, y: jwk.y } };
                    return writeKey(db, 'signing', record);
                  });
                });
            });
          }

          function ensureStateKey(db) {
            return readKey(db, 'state').then(function (stored) {
              if (stored && stored.pair && stored.pair.privateKey) { return stored; }
              return window.crypto.subtle
                .generateKey({ name: 'ECDH', namedCurve: 'P-256' }, false, ['deriveBits'])
                .then(function (pair) {
                  return window.crypto.subtle.exportKey('jwk', pair.publicKey).then(function (jwk) {
                    var record = { pair: pair, jwk: { kty: jwk.kty, crv: jwk.crv, x: jwk.x, y: jwk.y } };
                    return writeKey(db, 'state', record);
                  });
                });
            });
          }

          function registerSigningKey(record) {
            return window.fetch('/m/key', {
              method: 'POST',
              headers: { 'Content-Type': 'application/json' },
              credentials: 'same-origin',
              body: JSON.stringify(record.jwk)
            });
          }

          function registerStateKey(record) {
            return window.fetch('/m/statekey', {
              method: 'POST',
              headers: { 'Content-Type': 'application/json' },
              credentials: 'same-origin',
              body: JSON.stringify(record.jwk)
            });
          }

          function answer(record, id, nonce, decision) {
            var message = id + '.' + nonce + '.' + decision;
            var data = new window.TextEncoder().encode(message);
            return window.crypto.subtle
              .sign({ name: 'ECDSA', hash: 'SHA-256' }, record.pair.privateKey, data)
              .then(function (signature) {
                return window.fetch('/m/approve/' + window.encodeURIComponent(id), {
                  method: 'POST',
                  headers: { 'Content-Type': 'application/json' },
                  credentials: 'same-origin',
                  body: JSON.stringify({ decision: decision, signature: toBase64Url(new Uint8Array(signature)) })
                });
              });
          }

          // The page arrives sealed: an ephemeral key from the bridge, a shared secret only this browser
          // can derive, and AES-256-GCM over the contents. Nothing in it is readable in transit, and a
          // modified envelope fails to decrypt instead of showing something false.
          function open(envelope, record) {
            if (!envelope || envelope.alg !== 'ECDH-ES-256-GCM' || !envelope.epk) {
              throw new Error('unknown envelope');
            }
            var epk = { kty: envelope.epk.kty, crv: envelope.epk.crv, x: envelope.epk.x, y: envelope.epk.y, ext: true };
            return window.crypto.subtle
              .importKey('jwk', epk, { name: 'ECDH', namedCurve: 'P-256' }, false, [])
              .then(function (publicKey) {
                return window.crypto.subtle.deriveBits({ name: 'ECDH', public: publicKey }, record.pair.privateKey, 256);
              })
              .then(function (shared) {
                return window.crypto.subtle.importKey('raw', shared, 'HKDF', false, ['deriveKey']);
              })
              .then(function (ikm) {
                return window.crypto.subtle.deriveKey(
                  { name: 'HKDF', hash: 'SHA-256', salt: new Uint8Array(0), info: INFO },
                  ikm, { name: 'AES-GCM', length: 256 }, false, ['decrypt']);
              })
              .then(function (key) {
                return window.crypto.subtle.decrypt(
                  { name: 'AES-GCM', iv: fromBase64Url(envelope.iv) }, key, fromBase64Url(envelope.ct));
              })
              .then(function (plain) { return new window.TextDecoder().decode(plain); });
          }

          function draw(html) {
            var host = document.getElementById('app');
            if (!host) { return; }
            // Never swap the page out from under a finger: while an answer is in flight the redraw waits
            // for the next tick, and the scroll position is kept so a refresh does not jump to the top.
            // The flag is cleared as soon as the answer lands, so the redraw that removes the answered
            // button is not blocked by the very button it is removing.
            if (answering) { return; }
            var scroll = window.scrollY || 0;
            // The contents are the server's own rendered and escaped output, sealed and authenticated on
            // the way here; the phone never builds any of it. Assigning it is the one place this page
            // writes markup, and what it writes was decrypted with a key only this browser holds.
            host.innerHTML = html;
            if (scroll) { window.scrollTo(0, scroll); }
          }

          var answering = false;
          var db = openDb();
          var signing = db.then(ensureSigningKey);
          var state = db.then(ensureStateKey);

          var ready = Promise.all([signing, state]).then(function (keys) {
            return registerSigningKey(keys[0]).then(function () {
              return registerStateKey(keys[1]);
            }).then(function () {
              return { signing: keys[0], state: keys[1] };
            });
          });

          function refresh(keys) {
            return window.fetch('/m/state.json', { credentials: 'same-origin' }).then(function (response) {
              if (response.status === 409) {
                // This session has no state key yet (a fresh pairing, or the browser cleared storage).
                return registerStateKey(keys.state).then(function () { return refresh(keys); });
              }
              if (!response.ok) { throw new Error('the bridge answered ' + response.status); }
              return response.json().then(function (envelope) {
                return open(envelope, keys.state).then(draw);
              });
            });
          }

          ready.then(function (keys) {
            return refresh(keys).then(function () {
              say('This browser holds a signing key. Approvals you give here are signed with it.');
            });
          }).catch(function (error) {
            var host = document.getElementById('app');
            if (host && host.textContent === 'opening...') {
              host.textContent = 'The bridge did not send this page: ' + String(error && error.message ? error.message : error);
            }
            say('This browser could not make or register a key, so this page cannot be opened.');
          });

          document.addEventListener('click', function (event) {
            var button = event.target && event.target.closest ? event.target.closest('button[data-decision]') : null;
            if (!button) { return; }
            event.preventDefault();
            var id = button.getAttribute('data-id');
            var nonce = button.getAttribute('data-nonce');
            var decision = button.getAttribute('data-decision');
            button.disabled = true;
            answering = true;
            ready.then(function (keys) {
              return answer(keys.signing, id, nonce, decision).then(function (response) {
                return response.json().then(function (body) {
                  answering = false;
                  if (response.ok) { return refresh(keys); }
                  say('The bridge refused that answer: ' + (body && body.error ? body.error : response.status));
                  button.disabled = false;
                });
              });
            }).catch(function () {
              answering = false;
              say('That answer could not be signed or sent. Nothing was approved.');
              button.disabled = false;
            });
          });

          // The page refreshes itself: the contents are fetched again and redrawn, no reload, so the
          // sealed payload is the only thing that ever carries state.
          setInterval(function () {
            ready.then(refresh).catch(function () { /* the next tick tries again */ });
          }, 5000);
        })();
        """;


    private static string OneLine(string? detail)
    {
        if (string.IsNullOrWhiteSpace(detail)) return "";
        var text = detail.Replace("\r", " ").Replace("\n", " ").Trim();
        return text.Length > 120 ? text[..120] + "..." : text;
    }

    private static string H(string? value) => WebUtility.HtmlEncode(value ?? "");

    /// <summary>
    /// The page's stylesheet. In one place because the shell and the fragment it receives are rendered at
    /// different times: the shell is served, the fragment arrives encrypted.
    /// </summary>
    public const string Styles = """
        body{font:15px/1.45 -apple-system,system-ui,sans-serif;margin:0;padding:12px;background:#111;color:#e8e8e8;-webkit-text-size-adjust:100%}
        h1{font-size:17px;margin:0 0 2px}h2{font-size:13px;text-transform:uppercase;letter-spacing:.06em;color:#8a8a8a;margin:22px 0 6px}
        table{width:100%;border-collapse:collapse}td,th{text-align:left;padding:5px 6px;border-bottom:1px solid #262626;font-size:13px;vertical-align:top}
        th{color:#8a8a8a;font-weight:500}.k{color:#8a8a8a}.ok{color:#5ad46a}.bad{color:#e5645c}.warn{color:#e0b341}
        code{font:12px ui-monospace,monospace;color:#cfcfcf;word-break:break-all}
        button{min-height:44px;min-width:44px;padding:10px 14px;font-size:15px;border-radius:6px;border:1px solid #2a2a2a;background:#1b1f24;color:#e8e8e8}
        input{min-height:44px;font-size:16px}
        p.ask{font-size:16px;margin:0 0 4px;line-height:1.5;color:#f0f0f0}
        @media (max-width:400px){td,th{padding:6px 4px;font-size:13px}table{table-layout:fixed;width:100%}td{word-break:break-word}}
        """;

    /// <summary>
    /// The page a phone opens: a shell with no data in it, and the script that fetches the data encrypted
    /// and puts it in. What is served here is the same bytes for every phone and every moment - the device
    /// name, the sessions, the waiting request and the owner's notes are all in the sealed payload, which
    /// the tunnel provider cannot read. A shell that carried the data would defeat the point of sealing it.
    /// </summary>
    public static string Shell() => """
        <!doctype html><html lang="en"><head><meta charset="utf-8">
        <meta name="viewport" content="width=device-width,initial-scale=1,viewport-fit=cover">
        <meta name="theme-color" content="#111418">
        <link rel="manifest" href="/m/manifest.webmanifest">
        <meta name="apple-mobile-web-app-capable" content="yes">
        <meta name="apple-mobile-web-app-status-bar-style" content="black-translucent">
        <meta name="apple-mobile-web-app-title" content="Bridge">
        <link rel="apple-touch-icon" href="/m/icon-192.png">
        <title>Instinct Bridge</title><style>
        """ + Styles + """
        </style></head><body>
        <div id="app"><p class="k">opening...</p></div>
        <script src="/m/app.js" defer></script>
        </body></html>
        """;

    /// <summary>
    /// The page's contents, server-rendered and escaped, then sealed to the phone's key by the caller.
    /// Every value is encoded here: a device name, a journal detail or a remote address is text from
    /// somewhere else, and one of them will eventually contain an angle bracket. Nothing in it is built on
    /// the phone, so the escaping stays in one place.
    /// </summary>
    public static string Render(MobileView view)
    {
        if (view.ThroughTunnel) view = Redact(view);
        var uptime = TimeSpan.FromSeconds(Math.Max(0, view.UptimeSeconds));
        var html = new StringBuilder();
        html.Append("<h1>").Append(H(view.DeviceName)).Append("</h1>");
        html.Append("<div class=\"k\">bridge ").Append(H(view.Version)).Append(" &middot; up ").Append(H(uptime.ToString(@"d\d\ hh\h\ mm\m"))).Append(" &middot; read and answer</div>");
        html.Append("<div class=\"k\" id=\"key-state\">checking this browser for a signing key...</div>");

        html.Append("<h2>State</h2><table>");
        Row(html, "listening on", view.ListeningOn);
        Row(html, "profile", view.Profile);
        Row(html, "tools", view.ToolsTotal.ToString());
        Row(html, "tunnel", view.TunnelUp ? "up" : "down", view.TunnelUp ? "ok" : "bad");
        if (view.TunnelUp && view.TunnelUrl.Length > 0)
            html.Append("<tr><td class=\"k\">public url</td><td><code>").Append(H(view.TunnelUrl)).Append("</code></td></tr>");
        Row(html, "omnilink", view.OmniLine, view.OmniLine.StartsWith("running", StringComparison.Ordinal) ? "ok" : "warn");
        Row(html, "last action", view.LastAudit);
        Row(html, "waiting for you", view.Waiting == 0 ? "nothing" : view.Waiting + " request(s)", view.Waiting == 0 ? "" : "warn");
        html.Append("</table>");

        if (view.Notes.Count > 0)
        {
            html.Append("<h2>Your notes</h2><table>");
            foreach (var note in view.Notes)
                html.Append("<tr><td>").Append(H(note.Text)).Append("<br><span class=\"k\">")
                    .Append(note.TaskId.Length == 0 ? "for any session" : "for " + H(Short(note.TaskId)))
                    .Append(" &middot; ").Append(H(note.CreatedAt.ToLocalTime().ToString("HH:mm"))).Append("</span></td></tr>");
            html.Append("</table>");
        }

        if (view.Approvals.Count > 0)
        {
            html.Append("<h2>Waiting for you</h2><table>");
            foreach (var approval in view.Approvals)
            {
                html.Append("<tr><td><p class=\"ask\" dir=\"rtl\">").Append(H(PlainWhat(approval.Tool, approval.Target)))
                    .Append("</p><span class=\"k\">#").Append(H(Short(approval.Id)))
                    .Append(" &middot; asked ").Append(H(approval.Age)).Append("</span><br>")
                    .Append("<button data-id=\"").Append(H(approval.Id)).Append("\" data-nonce=\"").Append(H(approval.Nonce))
                    .Append("\" data-decision=\"approve\" class=\"ap\">Approve</button> ")
                    .Append("<button data-id=\"").Append(H(approval.Id)).Append("\" data-nonce=\"").Append(H(approval.Nonce))
                    .Append("\" data-decision=\"deny\" class=\"ap\">Deny</button>")
                    .Append("</td></tr>");
            }
            html.Append("</table>");
        }

        if (view.Progress is { Count: > 0 })
        {
            html.Append("<h2>What it is doing</h2>");
            foreach (var task in view.Progress)
            {
                var stateClass = task.State switch
                {
                    "running" or "queued" or "pending" => "warn",
                    "failed" or "cancelled" or "timed_out" => "bad",
                    _ => "ok"
                };
                html.Append("<table><tr><td><span class=\"").Append(stateClass).Append("\">").Append(H(task.State))
                    .Append("</span> <code>").Append(H(task.Tool)).Append("</code> <span class=\"k\">")
                    .Append(H(task.Age)).Append("</span>");
                if (task.Steps.Count > 0)
                {
                    html.Append("<br><span class=\"k\">steps</span>");
                    foreach (var step in task.Steps)
                    {
                        var stepClass = step.State switch
                        {
                            "running" or "pending" => "warn",
                            "failed" or "cancelled" => "bad",
                            _ => "ok"
                        };
                        html.Append("<br><span class=\"").Append(stepClass).Append("\">").Append(H(step.State))
                            .Append("</span> ").Append(H(step.Name));
                        if (step.When.Length > 0) html.Append(" <span class=\"k\">").Append(H(step.When)).Append("</span>");
                    }
                }
                if (task.Log.Count > 0)
                {
                    html.Append("<br><span class=\"k\">last lines</span>");
                    foreach (var line in task.Log)
                        html.Append("<br><span class=\"k\">").Append(H(line)).Append("</span>");
                }
                html.Append("</td></tr></table>");
            }
        }

        html.Append("<h2>Sessions</h2><table>");
        if (view.Sessions.Count == 0) html.Append("<tr><td class=\"k\">nothing has run yet</td></tr>");
        foreach (var session in view.Sessions)
        {
            var stateClass = session.State switch
            {
                "running" or "queued" or "pending" => "warn",
                "failed" or "cancelled" or "timed_out" => "bad",
                _ => "ok"
            };
            html.Append("<tr><td><span class=\"").Append(stateClass).Append("\">").Append(H(session.State)).Append("</span> <code>")
                .Append(H(session.Tool)).Append("</code>");
            if (session.Note.Length > 0)
                html.Append("<br><span class=\"k\">").Append(H(session.Note)).Append("</span>");
            html.Append("</td><td class=\"k\">").Append(H(session.Age)).Append("<br><code>").Append(H(Short(session.Id))).Append("</code>");
            // A plain form: no script, so this works on any phone browser with nothing to allow.
            html.Append("<form method=\"post\" action=\"").Append(Path).Append("/note\" style=\"margin:6px 0 0\">")
                .Append("<input type=\"hidden\" name=\"task\" value=\"").Append(H(session.Id)).Append("\">")
                .Append("<input name=\"text\" maxlength=\"500\" placeholder=\"a line for this session\" ")
                .Append("style=\"width:100%;padding:6px;background:#0e1828;color:#e8e8e8;border:1px solid #2a2a2a;border-radius:4px\">")
                .Append("<button type=\"submit\" style=\"margin-top:4px;padding:6px 10px\">Send</button></form>");
            html.Append("</td></tr>");
        }
        html.Append("</table>");

        html.Append("<h2>Devices</h2><table>");
        if (view.Devices.Count == 0) html.Append("<tr><td class=\"k\">none yet</td></tr>");
        foreach (var device in view.Devices)
            html.Append("<tr><td>").Append(H(device.Kind)).Append("<br><span class=\"k\">")
                .Append(H(device.Remote))
                .Append("</span></td><td class=\"k\">").Append(H(device.When)).Append("</td></tr>");
        html.Append("</table>");

        html.Append("<h2>Last actions</h2><table>");
        if (view.Actions.Count == 0) html.Append("<tr><td class=\"k\">nothing yet</td></tr>");
        foreach (var action in view.Actions)
        {
            html.Append("<tr><td class=\"k\">").Append(H(action.When)).Append("<br>").Append(H(action.Actor)).Append("</td><td>")
                .Append(H(action.Action));
            if (action.Tool.Length > 0) html.Append(" <code>").Append(H(action.Tool)).Append("</code>");
            // A journal detail names the target of a call - a path or a command line - so it is the one
            // field that is dropped rather than shortened on the tunnel hop.
            html.Append("<br><span class=\"k\">").Append(H(action.Decision))
                .Append(action.Detail.Length == 0 ? "" : " " + H(action.Detail)).Append("</span></td></tr>");
        }
        html.Append("</table>");
        html.Append("</body></html>");
        return html.ToString();
    }

    private static void Row(StringBuilder html, string key, string value, string css = "")
    {
        html.Append("<tr><td class=\"k\">").Append(H(key)).Append("</td><td class=\"").Append(css).Append("\">")
            .Append(H(value)).Append("</td></tr>");
    }
}
