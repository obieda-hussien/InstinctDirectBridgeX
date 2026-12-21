# Instinct Mobile Command Center — readiness dossier

**What this is.** A pre-activation review of the Mobile Command Center directive against the actual state of InstinctDirectBridgeX. It answers one question: if the directive were activated tomorrow, what would already be there, what would be missing, what would break, and how would we know each phase is really done.

**Where it came from.** The directive is his, written in the Telegram chat with the Instinct bot on 22 December 2026 between 01:22 and 01:23 EET, captured word for word in `docs/MOBILE-COMMAND-CENTER.md`. This dossier is the analysis beside it.

**Status of the directive.** Not activated. Section 0 of the directive forbids implementation until the bridge is completed, reviewed, released and its acceptance criteria met. Nothing in this document starts that work. No Android code exists, and none should until the gate in section 6 is passed.

**Repository reviewed.** `obieda-hussien/InstinctDirectBridgeX` (private), C# on .NET, at commit `c6c4c2d` — the commit `v0.3.0-pre` is tagged from. 149 files, 86 of them C#, about 12,200 lines. Every line reference below was read at that commit. Evidence conventions are in section 1.

---

## 0. The short answer

1. **The bridge is a real foundation for phases 1 to 5.** It already has the hard parts a mobile control surface needs: persistent tasks in SQLite with leases, checkpoints and an explicit UNKNOWN state, an audit journal that names the acting client, a per-tool authorizer, OAuth 2.1 with S256 PKCE and refresh-token families, a `requireAdministrator` helper behind an HMAC-SHA256 nonce handshake, a tunnel supervisor with a four-route allowlist, and 70 working tools across shell, files, processes, applications, network and desktop automation. Those are the pieces most people build badly. They exist, they are tested, and 42 of the 70 tools have been exercised on a real Windows runner.

2. **Remote desktop is not an extension of that work, it is a second product.** Nothing in the bridge captures a live screen, encodes video or carries input events as a stream. There is no event stream of its own either: task state is read by asking, and the MCP transport's SSE carries responses, not events. The directive treats phase 6 as one phase among ten; by effort it is closer to phases 1 to 5 combined.

3. **"From anywhere" cannot be promised on this network and this budget.** Direct inbound needs a public, reachable address on the Windows side. Mobile data in Egypt is commonly behind carrier-grade NAT, and home connections often sit behind a second NAT. The bridge already classifies both cases (`NetworkContracts.cs:6-12`), which means the honest answer is available on day one rather than after a failed release. The directive knows this and says so; the plan does not follow through, because it puts pairing and monitoring before any transport that survives NAT.

4. **Three decisions settle most of the cost, and all three belong to him:** whether there is an account layer at all, whether remote access is LAN-only or rides a free overlay network, and whether streaming is built in-house or deferred.

5. **The directive is buildable as written only if it is read as a two-product roadmap.** Read as one project with one release, it will either stall in phase 6 or ship phases 1 to 5 with a "remote desktop" screen that lies. Nine of its assumptions have no code behind them at all: QR pairing, the approval queue, a real-time channel, notifications, streaming, risk classification, pause and resume, a versioned mobile contract, and any notion of an account.

---

## 1. How to read this

**Verdicts.** `PRESENT` means the capability exists and a mobile gateway could call it today. `PARTIAL` means the mechanism exists but something the directive needs is missing (a state, an endpoint, a guarantee). `ABSENT` means the bridge has nothing for it and it must be built.

**Evidence.** Every verdict cites the file and, where a line is known, `file:line`. A path without a line is a file-level fact: the file exists and carries the symbol. Nothing in the inventory is sourced from a progress report, a release note or a chat message. Where a claim could not be checked against the checkout, it says so in the row.

**What counts as proof.** A green build is not proof. A unit test is not proof. Proof is an observable state change in a real system: a row in the audit journal, a task in the database, a packet that arrived, a frame that rendered, a file that hashed the same on both ends. Section 5 states, per phase, the exact evidence that closes it and the evidence that does not.

---

## 2. Coverage inventory

Read at `c6c4c2d`. "The bridge has it" and "a phone can use it" are different questions, so the last column says what is still missing between the two.

### 2.1 Verdict table

| Capability (directive ref) | Verdict | Evidence at c6c4c2d |
| --- | --- | --- |
| Persistent task IDs (§2.1, §7) | PRESENT | `TaskStore.cs:21` — `"task-" + Guid…[..16]`; `Migrations.cs:75-96` |
| SQLite task persistence (§2.1) | PRESENT | `Migrations.cs:75-110` (task, task_step, task_artifact); `BridgeDatabase.cs` |
| Checkpoints and recovery (§2.1, §7) | PRESENT | `TaskStore.cs:124-129`, `:161-188`; `TaskRunner.cs:40-50`; tools `tasks.recover`, `tasks.resolve` (`ToolCatalog.cs:86-87`) |
| Idempotency (§2.1) | PRESENT | `TaskStore.cs:23-27`, `:50-55`; `TaskTools.cs:25`, `:43` |
| Execution leases (§2.1) | PRESENT | `TaskStore.cs:67-77`; taken at `TaskRunner.cs:60`, released at `:99-115` |
| UNKNOWN side-effect handling (§2.1, §7) | PRESENT | `Models.cs:17`; `TaskRunner.cs:92`, `:99`; `TaskStore.cs:174-183`, `:191-218` |
| Audit journal (§2.1, §12) | PRESENT | `AuditJournal.cs:19-30`; table `Migrations.cs:47-60`; per-client actor `ToolGuard.cs:56-59` |
| Permission profiles (§2.1, §12.2) | PARTIAL | `ToolAuthorizer.cs:27-29` (three profiles), `:35-56`; `PermissionSeeder.cs:15-20`; enforced `ToolGuard.cs:63-73` |
| UAC helper (§2.1, §9.4) | PARTIAL | `Bridge.Elevated/app.manifest:7`; `ElevationService.cs`; `tests/uac-verified.json` = **NOT_VERIFIED** |
| HMAC IPC (§2.1) | PRESENT | `ElevatedIpc.cs:49-57`, `:142-146`, `:220-221`; `tests/Bridge.Tests/ElevatedIpcTests.cs` |
| MCP transport (§2.1, §13) | PRESENT | `BridgeHost.cs:128-130`, `:209`; 70 tools in `ToolCatalog.cs` |
| OAuth 2.1 / PKCE (§4.1) | PARTIAL | `OAuthService.cs:82-92`, `:101-122`, `:264-267`; `OAuthEndpoints.cs:93`, `:184`, `:225` |
| The tunnel (§2.3, §13) | PRESENT | `NgrokProvider.cs:53`, `:118-119`, `:162`; `TunnelService.cs:101-165`; `TunnelSupervisor.cs` |
| Desktop capture (§9.1) | PARTIAL | stills only: `DesktopEngine.cs:85-99`, `:101-135`, `:137-145`; tools `ToolCatalog.cs:53-54` |
| Desktop input (§9.2) | PARTIAL | `DesktopEngine.cs:282`, `:314-326`; tools `ToolCatalog.cs:61-65` |
| Filesystem operations (§10) | PRESENT | `FileSystemEngine.cs:43-65` (root allow-list); 13 tools `ToolCatalog.cs:31-43` |
| Process and application management (§11) | PRESENT | `ProcessEngine.cs`; tools `ToolCatalog.cs:45-50`, `:71-73`; `ApplicationsEngine.cs` |
| Network diagnostics (§2.3) | PARTIAL | `NetworkEngine.cs:41-108`; `NetworkContracts.cs:6-12` (Cgnat, DoubleNat, Unknown); `NetworkDiagnosisService.cs` |
| QR pairing (§4.2) | ABSENT | pairing is a typed code: `OAuthEndpoints.cs:242-260`, `OAuthService.cs:222-260`, `MainWindow.xaml:324-328` |
| Device identity and revocation (§4.3) | PARTIAL | `oauth/revoke` `OAuthEndpoints.cs:225`; machine identity `DeviceIdentity.cs:22`; no device record, list, rename or last-seen |
| Account layer (§4.1) | ABSENT | no user table, no identity provider; `oauth_client` `Migrations.cs:125` is a client registration, not an account |
| Per-operation approval queue (§8) | ABSENT | `AwaitingApproval` exists in `Models.cs:19` and is never assigned; no approvals table |
| Event sequencing and cursor sync (§7) | PARTIAL | per-task `seq` `TaskStore.cs:131-149`; `audit_event.ts` indexed `Migrations.cs:59`; no global cursor, no event stream |
| Real-time event channel (§13) | ABSENT | no event feed in `src` (grep for WebSocket and SSE: 0 hits); MCP Streamable HTTP's SSE carries responses only |
| Notifications / push (§8) | ABSENT | nothing in the tree |
| Remote desktop streaming (§9.1) | ABSENT | no capture loop, no encoder, no frame transport, no input event channel |
| Risk classification (§12.3) | ABSENT | only `Mutating` and `RequiresElevation` flags, `ToolCatalog.cs:28-29` |
| Pause and resume (§7, §9.3) | ABSENT | `tasks.cancel` only, `ToolCatalog.cs:85`; no pause/resume in `src` |
| Clipboard transfer (§9.2) | PRESENT (text) | `ToolCatalog.cs:66-67` |
| Session and lock state (§9.4) | PRESENT | `SessionMonitor.cs:10-15`, `:48-59`; tool `desktop.session_state` `ToolCatalog.cs:51` |
| Versioned mobile API contract (§16) | ABSENT | MCP tool schemas plus the token-gated admin API `AdminEndpoints.cs:31-33`; no versioned mobile contract |

### 2.2 What each PARTIAL is missing

**Permission profiles.** The three profiles (Standard, Elevated, OwnerFullTrust) are machine-wide, not per-device: any client holding a token gets the active profile's rights. There is no `desktop.view` versus `desktop.control`, no `files.read` versus `files.modify`, and nothing binds a scope to a paired phone. Directive 12.2's fifteen scopes do not exist in any form, and a modified APK would get exactly what a genuine one gets, which is the thing 12.2 says must not happen.

**OAuth.** The protocol work is real and current: S256 PKCE only, opaque tokens stored hashed, refresh rotation with family revocation, a consent page that is loopback-only on purpose (`OAuthEndpoints.cs:128-182`), and `/oauth/token` on the tunnel origin for the refresh grant only (`BridgeHost.cs:160`). What is missing is the subject: a token identifies a client, not a person and not a phone. There is no device key, no per-device revocation list, no "these are my paired devices" screen.

**Desktop capture.** A still is a screenshot; a stream is a pipeline. The bridge has the first: `CopyFromScreen` with a `PrintWindow` fallback, saved as PNG, plus a real input layer (`SetCursorPos`, `SendInput`, key chords, clipboard). It has no capture loop, no dirty-rectangle detection, no encoder, no frame pacing, no transport and no back-pressure. Every one of those is new code in a new subsystem.

**Desktop input.** The primitives exist and are used by the agent today. What a phone needs on top is an event channel with ordering, coalescing and rate limits, plus the takeover semantics that decide when input is refused.

**Network diagnostics.** The classifier already knows the two things that matter most for this directive: `Cgnat` and `DoubleNat` (`NetworkContracts.cs:6-12`), plus public IPv4, public IPv6, UPnP gateway WAN address and firewall state. What it does not do is verify reachability *from outside* — the directive's "externally verified reachable" state. Nothing in the bridge ever dials itself from the internet, so the honest current states are: local, potentially reachable, CGNAT, double NAT, unknown.

**UAC helper.** The mechanism is solid: a separate `requireAdministrator` binary, an HMAC-SHA256 handshake over a fresh 128-bit nonce on a named pipe, and unit tests for the handshake. Its own evidence file says `NOT_VERIFIED` on a real Windows machine, because a CI runner cannot click a consent dialog. That is honest bookkeeping, and it means the elevated path is the one part of the bridge nobody has yet watched work on hardware.

**Event sequencing.** Per-task step numbers exist and are enough to rebuild one task's history. A phone that was offline for ten minutes needs something else: a monotonic cursor across *all* tasks and audit rows, so it can ask "everything after X". Today the only read is `tasks.list` (limit, newest first) and `audit.Tail(limit)`, which cannot express "since".

### 2.3 What the bridge does not have at all

Stated plainly, because this is the list that decides how far the mobile app is from buildable:

- **No QR pairing.** Pairing is a short one-time code the owner reads on the PC and types into the client. There is no QR payload, no expiry-bound challenge bound to a machine, no device keypair, and no second-device confirmation step. Directive 4.2 is entirely new.
- **No approval queue.** A tool call is allowed or denied at the moment it arrives (`ToolGuard.cs:63-73`). Nothing can stop mid-task, wait for a human, expire, and resume. `AwaitingApproval` is a name in an enum with no writer.
- **No real-time channel of its own.** No WebSocket, no event feed, no long-poll: the phone cannot be told that a task finished, only ask. The MCP transport does use SSE, but for the response to a request, not to push state.
- **No notifications.** No push registration, no device tokens, no sender.
- **No streaming.** See above.
- **No accounts.** One machine, one operator, one active permission profile.
- **No per-device scoping.** A token is a token.
- **No pause.** Cancellation exists; suspension does not.
- **No risk model.** Two booleans on a tool descriptor.
- **No mobile API surface.** MCP tools are shaped for an agent, not for a phone UI: there is no "give me the dashboard state in one call", no pagination, no ETags, no version field.
- **No update path.** An installer, no updater.

### 2.4 The tunnel allowlist, and what it means for phase 1

The tunnel-origin listener is wrapped in a middleware that 404s everything not on a four-item list (`BridgeHost.cs:151-168`): the MCP path, `/pair`, `/health`, and `/oauth/token`. The admin API the dashboard uses answers 404 there on purpose.

Three consequences for the directive:

1. **Every new mobile endpoint is a deliberate edit to that list.** That is good design — the exposed surface is one screen of code — but it means "add a mobile gateway" is not a free action, and the review of each addition is a security review.
2. **The QR flow of directive 4.2 has no path today.** It needs at least a pairing-challenge endpoint reachable from the phone and a status endpoint to poll while the human approves on the PC. Both would be new entries on that allowlist, and the second one must be safe for an unauthenticated stranger holding the URL.
3. **The consent page is loopback-only by design** and must stay that way. Any design that has the phone approve its own pairing over the internet is fighting the existing decision, and the existing decision is right: a consent page that any POST can approve is not a gate.

---

## 3. Risk register

Severity is about the directive's promise, not about code quality. **Critical** means a headline capability cannot be delivered as written. **High** means it can be delivered but the plan or the budget must change. **Medium** means it costs schedule or honesty. **Low** means it is a detail worth writing down once.

### R1 — CGNAT and symmetric NAT make direct inbound impossible for most of his real locations
**Severity: Critical for "from anywhere"; none for LAN.**
The Windows PC is behind whatever the home connection provides, and the phone is behind the carrier. Mobile data in Egypt is commonly CGNAT: the phone has no reachable inbound address at all. The PC's situation varies by ISP and router and has to be measured, not assumed. When either side is CGNAT, no amount of client engineering makes a direct connection work, because there is no address to dial.
**What it breaks.** Directive 2.3 option 2 ("direct authenticated internet connection"), which the phase plan needs in phase 1 to test pairing off-LAN, and phase 6 for remote desktop away from home.
**Cheapest mitigation.** Two-track networking, decided at design time and shown in the UI: LAN path (mDNS/QR with the local address) for home, and an outbound-dialed path for away. For the outbound path, the cheapest honest answer is a free WireGuard overlay (Tailscale's free tier covers 100 devices at zero cost and does its own NAT traversal with relays as fallback). That is directive 2.3 option 3, "an explicitly configured secure VPN/overlay network, if the user chooses", and it costs nothing. It must be disclosed as a third-party dependency in the connection screen.
**How we would know.** A diagnostic that compares the public IP an external echo service sees with the WAN address the router reports. Equal: possibly reachable. Different: CGNAT, direct inbound is off the table. The bridge already has a network diagnosis service to hang this on.

### R2 — The free ngrok tunnel cannot carry a desktop stream, and the arithmetic is not close
**Severity: Critical for phase 6 over the tunnel.**
The free plan gives 20,000 HTTP requests and 1 GB of bandwidth per month and one online endpoint. The address is not the problem: a free account's reserved dev domain survives restarts, which is why the bridge chose ngrok (`NgrokProvider.cs:40-43`). One gigabyte is about 1.6 hours of 720p at 1.5 Mbps, about 29 minutes at 5 Mbps, and roughly 4.8 hours at 500 kbps. A single 30-minute support session at usable quality eats a quarter of the month's allowance. Request count is the smaller problem: one long-lived connection costs one request, but any polling design (every two seconds for a month) is 1.3 million requests.
**What it breaks.** Live desktop viewing and any "leave it connected all day" mode. It does not break task monitoring, provided the transport is event-driven rather than polled.
**Cheapest mitigation.** Never route video through the tunnel. Desktop viewing is LAN-only in v1, or rides the same overlay as R1 (Tailscale carries the traffic without a per-gigabyte meter). Keep the tunnel for control-plane traffic only, and make the connection screen say which path is in use.

### R3 — The tunnel URL is public, so the gateway is exposed to the internet the moment it starts
**Severity: High.**
An ngrok URL is guessable by scanning and is served to anyone who finds it. Everything behind it must therefore be safe against an unauthenticated stranger: pairing endpoints, token endpoints, any admin route, and any static file. The bridge has rate limiting and an authorizer, but the exposure model changes from "localhost" to "internet" the moment the tunnel is on, and that is a different threat model from the one the current security work was written against.
**What it breaks.** Directive 12's "do not expose the Windows gateway publicly by default". It is exposed by default today whenever the tunnel runs.
**Cheapest mitigation.** Pairing challenge with at least 128 bits of entropy and a five-minute single-use TTL, strict rate limits per source, and a per-device keypair so a stolen URL is worthless without the device key. Add a switch that starts the tunnel only when remote access is deliberately turned on.

### R4 — Desktop streaming shares nothing with the MCP tunnel and needs its own transport, encoder and input channel
**Severity: High.**
The bridge speaks MCP over HTTP. Screen video needs capture (DXGI Desktop Duplication or Windows.Graphics.Capture), encoding (Media Foundation hardware H.264, or JPEG/WebP frames), a low-latency transport, and a reverse channel for mouse and keyboard. WebRTC is the obvious answer and the most expensive one in .NET: there is no first-party stack, the managed libraries do not bring an H.264 encoder, and native libwebrtc is a large dependency to ship in an installer that is currently a single NSIS package.
**What it breaks.** Phase 6 as a single phase, and the installer's simplicity.
**Cheapest mitigation.** Two steps, in this order. Step one: a WebSocket channel added to the gateway next to the MCP path, carrying JPEG or WebP frames at 480p to 720p and 5 to 10 fps, adaptive to measured RTT, with input events as small JSON messages on the same socket. That is a few thousand lines, no native dependencies, and it is enough to prove the takeover semantics end to end. Step two, only if step one measures badly: H.264 through Media Foundation with a custom frame protocol, and WebRTC only if a TURN server is ever funded.

### R5 — "One prompt and it connects" contradicts how the bridge installs and runs today
**Severity: High for the product promise; Medium for the function.**
Today the bridge is a Windows GUI application that a person installs with an NSIS installer, launches, and points at a manually pasted ngrok token. It also has to run in the interactive desktop session, because desktop automation and capture need that session; it cannot be moved to a Windows service without losing those capabilities to session 0 isolation.
**What it breaks.** Directive 1's framing of a command center that is simply there, and directive 14's polished first-run experience.
**Cheapest mitigation.** Accept the GUI app and make first run one wizard: sign in to ngrok through its own browser flow instead of pasting a token, auto-start at logon through Task Scheduler (not a service), and put the pairing QR on the first screen after install. Then say it honestly: install once, then one prompt.

### R6 — His phone is the low end of the target, and the directive's floor assumes better
**Severity: High.**
Directive 15 sets the floor at Android 11 with about 4 GB of RAM. His own device is the one that has to run this, and the evidence we have is not encouraging: in the game work, his phone held 15 fps on a scene that a desktop browser rendered comfortably. Live video decode plus a foreground service plus a socket plus a Compose UI is a heavier load than that scene.
**What it breaks.** Phase 6 on his device, and any claim that "it works on Android 11" based on an emulator.
**Cheapest mitigation.** Measure before designing: ask him for the model and run one decode test at 480p, 720p and 1080p. Cap the stream at whatever his device holds at 24 fps with headroom, default to 480p, and treat the emulator as a compile check only. Record the model in the ledger so no later claim drifts.

### R7 — Notifications cannot be delivered while disconnected without a push service
**Severity: High.**
Directive 8 wants notifications for task completion, failures and disconnects, and directive 7 wants recovery after connectivity loss. Android delivers none of that on its own: with no connection there is no socket, and the app cannot be woken without a push message. Push means Firebase Cloud Messaging, which means a Google project, a server key, and a sender that is reachable when the PC is not.
**What it breaks.** The "receive notifications about important events" promise in directive 1, and phase 7's reliability story.
**Cheapest mitigation.** Split the promise. While connected, notifications are local and instant. While disconnected, nothing is promised except a correct state on reconnect, and the settings screen says so. If push is ever wanted, the cheapest form is a small free-tier function that forwards one message per event, which is a new service to run and a new dependency to disclose.

### R8 — There is no account layer, and directive 4.1 assumes one exists
**Severity: High.**
Directive 4.1 asks for account sign-in, multi-device account management, optional MFA, refresh-token rotation and revocation. The bridge has OAuth 2.1 with PKCE for MCP clients, but it is a single-operator local application: there are no user accounts, no identity provider, and no notion of one person owning several computers.
**What it breaks.** Phase 1 as written, and the "sign in" screen in directive 14's list of 23 screens.
**Cheapest mitigation.** Cut the account layer from v1. The unit of trust is a pairing between one phone and one computer, with a device keypair, a device name and a revoke button. "Multiple computers" becomes a list of pairings in the app. That removes an entire identity service, its password reset flows, its MFA and its breach surface, and loses nothing he actually asked for.

### R9 — Approvals are policy decisions today, not a queue a human answers
**Severity: High.**
The bridge decides allow or deny per tool call from permission profiles. Directive 8 needs the third state: a request that stops, waits for a human, expires, and is bound to exactly that operation. That state does not exist, and it has to exist on both sides, including a task state that survives a restart.
**What it breaks.** Phase 4 entirely, and the honest version of "review and approve sensitive operations" in directive 1.
**Cheapest mitigation.** One table and one state. An approvals row keyed to task id, tool name and a hash of the exact arguments, with an expiry and a single-use nonce; a `WAITING_FOR_APPROVAL` task state; and a rule that a changed argument set invalidates the row. The runtime already pauses between tool calls, so the hook exists.

### R10 — "Pause" and "resume" of a running task may not exist as a real state
**Severity: Medium.**
Directive 7 lists pause and resume, and directive 9.3C needs the agent's desktop automation to pause for a human takeover. Cancellation is the easy state; a cooperative pause that stops between tool calls, holds a lease and resumes exactly where it stopped is a different mechanism.
**What it breaks.** Human takeover's exclusive mode, and the pause button in the task screen.
**Cheapest mitigation.** Define pause as "stop before the next tool call, keep the task in PAUSED with its lease intact". For takeover, pause at the tool boundary and refuse to resume the interrupted desktop sequence at all: after a human has touched the machine, the sequence is stale, and the directive already says not to replay it.

### R11 — Remote control stops working exactly when elevation is needed
**Severity: Medium.**
UAC runs on a secure desktop that a normal user-session capture cannot see or drive. So the moment an administrative prompt appears, the phone's view freezes on the last frame and input goes nowhere.
**What it breaks.** Any expectation of administering the machine remotely.
**Cheapest mitigation.** Detect the secure desktop and show a specific, honest state: "approval required on the PC". Never attempt to automate the prompt, and keep the existing UAC helper as the only path to elevation.

### R12 — The gateway is a second HTTP surface on a machine that already has one
**Severity: Medium.**
Directive 2.2 wants a separate "Windows Mobile Gateway". A new listener means a new port, a new TLS story, a new auth stack and a second thing to keep patched. The MCP host already terminates TLS, authorizes, rate-limits and audits.
**What it breaks.** Nothing directly; it doubles the attack surface for no gain.
**Cheapest mitigation.** A scoped route group inside the existing host with its own authorization policy, not a new process.

### R13 — Tool-name risk classification is what exists; directive 12.3 wants operation-level risk
**Severity: Medium.**
The guard classifies by tool. Directive 12.3 says risk must come from the operation and its context, not the tool name, and gives the example of `files.delete` being low risk on a temp file and critical on a system directory. Getting that right needs a classifier per tool with argument inspection.
**What it breaks.** The risk badge on the approval screen, if it is built from tool names.
**Cheapest mitigation.** A per-tool classifier function with the argument set as input, starting with the four tools that matter (file write/delete, shell, process kill, system config), and a default of HIGH for anything unclassified.

### R14 — Version skew between phone and PC has no update path
**Severity: Medium.**
There is an installer and no updater. A phone app that outlives a bridge release will hit an API it does not know. Directive 16 wants compatibility tests between versions; the cheap part is the contract, the expensive part is the fleet.
**What it breaks.** Nothing on day one; everything after the first protocol change.
**Cheapest mitigation.** A version field in every handshake with an explicit refusal message, and a rule that the gateway serves the previous major version for one release.

### R15 — Verification will require hardware that no agent in this environment has
**Severity: High for any "done" claim.**
The acceptance criteria that matter (real phone, real Windows machine, real network) cannot be executed by an agent working in a Linux container. Directive 19 is right that a claim without that evidence is worthless, and directive 21 makes physical verification a minimum.
**What it breaks.** Any phase marked complete without him in the loop.
**Cheapest mitigation.** Split every acceptance criterion into "agent-verifiable" and "user-verifiable", and never close a phase on agent evidence alone. The ledger records who verified what, with the date.

### R16 — An unsigned app that captures the screen and runs shell commands looks like a remote-access trojan to antivirus
**Severity: Medium.**
Screen capture plus keyboard injection plus a hidden shell is the exact behaviour profile Defender and third-party AV flag. An unsigned NSIS installer already triggers SmartScreen. The first false positive on his machine will look like the product is broken.
**What it breaks.** Install trust, and any distribution beyond his own PC.
**Cheapest mitigation.** Code signing is the real fix and costs money. Without it: keep the installer and binary stable in name and publisher, document the Defender exclusion he may need, and never add persistence mechanisms (services, registry run keys) that raise the score.

### R17 — A sleeping or shut-down PC is an unreachable agent, and Wake-on-LAN cannot cross NAT
**Severity: Medium.**
The command center's promise is a live agent. A laptop that sleeps at night is a dead agent, and there is no remote wake over CGNAT.
**What it breaks.** "Check on it from anywhere" at the exact moment he would want to.
**Cheapest mitigation.** A power setting the installer offers: never sleep while plugged in. And an honest state in the app: "computer offline since 23:41", not a spinner.

### R18 — Two phones, one machine: concurrent sessions are untested territory
**Severity: Low.**
Directive 17.3 asks for simultaneous mobile sessions. The bridge was built for one operator; concurrent control sessions on one desktop, with a takeover by one and an automation run by the other, is a state machine nobody has designed.
**What it breaks.** Phase 7's multi-device tests.
**Cheapest mitigation.** Allow one control session at a time and queue or refuse the second with a clear message. Viewing can be shared; control cannot.

### R19 — Scope: 23 screens, 10 phases, one person, and a bridge still in pre-release
**Severity: High (opportunity cost, not technology).**
The directive is a full product. Phases 1 to 5 are a few months of careful work; phase 6 is more; phases 7 to 8 are the part everyone underestimates. Meanwhile the bridge itself is at 0.3.0-pre with its own security block still open.
**What it breaks.** The bridge's own release, if mobile work starts before the gate.
**Cheapest mitigation.** The gate in section 6, held literally. And a rule for activation: no mobile phase starts while the bridge has an open critical security item.

---

## 4. Where the directive is wrong or unbuildable as written

1. **4.1 Account sign-in assumes an identity provider that does not exist.** Building it is a separate project with its own security obligations (password reset, MFA, breach handling). Nothing in the rest of the directive needs it. Dropping it changes one screen and removes a whole service.

2. **2.3's "direct-first" ordering cannot be satisfied by the phase plan.** Option 2, a direct authenticated internet connection, is the one that fails most often, and phase 1 needs it to test pairing away from home. Either phase 1 is explicitly LAN-only, or an overlay lands before phase 1. As written, phase 1's deliverable ("a real Android device can securely pair with a real Windows Bridge") is only demonstrable on the same Wi-Fi.

3. **Section 8's notifications have no delivery path.** No push service is mentioned anywhere in 22 sections, yet three of the ten notification categories are about events that happen while the phone is away.

4. **Section 9 is one phase for two products.** Capture, encode, transport, decode, input mapping, takeover semantics, secure-desktop boundaries, and a second render pipeline on Android. It should be at least three phases with its own gate.

5. **Section 5's "battery-conscious connection mode" fights section 13's live event channel.** A persistent socket and a foreground service are the opposite of battery-conscious; the honest design is connect-on-open plus a low-frequency presence check, and it should be written down as the tradeoff rather than promised as a mode.

6. **Section 12.3 says risk comes from the operation, not the tool name, but the bridge classifies by tool.** Either the classification layer is in phase 4's scope (it should be) or the risk badges will be wrong on day one.

7. **Section 3.1's ML Kit barcode scanning is an unnecessary dependency.** ZXing decodes a QR offline with no Google Play Services, which matters on a device that may not have them.

8. **Section 21's "no hidden relay dependency" and 2.3's option 4 are in tension with "from anywhere".** The directive resolves it at the very end ("from anywhere the configured network architecture permits"), which is the honest wording. It should be in section 1 too, so nobody reads the vision and hears "from anywhere".

9. **Nothing in the directive says what happens to a running task when the PC sleeps, reboots or the app is closed.** The runtime lives in the app process; a task in flight dies with it. The bridge already handles this correctly and honestly (a Running task becomes `Unknown` with a reason on the next start, `TaskStore.cs:174-183`), which makes it stranger that section 7 never mentions it: the phone has to render that state, and the user has to be able to resolve it (`tasks.resolve`).

10. **Section 18 puts hardening in phase 8, after remote desktop.** The security review has to happen before the internet-facing surface is built, not after.

11. **Section 4.2's QR flow collides with an existing, deliberate security decision.** The OAuth consent page is loopback-only because a consent page reachable from the internet is not a gate (`OAuthEndpoints.cs:128-182`, comment at `BridgeHost.cs:148-150`). A QR pairing flow that lets the phone authorize itself over the tunnel would undo that. The flow has to keep the human at the PC as the approver, with the phone polling for the result, and that is a different design from "both devices complete cryptographic identity verification" as written.

12. **Every mobile endpoint is a change to a four-route allowlist.** `BridgeHost.cs:151-168` 404s anything on the tunnel origin that is not the MCP path, `/pair`, `/health` or `/oauth/token`. That is the right shape, and it means the mobile gateway's surface is a reviewed list rather than whatever the framework happens to mount. The directive never mentions this list, and its phase 1 assumes the surface grows freely.

13. **The directive treats "device" as a thing that exists.** Today a paired phone is an OAuth client name and a bearer token. There is no device record, no keypair, no last-seen, no rename, no revoke button beyond revoking a token. Section 4.3's device management screen has no data behind it until that table exists.

---

## 5. Phased plan with acceptance criteria

Every phase lists what proves it done, in observable evidence, and what does not count. Phases map one-to-one onto the directive's own 0 to 9.

### Phase 0 — Discovery and architecture (this dossier is its first half)
**Goal.** A verified map of what exists, a threat model, an API contract, and a network decision.
**Starting point from the code.** Section 2 is the first half of this phase and it is already done: 31 capabilities classified, of which 14 are present, 8 partial and 9 absent outright.
**Proves it done:**
- Every capability in section 2 carries PRESENT/PARTIAL/ABSENT with a file, and a line where the line matters, so a second person can re-run the check from the row alone.
- An API contract where every endpoint states request, response, auth, scope, failure, idempotency and timeout behaviour.
- A threat model with at least one control per STRIDE class, each naming the file that enforces it.
- A network decision matrix with measured facts from his actual connection: public IP versus router WAN IP, and whether a phone on mobile data can reach the tunnel URL at all.
- A streaming transport decision with numbers from a prototype on the Windows machine, not from vendor claims.
**Does not count:** a document that cites the release notes. A diagram with no file behind it.
**Verified by:** agent for the code rows; him for the network measurements.

### Phase 1 — Secure pairing foundation
**Goal.** A phone that is trusted by one computer, and can be untrusted again.
**What has to be built first.** A device table and a QR challenge, neither of which exists. Pairing today is a typed one-time code (`OAuthService.cs:222-260`), a token is issued to a client name, and the tunnel allows exactly four paths (`BridgeHost.cs:157-160`). The QR payload, the polling status endpoint and the device record are all new, and two of them touch the allowlist.
**Proves it done:**
- A QR shown by the real dashboard is scanned on the real phone, the PC displays the phone's identity, a human approves, and the audit journal contains one pairing event naming both fingerprints.
- The same QR scanned a second time is refused, and the refusal is in the log with the reason.
- A pairing request replayed byte-for-byte is refused.
- A device revoked from the dashboard gets a 401 on its next call; the exact request and response are in the evidence file.
- The pairing challenge expires: a QR older than its TTL is refused with the TTL in the message.
**Does not count:** an emulator, a mocked dashboard, or "the token endpoint returned 200".
**Verified by:** him (physical phone and PC), with the agent checking the audit rows afterwards.

### Phase 2 — Read-only command center
**Goal.** The phone shows the truth about the machine.
**What has to be built first.** A read path. There is no event stream, so either the phone polls `tasks.list` and the audit tail (cheap, and adequate for phase 2) or a cursor-based event feed is added now. Polling first is the smaller mistake: it proves the state machine before the transport is optimised.
**Proves it done:**
- The task list on the phone matches `SELECT id, status FROM tasks` on the PC at the same moment: same IDs, same states, no extras.
- Killing the bridge while the app is open makes the app show "computer offline" within one heartbeat, not a stale green.
- On reconnect the app fetches only events after its cursor, and a duplicate count of zero is shown from the client's own dedupe counter.
- A task that was RUNNING when the bridge died is displayed as `UNKNOWN` with its last known step, not as completed.
**Does not count:** a screenshot of a happy path. Sample data.
**Verified by:** agent for the reconciliation logic; him for the offline test.

### Phase 3 — Remote command execution
**Goal.** He can start, watch and stop work from the phone.
**Proves it done:**
- A command typed on the phone produces one audit row with actor `client:<device>`, one task id, and the tool's real result.
- Cancelling a running task leaves the task CANCELLED and the child process gone from the process list.
- The phone is put in airplane mode mid-task; on reconnect the task shows its true terminal state and the audit journal shows exactly one invocation of the side-effecting tool.
- A command whose arguments are malformed returns the runtime's real error text, not a generic failure.
**Does not count:** a task created by curl.
**Verified by:** him; agent checks the audit rows.

### Phase 4 — Approval and security center
**Goal.** Sensitive operations stop and wait for a human, and only that human, for that operation.
**What has to be built first.** The approvals table, the state writer, and the binding. The task state name already exists and nothing writes it (`Models.cs:19`), and `TaskRunner` has the exact seam: the checkpoint before a side effect at `TaskRunner.cs:74` is where a task can stop and wait without losing its place.
**Proves it done:**
- A delete-file request from the phone lands in `WAITING_FOR_APPROVAL`, the approval screen shows operation, target, risk, required scope and expiry, and approving it runs the operation exactly once.
- Rejecting leaves the file in place and the task FAILED with reason "rejected".
- An approval used after its expiry is refused, with the expiry in the message.
- An approval minted for task A is refused when presented for task B, and the refusal is a 409 in the evidence.
- A modified APK that calls the same endpoint without the approval scope gets 403, proven by calling the endpoint directly with the device token.
**Does not count:** hiding a button in the UI.
**Verified by:** agent for the API-level refusals; him for the screen.

### Phase 5 — File and process management
**Goal.** Real transfers and real process control, scoped.
**Proves it done:**
- A 50 MB file transferred from phone to PC has the same SHA-256 on both ends, shown side by side.
- A cancelled transfer leaves no partial file at the destination, or leaves a `.part` that the file browser marks as incomplete.
- `../../Windows/System32` in a destination path is refused by the server, and the refusal names the scope rule.
- Terminating a process from the phone removes it from the process list, and the app says "terminated", not "closed".
- A file operation appears in the audit journal with actor, path and result.
**Does not count:** a transfer that worked once on localhost.
**Verified by:** agent for the path refusals; him for the real transfer.

### Phase 6 — Remote desktop (split into 6a, 6b, 6c)
**6a — view only.** Proves it done: the phone renders the PC's actual desktop at a measured frame rate and latency at three quality levels on LAN, with the numbers in the ledger; the capture stops when the view closes, proven by CPU returning to its pre-session baseline. Nothing of this exists today: the bridge takes stills (`DesktopEngine.cs:85-145`), and there is no frame path at all.
**6b — input.** Proves it done: a tap on the phone activates the correct item at 1080p; typing in Notepad arrives correctly including shifted characters; a drag selects text; input is refused when the session is view-only.
**6c — takeover semantics.** Proves it done: starting a takeover writes an audit row; in exclusive mode a scripted automation step does not execute while the human is in control; on release, the interrupted sequence is not replayed, and the task is marked `RECOVERING` then either resumed from a fresh observation or failed with a reason.
**Does not count:** an emulator, a still image, a recorded video, or "it felt smooth".
**Verified by:** him, with numbers the agent records.

### Phase 7 — Notifications and reliability
**Goal.** It behaves under real network conditions.
**Proves it done:**
- Airplane mode for 60 seconds, then reconnect: state correct within 5 seconds, zero duplicate events, zero replayed side effects.
- Force-stop the app, reopen: task list restored from the server, cursor resumed.
- Restart the bridge: the app recovers without a re-pair.
- Two phones: both show the same tasks; the second control session is refused with a clear message.
- A notification for a completed task arrives while the app is in the background and connected, and opens the exact task.
- Disconnected: the app says so, and does not claim to have notified him.
**Verified by:** him.

### Phase 8 — Hardening and release
**Proves it done:**
- Every threat-model item has a test that would fail if the control were removed.
- A grep of the log directory for the device token, the ngrok token and the pairing secret returns zero hits.
- Performance measured on his phone: cold start, steady memory over 10 minutes of streaming, battery percentage per 10 minutes, all recorded.
- A signed APK with the signing key held by him, and the release notes state the SHA-256.
- The installer works on a clean Windows install with no .NET preinstalled.
**Verified by:** him for the physical checks; agent for the log and hash checks.

### Phase 9 — Future expansion
Feasibility documents only: iOS (needs a Mac and a $99/yr account, neither of which he has), tablets, wearables. No code until the core is stable.

---

## 6. The activation gate

The directive may be activated when all of these are true. Until then, no Android code.

- [ ] The bridge's current release is published and its own acceptance criteria are met.
- [ ] No open critical security item in the bridge.
- [ ] This dossier's inventory rows have all been verified against the release commit, not against a working tree.
- [ ] The three decisions below are made by him.
- [ ] A physical Android device and a Windows machine are available for the phases that need them, and it is written down who runs them.
- [ ] The network facts are measured, not assumed: public versus WAN IP at home, and whether mobile data can reach the tunnel at all.

**The three decisions.**
1. **Account layer or not.** Recommendation: no accounts in v1; pairings only. Removes a service and its entire security surface.
2. **Remote access path.** Recommendation: LAN first, free overlay (Tailscale) for away, no relay we pay for. This is the only zero-cost path that survives CGNAT.
3. **Streaming approach.** Recommendation: JPEG/WebP over a new authenticated socket in the gateway, at a low frame rate, first; H.264 or WebRTC only after measurement proves the cheap version insufficient.

---

## 7. Open questions for him

1. What phone is it exactly (model, Android version, RAM)? The performance floor depends on it, and the game work suggests it is weaker than the directive's assumed floor.
2. Is his home connection behind a public IP or the ISP's NAT? A single visit to an IP-checking page from the PC answers it, and it decides whether "from anywhere" is possible without an overlay.
3. Does he want the phone to be able to do administrative things, or is "approve it on the PC" acceptable? This decides whether the UAC boundary stays a wall or becomes a workflow.
4. Is a third-party overlay network acceptable if it is the only free way to reach the PC from outside? It is disclosed, optional, and removable.

