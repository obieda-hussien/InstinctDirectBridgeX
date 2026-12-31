# The server surface, route by route

Phase 1 of `docs/MIGRATION.md` moves every HTTP door the product serves into the Rust core. This is the list of
doors, generated from the tree rather than written by hand, so the port has a checklist that cannot quietly lose one.

Counted here: **63 explicit routes** in the .NET host, plus the doors registered by helper methods - the MCP
endpoint (`/mcp`), the tool-call door (`/v1/tools/call`), the OpenAI-compatible pair, the phone page and its
static assets, and the native-host mode, which is not HTTP at all.

Every one of them goes through the same gate and the same journal when it reaches a tool. A route that only reads
state does not, because it never runs anything.


## `src/Bridge.Mcp/Admin/AdminEndpoints.cs`

| Method | Path |
|---|---|
| GET | `/audit/verify` |
| GET | `/browser/status` |
| GET | `/chat` |
| POST | `/chat` |
| GET | `/chat/file/{id}` |
| POST | `/chat/read` |
| POST | `/confirmation-switch` |
| GET | `/confirmations` |
| POST | `/confirmations/{id}` |
| GET | `/connections` |
| GET | `/elevation` |
| POST | `/elevation` |
| GET | `/grants` |
| POST | `/grants` |
| POST | `/grants/{id}/revoke` |
| GET | `/groups` |
| POST | `/groups/{name}` |
| GET | `/health` |
| GET | `/log` |
| GET | `/mobile` |
| POST | `/mobile/enable` |
| POST | `/mobile/pairing` |
| POST | `/mobile/session/{id}/revoke` |
| POST | `/mobile/token` |
| GET | `/network` |
| POST | `/omni/disconnect` |
| GET | `/omni/peers` |
| POST | `/omni/peers/approve` |
| POST | `/omni/peers/reject` |
| GET | `/omni/status` |
| POST | `/pairing` |
| GET | `/permissions` |
| GET | `/profile` |
| POST | `/profile` |
| GET | `/progress` |
| GET | `/saved-tasks` |
| POST | `/saved-tasks` |
| POST | `/saved-tasks/{id}/remove` |
| GET | `/startup` |
| POST | `/startup` |
| GET | `/status` |
| GET | `/tasks` |
| POST | `/token/rotate` |
| GET | `/transfers` |
| GET | `/tunnel` |
| POST | `/tunnel/agent/download` |
| POST | `/tunnel/auto-connect` |
| POST | `/tunnel/hostname` |
| POST | `/tunnel/hostname/clear` |
| POST | `/tunnel/start` |
| POST | `/tunnel/stop` |
| POST | `/tunnel/token` |
| POST | `/tunnel/token/clear` |

## `src/Bridge.Mcp/BridgeHost.cs`

| Method | Path |
|---|---|
| GET | `/health` |

## `src/Bridge.Mcp/Public/MobilePage.cs`

| Method | Path |
|---|---|
| GET | `/` |

## `src/Bridge.Mcp/Security/OAuthEndpoints.cs`

| Method | Path |
|---|---|
| GET | `/.well-known/oauth-authorization-server` |
| GET | `/.well-known/oauth-protected-resource` |
| GET | `/oauth/authorize` |
| POST | `/oauth/authorize` |
| POST | `/oauth/register` |
| POST | `/oauth/revoke` |
| POST | `/oauth/token` |
| POST | `/pair` |

## What this means for the port

- The admin API is 53 of the 63 routes and one file, which is why phase 1 starts with it: one file to read, one
  set of stores to move behind it, and the dashboard's whole surface at the end of it.
- The OAuth routes are 8 and they are the phone's door. They are the part of this list that has to be right rather
  than merely working.
- Nothing here is a new door: the port keeps the paths, the methods and the answers, so a dashboard or a phone that
  works today keeps working on the day the core serves it.
