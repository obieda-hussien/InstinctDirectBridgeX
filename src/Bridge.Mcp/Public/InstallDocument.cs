using Bridge.Core.Configuration;
using Bridge.Mcp.Runtime;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace Bridge.Mcp.Public;

/// <summary>
/// Serves GET /install.md: the whole setup for an agent that has never seen this machine, written at
/// request time from the bridge's own configuration so it is correct for whatever origin the owner's
/// tunnel publishes.
///
/// It follows the rule the rest of the public surface already follows: nothing on this document is
/// reconnaissance. No machine name, no schema version, no tool count, no path outside the four the
/// tunnel origin already answers, and no secret. The pairing code is never in here; it arrives in the
/// prompt the owner pastes, because a code in a URL ends up in a tunnel provider's request log.
/// </summary>
public static class InstallDocument
{
    public const string Path = "/install.md";

    /// <summary>
    /// The same facts, short, as plain text.
    ///
    /// It exists because a free tunnel answers a request that does not look like a browser with its own warning
    /// page - HTTP 200, HTML, no setup text at all - and the one document whose whole job is to onboard an agent
    /// was therefore the least reliable route in. A text/plain body is not always exempt from that either, so this
    /// carries the header line first and the essentials only: it is what an agent can read when the long document
    /// comes back as somebody else's HTML.
    /// </summary>
    public const string SummaryPath = "/install.txt";

    public static void MapInstallDocument(this WebApplication app, BridgeOptions options, TunnelState tunnel)
    {
        app.MapGet(Path, (HttpContext context) =>
        {
            var origin = Origin(context, options, tunnel);
            context.Response.Headers.CacheControl = "no-store";
            return Results.Text(Build(origin, tunnel), "text/markdown; charset=utf-8");
        });

        app.MapGet(SummaryPath, (HttpContext context) =>
        {
            var origin = Origin(context, options, tunnel);
            context.Response.Headers.CacheControl = "no-store";
            return Results.Text(Summary(origin, tunnel), "text/plain; charset=utf-8");
        });
    }

    /// <summary>
    /// The short version. Every line here is already public on the long document: nothing about the machine, no
    /// schema, no tool count, no path, no secret. It is shorter, not wider.
    /// </summary>
    internal static string Summary(string origin, TunnelState tunnel) => """
        __PRODUCT__ - connect an agent to this machine
        ==========================================================

        Read this first: if a tunnel is in front of this machine, send this header on every request.
        Without it a free ngrok tunnel answers with its own warning page instead of the bridge's answer.

            ngrok-skip-browser-warning: true

        origin: __ORIGIN__
        mcp endpoint: __ORIGIN__/mcp   (Streamable HTTP, JSON-RPC 2.0)
        auth header: Authorization: Bearer <access_token>
        tunnel: __STATUS__

        Can you do these four things? Answer honestly, then act on the answers.

          1. Make an HTTP request to a URL you were given ................. yes/no
          2. Send a custom request header ................................. yes/no
          3. Keep a token between turns ................................... yes/no
          4. Act on your own later, without the user typing ............... yes/no

        All four yes        -> use the MCP route: pair, then call __ORIGIN__/mcp with the bearer header.
        HTTP but no headers -> say so and stop. The bridge cannot be reached without a header.
        No HTTP at all      -> say it in one sentence and point the user at a client on the machine itself.
        No token between    -> pair inside this session and say the session ends with the conversation.

        Pairing: POST __ORIGIN__/pair with {"code":"<one-time code>","client_name":"<your name>"}.
        The code is 18 lowercase hex characters, one use, five minutes. Ask the owner for it; never log it.

        The only proof you connected is a tool call that returns a result. Never say you are connected
        before one does.

        The full document is __ORIGIN__/install.md - same facts, every client, and the failure table.
        """
        .Replace("__ORIGIN__", origin)
        .Replace("__PRODUCT__", Bridge.Core.Runtime.BridgeIdentity.DisplayName)
        .Replace("__STATUS__", tunnel.IsRunning
            ? "up; this address answers from the internet"
            : "NOT running; nothing outside this machine can reach " + origin + " until it is turned on");



    /// <summary>
    /// The origin this document advertises, in order of how much it can be trusted: the address the
    /// running tunnel actually published, then the reserved hostname from config, then the Host header
    /// but only when the request arrived on the tunnel-origin port, then loopback with the truth said
    /// out loud.
    /// </summary>
    internal static string Origin(HttpContext context, BridgeOptions options, TunnelState tunnel)
    {
        // A request that arrived on the phone's own door is answered with that door's address. The tunnel
        // being up says nothing about where this request came from: an agent reading this on the local
        // network would be told to configure itself against a public address it does not need.
        if (options.Mobile.LanPort > 0 && context.Connection.LocalPort == options.Mobile.LanPort)
        {
            var lanHost = context.Request.Host.Value;
            if (!string.IsNullOrWhiteSpace(lanHost) && Uri.CheckHostName(lanHost.Split(':')[0]) != UriHostNameType.Unknown)
                return context.Request.Scheme + "://" + lanHost;
        }

        if (tunnel.IsRunning && !string.IsNullOrWhiteSpace(tunnel.PublicUrl))
            return tunnel.PublicUrl.TrimEnd('/');

        var reserved = options.Tunnel.PublicHostname?.Trim().TrimEnd('/');
        if (!string.IsNullOrEmpty(reserved))
            return "https://" + reserved;

        if (context.Connection.LocalPort == options.Tunnel.OriginPort)
        {
            var host = context.Request.Host.Value;
            if (!string.IsNullOrWhiteSpace(host) && Uri.CheckHostName(host.Split(':')[0]) != UriHostNameType.Unknown)
                return "https://" + host;
        }

        return "http://127.0.0.1:" + options.Server.Port;
    }

    internal static string Build(string origin, TunnelState tunnel)
    {
        var status = tunnel.IsRunning
            ? "the tunnel is up; this address answers from the internet"
            : "the tunnel is NOT running. Nothing outside this machine can reach "
              + origin + " until someone turns it on in the dashboard.";

        return Document
            .Replace("__ORIGIN__", origin)
            .Replace("__PRODUCT__", Bridge.Core.Runtime.BridgeIdentity.DisplayName)
            .Replace("__STATUS__", status);
    }

    private const string Document = """
        # __PRODUCT__: connect an agent to this machine

        This file is served by the machine it describes. If you can read it, the bridge is running and
        the only thing still missing is a pairing code.

        - origin: __ORIGIN__
        - MCP endpoint: __ORIGIN__/mcp (Streamable HTTP, JSON-RPC 2.0)
        - phone page: __ORIGIN__/m (a read-only page for the owner's phone, with its own one-time code)
        - this document: __ORIGIN__/install.md
        - authentication: `Authorization: Bearer <access_token>` on every /mcp request
        - tunnel: __STATUS__
        - token renewal: POST __ORIGIN__/oauth/token, form encoded, `grant_type=refresh_token`

        ## Read this before you fetch anything else

        If a tunnel is in front of this machine, send this header on every request, including the one that
        fetched this document:

        ```
        ngrok-skip-browser-warning: true
        ```

        Without it a free ngrok tunnel answers a request that does not look like a browser with its own
        warning page: HTTP 200, HTML, and none of this text. That is also the first row of the failure table
        below. If what you received was HTML rather than Markdown, that is what happened - send the header
        and fetch again. The same facts in plain text, shorter, are at __ORIGIN__/install.txt.

        ## The two addresses this bridge answers on

        The same routes answer on both; they differ in who can reach them.

        - **The tunnel address** - whatever `origin:` above says when the tunnel is running. It works from
          anywhere, through a third party that terminates TLS and can see the traffic.
        - **The local-network address** - `https://<this machine's LAN address>:8788`. It works from the
          same WiFi and from nowhere else. The certificate is one this machine signed itself, so a browser
          warns once: **Advanced**, then **Proceed**. An agent that refuses self-signed certificates has to
          be told to trust this one, or it should use the tunnel address instead.

        Which one to use: the local address when the client is on the same network (nothing in the middle,
        no public exposure), the tunnel address when it is not. The pairing code, the tokens and the tools
        are identical on both, and a token issued on one works on the other.

        ## Two kinds of code, and they are not interchangeable

        The dashboard mints both, and mixing them up is the first thing that goes wrong.

        - **The client code** - 18 lowercase hex characters, redeemed at `POST __ORIGIN__/pair`, valid for
          five minutes, one use. This is the one an agent uses, and the one the rest of this document is
          about. It comes from **Create pairing code** under Pairing & Access.
        - **The phone code** - 8 characters, opened at `__ORIGIN__/m/pair` (or scanned as a QR), valid for
          ten minutes, one use. It pairs the owner's phone page, not an agent. It is a different store with
          a different lifetime, and it cannot be exchanged for an MCP token.

        A client code posted to `/m/pair`, or a phone code posted to `/pair`, is refused. If you were given
        eight characters and you are an agent, ask for the client code instead.

        ## First: answer four questions about yourself

        Nothing below depends on which product you are. It depends on four things you can check by trying
        them, and they are worth answering out loud before you touch anything.

        1. Can you make an HTTP request to a URL you were given? (Any tool that fetches a URL counts.)
        2. Can you send a custom request header, and not only a URL and a body?
        3. Can you keep a value between turns - a token you stored yourself, or one in your own configuration?
        4. Can you act on your own later, without the person typing again? A scheduled wake, a background job,
           or a server that keeps running all count.

        | Your answers | What to do |
        |---|---|
        | All four yes | Use the MCP route in this document: pair, then call `/mcp` with the bearer header. |
        | HTTP, but no control over headers | Say so and stop. This bridge takes no credential in a URL or in a body. |
        | HTTP, but nothing persists between turns | Pair inside this session, and say plainly that the session ends when the conversation does. |
        | No HTTP at all | Say it in one sentence and point the person at a client running on the machine itself. Do not try to work around it. |

        **The only proof that you connected is a tool call that returns a result.** Not a 200, not a
        successful pairing, not a token you are holding. Never say you are connected before one does, and
        never say it on the person's behalf if you could not test it.

        ## Then, in this order

        1. If you do not already have a pairing code in your instructions, ask the person who owns the
           machine for one. It is 18 lowercase hex characters, single use, and valid for 5 minutes.
           Never log it, never put it in a URL or query string, and never print it back.
        2. Pair (the next section). Keep the tokens where you keep configuration, not in a file you commit.
        3. If your four answers said yes, verify with a real tool call. If they did not, say the sentence
           your row gives and stop. The appendix at the end covers clients that need a config file; it
           changes none of the four answers.
        4. If something fails, read "When it fails" before changing anything. Every entry there is something
           you can observe from where you are.
        5. The queue. The person who owns the machine types instructions on his phone, and they wait in
           `commands.list`. If you have no always-on connection or push to this bridge, call it every 5
           minutes: `commands.claim` takes the oldest waiting one, and `commands.complete` writes the answer
           back to his phone. If you do have one, no polling is needed.

        ## Pairing

        ```
        POST __ORIGIN__/pair
        Content-Type: application/json

        {"code":"<the one-time code>","client_name":"claude-code"}
        ```

        A 200 returns:

        ```json
        {"access_token":"...","token_type":"Bearer","expires_in":3600,
         "refresh_token":"...","scope":"bridge","client_id":"paired-..."}
        ```

        The access token lives 1 hour. The refresh token lives 30 days and rotates on every use; if a
        refresh token is presented twice the whole family is revoked, so store the new one every time.

        ```
        curl -sS -X POST __ORIGIN__/oauth/token \
          -d grant_type=refresh_token -d refresh_token=<refresh_token> -d client_id=<client_id>
        ```

        Only `grant_type=refresh_token` is accepted on this origin. The browser authorization-code flow
        stays on the machine itself and is not usable from here.

        ## Verify it works

        Responses come back as Server-Sent Events frames, so read the `data:` line and parse it as JSON.

        ```
        curl -sS -X POST __ORIGIN__/mcp \
          -H "Authorization: Bearer <access_token>" \
          -H "Content-Type: application/json" \
          -H "Accept: application/json, text/event-stream" \
          -d '{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"install-md","version":"1"}}}'
        ```

        Expect `event: message` followed by `data: {"result":{"protocolVersion":...}}`. Then send
        `notifications/initialized` (no id, answers 202) and `tools/list` with the same headers and the
        `Mcp-Session-Id` the server returns, if it returns one. A tool list with entries in it is the
        only proof that the pairing worked.

        ## When it fails

        The windows and limits quoted below are the shipped defaults; they are configuration, so the
        dashboard's owner can change them.

        | Symptom | Cause | Fix |
        |---|---|---|
        | An HTML page instead of JSON | the tunnel provider shows a browser interstitial | send `ngrok-skip-browser-warning: 1` on every request, or use a client that is not browser-like |
        | 404 with an empty body on /mcp or /pair | the tunnel points at a different port, or the build is older than the document | check `GET __ORIGIN__/health`; `{"status":"ok"}` means the tunnel reaches the bridge and the build is old |
        | The browser warns the certificate is not trusted | the local-network address is https with a certificate this machine signed | Advanced, then Proceed. It is a warning about who signed it, not about the connection being unencrypted |
        | 401 `open the pairing code the dashboard showed you` on /m | the phone has no session yet, or its session expired | open the pairing link from the dashboard once; a code works one time and lives ten minutes |
        | 409 `register a state key first` on /m/state.json | the page has a session but has not registered its key yet | reload the page once; it registers the key itself and retries |
        | 404 on /install.md | the request arrived on the local-network port of a build older than 1.15.2 | use the tunnel address, or update the bridge |
        | 404 on /admin/... | expected: the admin API is loopback-only and never public | nothing to fix |
        | 401 `missing_token` | no Authorization header | add it |
        | 401 `invalid_token` | token expired or revoked | renew, or ask for a new pairing code |
        | 400 `code_required` | the body had no `code` field | send `{"code":"..."}` as JSON |
        | 400 `invalid_pairing_code` | wrong code | ask for a fresh one; 10 failures lock pairing for 15 minutes |
        | 400 `pairing_code_expired` | the code is older than 5 minutes | ask for a fresh one |
        | 400 `pairing_code_already_used` | the code was already redeemed | ask for a fresh one |
        | 429 `rate_limited` | more than 5 pair attempts a minute from one address | wait for the `Retry-After` seconds |
        | 405 on /pair | you used GET | POST it |

        ## What is not supported

        Say one of these out loud rather than working around it.

        - **The browser authorization-code flow from outside.** `/oauth/token` on the tunnel address accepts
          `grant_type=refresh_token` only. The code exchange and its consent page stay on the machine.
        - **The phone page as a way in for an agent.** `/m` is for the owner's phone: it reads state and
          answers requests that are already waiting. It starts no work and holds no MCP session.
        - **Writes without the gate.** Every tool that writes, deletes or changes a setting stops at the
          confirmation gate and waits for the owner's phone, whichever client asked.
        - **A token in a URL.** Tokens go in the `Authorization` header. Nothing here reads one from a query
          string, and a URL ends up in logs.

        ## What this document cannot do

        It cannot install the bridge, start it, or turn the tunnel on. Someone on that machine has to
        run the installer once, start the bridge, turn the tunnel on in the dashboard, and read a
        pairing code out of it. Everything after that point is in this file, and nothing in this file
        replaces that first step.
        ## Appendix: per-client configuration

        None of this is needed to connect: the four answers above decide that. It is here for a client
        that keeps its servers in a config file, and it was checked against each client's own
        documentation on 22 Dec 2026 (the source URL behind every row is in docs/AGENT-COMPATIBILITY.md).

        The syntax below was checked against each client's own documentation on 22 Dec 2026; see
        docs/AGENT-COMPATIBILITY.md in the repository for the source URL behind every row.

        ### Claude Code

        ```
        claude mcp add --transport http bridge __ORIGIN__/mcp \
          --header "Authorization: Bearer <access_token>"
        ```

        Check it with `claude mcp list`; the bridge should show `Connected`.

        ### OpenAI Codex CLI

        ```
        codex mcp add bridge --url __ORIGIN__/mcp
        ```

        `codex mcp add` has no header flag, so put the token in `~/.codex/config.toml`:

        ```toml
        [mcp_servers.bridge]
        url = "__ORIGIN__/mcp"
        http_headers = { Authorization = "Bearer <access_token>" }
        ```

        ### Gemini CLI

        ```
        gemini mcp add --transport http --header "Authorization: Bearer <access_token>" \
          bridge __ORIGIN__/mcp
        ```

        In `settings.json` the Streamable HTTP endpoint is `httpUrl`, not `url`; `headers` carries the
        bearer token.

        ### Cline

        ```
        cline mcp add bridge __ORIGIN__/mcp --transport http \
          --header "Authorization: Bearer <access_token>" --yes
        ```

        In `cline_mcp_settings.json` the entry needs `"type": "streamableHttp"` written out. Leaving
        `type` off makes Cline treat it as the legacy SSE transport.

        ### VS Code with Copilot

        Workspace-root `.mcp.json` or the Copilot user file `mcp-config.json`:

        ```json
        {
          "mcpServers": {
            "bridge": {
              "type": "http",
              "url": "__ORIGIN__/mcp",
              "headers": { "Authorization": "Bearer ${BRIDGE_TOKEN}" }
            }
          }
        }
        ```

        The Copilot harness has no way to move a prompted secret into an HTTP header, so the token has
        to reach the header through an environment variable. Do not commit a literal token.

        ### Cursor and Windsurf

        Their documentation addresses now redirect to successor products (Grok Build and Devin Local,
        both verified on 22 Dec 2026). If the client you are running still reads `mcp.json` with
        `mcpServers`, the entry shape is the Claude Code one: `url` plus `headers`. If it does not,
        stop and report which client and version you are, rather than guessing at a config path.

        ### ChatGPT

        It depends on the plan, not on whether the product supports it. Custom MCP servers are added in
        the web console, in Developer mode: **Settings > Apps > Advanced settings**, then **Plugins**,
        then **+**, then **Add custom MCP server**.

        - **Business, Enterprise, Edu** - full: the server can be added and its tools used.
        - **Pro** - read-only: the server can be added and read, but not used to act.
        - **Plus and Free** - cannot add a custom server at all.

        No file and no command line configures it either way. Ask which plan the person is on before
        walking them through a menu that may refuse them, and if the plan does not allow it, say that
        plainly and stop.

        """;
}
