# Security

Instinct Direct Bridge X gives a remote agent control of a Windows machine. That is the product, and it
is also the whole risk. This document says what is protected, how, what it does not protect against, and
how to report a problem.

## Reporting a vulnerability

Open a private security advisory on this repository (Security -> Advisories -> Report a vulnerability).
Do not open a public issue for anything that could let someone else reach a machine.

Include the version (`bridge.status` -> `bridge_version`, or the dashboard footer), what you did, and what
happened. If you have a reproduction against a local host, say so - the `tests/` directory has the
harnesses for it, and a reproduction is worth more than a description.

This is a pre-release project maintained by one person. Expect an acknowledgement within a few days. There
is no bug bounty.

## What the threat model assumes

- **The machine is the thing being protected**, not the network it sits on.
- **The tunnel origin is hostile.** Every request that arrives there is treated as coming from the
  internet, because it did. Anything on that origin is public.
- **A paired client is trusted to act on this machine** within the active permission profile. Pairing is
  the consent event: it needs a code that only someone at the machine can mint.
- **The owner's Windows account is trusted.** Anything that can write to `%LOCALAPPDATA%` as that user can
  already run code as that user, so the bridge does not try to defend that boundary.
- **Not assumed:** that the tunnel provider is honest about the client's address (headers are only believed
  when the connection really is the local tunnel hop), that a client keeps its token secret, or that the
  network is up.

## What is reachable from the internet

Only these paths answer on the tunnel-origin port (`src/Bridge.Mcp/BridgeHost.cs`). Everything else is
404 there, including the entire admin API:

| Path | Why it is public |
| --- | --- |
| `/mcp` | The point of the product. Bearer token required. |
| `/pair` | Redeems a single-use pairing code. The code can only be minted from the dashboard, so a person at the machine is always in the loop. |
| `/health` | `{"status":"ok"}` and nothing else - no machine name, version or tool count. |
| `/oauth/token` | **Refresh grant only** on this port. The authorization-code exchange is loopback-only. |
| `/.well-known/oauth-protected-resource`, `/.well-known/oauth-authorization-server` | Static discovery documents, derived from the request's own origin, no secret. `/mcp`'s 401 points at the first one, so a client that cannot fetch it cannot renew. |
| `/install.md` | Setup instructions for an agent that has never seen this machine. No token, no machine identity, no tool count. |

The consent page and the authorization-code exchange are deliberately **not** on that origin: the consent
page has no owner session behind it, and a consent page any POST can approve is not a gate.

## Authentication and tokens

- Pairing mints a client with an access token (1 hour) and a refresh token (30 days).
- Refresh **rotates**: the old refresh token is revoked on use, and presenting a revoked one revokes the
  whole family - reuse detection, so a stolen copy is worth one attempt rather than thirty days.
- Tokens are stored only as SHA-256 hashes in `bridge.db`. Nothing in the database can be replayed.
- Every tool call, resource read and prompt get is journalled with the client id and a token fingerprint,
  so the journal answers "which client, which token" rather than "a client did it".

## Authorization

Three profiles, chosen in the dashboard and stored so it survives a restart:

- **Standard** - the default. Refuses every tool that needs elevation.
- **Elevated** - adds the tools that need an elevated helper, which raises its own UAC prompt.
- **OwnerFullTrust** - everything.

Every tool is declared in one catalog (`ToolCatalog`) that the authorizer, the dashboard's permissions tab
and the capability listing all read. A tool that is not in the catalog is not a tool: the request is
refused as unknown, not silently allowed.

## Two controls on top of the profile

A profile says what this machine may ever do for a client. These two say what it may do right now, and
both are switches in the dashboard's Permissions tab, stored in `settings` so they survive a restart.

**The administrator switch** (`elevation.enabled`, on by default). Off means every tool that needs the
elevated helper is refused, and the refusal is journalled with that reason. On means the bridge may ask
Windows for elevation; Windows still shows its own UAC prompt before anything runs elevated. A switch with
no evidence behind it is a promise, so the tab also shows how many tools it governs and when one of them
last ran.

**The confirmation gate** (`confirmation.enabled`, on by default). A call that deletes, writes a file or
changes a setting that outlives the call is refused the first time with an id and a `pending` journal row.
The owner sees the tool, the target, who asked and when it expires in the dashboard, approves or declines
it there, and the client retries the same call. Three properties make it a gate rather than a prompt:

- The approval is bound to the call - tool name, named target and the SHA-256 of the arguments - and is
  spent once. An approval for one file cannot be spent on another.
- Nothing about the decision travels through the model. The client is never handed a value it could echo
  back as consent; the approval lives in the host and only the owner's click puts it there.
- The answer can only come from the loopback admin API, which is not mounted on the tunnel origin at all.

Covered: names that destroy (`delete`, `remove`, `kill`, `uninstall`, `wipe`, `purge`, `truncate`,
`revoke`, `reset`, `terminate`, `format`), file writes (`write_text`, `move`, `copy`, `create_directory`),
settings that persist (`env_set`, `env_set_machine`, `port_map_add`, `port_map_remove`, `firewall`,
`ngrok.authtoken`, tunnel start and stop), `shell.run` and `shell.run_elevated` when the command line is a
deletion (`del`, `rm`, `rmdir`, `rd`, `Remove-Item`, `Clear-Content`, `format`, `git clean`, `find -delete`
and the same words behind a launcher such as `cmd /c`), and `tasks.start` when the task would run a
covered tool. Driving the desktop - click, type, launch - is not confirmed: that is the surface the
product exists for, and a prompt on every click teaches the owner to click yes without reading.

The rule does not judge whether a target is a good idea, only that one is named. A delete that names no
target is refused outright, and `*`, `**` and `.` are not names: a wildcard is the absence of a target,
not one.

## Rate limits and lockouts

Per source, applied before authentication so a flood never reaches the token check: `/pair` 5/min with a
15-minute lockout after 10 failures, `/oauth/token` 20/min with a 5-minute lockout after 30 failures,
`/mcp` 240/min, `/admin` 300/min. Failures that count are 400, 401 and 403 on the pairing and token routes.

The source address is the connection's, unless the request arrived through the running tunnel - then the
provider's forwarding header is used, and only then, because otherwise a client could pick its own bucket
by lying.

## Secrets on disk

All under the data directory (`%LOCALAPPDATA%\InstinctBridgeX` by default), none of them in the repository
or in a log:

- `dashboard.token` - the admin API token, 64 hex characters, created on first run. The admin API is
  loopback-only and 404s on the tunnel origin.
- `secrets\ngrok.authtoken` - the tunnel provider's token, stored through `SecretStore`.
- `certs\` - the local TLS certificate and key.
- `bridge.db` - audit journal, tasks, clients and token **hashes**.

The dashboard token and the tunnel token are never printed, never returned by an API, and never written to
the audit journal.

## What this does not protect against

Stated plainly, because a security document that only lists strengths is marketing:

- **An attacker who is already the user on this machine.** They can read the data directory, replace the
  binaries, or pair themselves.
- **A compromised tunnel provider.** It terminates TLS for the public origin and can log every request.
- **A client that leaks its own tokens.** Rotation and reuse detection limit the damage; they do not undo
  it.
- **Anything an authorized client asks for.** If the profile allows `shell.run`, the bridge will run the
  command. The permission profile is the boundary, not the tool.
- **The installer is unsigned.** Windows SmartScreen will warn on first run. See the README for what that
  means and how to verify the download.
- **Memory-resident secrets.** The dashboard token and the tunnel token are in process memory while the
  host runs, as they must be to be used.

## If you think a machine was reached

1. Turn the tunnel off in the dashboard (or delete `<data>\tunnel\auto-connect` so it does not come back on
   its own), then stop the host.
2. Read the audit journal: `bridge.audit_tail` if you still have a paired client, otherwise the database.
   Every tool call, pairing, token issue and tunnel event is in it with a timestamp, a client and a token
   fingerprint.
3. Revoke the clients you do not recognize: `POST /oauth/revoke` on loopback, or delete their rows.
4. Rotate the tunnel authtoken in the provider's dashboard and re-enter it here.
5. Report it as above.
