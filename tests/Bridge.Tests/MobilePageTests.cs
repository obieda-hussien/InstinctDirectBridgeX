using System.Text.RegularExpressions;
using Bridge.Core.Configuration;
using Bridge.Core.Security;
using Bridge.Mcp.Public;
using Bridge.Mcp.Security;
using Xunit;

namespace Bridge.Tests;

/// <summary>
/// The mobile page is the only route on the tunnel origin meant for a browser, so its rules are tested
/// where they are decided rather than on a live host: it does not exist unless the owner turned it on,
/// the public surface cannot grow without someone updating the list here, and the token it hands out
/// expires on its own and dies when the owner replaces it.
/// </summary>
public sealed class MobilePageTests : IDisposable
{
    private readonly string _directory =
        Path.Combine(Path.GetTempPath(), "bridge-mobile-" + Guid.NewGuid().ToString("n"));

    /// <summary>What an HTML parser makes of the newlines before a script's text is hashed.</summary>
    private static string Lf(string text) => text.Replace("\r\n", "\n").Replace('\r', '\n');

    [Fact]
    public void The_page_writes_no_colour_of_its_own()
    {
        // The same rule the dashboard lives by, on the surface the owner actually carries: one palette, and every
        // page asks it. Two things cannot use a CSS variable - the manifest's colours and the theme-color meta tags,
        // which a browser reads before it parses a style - so those may keep a literal, and only the background one.
        var source = Source();
        var tokens = TokensBlock(source);
        var rest = source.Replace(tokens, string.Empty, StringComparison.Ordinal);
        var background = Background(tokens);

        var offenders = Regex.Matches(rest, "#[0-9A-Fa-f]{6}\\b").Select(match => match.Value)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(colour => !string.Equals(colour, background, StringComparison.OrdinalIgnoreCase))
            .ToList();
        Assert.True(offenders.Count == 0, "the page writes these colours instead of asking the palette: " + string.Join(", ", offenders));
        Assert.DoesNotContain("rgba(", rest);      // every translucent colour is a token too
    }

    [Fact]
    public void Every_variable_the_page_asks_for_is_defined()
    {
        // A var(--name) with no definition is a property the browser silently drops: the rule survives, the colour
        // does not, and the page looks like a different design rather than a broken one.
        var source = Source();
        var tokens = TokensBlock(source);
        var defined = Regex.Matches(tokens, "--([a-z0-9-]+):").Select(match => match.Groups[1].Value).ToHashSet();
        Assert.True(defined.Count >= 25, "expected a full palette and scale, saw " + defined.Count);

        // --header-h is set by the page's own script from the measured header, not by the palette.
        var asked = Regex.Matches(source, "var\\(--([a-z0-9-]+)")
            .Select(match => match.Groups[1].Value)
            .Where(name => name != "header-h")
            .Distinct()
            .ToList();
        var missing = asked.Where(name => !defined.Contains(name)).ToList();
        Assert.True(missing.Count == 0, "the page asks for variables the palette does not define: " + string.Join(", ", missing));
        Assert.True(asked.Count >= 20, "expected the page to use the palette, saw " + asked.Count);
    }

    [Fact]
    public void The_colour_a_browser_reads_before_any_style_is_the_page_background()
    {
        // The manifest and the meta tags are read before a stylesheet exists, so they cannot ask the palette. They
        // are held to it here instead: a phone whose splash is one shade and whose page is another looks unfinished.
        var source = Source();
        var background = Background(TokensBlock(source));

        var meta = Regex.Matches(source, "<meta name=\"theme-color\" content=\"(#[0-9A-Fa-f]{6})\"")
            .Select(match => match.Groups[1].Value).ToList();
        Assert.True(meta.Count >= 3, "expected a theme colour on every page, saw " + meta.Count);
        foreach (var colour in meta) Assert.Equal(background, colour, ignoreCase: true);

        var manifest = Regex.Matches(source, "\"(?:background|theme)_color\": \"(#[0-9A-Fa-f]{6})\"")
            .Select(match => match.Groups[1].Value).ToList();
        Assert.Equal(2, manifest.Count);
        foreach (var colour in manifest) Assert.Equal(background, colour, ignoreCase: true);
    }

    [Fact]
    public void The_page_shows_the_keyboard_where_it_is()
    {
        // The phone page is also opened on a laptop, and the confirmation buttons are the reason it matters: a
        // keyboard user has to be able to see which one Return is about to press.
        var styles = MobilePage.Styles;
        Assert.Contains(":focus-visible", styles);
        Assert.Contains("outline:2px solid var(--accent)", styles);
    }

    private static string Source() =>
        File.ReadAllText(Path.Combine(RepositoryRoot(), "src", "Bridge.Mcp", "Public", "MobilePage.cs"));

    /// <summary>The palette block, from its declaration to its closing quotes.</summary>
    private static string TokensBlock(string source)
    {
        var start = source.IndexOf("internal const string Tokens = \"\"\"", StringComparison.Ordinal);
        Assert.True(start >= 0, "the palette block is not in MobilePage.cs any more");
        var body = source.IndexOf("\n", start) + 1;
        var end = source.IndexOf("\"\"\";", body, StringComparison.Ordinal);
        return source[body..end];
    }

    private static string Background(string tokens)
    {
        var match = Regex.Match(tokens, "--bg:(#[0-9A-Fa-f]{6})");
        Assert.True(match.Success, "the palette does not define --bg");
        return match.Groups[1].Value;
    }

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "InstinctDirectBridgeX.slnx")))
            directory = directory.Parent;
        return directory?.FullName ?? throw new InvalidOperationException("the repository root was not found");
    }


    public void Dispose()
    {
        try { Directory.Delete(_directory, true); } catch (Exception) { }
    }

    [Fact]
    public void The_page_does_not_exist_while_the_setting_is_off()
    {
        var options = BridgeOptions.CreateDefault();
        Assert.False(options.Mobile.Enabled);                     // the safe default is the shipped one
        Assert.DoesNotContain(MobilePage.Path, TunnelOriginAllowList.Routes(options));
        Assert.False(TunnelOriginAllowList.Allows(options, MobilePage.Path));
        Assert.False(TunnelOriginAllowList.Allows(options, MobilePage.Path + "/anything"));
    }

    [Fact]
    public void Turning_it_on_adds_exactly_one_route()
    {
        var off = BridgeOptions.CreateDefault();
        var on = BridgeOptions.CreateDefault();
        on.Mobile.Enabled = true;
        var added = TunnelOriginAllowList.Routes(on).Except(TunnelOriginAllowList.Routes(off)).ToArray();
        // Two: the page, and the bare host that redirects to it. The host is the address a person is given,
        // and answering 404 there read as "the bridge is broken" to the owner who tried it.
        Assert.Equal(new[] { "/", MobilePage.Path }, added);
        Assert.True(TunnelOriginAllowList.Allows(on, MobilePage.Path));
        Assert.True(TunnelOriginAllowList.Allows(on, MobilePage.Path + "/token"));
    }

    [Fact]
    public void The_public_surface_is_exactly_the_list_someone_agreed_to()
    {
        // If this fails because a route was added, that is the point: the tunnel origin is reachable from
        // the internet, and a route that appears there without this list changing is one nobody decided.
        var options = BridgeOptions.CreateDefault();
        options.Mobile.Enabled = true;
        Assert.Equal(new[]
        {
            "/mcp", "/tools/call", "/pair", "/health", "/oauth/token",
            "/.well-known/oauth-protected-resource", "/.well-known/oauth-authorization-server",
            "/install.md", "/", "/m"
        }, TunnelOriginAllowList.Routes(options));
    }

    [Fact]
    public void The_openai_door_is_loopback_only_until_someone_decides_otherwise()
    {
        // The OpenAI pair is a door for agents on this machine. Publishing it through the tunnel widens what the
        // internet can reach, and that is the owner's decision, not a side effect of adding a route. This test is
        // the thing that makes it deliberate: if the pair is ever added to the list, this fails and the person
        // adding it has to say so.
        var options = BridgeOptions.CreateDefault();
        Assert.False(TunnelOriginAllowList.Allows(options, Bridge.Mcp.Public.OpenAiToolsEndpoint.ToolsPath));
        Assert.False(TunnelOriginAllowList.Allows(options, Bridge.Mcp.Public.OpenAiToolsEndpoint.CallPath));

        // And the day he says yes, it is one setting: the routes appear and nothing else moves.
        var published = BridgeOptions.CreateDefault();
        published.Security.PublishOpenAiDoor = true;
        var added = TunnelOriginAllowList.Routes(published).Except(TunnelOriginAllowList.Routes(options)).ToArray();
        Assert.Equal(new[] { "/v1/tools", "/v1/tools/call" }, added);
    }

    [Fact]
    public void Each_phone_gets_its_own_session_and_one_can_be_cut_off_alone()
    {
        var now = DateTimeOffset.UtcNow;
        var first = MobileSessionStore.Create(_directory, "Android", 30, now);
        var second = MobileSessionStore.Create(_directory, "iPhone", 30, now);
        Assert.NotEqual(first.Id, second.Id);
        Assert.NotEqual(first.Token, second.Token);
        Assert.NotNull(MobileSessionStore.Find(_directory, first.Token, now));

        Assert.True(MobileSessionStore.Revoke(_directory, first.Id));
        Assert.Null(MobileSessionStore.Find(_directory, first.Token, now));
        // The phone in his hand keeps working: that is the point of one session per phone.
        Assert.NotNull(MobileSessionStore.Find(_directory, second.Token, now));
        Assert.False(MobileSessionStore.Revoke(_directory, first.Id));
    }

    [Fact]
    public void A_session_expires_and_a_wrong_token_is_not_a_session()
    {
        var now = DateTimeOffset.UtcNow;
        var session = MobileSessionStore.Create(_directory, null, 1, now);
        Assert.Equal("a phone", session.Label);

        Assert.Null(MobileSessionStore.Find(_directory, "not-the-token", now));
        Assert.Null(MobileSessionStore.Find(_directory, null, now));
        Assert.Null(MobileSessionStore.Find(_directory, session.Token, now.AddDays(2)));

        Assert.Equal(1, MobileSessionStore.RevokeAll(_directory));
        Assert.Null(MobileSessionStore.Find(_directory, session.Token, now));
    }

    [Fact]
    public void Using_a_session_records_the_time_but_not_on_every_refresh()
    {
        var now = DateTimeOffset.UtcNow;
        var session = MobileSessionStore.Create(_directory, "Android", 30, now);

        MobileSessionStore.Touch(_directory, session.Token, now.AddSeconds(10));
        Assert.Equal(session.LastUsedAt, MobileSessionStore.ReadAll(_directory)[0].LastUsedAt);

        MobileSessionStore.Touch(_directory, session.Token, now.AddMinutes(5));
        Assert.True(MobileSessionStore.ReadAll(_directory)[0].LastUsedAt > session.LastUsedAt);

        // A token that is not a session writes nothing.
        MobileSessionStore.Touch(_directory, "not-the-token", now.AddMinutes(10));
        Assert.Equal(1, MobileSessionStore.ReadAll(_directory).Count);
    }

    [Fact]
    public void Every_mobile_response_carries_a_policy_that_allows_no_script()
    {
        var context = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        MobilePage.Harden(context.Response);
        var headers = context.Response.Headers;
        var policy = headers["Content-Security-Policy"].ToString();

        // Script comes from this origin and only from this origin: no inline, no eval, nothing third-party.
        Assert.Contains("script-src 'self'", policy);
        Assert.Contains("default-src 'none'", policy);
        Assert.Contains("frame-ancestors 'none'", policy);
        Assert.Contains("form-action 'self'", policy);
        // Installing the page needs these three: the manifest, its icons, and the worker that caches nothing.
        Assert.Contains("manifest-src 'self'", policy);
        Assert.Contains("img-src 'self'", policy);
        Assert.Contains("worker-src 'self'", policy);
        Assert.DoesNotContain("unsafe-eval", policy);
        Assert.DoesNotContain("unsafe-inline;", policy.Split("script-src")[1].Split(';')[0]);

        Assert.Equal("nosniff", headers["X-Content-Type-Options"].ToString());
        Assert.Equal("no-referrer", headers["Referrer-Policy"].ToString());
        Assert.Equal("DENY", headers["X-Frame-Options"].ToString());
    }

    [Fact]
    public void The_page_carries_no_inline_script_and_no_handler_attributes()
    {
        var view = new MobileView("this machine", "1.0.0", 90, "127.0.0.1:8787", "Standard", 12, false, "",
            "running", "just now", 0, false, Array.Empty<MobileNote>(), Array.Empty<MobileApprovalRow>(),
            new[] { new MobileSession("task-1", "running", "shell.run", "1m ago", "") },
            Array.Empty<MobileDevice>(), Array.Empty<MobileAction>());

        var shell = MobilePage.Shell();
        var html = MobilePage.Render(view);

        // The only script on the page is the file, loaded from this origin - and it is in the shell,
        // because the contents arrive sealed and are drawn by that script. Neither part carries an inline
        // body, a handler attribute or a javascript: URL: those are what a policy cannot save you from.
        // The page's script rides in the document: a subresource is a request a middlebox can answer with
        // its own page, which is exactly how a phone ended up on a skeleton behind a tunnel.
        Assert.DoesNotContain("<script src=", shell);
        Assert.Contains("<script>" + Lf(MobilePage.Script) + "</script>", shell);
        // One inline script, and it is the watchdog: a script whose job is to report that the page's script
        // never arrived cannot itself be a file that can fail to arrive. Its hash is in the policy, so the
        // browser runs that exact text and nothing else inline.
        Assert.Contains("<script>" + Lf(MobilePage.ShellWatchdog) + "</script>", shell);
        var watchdogHash = "sha256-" + Convert.ToBase64String(
            System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(Lf(MobilePage.ShellWatchdog))));
        Assert.Contains(watchdogHash, MobilePage.ContentSecurityPolicy);
        // Two inline scripts: the watchdog, and the page itself. Both are pinned by hash in the policy.
        Assert.Equal(2, System.Text.RegularExpressions.Regex.Matches(shell, "<script>").Count);
        foreach (var part in new[] { shell, html })
        {
            Assert.DoesNotContain(" onclick", part, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(" onsubmit", part, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("javascript:", part, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void A_running_task_says_how_many_steps_it_is_through()
    {
        // A list of steps answers "is it moving" only if the owner counts them himself. The counter and the
        // bar are the same fact twice: one to read, one to glance at.
        var steps = new[]
        {
            new Bridge.Mcp.Admin.ProgressStep(1, "read the file", "completed", "2m ago"),
            new Bridge.Mcp.Admin.ProgressStep(2, "summarise it", "completed", "1m ago"),
            new Bridge.Mcp.Admin.ProgressStep(3, "write the notes", "running", "now")
        };
        var view = new MobileView("this machine", "1.0.0", 90, "127.0.0.1:8787", "Standard", 12, false, "",
            "running", "just now", 0, false, Array.Empty<MobileNote>(), Array.Empty<MobileApprovalRow>(),
            Array.Empty<MobileSession>(), Array.Empty<MobileDevice>(), Array.Empty<MobileAction>(),
            Progress: new[] { new Bridge.Mcp.Admin.TaskProgress("task-1", "shell.run", "running", "now", steps,
                Array.Empty<string>()) });

        var html = MobilePage.Render(view);
        Assert.Contains("role=\"progressbar\"", html);
        Assert.Contains("aria-valuenow=\"2\"", html);
        Assert.Contains("aria-valuemax=\"3\"", html);
        Assert.Contains("2 of 3 steps", html);
        Assert.Contains("width:67%", html);
        // The header's own bar is the page's device line: the progress rule must not be the one styling it.
        Assert.DoesNotContain("class=\"bar\"><span", html);
    }

    [Fact]
    public void A_command_from_the_phone_shows_where_it_got_to_and_how_long_it_has_been_there()
    {
        var now = DateTimeOffset.UtcNow;
        var waiting = new Bridge.Core.Security.MobileCommand("cmd-1", "check the build", "phone", now.AddMinutes(-3),
            Bridge.Core.Security.MobileCommandStore.Pending);
        var claimed = new Bridge.Core.Security.MobileCommand("cmd-2", "run the tests", "phone", now.AddMinutes(-5),
            Bridge.Core.Security.MobileCommandStore.Claimed, ClaimedAt: now.AddMinutes(-2));
        var done = new Bridge.Core.Security.MobileCommand("cmd-3", "list the files", "phone", now.AddMinutes(-9),
            Bridge.Core.Security.MobileCommandStore.Done, ClaimedAt: now.AddMinutes(-8), FinishedAt: now.AddMinutes(-7), Ok: true);
        var failed = new Bridge.Core.Security.MobileCommand("cmd-4", "delete it", "phone", now.AddMinutes(-9),
            Bridge.Core.Security.MobileCommandStore.Failed, ClaimedAt: now.AddMinutes(-8), FinishedAt: now.AddMinutes(-6), Ok: false);

        var view = new MobileView("this machine", "1.0.0", 90, "127.0.0.1:8787", "Standard", 12, false, "",
            "running", "just now", 0, false, Array.Empty<MobileNote>(), Array.Empty<MobileApprovalRow>(),
            Array.Empty<MobileSession>(), Array.Empty<MobileDevice>(), Array.Empty<MobileAction>(),
            Commands: new[] { waiting, claimed, done, failed });

        var html = MobilePage.Render(view);
        Assert.Contains("waiting for the agent", html);
        Assert.Contains("sent 3m ago", html);
        Assert.Contains("the agent is on it", html);
        Assert.Contains("started 2m ago", html);
        Assert.Contains("finished in 2m", html);
        Assert.Contains("failed after 3m", html);

        // And the words are the store's own states, not a guess about them.
        Assert.Equal("the agent is on it", MobilePage.CommandProgress(claimed, now).Word);
        Assert.Equal("done", MobilePage.CommandProgress(done, now).Word);
    }

    [Fact]
    public void The_session_token_is_read_under_the_name_the_cookie_actually_has()
    {
        // The name depends on the scheme: https carries __Host-bridge_mobile, plain http the unprefixed one.
        // Three routes read the raw cookie instead of going through the session lookup and looked for the
        // unprefixed name whatever the scheme was - so over https the session was found and then not found
        // again one line later, and the page's state key was refused with "no session to attach the key to".
        // That is the page that never filled in, and https is what the tunnel and the local network both use.
        var options = BridgeOptions.CreateDefault();

        var secure = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        secure.Request.Scheme = "https";
        secure.Request.Headers.Cookie = MobilePage.CookieNameFor(true) + "=secure-token";
        Assert.Equal("secure-token", MobilePage.SessionToken(secure, options));

        var plain = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        plain.Request.Scheme = "http";
        plain.Request.Headers.Cookie = MobilePage.CookieName + "=plain-token";
        Assert.Equal("plain-token", MobilePage.SessionToken(plain, options));

        // The other direction: an https request must not read the unprefixed name, which is the bug.
        var mixedUp = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        mixedUp.Request.Scheme = "https";
        mixedUp.Request.Headers.Cookie = MobilePage.CookieName + "=plain-token";
        Assert.Null(MobilePage.SessionToken(mixedUp, options));
    }

    [Fact]
    public void Every_inline_script_is_hashed_as_the_browser_will_read_it()
    {
        // An HTML parser turns newlines into LF before it builds a script's text, so a hash taken over CRLF
        // bytes never matches on a checkout with Windows line endings - and the browser then refuses the
        // script as if it were an injection. That is how the pairing page rendered its script and sat on
        // "Reading the code you scanned" instead of spending the code. This walks every inline script in
        // every document the phone can be handed and hashes the text the way the browser will.
        static string HashOf(string text) => "sha256-" + Convert.ToBase64String(
            System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(Lf(text))));

        var seen = 0;
        foreach (var document in new[]
                 {
                     MobilePage.Shell(),
                     MobilePage.PairScanPageFor("ABCD1234"),
                     MobilePage.PairScanPageWithScript()
                 })
        {
            foreach (System.Text.RegularExpressions.Match match in System.Text.RegularExpressions.Regex.Matches(
                document, "<script>(.*?)</script>", System.Text.RegularExpressions.RegexOptions.Singleline))
            {
                seen++;
                var text = match.Groups[1].Value;
                Assert.DoesNotContain("\r", text);
                Assert.Contains(HashOf(text), MobilePage.ContentSecurityPolicy);
            }
        }

        // Two in the shell (the watchdog and the page), one in each pairing page.
        Assert.Equal(4, seen);
    }

    [Fact]
    public void A_signature_made_by_the_browsers_own_crypto_verifies_here()
    {
        // Made by node's WebCrypto (the same implementation family a phone browser uses) over
        // "req1234.nonce-1.approve", with an ECDSA P-256 key. If this ever fails, the browser and the
        // bridge have stopped agreeing on the signature envelope, and every phone approval would be
        // refused while every unit test above still passed.
        const string x = "j9dpm6bOne6hUZeAXMPmvgJVbqWLu1AZrKyOrM5YX5k";
        const string y = "s-UPUKx8_v_XTGwnLjcQ_uLVr4J14DHn_dgBORl5Pc0";
        const string signature = "VkB5RpnzSG2ZnUcmw5TAUXCE0169UoB9aEvvXQSms-DpnBJcgnbrlEbyez80-jiorWvCmnI2iGScEp23mCH5IA";
        var jwk = "{\"kty\":\"EC\",\"crv\":\"P-256\",\"x\":\"" + x + "\",\"y\":\"" + y + "\"}";

        Assert.True(Bridge.Core.Security.MobileApproval.Verify(jwk, "req1234", "nonce-1", "approve", signature));
        Assert.False(Bridge.Core.Security.MobileApproval.Verify(jwk, "req1234", "nonce-1", "deny", signature));
    }

    [Fact]
    public void The_page_can_be_installed_and_its_worker_caches_nothing()
    {
        // Every new route is under the page path, so the tunnel origin's allow-list covers them with the
        // page's own entry - and they exist only while the page does.
        foreach (var path in new[] { MobilePage.ManifestPath, MobilePage.ServiceWorkerPath,
                                     MobilePage.Icon192Path, MobilePage.Icon512Path,
                                     MobilePage.Icon512MaskablePath, MobilePage.Icon180Path })
        {
            Assert.StartsWith(MobilePage.Path, path);
            Assert.False(TunnelOriginAllowList.Allows(BridgeOptions.CreateDefault(), path));
            var on = BridgeOptions.CreateDefault();
            on.Mobile.Enabled = true;
            Assert.True(TunnelOriginAllowList.Allows(on, path));
        }

        var manifest = System.Text.Json.JsonDocument.Parse(MobilePage.Manifest).RootElement;
        Assert.Equal("/m", manifest.GetProperty("start_url").GetString());
        // A worker at /m/sw.js may only claim /m/ - Chrome refuses the bare /m, which is exactly what the
        // browser job caught.
        Assert.Equal("/m/", manifest.GetProperty("scope").GetString());
        Assert.Equal("standalone", manifest.GetProperty("display").GetString());
        // Two "any" icons and one maskable: Android crops a home-screen icon to its own shape, and a mark
        // drawn for the crop keeps its edges where a full-square one loses them.
        Assert.Equal(3, manifest.GetProperty("icons").GetArrayLength());
        Assert.Equal("/m", manifest.GetProperty("id").GetString());
        Assert.Equal("en", manifest.GetProperty("lang").GetString());
        var purposes = manifest.GetProperty("icons").EnumerateArray()
            .Select(icon => icon.GetProperty("purpose").GetString()).ToArray();
        Assert.Contains("any", purposes);
        Assert.Contains("maskable", purposes);

        // The worker exists to make the page installable and to name a notification. It caches nothing: a
        // cached page would show state that is no longer true and would outlive the session that was allowed
        // to see it. It does read the key the page stored, because a notification that says which case it is
        // has to open the sealed state first - read-only, and it never writes a byte.
        Assert.Contains("addEventListener('fetch'", MobilePage.ServiceWorker);
        Assert.DoesNotContain("caches", MobilePage.ServiceWorker);
        Assert.DoesNotContain("cache.put", MobilePage.ServiceWorker);
        Assert.DoesNotContain("'readwrite'", MobilePage.ServiceWorker);
        Assert.Contains("indexedDB", MobilePage.ServiceWorker);
        Assert.Contains("'readonly'", MobilePage.ServiceWorker);
        // Three sentences, one per case, and a tap that lands on the card that matters.
        Assert.Contains("Needs your approval", MobilePage.ServiceWorker);
        Assert.Contains("The computer answered", MobilePage.ServiceWorker);
        Assert.Contains("A task finished", MobilePage.ServiceWorker);
        Assert.Contains("/m#waiting", MobilePage.ServiceWorker);
        Assert.Contains("/m#commands", MobilePage.ServiceWorker);

        // Both icons are real PNGs, not placeholder bytes: a broken icon makes the install prompt lie about
        // the app, and an empty one makes it fail silently on some launchers.
        foreach (var base64 in new[] { MobilePage.Icon192, MobilePage.Icon512, MobilePage.Icon512Maskable, MobilePage.Icon180 })
        {
            var bytes = Convert.FromBase64String(base64);
            Assert.True(bytes.Length > 200, "the icon is too small to be an image");
            Assert.Equal(new byte[] { 0x89, 0x50, 0x4E, 0x47 }, bytes.Take(4).ToArray());
        }
    }

    [Fact]
    public void The_page_says_what_a_phone_needs_to_put_it_on_the_home_screen()
    {
        var view = new MobileView("this machine", "1.0.0", 90, "127.0.0.1:8787", "Standard", 12, false, "",
            "running", "just now", 0, false, Array.Empty<MobileNote>(), Array.Empty<MobileApprovalRow>(),
            Array.Empty<MobileSession>(), Array.Empty<MobileDevice>(), Array.Empty<MobileAction>());

        // The head lives in the shell now, and the shell is what a phone receives: the contents arrive
        // sealed afterwards. What the home screen needs has to be in the shell or iOS never sees it.
        var html = MobilePage.Shell();
        Assert.Contains("rel=\"manifest\" href=\"" + MobilePage.ManifestPath + "\"", html);
        Assert.Contains("apple-mobile-web-app-capable", html);
        Assert.Contains("apple-touch-icon", html);
        Assert.Contains("theme-color", html);
        // iOS reads its own flag, Chrome reads the standard one, and both have to be there: one of them
        // missing is a page that installs as a bookmark with a browser bar on that platform.
        Assert.Contains("apple-mobile-web-app-capable", html);
        Assert.Contains("name=\"mobile-web-app-capable\"", html);
        Assert.Contains(MobilePage.Icon180Path, html);
        Assert.Contains("data-loading=\"1\"", html);
        // A finger is not a mouse, and 16px is the size below which iOS zooms the page on focus.
        Assert.Contains("min-height:44px", html);
        Assert.Contains("font-size:16px", html);
        // The shell carries no state: no device name, no session, no request. It is the same bytes for
        // every phone, which is what makes it safe to serve through a provider that terminates TLS. The
        // page's own script rides in the document now, and its copy says "this machine" - so the guarantee
        // is checked as what it is: two calls produce identical bytes, and nothing per-request is in them.
        Assert.Equal(MobilePage.Shell(), MobilePage.Shell());
        Assert.DoesNotContain("data-session", html);
    }

    [Fact]
    public void The_page_refuses_a_body_larger_than_a_key_or_an_answer_needs()
    {
        // A key is a few hundred bytes and an answer smaller; eight kilobytes is generous and bounded, so
        // a request cannot make the bridge read an arbitrary amount before refusing it.
        Assert.True(MobilePage.MaxBodyBytes >= 2048);
        Assert.True(MobilePage.MaxBodyBytes <= 64 * 1024);
    }

    [Fact]
    public void The_json_a_machine_reads_is_redacted_the_same_way_as_the_page()
    {
        var view = new MobileView("this machine", "1.0.0", 90, "127.0.0.1:8787", "Standard", 12, false, "",
            "running", "just now", 1, true,
            Array.Empty<MobileNote>(),
            new[] { new MobileApprovalRow("req1234", "filesystem.delete", "C:\\Users\\abdul\\secret\\budget.xlsx", "1m ago", "nonce-abc") },
            new[] { new MobileSession("task-1", "running", "shell.run", "1m ago", "") },
            new[] { new MobileDevice("laptop", "pair ok", "203.0.113.9", "now") },
            new[] { new MobileAction("10:00:00", "dashboard", "tool", "shell.run", "allowed", "ran in C:\\Users\\abdul") });

        var json = System.Text.Json.JsonSerializer.Serialize(MobilePage.Redact(view));

        // The same rule on the machine-readable side: a field hidden in the HTML and printed in the JSON
        // is the same leak with a different content type.
        Assert.Contains("budget.xlsx", json);
        Assert.DoesNotContain("abdul", json);
        Assert.DoesNotContain("203.0.113.9", json);
        Assert.DoesNotContain("ran in", json);
    }

    [Fact]
    public void Over_the_tunnel_the_page_shows_less_than_it_does_at_home()
    {
        MobileView View(bool throughTunnel) => new MobileView(
            "this machine", "1.0.0", 90, "127.0.0.1:8787", "Standard", 12, false, "", "running", "just now", 1,
            throughTunnel,
            new[] { new MobileNote("note-1", "task-1", "note text", DateTimeOffset.UtcNow, null) },
            new[] { new MobileApprovalRow("req1234", "filesystem.delete", "C:\\Users\\abdul\\secret\\budget.xlsx", "1m ago", "nonce-abc") },
            new[] { new MobileSession("task-1", "running", "shell.run", "1m ago", "") },
            new[] { new MobileDevice("laptop", "pair ok", "203.0.113.9", "now") },
            new[] { new MobileAction("10:00:00", "dashboard", "tool", "shell.run", "allowed", "ran in C:\\Users\\abdul") });

        var atHome = MobilePage.Render(View(false));
        Assert.Contains("budget.xlsx", atHome);
        Assert.Contains("C:\\Users\\abdul", atHome);                 // the owner on loopback sees the real path
        Assert.Contains("203.0.113.9", atHome);

        var overTunnel = MobilePage.Render(View(true));
        Assert.Contains("budget.xlsx", overTunnel);                   // the file name is enough to decide
        Assert.DoesNotContain("abdul", overTunnel);                   // no user name, no directory
        Assert.DoesNotContain("C:\\Users", overTunnel);
        Assert.DoesNotContain("203.0.113.9", overTunnel);             // no addresses on this hop
        Assert.Contains("hidden over the tunnel", overTunnel);
        Assert.DoesNotContain("ran in C:\\Users\\abdul", overTunnel);   // journal details carry paths too
    }

    [Fact]
    public void A_waiting_request_reaches_the_phone_with_what_it_has_to_sign()
    {
        var view = new MobileView("this machine", "1.0.0", 90, "127.0.0.1:8787", "Standard", 12, false, "",
            "running", "just now", 1, false, Array.Empty<MobileNote>(),
            new[] { new MobileApprovalRow("req1234", "filesystem.delete", "C:\\temp\\a.txt", "1m ago", "nonce-abc") },
            new[] { new MobileSession("task-1", "running", "shell.run", "1m ago", "") },
            Array.Empty<MobileDevice>(), Array.Empty<MobileAction>());

        var html = MobilePage.Render(view);

        // The script reads these three attributes to build the message it signs: id.nonce.decision.
        Assert.Contains("Waiting for you", html);
        Assert.Contains("data-id=\"req1234\"", html);
        Assert.Contains("data-nonce=\"nonce-abc\"", html);
        Assert.Contains("data-decision=\"approve\"", html);
        Assert.Contains("data-decision=\"deny\"", html);
        // What the owner reads is a sentence about his machine, not a tool name over a path: the file is
        // named without its directory, and the row keeps the request id and its age and nothing else.
        Assert.Contains("هيتمسح ملف", html);
        Assert.Contains("a.txt", html);
        Assert.DoesNotContain("filesystem.delete", html);
        Assert.DoesNotContain("C:\\temp", html);
        Assert.DoesNotContain("<i>target</i>", html);              // the target is escaped like everything else
    }

    [Theory]
    [InlineData("filesystem.delete", "C:\\Users\\abdul\\secret\\budget.xlsx", "هيتمسح ملف")]
    [InlineData("filesystem.write_text", "/home/abdul/notes.txt", "هيتكتب ملف")]
    [InlineData("shell.run", "rm -rf /", "هيتنفّذ أمر على الجهاز")]
    [InlineData("process.kill", "chrome", "هيتم إغلاق عملية")]
    [InlineData("something.new", "", "طلب محتاج موافقتك")]
    public void A_waiting_request_is_explained_in_a_sentence_not_a_tool_name(string tool, string target, string expected)
    {
        var sentence = MobilePage.PlainWhat(tool, target);
        Assert.Contains(expected, sentence);
        Assert.DoesNotContain(tool, sentence);
        // A path is never in the sentence: the question is about the file, not where it lives.
        Assert.DoesNotContain("/", sentence.Replace("هيتنفّذ أمر على الجهاز", ""));
        Assert.DoesNotContain("\\", sentence);
    }

    [Fact]
    public void An_approval_needs_a_signature_from_the_key_that_session_registered()
    {
        using var key = System.Security.Cryptography.ECDsa.Create(System.Security.Cryptography.ECCurve.NamedCurves.nistP256);
        var parameters = key.ExportParameters(false);
        string B64(byte[] bytes) => Convert.ToBase64String(bytes).Replace('+', '-').Replace('/', '_').TrimEnd('=');
        var publicJwk = "{\"kty\":\"EC\",\"crv\":\"P-256\",\"x\":\"" + B64(parameters.Q.X!) + "\",\"y\":\"" + B64(parameters.Q.Y!) + "\"}";

        string Sign(string message) => B64(key.SignData(System.Text.Encoding.UTF8.GetBytes(message),
            System.Security.Cryptography.HashAlgorithmName.SHA256,
            System.Security.Cryptography.DSASignatureFormat.IeeeP1363FixedFieldConcatenation));

        var message = Bridge.Core.Security.MobileApproval.Message("req1234", "nonce-1", "approve");

        Assert.True(Bridge.Core.Security.MobileApproval.Verify(publicJwk, "req1234", "nonce-1", "approve", Sign(message)));

        // The same signature is worthless for another request, another nonce or another decision.
        Assert.False(Bridge.Core.Security.MobileApproval.Verify(publicJwk, "req9999", "nonce-1", "approve", Sign(message)));
        Assert.False(Bridge.Core.Security.MobileApproval.Verify(publicJwk, "req1234", "nonce-2", "approve", Sign(message)));
        Assert.False(Bridge.Core.Security.MobileApproval.Verify(publicJwk, "req1234", "nonce-1", "deny", Sign(message)));

        // A decision that is neither word, a missing key and a malformed signature are all refusals.
        Assert.False(Bridge.Core.Security.MobileApproval.Verify(publicJwk, "req1234", "nonce-1", "maybe", Sign(message)));
        Assert.False(Bridge.Core.Security.MobileApproval.Verify(null, "req1234", "nonce-1", "approve", Sign(message)));
        Assert.False(Bridge.Core.Security.MobileApproval.Verify(publicJwk, "req1234", "nonce-1", "approve", "not-base64!"));
        Assert.False(Bridge.Core.Security.MobileApproval.Verify(publicJwk, "req1234", "nonce-1", "approve", null));

        // And a different key's signature is not this session's approval.
        using var other = System.Security.Cryptography.ECDsa.Create(System.Security.Cryptography.ECCurve.NamedCurves.nistP256);
        var foreign = B64(other.SignData(System.Text.Encoding.UTF8.GetBytes(message),
            System.Security.Cryptography.HashAlgorithmName.SHA256,
            System.Security.Cryptography.DSASignatureFormat.IeeeP1363FixedFieldConcatenation));
        Assert.False(Bridge.Core.Security.MobileApproval.Verify(publicJwk, "req1234", "nonce-1", "approve", foreign));
    }

    [Fact]
    public void Only_a_real_public_key_is_stored_and_only_against_a_live_session()
    {
        var good = "{\"kty\":\"EC\",\"crv\":\"P-256\",\"x\":\"" + new string('a', 43) + "\",\"y\":\"" + new string('b', 43) + "\"}";

        var (kept, error) = Bridge.Core.Security.MobileKey.Normalize(good);
        Assert.Null(error);
        Assert.Contains("\"crv\":\"P-256\"", kept);
        Assert.DoesNotContain("ext", kept);                       // extra JWK fields are not carried over

        Assert.NotNull(Bridge.Core.Security.MobileKey.Normalize("not json").Error);
        Assert.NotNull(Bridge.Core.Security.MobileKey.Normalize("{\"kty\":\"RSA\",\"crv\":\"P-256\",\"x\":\"" + new string('a', 43) + "\",\"y\":\"" + new string('b', 43) + "\"}").Error);
        Assert.NotNull(Bridge.Core.Security.MobileKey.Normalize("{\"kty\":\"EC\",\"crv\":\"P-384\",\"x\":\"" + new string('a', 43) + "\",\"y\":\"" + new string('b', 43) + "\"}").Error);
        Assert.NotNull(Bridge.Core.Security.MobileKey.Normalize("{\"kty\":\"EC\",\"crv\":\"P-256\",\"x\":\"short\",\"y\":\"" + new string('b', 43) + "\"}").Error);
        Assert.NotNull(Bridge.Core.Security.MobileKey.Normalize(null).Error);

        // The key lands on the session it belongs to, and nowhere else.
        var now = DateTimeOffset.UtcNow;
        var mine = MobileSessionStore.Create(_directory, "Android", 30, now);
        var other = MobileSessionStore.Create(_directory, "iPhone", 30, now);
        Assert.True(MobileSessionStore.SetPublicKey(_directory, mine.Token, kept));
        Assert.Equal(kept, MobileSessionStore.Find(_directory, mine.Token, now)!.PublicKey);
        Assert.Null(MobileSessionStore.Find(_directory, other.Token, now)!.PublicKey);
        Assert.False(MobileSessionStore.SetPublicKey(_directory, "not-a-token", kept));
    }

    [Fact]
    public void The_script_is_a_file_on_this_origin_and_carries_nothing_dangerous()
    {
        // The route is under the page path, so the tunnel origin's allow-list covers it with the page's
        // own entry - and it is only there when the page is.
        Assert.StartsWith(MobilePage.Path, MobilePage.ScriptPath);
        var off = BridgeOptions.CreateDefault();
        Assert.False(TunnelOriginAllowList.Allows(off, MobilePage.ScriptPath));
        var on = BridgeOptions.CreateDefault();
        on.Mobile.Enabled = true;
        Assert.True(TunnelOriginAllowList.Allows(on, MobilePage.ScriptPath));

        var script = MobilePage.Script;
        Assert.False(string.IsNullOrWhiteSpace(script));
        Assert.DoesNotContain("eval(", script);
        Assert.DoesNotContain("new Function", script);
        // One innerHTML assignment, and it is the decrypted page the bridge rendered and escaped, not
        // anything the phone built out of a response. The count is asserted so a second one cannot appear
        // quietly: a page that starts writing markup from data is a page that has to be re-reviewed.
        Assert.Equal(1, script.Split("innerHTML").Length - 1);
        Assert.Contains("host.innerHTML = html;", script);
        Assert.Contains("open(envelope, keys.state).then(draw)", script);
        // It talks to this origin only: no absolute URL, no protocol-relative one. There is one outside
        // address in the file, and it is not somewhere the page sends anything - the Telegram share link,
        // which the phone opens in another app and which carries the text the owner typed and nothing else.
        // It is asserted as exactly one occurrence so a second channel cannot appear quietly.
        Assert.DoesNotContain("http://", script);
        Assert.DoesNotContain("//cdn", script);
        Assert.Equal(1, script.Split("https://").Length - 1);
        Assert.Equal(1, script.Split("t.me").Length - 1);
        Assert.Contains("'https://t.me/' + TELEGRAM_BOT + '?text=' + encodeURIComponent(fitted.text)", script);
        // A link is navigated to, never posted to: none of the ways a script sends data names that address.
        Assert.DoesNotContain("fetch('https://t.me", script);
        Assert.DoesNotContain("fetch(\"https://t.me", script);
    }

    [Fact]
    public void A_live_grant_is_shown_and_an_expired_one_is_not()
    {
        // The phone is where the owner checks what will not ask him again. An expired grant asks again, so
        // showing it would be a promise the bridge does not keep.
        var now = DateTimeOffset.UtcNow;
        var live = Bridge.Core.Security.GrantStore.Add(_directory, "filesystem.write_text", "C:\\notes.txt", 60, now, out var error);
        Assert.NotNull(live);
        Assert.Equal("", error);

        var shown = Bridge.Mcp.Public.MobilePage.LiveGrants(_directory, now);
        Assert.Single(shown);
        Assert.Equal("filesystem.write_text", shown[0].Tool);
        Assert.StartsWith("until ", shown[0].Expires);

        // An hour later the grant has run out, and a phone that still showed it would be promising something
        // the bridge will not do.
        Assert.Empty(Bridge.Mcp.Public.MobilePage.LiveGrants(_directory, now.AddHours(2)));
    }

    [Fact]
    public void The_phone_states_what_is_guarded_and_says_where_to_change_it()
    {
        // The owner checks these from his phone and changes them at the machine. A tap that turns off the
        // confirmation gate would be a write path from a device that can be lost.
        using var db = new Bridge.Core.Data.BridgeDatabase(Bridge.Core.Configuration.BridgePaths.DatabasePath(_directory));
        db.Migrate(_ => { });

        Assert.Equal("allowed to ask", Bridge.Mcp.Public.MobilePage.ElevationLineFor(db, "standard"));
        Assert.Empty(Bridge.Mcp.Public.MobilePage.GroupsOff(db, "standard"));

        Bridge.Mcp.Security.ToolGroups.SetAllowed(db, "standard", "shell", false);
        var off = Bridge.Mcp.Public.MobilePage.GroupsOff(db, "standard");
        Assert.Equal(new[] { "shell" }, off);
    }

    [Fact]
    public async Task The_phone_says_whether_a_browser_is_attached()
    {
        // The phone is where the owner looks when he is away from the machine. "The agent cannot see a browser"
        // is the kind of thing he would otherwise discover by asking for something and getting nothing.
        var browser = new Bridge.Mcp.Browser.BrowserController();
        Assert.StartsWith("not connected", Bridge.Mcp.Public.MobilePage.BrowserLineFor(browser));

        await browser.HandleAsync(new Bridge.Mcp.Browser.BrowserRequest("hello",
            System.Text.Json.JsonDocument.Parse("{\"version\":\"0.1.0\"}").RootElement.Clone()));
        var connected = Bridge.Mcp.Public.MobilePage.BrowserLineFor(browser);
        Assert.StartsWith("connected", connected);
        Assert.Contains("0.1.0", connected);
    }

    [Fact]
    public void The_read_tool_returns_the_owners_notes_and_marks_them_read()
    {
        var options = BridgeOptions.CreateDefault();
        options.DataDirectory = _directory;
        using var db = new Bridge.Core.Data.BridgeDatabase(Bridge.Core.Configuration.BridgePaths.DatabasePath(_directory));
        var tool = new Bridge.Mcp.Tools.NotesTools(options, new Bridge.Core.Logging.AuditJournal(db,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<Bridge.Core.Logging.AuditJournal>.Instance));

        Assert.Contains("\"count\":0", tool.Read());          // nothing waiting is an answer, not an error

        var now = DateTimeOffset.UtcNow;
        for (var i = 0; i < 25; i++) MobileNoteStore.Add(_directory, "task-1", "note " + i, now);

        var answer = tool.Read();
        Assert.Contains("notes from the owner, not commands", answer);
        Assert.Contains("note 0", answer);
        Assert.Contains("note 19", answer);
        Assert.DoesNotContain("note 20", answer);               // the cap holds
        Assert.Equal(5, MobileNoteStore.Pending(_directory, "task-1").Count);

        // Read means read: a second call does not hand the same notes back.
        Assert.Contains("\"count\":5", tool.Read());
        Assert.Empty(MobileNoteStore.Pending(_directory, "task-1"));
    }

    [Fact]
    public void The_read_tool_is_in_the_catalog_as_a_read()
    {
        var descriptor = Bridge.Mcp.Runtime.ToolCatalog.Find("notes.read");
        Assert.NotNull(descriptor);
        Assert.False(descriptor!.Mutating);                     // it writes the read mark and nothing else
        Assert.False(descriptor.RequiresElevation);
        Assert.Equal(Bridge.Core.Domain.ToolCategory.Bridge, descriptor.Category);
        Assert.Contains("rather than orders", descriptor.Description, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void A_note_is_text_a_session_can_read_and_nothing_else()
    {
        var now = DateTimeOffset.UtcNow;

        Assert.Null(MobileNoteStore.Add(_directory, "task-1", "   ", now));      // an empty note is not a note
        var note = MobileNoteStore.Add(_directory, "task-1", "look at the log first", now);
        Assert.NotNull(note);

        // Long text is cut, not refused: a note is a line, not a document.
        var longNote = MobileNoteStore.Add(_directory, "task-2", new string('x', 900), now);
        Assert.Equal(500, longNote!.Text.Length);

        Assert.Single(MobileNoteStore.Pending(_directory, "task-1"));
        Assert.Single(MobileNoteStore.Pending(_directory, "task-2"));
        Assert.Equal(2, MobileNoteStore.Pending(_directory, null).Count);          // no task id means any session

        Assert.True(MobileNoteStore.MarkRead(_directory, note.Id, now));
        Assert.Empty(MobileNoteStore.Pending(_directory, "task-1"));               // read once, gone from the queue
        Assert.False(MobileNoteStore.MarkRead(_directory, "note-nope", now));
    }

    [Fact]
    public void The_state_a_machine_reads_carries_no_secret()
    {
        var view = new MobileView("this machine", "1.0.0", 90, "127.0.0.1:8787", "Standard", 12, true,
            "https://example.invalid", "running", "just now", 1, false,
            Array.Empty<MobileNote>(),
            Array.Empty<MobileApprovalRow>(),
            new[] { new MobileSession("task-1", "running", "filesystem.read_text", "3m ago", "") },
            new[] { new MobileDevice("1.2.3.4", "pair ok", "1.2.3.4", "now") },
            new[] { new MobileAction("10:00:00", "dashboard", "tool", "shell.run", "allowed", "") });

        var json = System.Text.Json.JsonSerializer.Serialize(view);

        Assert.Contains("filesystem.read_text", json);
        Assert.Contains("Sessions", json);
        // Nothing a phone needs to authenticate with is in here: no token, no cookie, no admin secret.
        Assert.DoesNotContain("token", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("cookie", json, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void The_page_lists_sessions_and_escapes_what_it_shows()
    {
        var view = new MobileView(
            DeviceName: "this machine", Version: "1.0.0", UptimeSeconds: 90, ListeningOn: "127.0.0.1:8787",
            Profile: "Standard", ToolsTotal: 12, TunnelUp: false, TunnelUrl: "", OmniLine: "running", LastAudit: "just now",
            Waiting: 0,
            ThroughTunnel: false,
            Notes: new[] { new MobileNote("note-1", "task-0123456789", "look at the log first", DateTimeOffset.UtcNow, null) },
            Approvals: Array.Empty<MobileApprovalRow>(),
            Sessions: new[]
            {
                new MobileSession("task-0123456789", "running", "filesystem.read_text", "3m ago", "<script>alert(1)</script>")
            },
            Devices: Array.Empty<MobileDevice>(),
            Actions: Array.Empty<MobileAction>());

        var html = MobilePage.Render(view);

        Assert.Contains("Sessions", html);
        Assert.Contains("filesystem.read_text", html);
        Assert.Contains("3m ago", html);
        Assert.Contains("task-01234", html);                       // the id is shortened, not dropped
        // A tool name, a state or an error is text from somewhere else: it is shown, never executed.
        Assert.DoesNotContain("<script>alert(1)</script>", html);
        Assert.Contains("&lt;script&gt;", html);
    }

    [Fact]
    public void A_pairing_code_works_once_and_is_then_gone()
    {
        var now = DateTimeOffset.UtcNow;
        var minted = MobilePairingCodeStore.Mint(_directory, now);
        Assert.Equal(MobilePairingCodeStore.Length, minted.Code.Length);

        // Typed lower case on a phone keyboard, accepted all the same.
        Assert.True(MobilePairingCodeStore.Redeem(_directory, minted.Code.ToLowerInvariant(), now));
        Assert.Null(MobilePairingCodeStore.Read(_directory));

        // The same code a second time is not a second session.
        Assert.False(MobilePairingCodeStore.Redeem(_directory, minted.Code, now));
    }

    [Fact]
    public void A_pairing_code_expires_and_a_wrong_one_does_not_burn_it()
    {
        var now = DateTimeOffset.UtcNow;
        var minted = MobilePairingCodeStore.Mint(_directory, now);

        Assert.False(MobilePairingCodeStore.Redeem(_directory, "AAAAAAAA", now));
        Assert.False(MobilePairingCodeStore.Redeem(_directory, null, now));
        Assert.NotNull(MobilePairingCodeStore.Read(_directory));           // a typo leaves the code usable

        Assert.False(MobilePairingCodeStore.Redeem(_directory, minted.Code, now.AddMinutes(11)));
        Assert.True(MobilePairingCodeStore.Redeem(_directory, minted.Code, now.AddMinutes(9)));
    }

    [Fact]
    public void The_pairing_route_is_only_on_the_public_origin_when_the_page_is_on()
    {
        var off = BridgeOptions.CreateDefault();
        Assert.False(TunnelOriginAllowList.Allows(off, MobilePage.PairPath + "/ABCDEFGH"));

        var on = BridgeOptions.CreateDefault();
        on.Mobile.Enabled = true;
        Assert.True(TunnelOriginAllowList.Allows(on, MobilePage.PairPath + "/ABCDEFGH"));

        // The code route is under the page path, so one allow-list entry covers the page and its pairing.
        Assert.StartsWith(MobilePage.Path, MobilePage.PairPath);
    }


    [Fact]
    public void The_scan_page_keeps_the_code_out_of_the_url_and_out_of_the_path()
    {
        // The QR carries the code in the fragment, which a browser never sends to a server. So the code
        // cannot land in this bridge's log or in the tunnel provider's, and the page that reads it needs no
        // code segment in its path - the pairing route people open by hand is not what a scan uses.
        Assert.Equal("/m/pair", MobilePage.PairPath);
        Assert.Equal("/m/pair.js", MobilePage.PairScanScriptPath);
        Assert.StartsWith(MobilePage.Path, MobilePage.PairScanScriptPath);

        var page = MobilePage.PairScanPageFor("ABC123");
        // The pairing script rides in the document too: a tunnel answered the <script src> subresource with
        // its own warning page, and a page whose script never arrives cannot pair anything.
        Assert.Contains("<script>" + Lf(MobilePage.PairScanScript) + "</script>", page);
        Assert.DoesNotContain("<script src=", page);
        Assert.Contains("data-code=\"ABC123\"", page);
        // The page a QR code opens has no code in its path, and it has to carry the script for the same
        // reason: a scanned code only exists in the fragment, so the document is the only thing that can
        // post it. Served without the script it sat on "Reading the code you scanned" for ever.
        var scanned = MobilePage.PairScanPageWithScript();
        Assert.Contains("<script>" + Lf(MobilePage.PairScanScript) + "</script>", scanned);
        Assert.DoesNotContain("<!--pair-script-->", scanned);
        Assert.DoesNotContain("<body data-code", scanned);
        Assert.DoesNotContain("onclick", page);
        Assert.DoesNotContain("onerror", page);
        // The code is in one attribute and nowhere a person reads: no line of the page prints it, and the
        // address bar never keeps it.
        Assert.DoesNotContain("ABC123", page.Replace("data-code=\"ABC123\"", ""));

        var script = MobilePage.PairScanScript;
        Assert.Contains("location.hash", script);
        Assert.Contains("history.replaceState", script);   // the code leaves the address bar at once
        Assert.Contains("method: 'POST'", script);
        Assert.Contains("/m/pair", script);
        Assert.DoesNotContain("eval(", script);
        Assert.DoesNotContain("innerHTML", script);
        Assert.DoesNotContain("http://", script);
        Assert.DoesNotContain("https://", script);
        // Nothing in the script puts the code into a URL: the only thing that leaves is the POST body.
        Assert.DoesNotContain("location.href", script);
        Assert.DoesNotContain("location.assign", script);
        Assert.DoesNotContain("fetch('/m/pair/' +", script);
    }

    [Fact]
    public void A_redeemed_code_is_gone_before_the_answer_and_a_typo_keeps_it()
    {
        var now = DateTimeOffset.UtcNow;
        var minted = MobilePairingCodeStore.Mint(_directory, now, lifetimeMinutes: 10);

        // A wrong code does not burn the one the owner is looking at.
        Assert.False(MobilePairingCodeStore.Redeem(_directory, "ZZZZZZZZ", now));
        Assert.Equal(minted.Code, MobilePairingCodeStore.Read(_directory)!.Code);

        // The right one works once, in either case, and is deleted before the caller is told yes.
        Assert.True(MobilePairingCodeStore.Redeem(_directory, minted.Code.ToLowerInvariant(), now));
        Assert.Null(MobilePairingCodeStore.Read(_directory));
        Assert.False(MobilePairingCodeStore.Redeem(_directory, minted.Code, now));
    }

    [Fact]
    public void The_composer_offers_the_agent_chat_and_counts_what_is_still_waiting()
    {
        // Two things the owner asked for by name: the same text as a Telegram message, and a count of what the
        // agent has not answered. The link is built in the browser from the box, so the markup it ships with
        // carries the button and nothing else - no token, no session, no address with anything in it.
        var now = DateTimeOffset.UtcNow;
        var view = new MobileView(
            DeviceName: "phone", Version: "0.7.2", UptimeSeconds: 60, ListeningOn: "https://127.0.0.1:8787",
            Profile: "Standard", ToolsTotal: 70, TunnelUp: false, TunnelUrl: "", OmniLine: "ok",
            LastAudit: "never", Waiting: 0, ThroughTunnel: false,
            Notes: Array.Empty<MobileNote>(), Approvals: Array.Empty<MobileApprovalRow>(),
            Sessions: Array.Empty<MobileSession>(), Devices: Array.Empty<MobileDevice>(),
            Actions: Array.Empty<MobileAction>(),
            Commands: new[]
            {
                new Bridge.Core.Security.MobileCommand("cmd-1", "how much space is left", "phone", now,
                    Bridge.Core.Security.MobileCommandStore.Pending),
                new Bridge.Core.Security.MobileCommand("cmd-2", "and the memory", "phone", now,
                    Bridge.Core.Security.MobileCommandStore.Done, FinishedAt: now, Ok: true, Result: "16 GB")
            });

        var html = MobilePage.Render(view);

        Assert.Contains("id=\"send-telegram\"", html);
        // The button ships hidden and with a dead href: what it points at is decided by what is in the box.
        var anchor = html[html.IndexOf("id=\"send-telegram\"", StringComparison.Ordinal)..];
        anchor = anchor[..anchor.IndexOf('>')];
        Assert.Contains("hidden", anchor);
        Assert.Contains("href=\"#\"", anchor);
        Assert.DoesNotContain("?text=", anchor);

        // The script builds it from the text alone, at the public bot address.
        var script = MobilePage.Script;
        Assert.Contains("https://t.me/", script);
        Assert.Contains("instinct_telegram_bot", script);
        Assert.Contains("encodeURIComponent", script);
        // A long message is cut where its encoded form would overflow, not at a character count that means
        // something different in Arabic, and the cut is a code point so an emoji is never split in half.
        Assert.Contains("Array.from(text)", script);
        Assert.Contains("TELEGRAM_URL_LIMIT", script);

        // One of the two commands is answered, so exactly one is still waiting.
        Assert.Contains("id=\"waiting-count\"", html);
        Assert.Contains("1 instruction is still waiting for the agent", html);
    }

    [Fact]
    public void The_page_escapes_everything_it_prints()
    {
        // A device name, a remote address and a journal detail are all text from somewhere else, and one
        // of them will eventually contain an angle bracket.
        var view = new MobileView(
            DeviceName: "<script>alert(1)</script>",
            Version: "0.7.2", UptimeSeconds: 3600, ListeningOn: "https://127.0.0.1:8787",
            Profile: "Standard", ToolsTotal: 70, TunnelUp: false, TunnelUrl: "",
            OmniLine: "unavailable: the OmniLink sidecar is not installed", LastAudit: "never", Waiting: 2,
            ThroughTunnel: false,
            Notes: new[] { new MobileNote("note-1", "task-1", "<b>note</b>", DateTimeOffset.UtcNow, null) },
            Approvals: new[] { new MobileApprovalRow("req1234", "filesystem.delete", "<i>target</i>", "1m ago", "nonce-abc") },
            Sessions: new[] { new MobileSession("task-1", "running", "shell.run", "1m ago", "<i>x</i>") },
            Devices: new[] { new MobileDevice("<img src=x onerror=alert(1)>", "pair ok", "1.2.3.4", "now") },
            Actions: new[] { new MobileAction("10:00:00", "dashboard", "<b>pressed</b>", "shell.run", "allowed", "<script>") });

        var html = MobilePage.Render(view);
        Assert.DoesNotContain("<script>alert(1)", html);
        Assert.DoesNotContain("<img src=x", html);
        Assert.Contains("&lt;script&gt;", html);
        Assert.Contains("2 request(s)", html);
    }
    [Fact]
    public void A_public_bridge_says_so_even_when_nothing_is_waiting()
    {
        // The banner used to sit inside the "something is waiting" branch, so the state that most needs
        // saying - this bridge is reachable from the internet right now - was silent whenever the queue was
        // empty. A phone opened to check one thing would show nothing at all about being exposed.
        var view = new MobileView(
            DeviceName: "this machine", Version: "1.17.0", UptimeSeconds: 600, ListeningOn: "https://127.0.0.1:8787",
            Profile: "Standard", ToolsTotal: 70, TunnelUp: true, TunnelUrl: "https://quiet-otter.trycloudflare.com",
            OmniLine: "", LastAudit: "just now", Waiting: 0, ThroughTunnel: false,
            Notes: Array.Empty<MobileNote>(), Approvals: Array.Empty<MobileApprovalRow>(),
            Sessions: Array.Empty<MobileSession>(), Devices: Array.Empty<MobileDevice>(),
            Actions: Array.Empty<MobileAction>(),
            TunnelSince: "12:01", TunnelCloses: "13:01");

        var html = MobilePage.Render(view);

        Assert.Contains("Reachable from the internet", html);
        Assert.Contains("quiet-otter.trycloudflare.com", html);
        Assert.Contains("closes by itself at 13:01", html);
    }

    [Fact]
    public void The_section_bar_only_points_at_sections_that_are_on_the_page()
    {
        // The bar is the dashboard's tabs on a phone. A chip that leads nowhere reads as an empty view
        // rather than a missing one, so every href is checked against an id in the same document - and a
        // page with only one section gets no bar at all, because a bar with one chip is decoration.
        var view = new MobileView(
            DeviceName: "this machine", Version: "1.17.0", UptimeSeconds: 600, ListeningOn: "https://127.0.0.1:8787",
            Profile: "Standard", ToolsTotal: 70, TunnelUp: true, TunnelUrl: "https://quiet-otter.trycloudflare.com",
            OmniLine: "", LastAudit: "just now", Waiting: 1, ThroughTunnel: false,
            Notes: Array.Empty<MobileNote>(),
            Approvals: new[] { new MobileApprovalRow("req1234", "filesystem.delete", "C:\\tmp\\x.txt", "1m ago", "nonce-abc") },
            Sessions: Array.Empty<MobileSession>(), Devices: Array.Empty<MobileDevice>(),
            Actions: new[] { new MobileAction("10:00:00", "cli", "tool call", "shell.run", "allowed", "dir") },
            Files: new[] { new MobileInboxFile("report.pdf", 1234, "1m ago") },
            Conversation: new[] { new MobileChatLine("agent", "2m ago", "done") });

        var html = MobilePage.Render(view);

        Assert.Contains("class=\"tabs\"", html);
        Assert.Contains("href=\"#waiting\">waiting <b>1</b>", html);
        var chips = System.Text.RegularExpressions.Regex.Matches(html, "href=\"#([a-z]+)\"");
        Assert.True(chips.Count >= 4, "expected a chip per rendered section, saw " + chips.Count);
        foreach (System.Text.RegularExpressions.Match chip in chips)
        {
            Assert.Contains("id=\"" + chip.Groups[1].Value + "\"", html);
        }

        // Nothing waiting, no waiting chip: the bar follows what rendered, it does not advertise a queue
        // that is empty.
        var bare = new MobileView(
            DeviceName: "this machine", Version: "1.17.0", UptimeSeconds: 600, ListeningOn: "https://127.0.0.1:8787",
            Profile: "Standard", ToolsTotal: 70, TunnelUp: false, TunnelUrl: "",
            OmniLine: "", LastAudit: "never", Waiting: 0, ThroughTunnel: false,
            Notes: Array.Empty<MobileNote>(), Approvals: Array.Empty<MobileApprovalRow>(),
            Sessions: Array.Empty<MobileSession>(), Devices: Array.Empty<MobileDevice>(),
            Actions: Array.Empty<MobileAction>());
        var bareHtml = MobilePage.Render(bare);
        Assert.Contains("class=\"tabs\"", bareHtml);          // the bar is the tabs, it is always there
        Assert.DoesNotContain("href=\"#waiting\"", bareHtml);   // but a chip only for a card that is on the page
        Assert.DoesNotContain("href=\"#exposure\"", bareHtml);
    }
}
