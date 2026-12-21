# Agent compatibility: who can connect to the bridge, and how

Verified 22 Dec 2026 by fetching each client's own current documentation. Nothing in this
table comes from memory. Where a documentation URL no longer serves the product it names,
that is stated as a finding, with the redirect I observed.

The bridge exposes one Streamable HTTP MCP endpoint at `<origin>/mcp` and requires
`Authorization: Bearer <access_token>` on it. Live check against the current tunnel:

```
GET https://<your-static-domain>.ngrok-free.dev/mcp
401 application/json  {"error":"invalid_token","error_description":"missing_token"}
```

So every client below has to be able to send a static Authorization header.

## Summary

| Client | Remote MCP over HTTP | Exact way to configure | Custom `Authorization` header | Can an agent configure itself from a prompt | Doc read |
|---|---|---|---|---|---|
| Claude Code | Yes | `claude mcp add --transport http <name> <url>` | Yes, `--header` | Yes (CLI) | https://docs.claude.com/en/docs/claude-code/mcp |
| OpenAI Codex CLI | Yes | `codex mcp add <name> --url <url>`, then `http_headers` in `~/.codex/config.toml` | Yes, via `config.toml` (`http_headers`, `bearer_token_env_var`) | Yes (CLI plus one file edit) | https://developers.openai.com/codex/cli/reference and https://developers.openai.com/codex/config-reference |
| Gemini CLI | Yes | `gemini mcp add --transport http --header "Authorization: Bearer ..." <name> <url>` | Yes, `--header` / `headers` | Yes (CLI) | https://github.com/google-gemini/gemini-cli/blob/main/docs/tools/mcp-server.md |
| Cline | Yes | `cline mcp add <name> <url> --transport http --header "Authorization: Bearer ..." --yes` | Yes, `--header` / `headers` | Yes (CLI with `--yes`) | https://docs.cline.bot/mcp/adding-and-configuring-servers |
| VS Code with Copilot | Yes | `mcpServers` entry in workspace-root `.mcp.json` or Copilot user `mcp-config.json` | Yes, `headers`, but credentials are meant to come from `${ENV}` references | Partial: file write only, no supported CLI for the portable format | https://code.visualstudio.com/docs/agents/reference/mcp-configuration |
| Cursor | Unverifiable today: its doc URL 308-redirects to Grok Build docs | (successor docs) `mcp.json` `mcpServers` with `url` + `headers`, or `grok mcp add` | Yes, `headers` | Yes, per the successor docs | https://cursor.com/docs/context/mcp -> https://docs.grok.com/build/agents-window/mcp |
| Windsurf | Unverifiable today: its doc URL 308-redirects to Devin Local docs | (successor docs) `.devin/mcp_config.json` with a Streamable HTTP server entry | Not documented on the page I read | File edit only | https://docs.windsurf.com/windsurf/cascade/mcp -> https://docs.devin.ai/desktop/devin-local/customizations |
| ChatGPT connectors | Yes, remote HTTPS only | Plugins -> Add custom MCP server (web UI) | Configured in the connection UI, not verified for static bearer | No | https://help.openai.com/en/articles/12584461-connecting-custom-mcp-servers-in-chatgpt |

## Claude Code

Source: https://docs.claude.com/en/docs/claude-code/mcp

```
claude mcp add --transport http secure-api https://api.example.com/mcp \
  --header "Authorization: Bearer your-token"
```

- `--transport http` is the Streamable HTTP transport. SSE is deprecated; since v2.1.265
  Claude Code falls back to SSE automatically when a server refuses HTTP.
- File form: `.mcp.json` (project) or `~/.claude.json` (user), or `claude mcp add-json`.
  The `type` field accepts `streamable-http` as an alias for `http`. An entry with `url`
  but no `type` is an error, because Claude Code reads it as a stdio server and skips it.
- Static bearer works through `--header` or `headers` in JSON.
- Prompt-configurable: yes. It is a CLI, and `claude mcp list` prints the health status
  (`Connected` / `Needs authentication` / `Failed to connect`), which gives an agent a way
  to verify its own work.

## OpenAI Codex CLI

Sources: https://developers.openai.com/codex/cli/reference (`codex mcp` section) and
https://developers.openai.com/codex/config-reference (`mcp_servers` fields)

```
codex mcp add bridge --url https://<origin>/mcp
```

`codex mcp add` takes either `-- <command...>` (stdio) or `--url <value>` (streamable
HTTP). It has no header flag, so the bearer goes into `~/.codex/config.toml`:

```toml
[mcp_servers.bridge]
url = "https://<origin>/mcp"
http_headers = { Authorization = "Bearer <access_token>" }
# or, preferred when the token lives in the environment:
# bearer_token_env_var = "BRIDGE_TOKEN"
```

- Documented fields that matter here: `http_headers` (static headers on each request),
  `env_http_headers` (headers from environment variables), `bearer_token_env_var`
  (bearer from an environment variable).
- Prompt-configurable: yes. One CLI call plus one TOML edit; `codex mcp get <name> --json`
  reads it back.

## Gemini CLI

Source: https://github.com/google-gemini/gemini-cli/blob/main/docs/tools/mcp-server.md

```
gemini mcp add --transport http --header "Authorization: Bearer abc123" \
  bridge https://<origin>/mcp
```

- File form: `mcpServers` in `settings.json`. `httpUrl` is the Streamable HTTP endpoint;
  `url` is the SSE endpoint. `headers` applies to both.
- Prompt-configurable: yes. `gemini mcp list` shows connection errors, so an agent can
  check its own result.

## Cline

Source: https://docs.cline.bot/mcp/adding-and-configuring-servers

```
cline mcp add bridge https://<origin>/mcp --transport http \
  --header "Authorization: Bearer <access_token>" --yes
```

- File form: `~/.cline/data/settings/cline_mcp_settings.json` (override with
  `CLINE_MCP_SETTINGS_PATH`), `mcpServers` entry:

```json
{
  "mcpServers": {
    "bridge": {
      "type": "streamableHttp",
      "url": "https://<origin>/mcp",
      "headers": { "Authorization": "Bearer <access_token>" },
      "disabled": false,
      "autoApprove": []
    }
  }
}
```

- `type` must be written explicitly. Omitting it defaults to the legacy `sse` transport,
  which is a documented backward-compatibility trap, not a guess.
- Prompt-configurable: yes, `--yes` makes the CLI non-interactive.

## VS Code with Copilot

Sources: https://code.visualstudio.com/docs/agents/reference/mcp-configuration and
https://code.visualstudio.com/docs/copilot/customization/mcp-servers

- Portable Copilot configuration, top-level `mcpServers`, in workspace-root `.mcp.json`
  or the Copilot user file `$COPILOT_HOME/mcp-config.json`:

```json
{
  "mcpServers": {
    "bridge": {
      "type": "http",
      "url": "https://<origin>/mcp",
      "headers": { "Authorization": "Bearer ${BRIDGE_TOKEN}" }
    }
  }
}
```

- `type` is `stdio`, `http` (Streamable HTTP) or `sse`. Prefer `http`.
- Credentials: the reference says plainly not to store literal credentials in shared
  files, and offers `${NAME}` / `${NAME:-default}` references in header values. The
  Copilot harness has no built-in option to forward a prompted secret or `SecretStorage`
  value into an HTTP header. The workspace-root form rejects `${...}` expressions, so
  references there have to be typed in the source file.
- `code --add-mcp`, `.vscode/mcp.json` and profile `mcp.json` belong to the deprecated
  Local harness, which the docs say will be removed in February 2027. They are not the
  supported path for the Copilot harness.
- Prompt-configurable: partial. An agent that can write files can create the entry, but it
  has to leave the token as an environment reference and the human has to supply the
  variable. There is no supported CLI for the portable format.

## Cursor

Finding, not an opinion: the Cursor documentation URL no longer serves Cursor docs.

```
curl -I https://cursor.com/docs/context/mcp
HTTP/2 308
location: https://docs.grok.com/build/agents-window/mcp

curl -I https://docs.cursor.com/en/context/mcp
308 -> https://docs.grok.com/build
```

The redirect target is titled "Model context protocol (MCP) | SpaceXSI Docs" and documents
"Grok Build". So I cannot cite current Cursor documentation, because none is served at the
Cursor documentation address. What the successor documentation describes:

```json
{
  "mcpServers": {
    "bridge": {
      "url": "https://<origin>/mcp",
      "headers": { "Authorization": "Bearer <access_token>" }
    }
  }
}
```

- Streamable HTTP is listed as a supported transport with OAuth, and a `grok mcp add`
  command exists for the Terminal UI. Static OAuth client credentials are supported
  through an `auth` object (`CLIENT_ID`, `CLIENT_SECRET`, `scopes`).
- A bridge client with a static bearer token would work there, but the row stays
  "unverified against Cursor's own current docs" until Cursor docs are reachable again.

## Windsurf

Same class of finding:

```
curl -I https://docs.windsurf.com/windsurf/cascade/mcp
308 -> https://docs.devin.ai/desktop/cascade/mcp
308 -> https://docs.devin.ai/desktop/devin-local/customizations
```

The page is now "Devin Local Customizations". What it documents:

- MCP config files: project `.devin/mcp_config.json`, local override
  `.devin/mcp_config.local.json`, user `~/.config/devin/mcp_config.json`.
- Transports: `stdio`, `Streamable HTTP`, `SSE`, plus OAuth for remote servers.
- The page does not document the JSON field names for a remote server or for a custom
  Authorization header. That is a real gap in what I could verify, not something to
  invent. Treat Windsurf/Devin Local as "file edit, field shape unverified".

## ChatGPT connectors

Source: https://help.openai.com/en/articles/12584461-connecting-custom-mcp-servers-in-chatgpt
(page marked "Updated: 5 days ago")

- Custom MCP servers are added from Plugins -> "Add custom MCP server", with a name, a
  public HTTPS MCP endpoint, and an authentication setting. Developer Mode is no longer
  needed for this path.
- Plan and role limits: available for ChatGPT Business and Enterprise/Edu on the web.
  Business: only admins and owners can create and publish. Enterprise/Edu: admins grant
  permission with RBAC, and only admins and owners publish. Mobile cannot connect custom
  servers at all.
- Local or private-network servers are not supported directly. OpenAI's Secure MCP Tunnel
  is the documented way to bridge one.
- Prompt-configurable: no. It is an admin web console flow, not a file or CLI, so an agent
  cannot configure it by being told to.

## What this means for the one-prompt path

A prompt can drive a client to configure itself when that client has a CLI that accepts a
URL and a header, and the agent can run shell commands: Claude Code, Codex CLI, Gemini CLI
and Cline all qualify. VS Code qualifies with one caveat: the agent can write the config,
but the token has to arrive as an environment variable. ChatGPT does not qualify at any
plan level a prompt can reach. Cursor and Windsurf cannot be verified against their own
current docs because those docs redirect to successor products.

The bridge side of the job is the same for all of them: hand out a bearer token, publish
`<origin>/mcp`, and serve one document at `<origin>/install.md` that carries the exact
per-client syntax. See `docs/ONE-PROMPT-INSTALL.md`.
