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
    IReadOnlyList<Bridge.Mcp.Admin.TaskProgress>? Progress = null,
    /// <summary>What the owner has said his phone may start. Null means the caller did not ask for it.</summary>
    IReadOnlyList<SavedTask>? SavedTasks = null,
    /// <summary>What the owner asked for from the phone, and what came back. Null means the caller did not ask.</summary>
    IReadOnlyList<Bridge.Core.Security.MobileCommand>? Commands = null,
    /// <summary>The newest files that arrived in the inbox, so the phone can see its own upload land.</summary>
    IReadOnlyList<MobileInboxFile>? Files = null,
    /// <summary>What went wrong with the command queue's own file, in a sentence. Empty when nothing did.</summary>
    string QueueProblem = "",
    /// <summary>When the public address was opened, and when it will close by itself. Empty when it is off.</summary>
    string TunnelSince = "",
    string TunnelCloses = "",
    /// <summary>
    /// The whole handoff, ready to paste: where the setup document is, and a client code that works once.
    /// Empty when there is no live code, and empty through the tunnel, where a provider terminates TLS.
    /// </summary>
    string SetupLine = "",
    /// <summary>Whether a browser with the extension is attached, in the same words the dashboard card uses.
    /// The phone is where the owner looks when he is away from the machine, and "the agent cannot see a browser"
    /// is exactly the kind of thing he would otherwise discover by asking for something and getting nothing.</summary>
    string BrowserLine = "",
    /// <summary>The two switches the owner would otherwise have to open the dashboard to check: whether a write
    /// still waits for him, and whether tools that need administrator rights may ask. Read-only on this page -
    /// changing either is a decision made at the machine, not a tap on a phone.</summary>
    string ConfirmationsLine = "",
    string ElevationLine = "",
    /// <summary>Tool groups that are currently off, by name. Empty means every group is on.</summary>
    IReadOnlyList<string>? GroupsOff = null,
    /// <summary>What the owner has already said yes to for an hour: the tool, what it was pointed at, and when
    /// that runs out. Read-only here - a grant is created where the question was asked.</summary>
    IReadOnlyList<MobileGrant>? Grants = null,
    /// <summary>The newest messages of the conversation, oldest first. The phone is where he reads what the agent
    /// said while he was away; it does not post here yet, because the composer already sends him a line into the
    /// command queue and two ways to say the same thing is one too many.</summary>
    IReadOnlyList<MobileChatLine>? Conversation = null);

/// <summary>One line of the conversation, as a phone needs it.</summary>
public sealed record MobileChatLine(string Author, string When, string Text);

/// <summary>One standing grant, as a phone needs it: what, on what, and how long is left.</summary>
public sealed record MobileGrant(string Tool, string Target, string Expires);

/// <summary>One file in the inbox, as the phone is allowed to see it: a name, a size, a time.</summary>
public sealed record MobileInboxFile(string Name, long Bytes, string When);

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

    /// <summary>The icon Android crops, and the one iOS wants: both are part of the same install story.</summary>
    public const string Icon512MaskablePath = Path + "/icon-maskable-512.png";
    public const string Icon180Path = Path + "/icon-180.png";


    /// <summary>
    /// The page's palette and measurements, in one place.
    ///
    /// Every colour and distance the phone page draws is a variable defined here, and the pages below ask for the
    /// variable instead of writing the value. Two things cannot use a CSS variable and keep a literal: the manifest's
    /// colours and the theme-color meta tags, which a browser reads before any style is parsed. Those are held to the
    /// palette by a test that reads them out of the file, so they cannot drift away from --bg either.
    /// </summary>
    internal const string Tokens = """
        :root{--bg:#0e1114;--card:#161a20;--card2:#1b2128;--line:#252c34;--text:#e9edf1;--text-soft:#e6edf3;
        --text-quiet:#d7dee7;--dim:#8f9aa6;--dim2:#a9b4c0;--code:#c8d1da;--ink:#1a1205;--accent:#5ad4d4;
        --link:#7fd3e0;--ok:#4ecb71;--warn:#e8b13f;--bad:#f0706a;--approve-ink:#c3f4d1;--deny-ink:#f7c8c5;
        --field:#0e1319;--log:#0b0e12;--skel1:#171c22;--skel2:#20262e;--bar:rgba(14,17,20,.88);
        --bar2:rgba(14,17,20,.92);--ok-tint:rgba(78,203,113,.15);--ok-bg:rgba(78,203,113,.16);
        --ok-line:rgba(78,203,113,.45);--warn-tint:rgba(232,177,63,.15);--warn-glow:rgba(232,177,63,.18);
        --bad-tint:rgba(240,112,106,.15);--bad-bg:rgba(240,112,106,.12);--bad-line:rgba(240,112,106,.4);
        --radius:16px;--radius-sm:10px;--radius-lg:18px;--pill:999px;--space5:24px}
        """;


    /// <summary>
    /// A service worker with a fetch handler and no cache. Chrome will not offer to install a page without
    /// one; this one answers every request by letting it go to the network, which is the only correct
    /// behaviour for a page whose whole job is to show what is true right now.
    /// </summary>
    /// <summary>
    /// The page a QR code opens. It carries no code in the path on purpose: the code rides in the URL
    /// fragment, which a browser never sends to a server, so it is in no request log here and none at the
    /// tunnel provider. The script reads it, strips it from the address bar, and posts it once.
    /// </summary>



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
            // A link from the dashboard carries the code in the path, and the page it opens puts it here.
            code = (document.body && document.body.getAttribute('data-code') || '').toUpperCase();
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
    /// <summary>
    /// The one script the shell runs by itself: a watchdog that speaks if the page never fills in.
    ///
    /// It exists because of a real failure. A tunnel in front of this page answered the page's script
    /// request with its own warning page, so no script ran, nothing was drawn, and the phone sat on a
    /// skeleton for ever with nothing to read and nothing to press. Six seconds of a page that has not
    /// loaded is enough to say why, and it has to be inline: the failure it reports is "the script never
    /// arrived".
    /// </summary>
    public const string ShellWatchdog =
        "window.setTimeout(function(){var a=document.getElementById('app');" +
        "if(!a||a.getAttribute('data-loading')!=='1'){return;}" +
        "a.setAttribute('data-loading','0');a.removeAttribute('aria-busy');" +
        "a.innerHTML='<div style=\"padding:18px;font:15px/1.5 ui-sans-serif,system-ui;color:var(--text-quiet)\">" +
        "<b>This page did not finish loading.</b><br>Its data never arrived. If a tunnel is in front of the " +
        "bridge, open the bridge address once in this browser and tap through the warning, then reload." +
        "<br><br><a style=\"color:var(--link)\" href=\"' + location.pathname + '\">Reload</a></div>';},6000);";

    /// <summary>
    /// The bytes a browser hashes for an inline script.
    ///
    /// An HTML parser turns every newline in the document into LF before it builds the script's text, so a
    /// hash taken over CRLF bytes never matches on a checkout with Windows line endings - and the browser
    /// then refuses the script exactly as it would refuse an injection. That is not hypothetical: it is how
    /// the pairing page sat on "Reading the code you scanned" with the script that spends the code present
    /// in the document and never run. Every inlined script goes through here, so the text in the document
    /// and the text in the policy are the same bytes on any checkout.
    /// </summary>
    private static string Lf(string text) =>
        text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');

    private static string Hash(string script) => "sha256-" + Convert.ToBase64String(
        System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(Lf(script))));

    /// <summary>An inline script as it goes into the document: one shape, so it can only be hashed one way.</summary>
    private static string InlineScript(string script) => "<script>" + Lf(script) + "</script>";

    private static readonly string WatchdogHash = Hash(ShellWatchdog);

    /// <summary>
    /// The page's script rides in the document, not as a subresource.
    ///
    /// It used to be `<script src="/m/app.js">`, and a tunnel in front of the bridge answered that request
    /// with its own warning page - the browser will not send a custom header for a script tag - so no script
    /// ran and the phone got a skeleton. A subresource a middlebox can replace is a page that cannot load;
    /// inlined, there is nothing to replace. Both scripts are pinned by hash here, so the browser runs these
    /// exact bytes and nothing else inline.
    /// </summary>
    private static readonly string ScriptHash = Hash(Script);

    private static readonly string PairScriptHash = Hash(PairScanScript);

    public static string ContentSecurityPolicy =>
        "default-src 'none'; script-src 'self' '" + WatchdogHash + "' '" + ScriptHash + "' '" + PairScriptHash + "'; " +
        "style-src 'unsafe-inline'; img-src 'self'; " +
        "manifest-src 'self'; worker-src 'self'; connect-src 'self'; form-action 'self'; " +
        "base-uri 'none'; frame-ancestors 'none'";

    /// <summary>
    /// The core's answer to one of the phone's own paths, forwarded as it came: the status, the type, the headers and the
    /// bytes.
    ///
    /// These paths used to be built in this file. They are the Rust core's now, and this host asks it rather than keeping
    /// a second copy, because a page that exists twice is a page that drifts. A core that is not answering is a sentence
    /// a person can act on: the phone is the one place where a blank page leaves nothing to read and nothing to press.
    /// </summary>
    /// <remarks>
    /// Every one of these handlers takes a second argument on purpose. A handler whose only parameter is the
    /// <see cref="HttpContext"/> and whose body is a call that answers a <c>Task&lt;IResult&gt;</c> binds to the
    /// <c>RequestDelegate</c> overload instead of the handler overload, the result is thrown away, and the phone gets a
    /// 200 with no body and no type - which is exactly what happened, and looked like a page that was simply blank.
    /// </remarks>
    private static async Task<IResult> FromCore(HttpContext context, Bridge.Mcp.Core.CoreDoor? core, string pathAndQuery,
        CancellationToken cancellationToken)
    {
        if (core is not { IsConfigured: true }) return CoreNotAnswering();

        var page = await core.PageAsync(pathAndQuery, cancellationToken);
        if (page is null) return CoreNotAnswering();

        // Only the headers that make a page on a phone a page: the policy that says what may run, the two that stop a
        // browser guessing at a type, the one that keeps the address out of the next request, and no-store.
        foreach (var name in new[] { "Content-Security-Policy", "X-Content-Type-Options", "Referrer-Policy",
                                     "X-Frame-Options", "Cache-Control" })
        {
            if (page.Headers.TryGetValue(name, out var value)) context.Response.Headers[name] = value;
        }
        context.Response.StatusCode = page.Status;
        return Results.Bytes(page.Body, page.ContentType ?? "application/octet-stream");
    }

    private static IResult CoreNotAnswering() => Results.Text(
        "The phone page could not be loaded: the Rust core is not answering. Start the bridge again and this page will open.",
        "text/plain; charset=utf-8", statusCode: StatusCodes.Status503ServiceUnavailable);

    public static void Harden(HttpResponse response)
    {
        response.Headers["Content-Security-Policy"] = ContentSecurityPolicy;
        response.Headers["X-Content-Type-Options"] = "nosniff";
        response.Headers["Referrer-Policy"] = "no-referrer";
        response.Headers["X-Frame-Options"] = "DENY";
        response.Headers.CacheControl = "no-store";
    }

    public static void MapMobilePage(this WebApplication app, BridgeOptions options, BridgeDatabase db,
        BridgeRuntime runtime, AuditJournal audit, OmniSidecarHost omni, TunnelState tunnel, ConfirmationGate confirmations,
        Bridge.Mcp.Runtime.TaskRunner runner, Bridge.Mcp.Browser.BrowserController? browser = null,
        Bridge.Mcp.Core.CoreDoor? core = null)
    {
        // The switch is read on every request, not once at startup. An off page answers 404 for everything
        // under its path - the same answer a path that was never mapped gives - so nothing about it is
        // reachable while it is off, and turning it on does not need the process restarted.
        app.UseWhen(
            context => context.Request.Path.StartsWithSegments(Path, StringComparison.OrdinalIgnoreCase),
            branch => branch.Use(async (context, next) =>
            {
                if (!options.Mobile.Enabled)
                {
                    context.Response.StatusCode = StatusCodes.Status404NotFound;
                    return;
                }
                await next();
            }));

        // The link the dashboard hands over carries a short one-time code, never the session token: a URL
        // ends up in the tunnel provider's request log, in a screenshot and in a chat, and the token in it
        // would be good for its whole lifetime. A code that dies on first use costs nothing when it leaks.
        // The address a person is given is the tunnel's host, not ".../m". Opening it used to answer 404 and
        // look like the page was broken, so the root now says where the page is - and says plainly when it is
        // off, instead of pretending the path does not exist.
        app.MapGet("/", (HttpContext context) =>
            options.Mobile.Enabled
                ? Results.Redirect(Path, permanent: false)
                : Results.Text("The phone page is off on this bridge. Turn it on in the dashboard, "
                    + "under Pairing & Access, and this address will open it.", "text/plain; charset=utf-8"));

        // Opening the link does not spend the code.
        //
        // It used to: a GET redeemed it and set the cookie. Chrome prefetches a URL pasted into the address
        // bar, so the code was spent by a request the owner never saw, and pressing Enter landed on "that
        // code has expired or was already used" - with minutes still left on it. A prefetch fetches HTML and
        // runs no script, so the page is served here and the code is spent by the POST that page makes.
        app.MapGet(PairPath + "/{code}", (HttpContext context, string code, CancellationToken cancellationToken) =>
            FromCore(context, core, PairPath + "/" + Uri.EscapeDataString(code ?? ""), cancellationToken));

        // The page a QR code opens. No code in the path, so nothing here lands in a request log: the code
        // is in the fragment the browser keeps to itself. The page is public because it has to be - a phone
        // that has not paired yet has no session - and it says nothing about this bridge except that it can
        // be paired with.
        app.MapGet(PairPath, (HttpContext context, CancellationToken cancellationToken) =>
            FromCore(context, core, PairPath, cancellationToken));

        app.MapGet(PairScanScriptPath, (HttpContext context, CancellationToken cancellationToken) =>
            FromCore(context, core, PairScanScriptPath, cancellationToken));

        // The one place a scanned code is redeemed. The code travels in the body, never in the path, and a
        // redeemed code is deleted before this answers: a log line, a screenshot or a history entry that
        // caught it later is worth nothing.
        app.MapPost(PairPath, async (HttpContext context, CancellationToken cancellationToken) =>
        {
            Harden(context.Response);
            var now = DateTimeOffset.UtcNow;

            if (!SameSite(context))
                return Results.Json(new { error = "that request came from another site", origin = context.Request.Headers.Origin.ToString(), host = context.Request.Host.Value }, statusCode: 403);

            if (context.Request.ContentLength is > MaxBodyBytes)
                return Results.Json(new { error = "that body is too large" }, statusCode: 413);

            // The core spends the code, because the core is what mints it: a code with two owners is a code that can be
            // spent twice. The body travels as it arrived, and a refusal comes back with the sentence and the status the
            // phone has always read.
            var body = new byte[MaxBodyBytes];
            var read = 0;
            while (read < body.Length)
            {
                var got = await context.Request.Body.ReadAsync(body.AsMemory(read), cancellationToken);
                if (got == 0) break;
                read += got;
            }

            if (core is not { IsConfigured: true }) return CoreNotAnswering();
            var redeemed = await core.PostAsync(PairPath, body[..read], cancellationToken);
            if (redeemed is null) return CoreNotAnswering();
            if (redeemed.Status != StatusCodes.Status200OK)
            {
                context.Response.StatusCode = redeemed.Status;
                return Results.Bytes(redeemed.Body, redeemed.ContentType ?? "application/json; charset=utf-8");
            }

            IssueSession(context, options, now);
            // The code is not in this line and never will be: an audit trail that records it is a log of a
            // secret, and the whole point of a one-time code is that it leaves no usable trace.
            audit.Record("mobile", "mobile.pair", "paired", detail: "a phone paired by scanning the code");
            return Results.Json(new { ok = true });
        });

        // The page's script, served from this origin so the policy can name 'self' and refuse everything
        // else. No build step, no bundler, no third-party code: what is in this string is what runs.
        app.MapGet(ScriptPath, (HttpContext context, CancellationToken cancellationToken) =>
            FromCore(context, core, ScriptPath, cancellationToken));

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

            if (!SameSite(context))
                return Results.Json(new { error = "that request came from another site", origin = context.Request.Headers.Origin.ToString(), host = context.Request.Host.Value }, statusCode: 403);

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

            if (!SameSite(context))
                return Results.Json(new { error = "that request came from another site", origin = context.Request.Headers.Origin.ToString(), host = context.Request.Host.Value }, statusCode: 403);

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

            // A phone answers what a phone should answer. This is checked here, before the signature, so
            // the rule holds whatever the page renders and whoever holds a valid key.
            if (!ConfirmationGate.PhoneAnswerable(pending.Tool))
            {
                audit.Record("mobile", "mobile.approval", "refused", toolName: pending.Tool, target: pending.Target,
                    detail: "answered on the machine only: " + pending.Tool + " is not a phone decision");
                return Results.Json(
                    new { error = "this request has to be answered on the machine" },
                    statusCode: 403);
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

        app.MapGet(ManifestPath, (HttpContext context, CancellationToken cancellationToken) =>
            FromCore(context, core, ManifestPath, cancellationToken));
        app.MapGet(ServiceWorkerPath, (HttpContext context, CancellationToken cancellationToken) =>
            FromCore(context, core, ServiceWorkerPath, cancellationToken));
        app.MapGet(Icon192Path, (HttpContext context, CancellationToken cancellationToken) =>
            FromCore(context, core, Icon192Path, cancellationToken));
        app.MapGet(Icon512Path, (HttpContext context, CancellationToken cancellationToken) =>
            FromCore(context, core, Icon512Path, cancellationToken));
        app.MapGet(Icon512MaskablePath, (HttpContext context, CancellationToken cancellationToken) =>
            FromCore(context, core, Icon512MaskablePath, cancellationToken));
        app.MapGet(Icon180Path, (HttpContext context, CancellationToken cancellationToken) =>
            FromCore(context, core, Icon180Path, cancellationToken));

        // The same data the page renders, for anything that is not a browser: a native app, a widget, or a
        // watch. Read-only, same cookie, same rule - no token in the URL, and nothing here can act.
        // What the page shows, sealed to the phone's key. There is no plaintext variant: a cookie that
        // has not registered a key gets 409 and nothing else, because a fallback is exactly the door an
        // attacker holding a stolen cookie would use to read the page the way it used to be served.
        app.MapGet(StatePath, (HttpContext context) =>
        {
            Harden(context.Response);
            var now = DateTimeOffset.UtcNow;
            var token = SessionToken(context, options);
            var session = SessionFor(context, options, now);
            if (session is null)
                return Results.Json(new { error = "open the pairing code the dashboard showed you" }, statusCode: 401);

            if (!MobileStateEnvelope.TryReadPublicKey(session.StateKey, out var phoneKey))
                return Results.Json(new { error = "register a state key first", key = StateKeyPath }, statusCode: 409);

            MobileSessionStore.Touch(options.DataDirectory, token, now);
            context.Response.Headers.CacheControl = "no-store";
            var throughTunnel = context.Connection.LocalPort == options.Tunnel.OriginPort;
            var view = Build(options, db, runtime, audit, omni, tunnel, confirmations, throughTunnel,
                context.Request.Scheme + "://" + context.Request.Host.Value, browser);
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
            var token = SessionToken(context, options);
            if (SessionFor(context, options, now) is null)
                return Results.Json(new { error = "open the pairing code the dashboard showed you" }, statusCode: 401);

            if (!SameSite(context))
                return Results.Json(new { error = "that request came from another site", origin = context.Request.Headers.Origin.ToString(), host = context.Request.Host.Value }, statusCode: 403);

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

            if (!SameSite(context))
                return Results.Text("That request came from another site (" + context.Request.Headers.Origin.ToString()
                    + " for " + context.Request.Host + ").", "text/plain; charset=utf-8", statusCode: 403);

            var form = await context.Request.ReadFormAsync();
            var note = MobileNoteStore.Add(options.DataDirectory, form["task"], form["text"], now);
            if (note is null)
                return Results.Redirect(Path, permanent: false);

            MobileSessionStore.Touch(options.DataDirectory, session.Token, now);
            audit.Record("mobile", "mobile.note", "queued",
                detail: "a note from " + session.Label + " for " + (note.TaskId.Length == 0 ? "any session" : note.TaskId));
            return Results.Redirect(Path, permanent: false);
        });

        // A file from the phone, into the inbox a partner writes to. The phone sends one file per request, the
        // name is checked by the same policy the inbox uses, nothing is ever overwritten, and the bytes land
        // whole or not at all. This is the owner sending himself a file: it writes nothing outside the inbox
        // and it runs nothing.
        app.MapPost(Path + "/upload", async (HttpContext context) =>
        {
            // A file from the phone is the one thing this bridge is asked to take that is bigger than the
            // server's own limit, so it raises it here, by name, for this request only. Everything else stays
            // at Server.MaxRequestBodyBytes.
            var sizeFeature = context.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>();
            if (sizeFeature is { IsReadOnly: false }) sizeFeature.MaxRequestBodySize = MobileUploadMaxBytes + 1024 * 1024;
            return await UploadFromPhoneAsync(context, options, audit);
        });

        static async Task<IResult> UploadFromPhoneAsync(HttpContext context, BridgeOptions options, AuditJournal audit)
        {
            Harden(context.Response);
            var now = DateTimeOffset.UtcNow;
            var session = SessionFor(context, options, now);
            if (session is null)
                return Results.Text("Open the pairing code the dashboard showed you.", "text/plain; charset=utf-8", statusCode: 401);

            if (!SameSite(context))
                return Results.Text("That request came from another site.", "text/plain; charset=utf-8", statusCode: 403);

            if (!context.Request.HasFormContentType)
                return Results.Text("That was not a file.", "text/plain; charset=utf-8", statusCode: 400);

            var form = await context.Request.ReadFormAsync();
            var upload = form.Files.FirstOrDefault();
            if (upload is null || upload.Length == 0)
                return Results.Redirect(Path, permanent: false);

            var policy = new Bridge.Core.Security.FileInboxPolicy
            {
                InboxDirectory = InboxDirectory(options),
                MaxFileBytes = MobileUploadMaxBytes
            };
            var refusal = Bridge.Core.Security.FileInbox.NameRefusal(upload.FileName);
            if (refusal is not null)
                return Results.Text(refusal, "text/plain; charset=utf-8", statusCode: 400);
            if (upload.Length > policy.MaxFileBytes)
                return Results.Text("That file is larger than this page accepts.", "text/plain; charset=utf-8", statusCode: 413);

            var destination = Bridge.Core.Security.FileInbox.DestinationFor(policy, upload.FileName);
            var staging = destination + ".part";
            try
            {
                Directory.CreateDirectory(policy.InboxDirectory);
                await using (var stream = System.IO.File.Create(staging))
                {
                    await upload.CopyToAsync(stream);
                }
                System.IO.File.Move(staging, destination);
            }
            catch (Exception error)
            {
                try { System.IO.File.Delete(staging); } catch (Exception) { }
                audit.Record("mobile", "mobile.upload", "failed", target: upload.FileName,
                    detail: "a file from " + session.Label + " did not land: " + error.GetType().Name);
                return Results.Text("The file did not land. Try again.", "text/plain; charset=utf-8", statusCode: 500);
            }

            MobileSessionStore.Touch(options.DataDirectory, session.Token, now);
            audit.Record("mobile", "mobile.upload", "received", target: System.IO.Path.GetFileName(destination),
                detail: "a file from " + session.Label + " landed in the inbox (" + upload.Length + " bytes)");
            return Results.Redirect(Path, permanent: false);
        }

        // The composer's write: an instruction in the owner's words, queued for the agent on this machine.
        //
        // It is deliberately not a tool call. Nothing here chooses a tool, writes arguments or executes
        // anything: the agent claims the command through its own surface, does the work under the profile and
        // the confirmation gate it already has, and writes the answer back. A phone can ask; only the gate can
        // let the answer touch the machine.
        app.MapPost(Path + "/command", async (HttpContext context) =>
        {
            Harden(context.Response);
            var now = DateTimeOffset.UtcNow;
            var session = SessionFor(context, options, now);
            if (session is null)
                return Results.Text("Open the pairing code the dashboard showed you.", "text/plain; charset=utf-8", statusCode: 401);

            if (!SameSite(context))
                return Results.Text("That request came from another site (" + context.Request.Headers.Origin.ToString()
                    + " for " + context.Request.Host + ").", "text/plain; charset=utf-8", statusCode: 403);

            if (context.Request.ContentLength is > MaxBodyBytes)
                return Results.Text("That instruction is too long.", "text/plain; charset=utf-8", statusCode: 413);

            var form = await context.Request.ReadFormAsync();
            var command = Bridge.Core.Security.MobileCommandStore.Add(options.DataDirectory, form["text"], session.Label, now);
            if (command is null)
                return Results.Redirect(Path, permanent: false);

            MobileSessionStore.Touch(options.DataDirectory, session.Token, now);
            audit.Record("mobile", "mobile.command", "queued", target: command.Id,
                detail: "an instruction from " + session.Label + " is waiting for the agent");

            // The person at the machine may have the page closed, so the queue announces itself there too. It
            // runs off the request: a toast takes a moment to raise, and the phone should not wait for it.
            var dataDirectory = options.DataDirectory;
            var waiting = Bridge.Core.Security.MobileCommandStore.Waiting(dataDirectory).Count;
            var preview = command.Text;
            _ = Task.Run(() =>
            {
                var raised = Bridge.Mcp.Runtime.DesktopToast.Show(dataDirectory,
                    waiting > 1 ? waiting + " instructions are waiting" : "An instruction from the phone",
                    preview.Length <= 180 ? preview : preview[..180] + "...", out var note);
                audit.Record("mobile", "mobile.toast", raised ? "shown" : "not shown", target: command.Id, detail: note);
            });
            return Results.Redirect(Path, permanent: false);
        });

        // Steering a session that is already running: a note, a redirect of the next step, or a stop. The
        // schema is fixed - task id, one of three words, 500 characters - and nothing here reaches a tool,
        // starts work or answers a request. Every entry is journalled with what it said and to which task.
        app.MapPost(Path + "/steer", async (HttpContext context) =>
        {
            Harden(context.Response);
            var now = DateTimeOffset.UtcNow;
            var session = SessionFor(context, options, now);
            if (session is null)
                return Results.Text("Open the pairing code the dashboard showed you.", "text/plain; charset=utf-8", statusCode: 401);

            if (!SameSite(context))
                return Results.Text("That request came from another site (" + context.Request.Headers.Origin.ToString()
                    + " for " + context.Request.Host + ").", "text/plain; charset=utf-8", statusCode: 403);

            var form = await context.Request.ReadFormAsync();
            var action = form["action"].ToString();
            if (!MobileSteerStore.IsAction(action))
                return Results.Text("That is not a steering action.", "text/plain; charset=utf-8", statusCode: 400);

            var taskId = form["task"].ToString().Trim();
            if (taskId.Length == 0)
                return Results.Text("A steering action names the session it is for.", "text/plain; charset=utf-8", statusCode: 400);

            var steer = MobileSteerStore.Add(options.DataDirectory, taskId, action, form["text"], now);
            if (steer is null)
                return Results.Redirect(Path, permanent: false);

            MobileSessionStore.Touch(options.DataDirectory, session.Token, now);
            audit.Record("mobile", "mobile.steer", steer.Action, target: steer.TaskId,
                detail: "from " + session.Label + ": " + steer.Action + " for " + Short(steer.TaskId));
            return Results.Redirect(Path, permanent: false);
        });

        // Starting work, from a list the owner wrote on the machine. The phone chooses an entry; it never
        // chooses a tool, never writes arguments, and cannot reach anything that is not on the list. The two
        // refusals below are the whole safety story: an entry may not name a tool the phone cannot answer
        // for, and it may not be one the gate would hold - because then the phone would be asking itself.
        app.MapPost(Path + "/start", async (HttpContext context) =>
        {
            Harden(context.Response);
            var now = DateTimeOffset.UtcNow;
            var session = SessionFor(context, options, now);
            if (session is null)
                return Results.Text("Open the pairing code the dashboard showed you.", "text/plain; charset=utf-8", statusCode: 401);

            if (!SameSite(context))
                return Results.Text("That request came from another site (" + context.Request.Headers.Origin.ToString()
                    + " for " + context.Request.Host + ").", "text/plain; charset=utf-8", statusCode: 403);

            var form = await context.Request.ReadFormAsync();
            var saved = SavedTaskStore.Find(options.DataDirectory, form["saved"].ToString());
            if (saved is null)
                return Results.Text("That is not one of the tasks you saved.", "text/plain; charset=utf-8", statusCode: 404);
            if (!ConfirmationGate.CanStartFromPhone(saved.Tool))
            {
                audit.Record("mobile", "mobile.start", "refused", toolName: saved.Tool, target: saved.Id,
                    detail: "the saved entry is not something a phone may start");
                return Results.Text("That saved task has to be started on the machine.", "text/plain; charset=utf-8", statusCode: 403);
            }

            MobileSessionStore.Touch(options.DataDirectory, session.Token, now);
            var record = runner.Store.Create(saved.Tool, saved.ArgumentsJson, null, options.Execution.DefaultTimeoutSeconds);
            audit.Record("mobile", "mobile.start", "started", toolName: saved.Tool, target: saved.Id,
                detail: "from " + session.Label + ": " + saved.Name, correlationId: record.Id);
            // Off the request, because a task can run for minutes - but not off the record. An exception in
            // here used to go nowhere: the page kept showing a task that had started and never spoke again,
            // and the only person who could have noticed was the one holding the phone.
            _ = Task.Run(async () =>
            {
                try
                {
                    await runner.RunAsync(record, CancellationToken.None);
                }
                catch (Exception error)
                {
                    try
                    {
                        runner.Store.Fail(record.Id, "the task stopped before it produced anything: " + error.Message);
                    }
                    catch (Exception) { /* the journal row below is the record that matters */ }
                    audit.Record("mobile", "mobile.start", "failed", toolName: saved.Tool, target: record.Id,
                        detail: "the task threw " + error.GetType().Name + ": " + error.Message);
                }
            });
            return Results.Redirect(Path, permanent: false);
        });

        // The public half of the VAPID pair, for a page that wants to be woken. Session-gated like everything
        // else here: a push subscription that anyone could register would let a stranger's phone be told when
        // this machine has work waiting.
        app.MapGet(Path + "/push/key", (HttpContext context) =>
        {
            Harden(context.Response);
            var now = DateTimeOffset.UtcNow;
            var session = SessionFor(context, options, now);
            if (session is null)
                return Results.Json(new { error = "open the pairing code the dashboard showed you" }, statusCode: 401);
            var keys = VapidKeys.LoadOrCreate(options.DataDirectory);
            context.Response.Headers.CacheControl = "no-store";
            return Results.Json(new { key = keys.PublicKeyBase64Url });
        });

        app.MapPost(Path + "/push", async (HttpContext context) =>
        {
            Harden(context.Response);
            var now = DateTimeOffset.UtcNow;
            var session = SessionFor(context, options, now);
            if (session is null)
                return Results.Json(new { error = "open the pairing code the dashboard showed you" }, statusCode: 401);

            if (!SameSite(context))
                return Results.Json(new { error = "that request came from another site", origin = context.Request.Headers.Origin.ToString(), host = context.Request.Host.Value }, statusCode: 403);

            string endpoint = "", key = "", auth = "";
            try
            {
                using var document = await System.Text.Json.JsonDocument.ParseAsync(context.Request.Body);
                var root = document.RootElement;
                if (root.TryGetProperty("endpoint", out var e) && e.ValueKind == System.Text.Json.JsonValueKind.String) endpoint = e.GetString() ?? "";
                if (root.TryGetProperty("keys", out var keysElement) && keysElement.ValueKind == System.Text.Json.JsonValueKind.Object)
                {
                    if (keysElement.TryGetProperty("p256dh", out var p) && p.ValueKind == System.Text.Json.JsonValueKind.String) key = p.GetString() ?? "";
                    if (keysElement.TryGetProperty("auth", out var a) && a.ValueKind == System.Text.Json.JsonValueKind.String) auth = a.GetString() ?? "";
                }
            }
            catch (System.Text.Json.JsonException)
            {
                return Results.Json(new { error = "the subscription was not JSON" }, statusCode: 400);
            }

            // The device is the session's device, never one the caller names: a phone may only register itself.
            var subscription = PushSubscriptionStore.Add(options.DataDirectory, session.DeviceId, endpoint, key, auth, now, out var error);
            if (subscription is null) return Results.Json(new { error }, statusCode: 400);

            MobileSessionStore.Touch(options.DataDirectory, session.Token, now);
            audit.Record("mobile", "mobile.push", "registered", target: subscription.Id,
                detail: "this device asked to be woken");
            return Results.Json(new { id = subscription.Id });
        });

        app.MapGet(Path, async (HttpContext context, CancellationToken cancellationToken) =>
        {
            Harden(context.Response);
            var now = DateTimeOffset.UtcNow;
            var token = SessionToken(context, options);
            var session = SessionFor(context, options, now);
            if (session is null)
                return Results.Text("Open the pairing code the dashboard showed you.", "text/plain; charset=utf-8", statusCode: 401);
            MobileSessionStore.Touch(options.DataDirectory, token, now);
            // A shell, and only a shell: the contents arrive sealed on the next request, rendered here and sealed to the
            // phone's key. The shell itself is the core's bytes now - the same bytes for every phone, which is what makes
            // it safe to serve through a provider that terminates TLS.
            return await FromCore(context, core, Path, cancellationToken);
        });
    }

    public static MobileView Build(BridgeOptions options, BridgeDatabase db, BridgeRuntime runtime, AuditJournal audit,
        OmniSidecarHost omni, TunnelState tunnel, ConfirmationGate confirmations, bool throughTunnel = false,
        string origin = "", Bridge.Mcp.Browser.BrowserController? browser = null)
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
            SavedTasks: SavedTaskStore.ReadAll(options.DataDirectory),
            Commands: Bridge.Core.Security.MobileCommandStore.Recent(options.DataDirectory, 10),
            Files: NewestInboxFiles(options, 5),
            TunnelSince: tunnel.StartedAt is { } opened ? opened.ToLocalTime().ToString("HH:mm") : "",
            TunnelCloses: TunnelClosingAt(options, tunnel) is { } closes ? closes.ToLocalTime().ToString("HH:mm") : "",
            Notes: notes,
            Approvals: approvals,
            Sessions: sessions,
            Devices: devices,
            Actions: actions,
            Progress: progress,
            SetupLine: SetupLine(options, origin, throughTunnel, DateTimeOffset.UtcNow),
            QueueProblem: Bridge.Core.Security.MobileCommandStore.Problem(options.DataDirectory) ?? "",
            BrowserLine: browser is null ? "" : BrowserLineFor(browser),
            ConfirmationsLine: confirmations.IsEnabled()
                ? "on - a write waits for you"
                : "off - writes run without asking",
            ElevationLine: ElevationLineFor(db, runtime.ActiveProfile ?? ""),
            GroupsOff: GroupsOff(db, runtime.ActiveProfile ?? ""),
            Grants: LiveGrants(options.DataDirectory, DateTimeOffset.UtcNow),
            Conversation: RecentConversation(db, DateTimeOffset.UtcNow));
    }

    /// <summary>The last few lines of the conversation, oldest first. Read from the bridge's own table, so the
    /// phone reads what an agent wrote over MCP or from the command line as well as what the dashboard said.</summary>
    public static IReadOnlyList<MobileChatLine> RecentConversation(BridgeDatabase db, DateTimeOffset now)
    {
        try
        {
            return Bridge.Core.Data.ChatStore.Read(db, null, 20)
                .Select(m => new MobileChatLine(m.Author, Ago(m.At.ToString("O"), now), m.Body))
                .ToList();
        }
        catch (Exception)
        {
            // A database from before this table answers nothing rather than taking the page down with it.
            return Array.Empty<MobileChatLine>();
        }
    }

    /// <summary>The grants that are still live, newest first. A grant that has run out is not shown: the phone
    /// is where the owner checks what will not ask him again, and an expired grant asks again.</summary>
    public static IReadOnlyList<MobileGrant> LiveGrants(string dataDirectory, DateTimeOffset now) =>
        Bridge.Core.Security.GrantStore.ReadAll(dataDirectory)
            .Where(grant => grant.IsLive(now))
            .OrderByDescending(grant => grant.CreatedAt)
            .Select(grant => new MobileGrant(grant.Tool, string.IsNullOrWhiteSpace(grant.Target) ? "anything" : grant.Target!,
                "until " + grant.ExpiresAt.ToLocalTime().ToString("HH:mm")))
            .ToList();

    /// <summary>Whether tools that need administrator rights may ask for them, as the phone states it.</summary>
    public static string ElevationLineFor(BridgeDatabase db, string profile)
    {
        try { return new Bridge.Mcp.Security.ElevationGate(db).IsEnabled() ? "allowed to ask" : "refused"; }
        catch (Exception) { return "unknown"; }
    }

    /// <summary>The groups the owner has turned off, by name. An empty list is every group on, which is the
    /// install default: a page that shows "none off" and a page that cannot read the table look the same in a
    /// count, so this returns names.</summary>
    public static IReadOnlyList<string> GroupsOff(BridgeDatabase db, string profile)
    {
        var off = new List<string>();
        foreach (var group in Bridge.Mcp.Security.ToolGroups.All)
            if (!Bridge.Mcp.Security.ToolGroups.IsAllowed(db, profile, group)) off.Add(group);
        return off;
    }

    /// <summary>How the phone says whether a browser is attached. One sentence, the same one the dashboard uses.</summary>
    public static string BrowserLineFor(Bridge.Mcp.Browser.BrowserController browser) =>
        browser.IsConnected
            ? "connected (" + string.Join(", ", browser.Connected) + ")"
            : "not connected - load the extension in Chrome or Edge once";

    /// <summary>
    /// The line the owner hands to an agent, ready to paste: the document to read and a code that works once.
    ///
    /// He asked for this because the alternative is four steps - open the dashboard, press Create pairing
    /// code, copy the code, copy the address - and the code he did copy had expired by the time it was used.
    /// The page he already has open can carry the whole thing.
    ///
    /// Not through the tunnel: there a provider terminates TLS and reads the traffic, and a live code is a
    /// credential for the five minutes it lives. On his own network the page is sealed to his phone's key.
    /// </summary>
    internal static string SetupLine(BridgeOptions options, string origin, bool throughTunnel, DateTimeOffset now)
    {
        if (throughTunnel || string.IsNullOrWhiteSpace(origin)) return "";
        var code = Bridge.Core.Security.ClientPairingCodeStore.Read(options.DataDirectory, now);
        if (code is null) return "";
        var root = origin.TrimEnd('/');
        return root + "/install.md\ncode: " + code.Code + " (one use, expires "
            + code.ExpiresAt.ToLocalTime().ToString("HH:mm") + ")";
    }

    /// <summary>
    /// Whether a write came from this page rather than from somewhere else.
    ///
    /// The Origin has to name the host the request arrived on. The scheme is allowed to differ on purpose: a
    /// phone that reaches this page through the tunnel is on https while the bridge receives the request on
    /// http at its origin port, and comparing the whole string refused the owner's own phone with "that
    /// request came from another site". The cookie is SameSite=Strict and is the first guard; this is the
    /// second, and it is about which site, not which scheme.
    /// </summary>
    private static bool SameSite(HttpContext context)
    {
        var origin = context.Request.Headers.Origin.ToString().Trim().TrimEnd('/');
        if (origin.Length == 0) return true;
        // "null" is what a browser sends when the submitting document has no usable origin. Chromium does
        // this for the form on this page, and refusing it refused the owner's own phone. What actually stops
        // another site here is the SameSite=Strict session cookie, which the caller has already proved it
        // holds; Sec-Fetch-Site says where the browser thinks the request came from, and it is the header to
        // trust when Origin has nothing to say.
        if (string.Equals(origin, "null", StringComparison.OrdinalIgnoreCase))
        {
            var site = context.Request.Headers["Sec-Fetch-Site"].ToString();
            return site.Length == 0
                || string.Equals(site, "same-origin", StringComparison.OrdinalIgnoreCase)
                || string.Equals(site, "none", StringComparison.OrdinalIgnoreCase);
        }
        if (!Uri.TryCreate(origin, UriKind.Absolute, out var parsed)) return false;
        var host = context.Request.Host;
        if (string.Equals(parsed.Authority, host.Value, StringComparison.OrdinalIgnoreCase)) return true;
        // A default port written out on one side and left implicit on the other is the same site.
        var originPort = parsed.IsDefaultPort ? -1 : parsed.Port;
        var requestPort = host.Port ?? -1;
        return string.Equals(parsed.Host, host.Host, StringComparison.OrdinalIgnoreCase)
            && (originPort == requestPort || originPort == -1 || requestPort == -1);
    }

    /// <summary>What a phone may send in one file. Big enough for a video, small enough that a mistake on a
    /// phone plan is not a mistake on the disk.</summary>
    public const long MobileUploadMaxBytes = 64L * 1024 * 1024;

    /// <summary>When the public address closes itself, or null when it is off or the cap is disabled.</summary>
    public static DateTimeOffset? TunnelClosingAt(BridgeOptions options, TunnelState tunnel)
    {
        if (!tunnel.IsRunning || options.Tunnel.AutoCloseHours <= 0) return null;
        return tunnel.StartedAt?.AddHours(options.Tunnel.AutoCloseHours);
    }

    /// <summary>Where a file from the phone lands: the same inbox a partner writes to, one directory.</summary>
    public static string InboxDirectory(BridgeOptions options) =>
        // System.IO.Path, not Path: on this class Path is the page's own route.
        System.IO.Path.Combine(options.DataDirectory, "inbox");

    /// <summary>The newest files in the inbox, for the phone's own "it arrived" line. Names and sizes only:
    /// the page never lists a directory it was not asked about, and never shows a path.</summary>
    public static IReadOnlyList<MobileInboxFile> NewestInboxFiles(BridgeOptions options, int count)
    {
        try
        {
            var directory = InboxDirectory(options);
            if (!Directory.Exists(directory)) return Array.Empty<MobileInboxFile>();
            return new DirectoryInfo(directory).GetFiles()
                .Where(f => f.Extension != ".part")
                .OrderByDescending(f => f.LastWriteTimeUtc)
                .Take(Math.Max(0, count))
                .Select(f => new MobileInboxFile(f.Name, f.Length, f.LastWriteTimeUtc.ToString("O")))
                .ToList();
        }
        catch (Exception)
        {
            // A folder that cannot be read is a folder with nothing to show; it is not a page that fails.
            return Array.Empty<MobileInboxFile>();
        }
    }

    /// <summary>The state of a command in the words a person would use, not the queue's own names.</summary>
    private static string StateWord(Bridge.Core.Security.MobileCommand command) => command.State switch
    {
        Bridge.Core.Security.MobileCommandStore.Pending => "waiting for the agent",
        Bridge.Core.Security.MobileCommandStore.Claimed => "the agent is on it",
        Bridge.Core.Security.MobileCommandStore.Done => "done",
        Bridge.Core.Security.MobileCommandStore.Abandoned => "never finished",
        _ => "failed"
    };

    /// <summary>
    /// Where one of the owner's instructions has got to, in one line: the word and the time it has been
    /// there. The store keeps three timestamps, so the sentence can be exact instead of "recently".
    /// </summary>
    internal static (string Word, string Timing, string Tone) CommandProgress(
        Bridge.Core.Security.MobileCommand command, DateTimeOffset now)
    {
        var queued = Ago(command.CreatedAt.ToString("O"), now);
        switch (command.State)
        {
            case Bridge.Core.Security.MobileCommandStore.Pending:
                return ("waiting for the agent", queued.Length == 0 ? "just now" : "sent " + queued, "warn");
            case Bridge.Core.Security.MobileCommandStore.Claimed:
                var taken = Ago(command.ClaimedAt?.ToString("O"), now);
                return ("the agent is on it", taken.Length == 0 ? "just now" : "started " + taken, "warn");
            case Bridge.Core.Security.MobileCommandStore.Done:
                var took = Between(command.CreatedAt, command.FinishedAt);
                return ("done", took.Length == 0 ? "finished" : "finished in " + took, "ok");
            default:
                var failedAfter = Between(command.CreatedAt, command.FinishedAt);
                return ("failed", failedAfter.Length == 0 ? "failed" : "failed after " + failedAfter, "bad");
        }
    }

    /// <summary>How long something took, in the units a phone screen has room for. Empty when unknown.</summary>
    internal static string Between(DateTimeOffset from, DateTimeOffset? to)
    {
        if (to is null) return "";
        var delta = to.Value - from;
        if (delta < TimeSpan.Zero) delta = TimeSpan.Zero;
        if (delta < TimeSpan.FromMinutes(1)) return Math.Max(1, (int)delta.TotalSeconds) + "s";
        if (delta < TimeSpan.FromHours(1)) return (int)delta.TotalMinutes + "m";
        if (delta < TimeSpan.FromDays(1)) return (int)delta.TotalHours + "h " + delta.Minutes + "m";
        return (int)delta.TotalDays + "d";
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
    /// The session token this request carries, under the name the cookie actually has.
    ///
    /// The name depends on the scheme: https gets <c>__Host-bridge_mobile</c>, plain http the unprefixed
    /// one. Three routes read the raw cookie instead of going through <see cref="SessionFor"/> and looked
    /// for the unprefixed name unconditionally, so over https - which is the tunnel, and now the local
    /// network - the session was found by SessionFor and then not found again one line later. That is how
    /// the page's state key was refused with "no session to attach the key to" and the page never drew.
    /// </summary>
    internal static string? SessionToken(HttpContext context, BridgeOptions options)
        => context.Request.Cookies[CookieNameFor(SecureCookie(context, options))];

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
        Actions = view.Actions.Select(a => a with { Detail = "" }).ToList(),
        // A live pairing code is a credential for five minutes. Over the tunnel a provider terminates TLS
        // and reads the traffic, so the handoff line stays on the owner's own network.
        SetupLine = ""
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

          // Every call this page makes carries the header a tunnel looks for. Without it a free-tier tunnel
          // answers a fetch with its own warning page - HTTP 200, text/html - and the page sits on a
          // skeleton with nothing to show and nothing to say. It means nothing to any other host.
          function ask(url, options) {
            var settings = options || {};
            var headers = settings.headers || {};
            headers['ngrok-skip-browser-warning'] = 'true';
            settings.headers = headers;
            settings.credentials = 'same-origin';
            return window.fetch(url, settings);
          }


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

          // A registration that is not accepted says so with its status and the first words of the body.
          // Without that, a refused registration looked like a successful one and the page retried for ever
          // with nothing to read - which is what a phone did, nine times in ninety seconds.
          function mustAccept(url, record, what) {
            return ask(url, {
              method: 'POST',
              headers: { 'Content-Type': 'application/json' },
              credentials: 'same-origin',
              body: JSON.stringify(record.jwk)
            }).then(function (response) {
              if (response.ok) { return true; }
              return response.text().then(function (text) {
                throw new Error(what + ' was refused: HTTP ' + response.status + ' '
                  + String(text || '').replace(/\s+/g, ' ').slice(0, 120));
              });
            });
          }

          function registerSigningKey(record) { return mustAccept('/m/key', record, 'the signing key'); }
          function registerStateKey(record) { return mustAccept('/m/statekey', record, 'the page key'); }

          function answer(record, id, nonce, decision) {
            var message = id + '.' + nonce + '.' + decision;
            var data = new window.TextEncoder().encode(message);
            return window.crypto.subtle
              .sign({ name: 'ECDSA', hash: 'SHA-256' }, record.pair.privateKey, data)
              .then(function (signature) {
                return ask('/m/approve/' + window.encodeURIComponent(id), {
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
            // The shell draws a skeleton until the first sealed payload lands; the moment it does, the
            // page stops claiming to be loading, which is also what the error path below looks for.
            host.removeAttribute('data-loading');
            host.setAttribute('aria-busy', 'false');
            if (scroll) { window.scrollTo(0, scroll); }
            // The switch lives inside the sealed payload, so it only exists after a draw. Painting its state
            // once at startup ran before the card was on the page and left the line saying "checking this
            // browser" for ever - which the browser test caught.
            paintNotifyState();
            // The header's height is what the section bar has to clear, and it depends on the phone's own font
            // metrics: 58 pixels was 15 short on the runner. Measured after every draw, because a heading that
            // wraps changes it. The stylesheet keeps 73 as the fallback for the first paint.
            var headerBar = document.querySelector('header.bar');
            if (headerBar) {
              document.documentElement.style.setProperty('--header-h', Math.round(headerBar.getBoundingClientRect().height) + 'px');
            }
            // Anything that has to look at the markup that was just drawn - a label on a button, the link a
            // composer builds - runs here. Handlers that only delegate to the document do not need this;
            // anything that binds to an element does, because every draw replaces those elements.
            if (window.bridgeAfterDraw) { try { window.bridgeAfterDraw(); } catch (error) { } }
            // A notification that opened at /m#waiting or /m#commands should land on that card, and the card
            // only exists now.
            var anchor = (window.location.hash || '').replace('#', '');
            if (anchor) {
              var target = document.getElementById(anchor);
              if (target && target.scrollIntoView) { target.scrollIntoView({ block: 'start' }); }
            }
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
            // The skip header is for a tunnel that puts a warning page in front of a browser: without it a
            // fetch gets that page back instead of the bridge's answer, which is exactly what left a phone
            // sitting on a skeleton. It means nothing to any other host.
            return ask('/m/state.json').then(function (response) {
              if (response.status === 409) {
                // This session has no state key yet (a fresh pairing, or the browser cleared storage). One
                // retry, not a loop: a key the bridge keeps refusing is a fault to report, not to hammer.
                if (keys.retried) {
                  throw new Error('the bridge still has no page key for this session after registering one. '
                    + 'Reload once; if it happens again the session is stale - pair the phone again.');
                }
                keys.retried = true;
                return registerStateKey(keys.state).then(function () { return refresh(keys); });
              }
              if (response.status === 429) {
                // Busy is not broken. The bridge asked this phone to slow down; wait what it asked for and
                // try again rather than painting an error over a page that is about to work.
                var wait = parseInt(response.headers.get('Retry-After') || '2', 10);
                if (!isFinite(wait) || wait < 1) { wait = 2; }
                say('The bridge is busy; catching up in a moment.');
                return new Promise(function (resolve) { window.setTimeout(resolve, Math.min(30, wait) * 1000); })
                  .then(function () { return refresh(keys); });
              }
              if (response.status === 401) {
                // Not an error: this browser has no session yet. Say what to do instead of painting a failure
                // over a page that is waiting for the one-time link from the dashboard.
                throw new Error('this phone is not paired yet - open the pairing link the dashboard showed you');
              }
              if (response.status === 404) {
                throw new Error('the phone page is off on the bridge - turn it on in the dashboard under '
                  + 'Pairing & Access');
              }
              if (!response.ok) { throw new Error('the bridge answered ' + response.status); }
              // Read it as text first. A tunnel that intercepts the request answers 200 with its own HTML
              // page, and response.json() on that is a parse error with no story in it - the phone showed a
              // skeleton and nothing else. This says what happened instead.
              return response.text().then(function (text) {
                var envelope = null;
                try { envelope = JSON.parse(text); } catch (error) { envelope = null; }
                if (!envelope) {
                  throw new Error('this address answered with a web page instead of the bridge\'s data. '
                    + 'Open it once in this browser, tap through any warning it shows, then reload.');
                }
                return open(envelope, keys.state).then(draw);
              });
            });
          }

          function paintNotifyState() {
            var line = document.getElementById('notify-state');
            var button = document.getElementById('notify-on');
            if (!line || !button) { return; }
            if (!('Notification' in window) || !('PushManager' in window)) {
              line.textContent = 'This browser cannot show notifications.';
              button.style.display = 'none';
              return;
            }
            if (window.Notification.permission === 'granted') {
              line.textContent = 'On. This phone is told when a request is waiting, when the computer answers, and when a task finishes.';
              button.style.display = 'none';
            } else if (window.Notification.permission === 'denied') {
              line.textContent = 'Off, and this browser will not ask again. Turn notifications back on in the browser settings for this page.';
              button.style.display = 'none';
            } else {
              line.textContent = 'Off. Nothing is sent to this phone until you turn this on.';
              button.style.display = '';
            }
          }

          window.bridgeTurnOnNotifications = function () {
            var button = document.getElementById('notify-on');
            if (button) { button.disabled = true; }
            window.Notification.requestPermission().then(function (permission) {
              if (button) { button.disabled = false; }
              if (permission !== 'granted') { paintNotifyState(); return; }
              return ask('/m/push/key')
                .then(function (response) { return response.ok ? response.json() : null; })
                .then(function (answer) {
                  if (!answer || !answer.key) { return; }
                  var raw = window.atob(answer.key.replace(/-/g, '+').replace(/_/g, '/'));
                  var key = new Uint8Array(raw.length);
                  for (var i = 0; i < raw.length; i++) { key[i] = raw.charCodeAt(i); }
                  return navigator.serviceWorker.ready.then(function (registration) {
                    return registration.pushManager.subscribe({ userVisibleOnly: true, applicationServerKey: key });
                  }).then(function (subscription) {
                    var json = subscription.toJSON();
                    return ask('/m/push', {
                      method: 'POST',
                      headers: { 'Content-Type': 'application/json' },
                      credentials: 'same-origin',
                      body: JSON.stringify({ endpoint: json.endpoint, keys: json.keys })
                    });
                  });
                })
                .then(paintNotifyState);
            }).catch(function () { if (button) { button.disabled = false; } });
          };

          // What the handoff button will do, said on the button. A phone with a share sheet gets one tap;
          // everything else gets the clipboard. It runs after every draw, because the card it labels arrives
          // with the sealed payload - the version that ran once at load found nothing and labelled nothing.
          function labelHandoff() {
            var button = document.getElementById('copy-handoff');
            var hint = document.getElementById('handoff-hint');
            if (!button || !navigator.share) { return; }
            button.textContent = 'Send the line';
            if (hint) { hint.textContent = 'Send it to the agent you talk to - the share sheet has it.'; }
          }

          // The composer's second way out: the same text as a Telegram share link, built from what is in the
          // box. The bot's username is public - it is an address, not a secret - and the text is the owner's
          // own words. Nothing else travels in it.
          var TELEGRAM_BOT = 'instinct_telegram_bot';
          // A URL has a practical ceiling, and an Arabic character is six bytes once encoded: the limit is on
          // the encoded form, so the cut happens where the encoded text would overflow rather than at a
          // character count that means something else in another language.
          var TELEGRAM_URL_LIMIT = 3500;

          function telegramText(text) {
            // Code points, not code units: cutting an emoji in half leaves two replacement characters and a
            // message that reads as corruption.
            var points = Array.from(text);
            var kept = '';
            var encoded = '';
            for (var index = 0; index < points.length; index++) {
              var piece = encodeURIComponent(points[index]);
              if (encoded.length + piece.length > TELEGRAM_URL_LIMIT) {
                return { text: kept + '…', truncated: true };
              }
              encoded += piece;
              kept += points[index];
            }
            return { text: kept, truncated: false };
          }

          function updateTelegramLink() {
            var box = document.querySelector('#commands textarea[name="text"]');
            var link = document.getElementById('send-telegram');
            var note = document.getElementById('send-telegram-note');
            if (!box || !link) { return; }
            var text = box.value || '';
            if (!text.trim()) {
              link.hidden = true;
              link.setAttribute('href', '#');
              if (note) { note.textContent = ''; }
              return;
            }
            var fitted = telegramText(text);
            link.setAttribute('href', 'https://t.me/' + TELEGRAM_BOT + '?text=' + encodeURIComponent(fitted.text));
            link.hidden = false;
            if (note) {
              note.textContent = fitted.truncated
                ? 'Telegram takes the first ' + Array.from(fitted.text).length + ' characters; the queue keeps all of it.'
                : '';
            }
          }

          // Typing is the only thing that changes it, and the box is drawn and re-drawn, so this listens on
          // the document rather than on an element that may not exist yet.
          document.addEventListener('input', function (event) {
            if (event.target && event.target.name === 'text') { updateTelegramLink(); }
          });

          window.bridgeAfterDraw = function () {
            labelHandoff();
            updateTelegramLink();
          };

          document.addEventListener('click', function (event) {
            if (event.target && event.target.id === 'notify-on') { window.bridgeTurnOnNotifications(); }
            // The handoff line. Clipboard access needs a secure origin, which this page is on both doors
            // (https on the local network, loopback on the machine). When it is refused - a browser that
            // wants a different gesture - the line is still on screen to select by hand.
            if (event.target && event.target.id === 'copy-handoff') {
              var button = event.target;
              var line = button.getAttribute('data-line') || '';
              var hint = document.getElementById('handoff-hint');
              function copied() {
                button.textContent = 'Copied';
                if (hint) { hint.textContent = 'Paste it into the agent you want to connect.'; }
              }
              function manual() {
                button.textContent = 'Select the line above and copy it';
              }
              function copyIt() {
                if (navigator.clipboard && navigator.clipboard.writeText) {
                  navigator.clipboard.writeText(line).then(copied).catch(manual);
                } else { manual(); }
              }
              if (navigator.share) {
                navigator.share({ title: 'Instinct Bridge', text: line }).then(function () {
                  button.textContent = 'Sent';
                }).catch(function () { copyIt(); });
              } else {
                copyIt();
              }
            }
          });

          ready.then(function (keys) {
            return refresh(keys).then(function () {
              say('This browser holds a signing key. Approvals you give here are signed with it.');
              paintNotifyState();
            });
          }).catch(function (error) {
            // Never leave the skeleton in place without a sentence. Whatever went wrong, the phone shows it,
            // and the page keeps retrying on its own tick.
            var host = document.getElementById('app');
            var reason = String(error && error.message ? error.message : error);
            if (host && host.getAttribute('data-loading') === '1') {
              host.removeAttribute('data-loading');
              host.setAttribute('aria-busy', 'false');
              host.textContent = 'This page did not load: ' + reason;
            }
            say('Not loaded yet: ' + reason);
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

          // Being woken is opt-in and quiet: the page asks once, and a refusal is remembered for this
          // browser so nobody is asked again on every visit. A push carries no text - the worker says only
          // that something is waiting - so nothing about this machine passes through the push service.
          function offerNotifications(keys) {
            try {
              if (!('Notification' in window) || !('PushManager' in window)) { return; }
              if (window.localStorage.getItem('bridge.push.asked') === '1') { return; }
              window.localStorage.setItem('bridge.push.asked', '1');
              window.Notification.requestPermission().then(function (permission) {
                if (permission !== 'granted') { return; }
                return ask('/m/push/key')
                  .then(function (response) { return response.ok ? response.json() : null; })
                  .then(function (answer) {
                    if (!answer || !answer.key) { return; }
                    var raw = window.atob(answer.key.replace(/-/g, '+').replace(/_/g, '/'));
                    var applicationServerKey = new Uint8Array(raw.length);
                    for (var i = 0; i < raw.length; i++) { applicationServerKey[i] = raw.charCodeAt(i); }
                    return navigator.serviceWorker.ready.then(function (registration) {
                      return registration.pushManager.subscribe({
                        userVisibleOnly: true,
                        applicationServerKey: applicationServerKey
                      });
                    }).then(function (subscription) {
                      var json = subscription.toJSON();
                      return ask('/m/push', {
                        method: 'POST',
                        headers: { 'Content-Type': 'application/json' },
                        credentials: 'same-origin',
                        body: JSON.stringify({ endpoint: json.endpoint, keys: json.keys })
                      });
                    });
                  });
              }).catch(function () { /* a phone that refuses is a phone that polls */ });
            } catch (error) { /* notifications are a convenience, never a requirement */ }
          }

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

    /// <summary>The host of a public address, without the scheme or the path.</summary>
    private static string ShortHost(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return "";
        return Uri.TryCreate(url, UriKind.Absolute, out var parsed) ? parsed.Host : url;
    }

    /// <summary>A size a person can read on a phone, not a count of bytes.</summary>
    private static string HumanBytes(long bytes)
    {
        if (bytes < 1024) return bytes + " B";
        if (bytes < 1024L * 1024) return (bytes / 1024.0).ToString("0.#") + " KB";
        if (bytes < 1024L * 1024 * 1024) return (bytes / (1024.0 * 1024)).ToString("0.#") + " MB";
        return (bytes / (1024.0 * 1024 * 1024)).ToString("0.#") + " GB";
    }

    /// <summary>
    /// The page's stylesheet. In one place because the shell and the fragment it receives are rendered at
    /// different times: the shell is served, the fragment arrives encrypted.
    /// </summary>
    public const string Styles = Tokens + """
        *{box-sizing:border-box}
        html{-webkit-text-size-adjust:100%;background:var(--bg)}
        body{margin:0;background:var(--bg);color:var(--text);font:16px/1.5 -apple-system,BlinkMacSystemFont,"Segoe UI",system-ui,sans-serif;
        padding:0 0 calc(env(safe-area-inset-bottom) + 20px)}
        .wrap{max-width:640px;margin:0 auto;padding:0 14px}
        header.bar{position:sticky;top:0;z-index:5;display:flex;align-items:center;gap:11px;
        padding:calc(env(safe-area-inset-top) + 12px) 14px 12px;background:var(--bar);
        -webkit-backdrop-filter:blur(14px);backdrop-filter:blur(14px);border-bottom:1px solid var(--line)}
        header.bar img{width:34px;height:34px;border-radius:10px;flex:0 0 auto}
        .who{min-width:0;flex:1}
        .who b{display:block;font-size:16.5px;font-weight:600;white-space:nowrap;overflow:hidden;text-overflow:ellipsis}
        .who span{font-size:12.5px;color:var(--dim)}
        .badge{flex:0 0 auto;min-width:26px;height:26px;border-radius:999px;background:var(--warn);color:var(--ink);
        font-size:13px;font-weight:700;display:flex;align-items:center;justify-content:center;padding:0 8px}
        .tabs{position:sticky;top:var(--header-h, 73px);z-index:4;display:flex;gap:7px;overflow-x:auto;padding:9px 0 8px;margin:0 -14px;
        padding-left:14px;padding-right:14px;background:var(--bar2);border-bottom:1px solid var(--line);
        -webkit-backdrop-filter:blur(14px);backdrop-filter:blur(14px);scrollbar-width:none}
        .tabs::-webkit-scrollbar{display:none}
        .tabs a{flex:0 0 auto;text-decoration:none;color:var(--dim);font-size:12.5px;letter-spacing:.04em;
        text-transform:uppercase;border:1px solid var(--line);border-radius:999px;padding:5px 11px;background:var(--card)}
        .tabs a b{color:var(--ink);background:var(--warn);border-radius:999px;padding:0 6px;margin-left:4px;font-size:11px}
        .card{background:var(--card);border:1px solid var(--line);border-radius:var(--radius);padding:14px;margin:12px 0}
        .card:target{outline:2px solid var(--accent);outline-offset:2px}
        .card h2{display:flex;align-items:center;gap:8px;margin:0 0 10px;font-size:12px;font-weight:600;
        letter-spacing:.09em;text-transform:uppercase;color:var(--dim)}
        .count{background:var(--warn);color:var(--ink);border-radius:999px;padding:1px 8px;font-size:11px;letter-spacing:0}
        .kv{display:grid;grid-template-columns:auto 1fr;gap:7px 14px;margin:0;font-size:14px}
        .kv dt{color:var(--dim);white-space:nowrap}
        .kv dd{margin:0;overflow-wrap:anywhere}
        .kv dd.ok{color:var(--ok)}.kv dd.bad{color:var(--bad)}.kv dd.warn{color:var(--warn)}
        code{font:12.5px/1.4 ui-monospace,SFMono-Regular,Menlo,monospace;color:var(--code);overflow-wrap:anywhere}
        .task,.req{border-top:1px solid var(--line);padding-top:12px;margin-top:12px}
        .task:first-of-type,.req:first-of-type{border-top:0;padding-top:0;margin-top:0}
        .head{display:flex;align-items:center;gap:8px;flex-wrap:wrap}
        .name{font-size:15px;font-weight:600}
        .meta{color:var(--dim);font-size:12.5px}
        .pill{font-size:11.5px;font-weight:600;padding:2px 9px;border-radius:999px;background:var(--card2);color:var(--dim)}
        .pill.ok{background:var(--ok-tint);color:var(--ok)}
        .pill.warn{background:var(--warn-tint);color:var(--warn)}
        .pill.bad{background:var(--bad-tint);color:var(--bad)}
        ol.steps{list-style:none;margin:11px 0 0;padding:0 0 0 19px;position:relative;font-size:14px}
        ol.steps:before{content:"";position:absolute;left:5px;top:8px;bottom:8px;width:2px;background:var(--line)}
        ol.steps li{position:relative;padding:3px 0}
        ol.steps li:before{content:"";position:absolute;left:-18px;top:9px;width:8px;height:8px;border-radius:50%;background:var(--line)}
        ol.steps li.ok:before{background:var(--ok)}
        ol.steps li.warn:before{background:var(--warn);box-shadow:0 0 0 3px var(--warn-glow)}
        ol.steps li.bad:before{background:var(--bad)}
        /* A task's own progress: the bar is the glance, the counter is the fact. Named pbar because the
           page header is the element called "bar", and a progress rule on that name would shrink it to six
           pixels and hide the device name. */
        .pbar{height:6px;border-radius:999px;background:var(--card2);overflow:hidden;margin:10px 0 4px}
        .pbar>span{display:block;height:100%;border-radius:999px;background:var(--accent)}
        .pbar.done>span{background:var(--ok)}
        .pbar.failed>span{background:var(--bad)}
        .progress{font-size:12.5px;color:var(--dim);margin:0 0 2px}
        /* One line per instruction the owner sent from the phone: where it is, and how long it has been there. */
        .cmdline{display:flex;align-items:center;gap:8px;margin:6px 0 0;font-size:12.5px;color:var(--dim)}
        /* The handoff line is copied, not read: monospace, wraps anywhere, and keeps its own line break. */
        /* The Telegram line under the composer: a link styled as a second button, and quiet until there is
           text to send. */
        .sendline{display:flex;align-items:center;gap:10px;margin:10px 0 0;flex-wrap:wrap}
        .ghost{display:inline-block;padding:10px 14px;border:1px solid var(--line);border-radius:11px;
        color:var(--text);text-decoration:none;background:var(--card2);font-weight:600;font-size:14px}
        .ghost[hidden]{display:none}
        .waiting-count{color:var(--warn);font-size:13.5px;font-weight:600;margin:2px 0 10px}
        .handoff{font:13px/1.5 ui-monospace,SFMono-Regular,Menlo,monospace;background:var(--card2);
        border:1px solid var(--line);border-radius:10px;padding:10px;margin:10px 0;white-space:pre-wrap;
        word-break:break-all;direction:ltr;text-align:left}
        details.log{margin-top:11px}
        details.log summary{cursor:pointer;color:var(--dim);font-size:13px;list-style:none;min-height:32px;display:flex;align-items:center}
        details.log summary::-webkit-details-marker{display:none}
        details.log summary:before{content:"\25B8";margin-right:7px;color:var(--dim)}
        details.log[open] summary:before{content:"\25BE"}
        pre.log{margin:6px 0 0;padding:10px;background:var(--log);border:1px solid var(--line);border-radius:10px;
        font:12px/1.45 ui-monospace,SFMono-Regular,Menlo,monospace;color:var(--dim2);white-space:pre-wrap;
        overflow-wrap:anywhere;max-height:190px;overflow:auto}
        p.ask{font-size:16.5px;line-height:1.55;margin:0 0 6px}
        p.note{margin:0 0 4px;font-size:15px}
        .actions{display:flex;gap:10px;margin-top:11px}
        .actions button{flex:1}
        button{min-height:46px;padding:10px 16px;font:600 15.5px/1.2 inherit;border-radius:12px;
        border:1px solid var(--line);background:var(--card2);color:var(--text);font-family:inherit}
        button:active{transform:scale(.985)}
        button.ap[data-decision=approve]{background:var(--ok-bg);border-color:var(--ok-line);color:var(--approve-ink)}
        button.ap[data-decision=deny]{background:var(--bad-bg);border-color:var(--bad-line);color:var(--deny-ink)}
        button[disabled]{opacity:.55}
        /* What the keyboard is on. A phone rarely shows this, a laptop with a keyboard often does, and a page that
           hides it is a page somebody cannot use without a mouse. */
        a:focus-visible,button:focus-visible,input:focus-visible{outline:2px solid var(--accent);outline-offset:2px}
        form.noteform{display:flex;gap:8px;margin-top:10px}
        input{min-height:44px;font-size:16px;width:100%;padding:9px 11px;background:var(--field);color:var(--text);
        border:1px solid var(--line);border-radius:11px;font-family:inherit}
        form.noteform button{flex:0 0 auto;min-width:64px}
        .empty{color:var(--dim);font-size:14px;margin:2px 0}
        .hint{color:var(--dim);font-size:12.5px;margin:12px 2px 0}
        footer{color:var(--dim);font-size:12px;text-align:center;margin:22px 0 0;padding:0 14px}
        .skel{padding:16px}
        .skel span{display:block;height:14px;margin:10px 0;border-radius:7px;background:linear-gradient(90deg,var(--skel1),var(--skel2),var(--skel1));
        background-size:220% 100%}
        .skel span:nth-child(2){width:82%}.skel span:nth-child(3){width:64%}
        @media (prefers-reduced-motion:no-preference){
        .skel span{animation:sheen 1.6s ease-in-out infinite}
        .pill.warn{animation:breathe 2.4s ease-in-out infinite}}
        @keyframes sheen{0%{background-position:120% 0}100%{background-position:-40% 0}}
        @keyframes breathe{0%,100%{opacity:1}50%{opacity:.6}}
        @media (prefers-reduced-motion:reduce){*{animation:none!important;transition:none!important}}
        @media (max-width:400px){body{font-size:15.5px}.kv{grid-template-columns:1fr;gap:2px 0}
        .kv dt{margin-top:8px}.kv dd{margin-bottom:2px}}
        """;

    /// <summary>
    /// The page a phone opens: a shell with no data in it, and the script that fetches the data encrypted
    /// and puts it in. What is served here is the same bytes for every phone and every moment - the device
    /// name, the sessions, the waiting request and the owner's notes are all in the sealed payload, which
    /// the tunnel provider cannot read. A shell that carried the data would defeat the point of sealing it.
    /// </summary>
    private const string ShellHtml = """
        <!doctype html><html lang="en"><head><meta charset="utf-8">
        <meta name="viewport" content="width=device-width,initial-scale=1,viewport-fit=cover">
        <meta name="theme-color" content="#0e1114">
        <meta name="color-scheme" content="dark">
        <meta name="mobile-web-app-capable" content="yes">
        <meta name="apple-mobile-web-app-capable" content="yes">
        <meta name="apple-mobile-web-app-status-bar-style" content="black-translucent">
        <meta name="apple-mobile-web-app-title" content="Bridge">
        <link rel="manifest" href="/m/manifest.webmanifest">
        <link rel="icon" href="/m/icon-192.png" sizes="192x192" type="image/png">
        <link rel="apple-touch-icon" href="/m/icon-180.png">
        <title>Instinct Bridge</title><style>
        """ + Styles + """
        </style></head><body>
        <div id="app" data-loading="1" aria-busy="true">
        <div class="skel" aria-hidden="true"><span></span><span></span><span></span></div>
        </div>
        <!--watchdog-->
        <!--page-script-->
        </body></html>
        """;

    /// <summary>The shell a phone receives: the same bytes for every phone, with the watchdog spliced in.</summary>
    public static string Shell() => ShellHtml
        .Replace("<!--watchdog-->", InlineScript(ShellWatchdog), StringComparison.Ordinal)
        .Replace("<!--page-script-->", InlineScript(Script), StringComparison.Ordinal);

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
        var now = DateTimeOffset.UtcNow;
        var html = new StringBuilder();

        // The bar carries the device name, so it is part of the sealed fragment and not of the shell: the
        // shell is the same bytes for every phone at every moment.
        html.Append("<header class=\"bar\"><img src=\"").Append(Icon192Path)
            .Append("\" alt=\"\" width=\"34\" height=\"34\"><div class=\"who\"><b>").Append(H(view.DeviceName))
            .Append("</b><span>bridge ").Append(H(view.Version)).Append(" &middot; up ")
            .Append(H(uptime.ToString(@"d\d\ hh\h\ mm\m"))).Append("</span></div>");
        if (view.Waiting > 0) html.Append("<span class=\"badge\">").Append(view.Waiting).Append("</span>");
        html.Append("</header><main class=\"wrap\">");
        html.Append("<div class=\"hint\" id=\"key-state\">checking this browser for a signing key...</div>");

        // The sections this page actually rendered, so the bar below can only ever point at one of them. A
        // chip that leads nowhere is worse than no chip: it looks like a view that is empty rather than one
        // that is not there.
        var chips = new List<(string Id, string Label, string Count)>();
        var navAt = html.Length;

        // A public address is the one state a person must not have to go looking for. It sits above
        // everything else, names the host, and says when it closes by itself.
        //
        // It used to be nested inside the "something is waiting" branch, so a bridge that was open to the
        // internet with nothing pending showed no banner at all - the state that most needs saying was the
        // one state that could stay silent.
        if (view.TunnelUp)
        {
            chips.Add(("exposure", "public", ""));
            html.Append("<section class=\"card\" id=\"exposure\"><h2>Reachable from the internet</h2>")
                .Append("<p class=\"ask\">This bridge is public right now at <code>")
                .Append(H(ShortHost(view.TunnelUrl))).Append("</code>.</p>")
                .Append("<p class=\"hint\">");
            if (view.TunnelSince.Length > 0) html.Append("Open since ").Append(H(view.TunnelSince)).Append(". ");
            if (view.TunnelCloses.Length > 0) html.Append("It closes by itself at ").Append(H(view.TunnelCloses)).Append(".");
            else html.Append("It stays open until it is turned off on the machine.");
            html.Append("</p></section>");
        }

        // The thing that is waiting for an answer goes first: it is the only reason to open this page.
        if (view.Approvals.Count > 0)
        {
            chips.Add(("waiting", "waiting", view.Approvals.Count.ToString()));
            html.Append("<section class=\"card\" id=\"waiting\"><h2>Waiting for you <span class=\"count\">")
                .Append(view.Approvals.Count).Append("</span></h2>");
            foreach (var approval in view.Approvals)
            {
                html.Append("<div class=\"req\" data-request=\"\"><p class=\"ask\" dir=\"rtl\">")
                    .Append(H(PlainWhat(approval.Tool, approval.Target))).Append("</p><div class=\"meta\">#")
                    .Append(H(Short(approval.Id))).Append(" &middot; asked ").Append(H(approval.Age)).Append("</div>");
                if (!ConfirmationGate.PhoneAnswerable(approval.Tool))
                {
                    // The server refuses this one anyway; the page says so instead of offering a button
                    // that could only fail.
                    html.Append("<p class=\"meta\">This one is answered on the machine.</p></div>");
                    continue;
                }
                html.Append("<div class=\"actions\"><button data-id=\"").Append(H(approval.Id))
                    .Append("\" data-nonce=\"").Append(H(approval.Nonce))
                    .Append("\" data-decision=\"approve\" class=\"ap\">Approve</button>")
                    .Append("<button data-id=\"").Append(H(approval.Id))
                    .Append("\" data-nonce=\"").Append(H(approval.Nonce))
                    .Append("\" data-decision=\"deny\" class=\"ap\">Deny</button></div></div>");
            }
            html.Append("</section>");
        }

        if (view.Progress is { Count: > 0 })
        {
            chips.Add(("doing", "doing", ""));
            html.Append("<section class=\"card\" id=\"doing\"><h2>What it is doing</h2>");
            foreach (var task in view.Progress)
            {
                html.Append("<div class=\"task\"><div class=\"head\"><span class=\"pill ").Append(StateClass(task.State))
                    .Append("\">").Append(H(task.State)).Append("</span><code>").Append(H(task.Tool))
                    .Append("</code><span class=\"meta\">").Append(H(task.Age)).Append("</span></div>");
                if (task.Steps.Count > 0)
                {
                    // How far through it is, as a number and as a bar. A phone exists to answer "is it
                    // moving", and a list of steps answers that only if the owner counts them himself.
                    var finished = task.Steps.Count(step => step.State is "completed" or "failed");
                    var total = task.Steps.Count;
                    var percent = total == 0 ? 0 : (int)Math.Round(finished * 100.0 / total);
                    var barClass = task.State is "completed" ? "pbar done" : task.State is "failed" ? "pbar failed" : "pbar";
                    html.Append("<div class=\"").Append(barClass)
                        .Append("\" role=\"progressbar\" aria-valuenow=\"").Append(finished)
                        .Append("\" aria-valuemin=\"0\" aria-valuemax=\"").Append(total)
                        .Append("\" aria-label=\"step ").Append(finished).Append(" of ").Append(total)
                        .Append("\"><span style=\"width:").Append(percent).Append("%\"></span></div>")
                        .Append("<p class=\"progress\">").Append(finished).Append(" of ").Append(total)
                        .Append(total == 1 ? " step" : " steps").Append("</p>");
                    html.Append("<ol class=\"steps\">");
                    foreach (var step in task.Steps)
                    {
                        html.Append("<li class=\"").Append(StateClass(step.State)).Append("\">").Append(H(step.Name));
                        if (step.When.Length > 0) html.Append(" <span class=\"meta\">").Append(H(step.When)).Append("</span>");
                        html.Append("</li>");
                    }
                    html.Append("</ol>");
                }
                if (task.Log.Count > 0)
                {
                    // Folded away: a log is what a person opens when the one-line answer is not enough, and
                    // <details> is the whole mechanism - no script, nothing to allow, works on any phone.
                    html.Append("<details class=\"log\"><summary>last lines</summary><pre class=\"log\">");
                    foreach (var line in task.Log) html.Append(H(line)).Append("\n");
                    html.Append("</pre></details>");
                }
                html.Append("</div>");
            }
            html.Append("</section>");
        }

        // The handoff: one line, one paste. He asked for this because the four-step version - open the
        // dashboard, create a code, copy the code, copy the address - left a code that expired before it was
        // used. Only shown when there is a live code and the page is not being read through the tunnel.
        if (view.SetupLine.Length > 0)
        {
            chips.Add(("handoff", "pair", ""));
            html.Append("<section class=\"card\" id=\"handoff\"><h2>Hand this to your agent</h2>")
                .Append("<p class=\"hint\">Paste this to the agent you want to connect. It reads the document "
                    + "and pairs with the code, once.</p>")
                .Append("<pre class=\"handoff\" id=\"handoff-line\">").Append(H(view.SetupLine)).Append("</pre>")
                .Append("<button id=\"copy-handoff\" data-line=\"").Append(H(view.SetupLine))
                .Append("\" type=\"button\">Copy the line</button>")
                // The one-step version: on a phone the browser can hand the line to the share sheet, and the
                // share sheet has the chat with the agent in it. That is one tap and no clipboard. The label
                // is set by the page's own script, which is the only place that knows whether share exists.
                .Append("<p class=\"hint\" id=\"handoff-hint\">Copy it, then paste it into the agent you want "
                    + "to connect.</p></section>");
        }

        // The composer. This is what makes the phone a place work starts from rather than a window: the
        // owner types what he wants, the agent on this machine picks it up with the ordinary tools under the
        // ordinary gate, and the answer comes back here. The bridge itself never reads this text as an order.
        chips.Add(("commands", "ask", ""));
        html.Append("<section class=\"card\" id=\"commands\"><h2>Ask the computer</h2>");
        html.Append("<form method=\"post\" action=\"").Append(Path).Append("/command\" class=\"noteform\">")
            .Append("<textarea name=\"text\" rows=\"3\" maxlength=\"").Append(Bridge.Core.Security.MobileCommandStore.MaxText.ToString())
            .Append("\" placeholder=\"what should the computer do?\" required></textarea>")
            .Append("<button type=\"submit\">Send</button></form>");
        // The second way out: the same text, straight to the agent's own chat, in the app that reaches it in
        // a second instead of waiting for someone to poll a queue. It is a link, not a form: the phone opens
        // it in the Telegram app and the text lands in the message box, ready to send.
        html.Append("<p class=\"sendline\"><a id=\"send-telegram\" class=\"ghost\" href=\"#\" hidden "
            + "rel=\"noopener\" target=\"_blank\">Send it on Telegram</a>"
            + "<span class=\"meta\" id=\"send-telegram-note\"></span></p>");
        html.Append("<p class=\"hint\">It waits for the agent on the machine to pick it up. Anything that writes, "
            + "deletes or changes a setting still waits for your approval here.</p>");
        // A queue file that could not be read is said out loud, on the card the owner is already reading. The
        // old behaviour was an empty list, which is the one answer that looks exactly like "nothing waiting".
        if (view.QueueProblem.Length > 0)
            html.Append("<p class=\"hint\" id=\"queue-problem\">The command queue had a problem: ")
                .Append(H(view.QueueProblem)).Append("</p>");
        if (view.Commands is { Count: > 0 })
        {
            // How many are still unanswered, said once at the top: a list of commands with their own lines is
            // readable, but "is anything of mine still waiting" is a question a count answers at a glance.
            var pending = view.Commands.Count(c => c.State is Bridge.Core.Security.MobileCommandStore.Pending
                or Bridge.Core.Security.MobileCommandStore.Claimed);
            if (pending > 0)
            {
                html.Append("<p class=\"waiting-count\" id=\"waiting-count\">").Append(pending)
                    .Append(pending == 1 ? " instruction is still waiting for the agent" : " instructions are still waiting for the agent")
                    .Append("</p>");
            }
            foreach (var command in view.Commands)
            {
                html.Append("<div class=\"req\"><p class=\"ask\" dir=\"auto\">").Append(H(command.Text)).Append("</p>");
                // One line, the same shape as a task's: what it is doing and how long it has been doing it.
                // "waiting for the agent" alone does not say whether that is ten seconds or ten minutes, and
                // that difference is the whole question when the owner is away from the machine.
                var progress = CommandProgress(command, now);
                html.Append("<div class=\"cmdline\"><span class=\"pill ").Append(progress.Tone).Append("\">")
                    .Append(H(progress.Word)).Append("</span><span class=\"meta\">").Append(H(progress.Timing))
                    .Append("</span></div>");
                if (!string.IsNullOrWhiteSpace(command.Result))
                    html.Append("<p class=\"ask\" dir=\"auto\">").Append(H(command.Result)).Append("</p>");
                html.Append("</div>");
            }
        }
        html.Append("</section>");

        if (view.SavedTasks is { Count: > 0 })
        {
            html.Append("<section class=\"card\"><h2>Start something</h2>");
            foreach (var saved in view.SavedTasks)
            {
                html.Append("<div class=\"task\"><div class=\"head\"><b class=\"name\">").Append(H(saved.Name))
                    .Append("</b><code>").Append(H(saved.Tool)).Append("</code></div>")
                    .Append("<form method=\"post\" action=\"").Append(Path).Append("/start\" class=\"noteform\">")
                    .Append("<input type=\"hidden\" name=\"saved\" value=\"").Append(H(saved.Id)).Append("\">")
                    .Append("<button type=\"submit\">Start</button></form></div>");
            }
            html.Append("</section>");
        }

        chips.Add(("state", "state", ""));
        html.Append("<section class=\"card\" id=\"state\"><h2>State</h2><dl class=\"kv\">");
        Row(html, "listening on", view.ListeningOn);
        Row(html, "profile", view.Profile);
        Row(html, "tools", view.ToolsTotal.ToString());
        Row(html, "tunnel", view.TunnelUp ? "up" : "down", view.TunnelUp ? "ok" : "bad");
        if (view.TunnelUp && view.TunnelUrl.Length > 0)
            html.Append("<dt>public url</dt><dd><code>").Append(H(view.TunnelUrl)).Append("</code></dd>");
        Row(html, "omnilink", view.OmniLine, view.OmniLine.StartsWith("running", StringComparison.Ordinal) ? "ok" : "warn");
        if (view.BrowserLine.Length > 0)
            Row(html, "browser", view.BrowserLine, view.BrowserLine.StartsWith("connected", StringComparison.Ordinal) ? "ok" : "warn");
        Row(html, "last action", view.LastAudit);
        Row(html, "waiting for you", view.Waiting == 0 ? "nothing" : view.Waiting + " request(s)", view.Waiting == 0 ? "" : "warn");
        html.Append("</dl></section>");

        // The two switches, and the groups that are off. Read-only on purpose: the phone is where he checks,
        // the machine is where he changes. A tap that turns off the confirmation gate would be a write path from
        // a device that can be lost, and it is the one switch whose whole value is that it cannot be turned off
        // by accident.
        chips.Add(("guarded", "guarded", ""));
        html.Append("<section class=\"card\" id=\"guarded\"><h2>What is guarded</h2><dl class=\"kv\">");
        Row(html, "confirmations", view.ConfirmationsLine,
            view.ConfirmationsLine.StartsWith("on", StringComparison.Ordinal) ? "ok" : "bad");
        Row(html, "administrator tools", view.ElevationLine,
            view.ElevationLine.StartsWith("allowed", StringComparison.Ordinal) ? "ok" : "warn");
        var groupsOff = view.GroupsOff ?? Array.Empty<string>();
        Row(html, "tool groups off", groupsOff.Count == 0 ? "none" : string.Join(", ", groupsOff),
            groupsOff.Count == 0 ? "ok" : "warn");
        html.Append("</dl><p class=\"empty\">Change these on the machine: the dashboard's Permissions tab.</p></section>");

        if (view.Grants is { Count: > 0 })
        {
            html.Append("<section class=\"card\"><h2>Already answered</h2>");
            html.Append("<p class=\"empty\">These will not ask you again until they run out.</p>");
            foreach (var grant in view.Grants)
                html.Append("<div class=\"task\"><div class=\"head\"><b class=\"name\">").Append(H(grant.Tool))
                    .Append("</b><span class=\"meta\">").Append(H(grant.Expires)).Append("</span></div><div class=\"meta\">")
                    .Append(H(grant.Target)).Append("</div></div>");
            html.Append("</section>");
        }

        if (view.Conversation is { Count: > 0 })
        {
            chips.Add(("chat", "chat", ""));
            html.Append("<section class=\"card\" id=\"chat\"><h2>Conversation</h2>");
            foreach (var line in view.Conversation)
                html.Append("<div class=\"req\"><p class=\"ask\" dir=\"auto\">").Append(H(line.Text))
                    .Append("</p><div class=\"meta\">").Append(H(line.Author)).Append(" &middot; ")
                    .Append(H(line.When)).Append("</div></div>");
            html.Append("</section>");
        }

        if (view.Notes.Count > 0)
        {
            html.Append("<section class=\"card\"><h2>Your notes</h2>");
            foreach (var note in view.Notes)
            {
                html.Append("<div class=\"req\"><p class=\"note\">").Append(H(note.Text)).Append("</p><div class=\"meta\">")
                    .Append(note.TaskId.Length == 0 ? "for any session" : "for " + H(Short(note.TaskId)))
                    .Append(" &middot; ").Append(H(note.CreatedAt.ToLocalTime().ToString("HH:mm"))).Append("</div></div>");
            }
            html.Append("</section>");
        }

        chips.Add(("sessions", "sessions", ""));
        html.Append("<section class=\"card\" id=\"sessions\"><h2>Sessions</h2>");
        if (view.Sessions.Count == 0) html.Append("<p class=\"empty\">Nothing is running right now.</p>");
        foreach (var session in view.Sessions)
        {
            html.Append("<div class=\"task\"><div class=\"head\"><span class=\"pill ").Append(StateClass(session.State))
                .Append("\">").Append(H(session.State)).Append("</span><code>").Append(H(session.Tool))
                .Append("</code><span class=\"meta\">").Append(H(session.Age)).Append("</span></div>");
            if (session.Note.Length > 0) html.Append("<div class=\"meta\">").Append(H(session.Note)).Append("</div>");
            html.Append("<div class=\"meta\">#").Append(H(Short(session.Id))).Append("</div>");
            // A plain form: no script, so this works on any phone browser with nothing to allow.
            html.Append("<form method=\"post\" action=\"").Append(Path).Append("/note\" class=\"noteform\">")
                .Append("<input type=\"hidden\" name=\"task\" value=\"").Append(H(session.Id)).Append("\">")
                .Append("<input name=\"text\" maxlength=\"500\" placeholder=\"a line for this session\" autocomplete=\"off\">")
                .Append("<button type=\"submit\">Send</button></form>");
            // Steering: the same 500 characters, two more verbs. A stop is a form of its own so it is one
            // tap and cannot be typed into by accident, and a redirect is a note that changes the next step.
            html.Append("<form method=\"post\" action=\"").Append(Path).Append("/steer\" class=\"noteform\">")
                .Append("<input type=\"hidden\" name=\"task\" value=\"").Append(H(session.Id)).Append("\">")
                .Append("<input name=\"text\" maxlength=\"500\" placeholder=\"redirect the next step\" autocomplete=\"off\">")
                .Append("<button type=\"submit\" name=\"action\" value=\"").Append(MobileSteerStore.Redirect)
                .Append("\">Redirect</button>")
                .Append("<button type=\"submit\" name=\"action\" value=\"").Append(MobileSteerStore.Stop)
                .Append("\" formnovalidate>Stop</button></form></div>");
        }
        html.Append("</section>");

        html.Append("<section class=\"card\"><h2>Devices</h2>");
        if (view.Devices.Count == 0) html.Append("<p class=\"empty\">No device has connected yet.</p>");
        foreach (var device in view.Devices)
        {
            html.Append("<div class=\"task\"><div class=\"head\"><b class=\"name\">").Append(H(device.Kind))
                .Append("</b><span class=\"meta\">").Append(H(device.When)).Append("</span></div><div class=\"meta\">")
                .Append(H(device.Remote)).Append("</div></div>");
        }
        html.Append("</section>");

        // What the service worker needs to name the case without reading the page's prose. It is inside the
        // sealed payload, so it is no more readable in transit than the rest of this page.
        var answers = (view.Commands ?? Array.Empty<Bridge.Core.Security.MobileCommand>())
            .Count(c => c.State is Bridge.Core.Security.MobileCommandStore.Done or Bridge.Core.Security.MobileCommandStore.Failed);
        html.Append("<div id=\"hint\" data-approval=\"").Append(view.Approvals.Count)
            .Append("\" data-answer=\"").Append(answers).Append("\" hidden></div>");

        // Files from the phone go to the inbox the owner already opens. One file, a name the inbox policy
        // checks, nothing overwritten, and the newest few listed back so he can see it landed.
        chips.Add(("files", "files", ""));
        html.Append("<section class=\"card\" id=\"files\"><h2>Send a file to the computer</h2>")
            .Append("<form method=\"post\" action=\"").Append(Path).Append("/upload\" enctype=\"multipart/form-data\" class=\"noteform\">")
            .Append("<input type=\"file\" name=\"file\" required>")
            .Append("<button type=\"submit\">Send</button></form>")
            .Append("<p class=\"hint\">It lands in the inbox on the machine. It is not opened or run.</p>");
        if (view.Files is { Count: > 0 })
        {
            html.Append("<dl class=\"kv\">");
            foreach (var file in view.Files)
            {
                html.Append("<dt>").Append(H(file.Name)).Append("</dt><dd>")
                    .Append(H(HumanBytes(file.Bytes))).Append(" · ").Append(H(Ago(file.When, DateTimeOffset.UtcNow)))
                    .Append("</dd>");
            }
            html.Append("</dl>");
        }
        html.Append("</section>");

        // Turning the phone's notifications on is a press, not something that happens to a person on their
        // first visit. A refusal is remembered, and the button says what state it is in.
        html.Append("<section class=\"card\" id=\"notifications\"><h2>Notifications</h2>")
            .Append("<p class=\"hint\" id=\"notify-state\">Checking this browser...</p>")
            .Append("<button type=\"button\" id=\"notify-on\">Turn on notifications</button>")
            .Append("<p class=\"hint\">On an iPhone, add this page to the Home Screen first: iOS only allows "
                + "notifications for an installed web app.</p></section>");

        chips.Add(("actions", "actions", ""));
        html.Append("<section class=\"card\" id=\"actions\"><h2>Last actions</h2>");
        if (view.Actions.Count == 0) html.Append("<p class=\"empty\">Nothing has happened yet.</p>");
        foreach (var action in view.Actions)
        {
            html.Append("<div class=\"task\"><div class=\"head\"><span class=\"meta\">").Append(H(action.When))
                .Append("</span><b class=\"name\">").Append(H(action.Actor)).Append("</b></div><div>")
                .Append(H(action.Action));
            if (action.Tool.Length > 0) html.Append(" <code>").Append(H(action.Tool)).Append("</code>");
            // A journal detail names the target of a call - a path or a command line - so it is the one
            // field that is dropped rather than shortened on the tunnel hop.
            html.Append("</div><div class=\"meta\">").Append(H(action.Decision))
                .Append(action.Detail.Length == 0 ? "" : " " + H(action.Detail)).Append("</div></div>");
        }
        html.Append("</section>");

        // The dashboard has tabs. A phone gets the same thing as a bar that stays at the top while the page
        // scrolls, because sixteen cards in one column is a page where the owner scrolls past the thing he
        // opened it for. Only sections that rendered get a chip, and the waiting count rides on its own chip
        // so it is visible from anywhere on the page.
        if (chips.Count > 1)
        {
            var bar = new StringBuilder("<nav class=\"tabs\" aria-label=\"sections\">");
            foreach (var chip in chips)
            {
                bar.Append("<a href=\"#").Append(chip.Id).Append("\">").Append(H(chip.Label));
                if (chip.Count.Length > 0) bar.Append(" <b>").Append(H(chip.Count)).Append("</b>");
                bar.Append("</a>");
            }
            bar.Append("</nav>");
            html.Insert(navAt, bar.ToString());
        }

        html.Append("</main>");
        html.Append("<footer>read and answer &middot; refreshed every 5 seconds</footer>");
        return html.ToString();
    }

    /// <summary>
    /// The class a state word gets. One function, because the same four states are printed for a task, a
    /// step and a session, and a page that colours "running" green in one place and amber in another reads
    /// as two different facts.
    /// </summary>
    private static string StateClass(string state) => state switch
    {
        "running" or "queued" or "pending" => "warn",
        "failed" or "cancelled" or "timed_out" => "bad",
        "done" or "completed" or "succeeded" or "ok" => "ok",
        _ => ""
    };

    private static void Row(StringBuilder html, string key, string value, string css = "")
    {
        html.Append("<dt>").Append(H(key)).Append("</dt><dd class=\"").Append(css).Append("\">")
            .Append(H(value)).Append("</dd>");
    }
}
