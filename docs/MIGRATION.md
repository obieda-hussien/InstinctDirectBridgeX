# Moving the rest of the product to Rust

The core is done and shipped: 28 tools, the gate, the journal, the browser pipe and the conversation, in a binary that is
1,462,272 bytes, answers in 76 ms and idles at 6,136 K on Windows, against a .NET host that is 40,811,792 bytes in its
folder, 1,622 ms and 93,642,752 bytes. This is the plan for the rest of it.

## What is still .NET

Measured from the tree, not estimated:

| Project | Files | Lines | What it is |
|---|---|---|---|
| Bridge.Mcp | 80 | 14,206 | the server surface: admin API, phone page, pairing and OAuth, the MCP endpoint, the OpenAI door, the tool implementations, the browser host, the tunnel supervisor |
| Bridge.Core | 56 | 6,055 | stores (tasks, chat, mobile commands), migrations, configuration, security, the journal |
| Bridge.Dashboard | 26 | 3,500 | the WPF window |
| Bridge.Engines | 16 | 1,891 | the Windows engines: processes, the browser pipe, the elevated helper, the tunnel |
| Bridge.Desktop | 11 | 1,428 | tray, single instance, autostart |
| Bridge.Server | 9 | 381 | the entry point, the CLI, native-host mode |
| Bridge.Elevated | 4 | 235 | the UAC helper |

About 27,700 lines and 90 HTTP endpoints (44 GET, 46 POST) across seven projects. Two things stay out of scope because
they are not .NET: the browser extension and the OmniLink Java sidecar.

## The phases

### Phase 1 - the server surface

Everything an HTTP client talks to: the admin API the dashboard uses, the routes the phone page calls, pairing and the
OAuth token flow, the tunnel supervisor, the tasks store, the mobile command queue, the OpenAI-compatible door, and the
MCP endpoint with the whole catalog rather than the 28 tools the core carries.

- Roughly 12,000 of the 14,206 lines in Bridge.Mcp plus the stores in Bridge.Core.
- Reuses what exists: the HTTP door, the registry, the gate, the journal, the pending list, the browser pipe and the chat
  store are already Rust; this phase adds routing, the stores that are still missing, and TLS.
- The three parts that carry risk: TLS (below), the tunnel supervisor (process lifetime, which the installer test already
  taught us about), and the OAuth/pairing flow (crypto correctness, and it is the door a phone uses).
- Realistic cost: 3 to 5 weeks at the pace the core went, with the risk concentrated in those three.

### Phase 2 - the UI

A native Rust window with no WebView, reaching parity with the WPF dashboard: the tabs, the chat view with its states,
the tool cards, the confirmation prompts, the pairing QR, the log view, the tray and the autostart entry.

- 3,500 lines of WPF plus 1,428 of desktop plumbing, but the line count is the smaller half of the cost: the states,
  the design tokens, and the CI probes that photograph the window and drive it are the real work, and the probes are
  PowerShell automation against a WPF window - they get rewritten, not ported.
- Realistic cost: 4 to 6 weeks.

### Phase 3 - the remainder

The Windows engines (processes, the browser pipe, the elevated helper), the CLI, and then removing .NET from the
installer's payload: three Rust binaries where there were three .NET ones, and the .NET runtime leaves the download.

- About 2,100 lines plus the installer work.
- Realistic cost: 1 to 2 weeks.

Total: 8 to 13 weeks, which is in line with the 3 to 4 month estimate the owner was given for the whole move, and the
part with no precedent (the tools, the gate, the journal, the pipes) is already behind us.

## The dependencies, measured before they are taken

Every number below is a release build with this project's profile (`opt-level = "z"`, LTO, stripped), on Linux.

| Probe | Size | What it means |
|---|---|---|
| A hello-world binary | 281,088 | the floor, for comparison |
| The same with rustls and a served handshake | 1,908,104 | TLS costs about 1.6 MB. There is no smaller honest option: the tunnel origin and the phone page are HTTPS, and hand-writing TLS is not a thing to do |
| The same with egui and eframe, one window with text and a button | 4,461,920 | a native immediate-mode UI costs about 4.2 MB |
| The same, with a kill-on-close job object (windows-sys), on the Windows runner | 203,264 against 105,984 for the same hello-world there | the job object costs about 95 KB. The probe also proves it works: the job is created, kill-on-close is set, and a spawned child is assigned to it |
| The same, asking a public address a question over TLS (rustls client and webpki-roots) | 1,279,424 outside the core; 2,486,296 against 2,468,600 in it | about 975 KB on a hello-world, and 17,696 bytes on the real core, because rustls is already linked for its own doors. The in-core number is a lower bound for now: nothing calls the tunnel yet, and LTO is entitled to drop what nothing reaches. It gets measured again when the supervisor is wired to a route |
| Slint | not measured | its Linux build needs fontconfig, which this box does not have. I will not quote a number I could not produce; it gets measured on the Windows runner before it is chosen |

For scale: the .NET host's folder is 40.8 MB. TLS plus a UI toolkit is about 6 MB of the 40.8, and the rest of the
savings come from not shipping a runtime at all.

## Where the port stands

Written down here because the order stopped matching the list once the routes were read closely.

In the core, serving or ready to: TLS on the doors a phone and the tunnel reach (certificate and key from the host,
about 0.8 MB on the crate), the routing table with a 404 that names the routes it has, the admin door with its own
token and its own key, the database module, the tasks store read side behind `/admin/tasks`, and - as the first of the
admin routes that write a store of their own - the confirmation switch, whose `settings` row the core now writes and the
host only reads.

What the rest of the admin surface actually needs, and why it is not next in list order: most of those 53 routes
read state the host owns rather than a store of their own. The mobile status route is the clearest case - it composes
the enabled switch, the LAN address, the tunnel's public URL, the live pairing code, the waiting commands and the
paired sessions, and every one of those is host state. Porting that route before the tunnel supervisor exists would
mean either a route that answers half a picture or a second copy of the tunnel state, and the second copy is exactly
what "one writer per store" forbids.

So the order inside phase 1 is: the tunnel supervisor and its state (the job object included), then the mobile status
route and the rest of the phone's routes on top of it, then the pairing and OAuth routes, then the full tool catalog.
The route count in SERVER-SURFACE.md still says what has to move; this section says what has to exist first.

## Rules this plan keeps

- The gate and the journal stay in front of every door. A route added in Rust goes through the same `dispatch` the
  tools already go through.
- One writer per store. Chat is the core's; each store that moves keeps exactly one writer, and the .NET side stops
  writing it in the same release that moves it.
- Nothing gets a second implementation while it is being ported. .NET keeps serving what is not yet ported, and the
  split stays visible: a route the core does not carry answers `not in this core`.
- Every release note carries the measured before-and-after for size, memory and response time.
