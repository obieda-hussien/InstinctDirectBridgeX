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

## What the core answers today

The core's own table is `core/src/router.rs`, and its 404 names every route it serves. As of the phone's first slice it
answers these, and the host forwards each of them so the path, the status, the headers and the bytes a phone sees are the
ones it saw before:

| Method | Path | Where the bytes come from |
|---|---|---|
| GET | `/m/pair` | the pairing page, with its script in the document |
| GET | `/m/pair/{code}` | the same page with the code from the link, or the spent page with 401 |
| GET | `/m/pair.js` | the pairing script |
| GET | `/m/manifest.webmanifest` | the install manifest |
| GET | `/m/sw.js` | the service worker, which caches nothing |
| GET | `/m/icon-192.png` | 7,536 bytes |
| GET | `/m/icon-512.png` | 16,909 bytes |
| GET | `/m/icon-maskable-512.png` | 10,874 bytes |
| GET | `/m/icon-180.png` | 7,136 bytes |

The bytes are in `core/assets/mobile/` and are compiled into the binary: 56,031 bytes of page assets, against a
2,855,064-byte core. The policy header is built there rather than copied - the pairing script's hash is taken from those
bytes, which is how the header stays honest if the script ever changes - and the two hashes that belong to scripts the
host still inlines are constants until those scripts move.

Nothing here writes. The page that spends a pairing code, the session it leaves behind, the sealed state and the
approvals are still the host's, and they move one slice at a time.

## The admin door, route by route

The admin API is 53 routes and one file (`src/Bridge.Mcp/Admin/AdminEndpoints.cs`). The core answers these, and the
host delegates to it rather than writing a second copy of the same store:

| Method | Path | The store behind it | Who answers |
|---|---|---|---|
| GET | `/admin/health` | the schema version | the core |
| GET | `/admin/browser/status` | the browser controller | the core |
| GET | `/admin/tasks` | the task store | the core |
| GET | `/admin/mobile` | the phone page's state | the core |
| POST | `/admin/mobile/pairing` | the pairing code | the core |
| GET | `/admin/tunnel` | the tunnel supervisor | the core |
| POST | `/admin/tunnel/start` | the tunnel supervisor | the core |
| POST | `/admin/tunnel/stop` | the tunnel supervisor | the core |
| GET | `/admin/chat` | the conversation: messages, threads, unread from the host's watermark | the core |
| GET | `/admin/chat/file/{id}` | one attachment's bytes, from the row and the folder beside it | the core |
| POST | `/admin/chat/read` | the same watermark, written | the core |
| GET | `/admin/confirmation-switch` | the `settings` row `confirmation.enabled` | the core |
| POST | `/admin/confirmation-switch` | the same row | the core |
| POST | `/admin/elevation` | the `settings` row `elevation.enabled` | the core (the write; its read composes the catalog and the journal and stays the host's) |

Fourteen of the fifty-three touch the core, thirteen answered whole and one whose write moved while its read stays where
it is composed - so thirty-nine remain untouched, and the order they move in is the order of the store behind them rather
than the order they appear in the file. That is where phase 1 stops: every route still listed above as the host's is the
host's because its store has a second writer, or because it reads the tool catalog, and `docs/MIGRATION.md` names each one
with the reason. The switches moved first because each is one row with one writer, and because the
gates they turn off are the things that have to keep working while everything around them changes.

The switch stays the owner's: both routes are on the admin door, which takes the dashboard's token, and a client token
opens no admin route whatever scope it carries. `tests/Bridge.Tests/ConfirmationSwitchTests.cs` proves it with the real
core binary - a client token this bridge issued, presented at the core's own door, is refused with 401 and the row does
not move.
