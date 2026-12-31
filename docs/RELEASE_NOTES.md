# Release notes - v1.20.0

Published 2026-12-31 as tag `v1.20.0`, cut from `main`.

## What this one is for

The bridge is Rust now, in the part that matters: the tools, the gate, the journal and the conversation are served by a
second process that the host starts, and the host asks it rather than doing the work itself.

- **Twenty-eight tools in the Rust core.** Status, twelve filesystem tools, `shell.run`, `process.list` / `details` /
  `kill`, nine browser tools over the native-host pipe, and `chat.post` / `read` / `threads`. The same HTTP door and the
  same MCP surface (`POST /mcp`, JSON-RPC: initialize, tools/list, tools/call, ping), both through one dispatch, so the
  gate, the waiting list and the audit journal are one implementation rather than two.
- **One writer of the conversation.** Chat writes go through the core: the dashboard and the phone ask it, and so do the
  host's MCP chat tools. Attachments came first, with the host's own rules (25 MB, nothing empty, the inbox's refused
  extensions, bytes stored under their SHA-256), so retiring the host's write path took nothing away from anyone.
- **The host starts the core.** At boot the host generates a token it never writes down, picks a free port, starts the
  core from its own folder, waits for `/core/health`, and stops it on exit. The core ships in the installer, so the
  installed layout always has one.
- **The registry is the contract.** `core/registry/tools.json` is read by the core at compile time and checked against the
  host's own tool surface by a test. That test found ten tools whose arguments had drifted apart during the port -
  `content` against `text`, `timeout_seconds` against `timeout_ms`, `max` against `cap` - and they are reconciled: a call
  written from the registry works on either core.
- **What "the core is down" means.** It is a child of the host, so it means the host is down. The one exception is a build
  with no core binary beside the host (a dashboard-only or development build): there the host says so in its log and
  serves the conversation itself. In the shipped installer the binary is always there.

## Measured, not estimated

Both cores, measured on the Windows runner in the same CI run that built this installer, and the Rust core on Linux too.
These are the numbers the port is worth arguing about:

| | Rust core (Windows) | Rust core (Linux) | .NET host (Windows) |
|---|---|---|---|
| Shipped binary | 1,462,272 bytes (1.39 MiB) | 1,632,784 bytes (1.56 MiB) | 40,811,792 bytes (38.9 MiB) in its folder |
| Startup to first answer | 76 ms | 5 ms | 1,622 ms |
| Idle memory | 6,136 K | 2,864 K | 93,642,752 bytes (89.3 MiB) |

The core is about 1/28th of the host's bytes, starts in about a twentieth of its time, and idles at about 1/15th of its
memory. It is also not doing everything yet: the host still serves the tools that were never in the port order, and the
window, the tunnel and the phone page are still .NET.

## What the tests proved

- The core's own suite: 28 tools, the registry, the gate, the journal, the pending list, the pipes, the store. On both
  platforms, in the same job that measures it.
- The migration is proven on a real file, not a fresh one: `core/tests/fixtures/chat-before-the-port.db` was written by
  the .NET host's own migrations and its own `ChatStore.Add`, and a test reads a message out of it, then posts beside it
  and checks the old message is still first and still whole.
- The cutover: a write that goes through the core leaves the host's chat table empty, a core that refuses or does not
  answer returns a sentence and writes nothing, and a message that cannot be written never disappears.
- End to end with the real binary: the host starts the core, a dashboard post goes through it, the core writes it into the
  shared `bridge.db`, and the host reads it back.
- The installer installs, upgrades and uninstalls with the core in it, and the uninstall takes the core with it.

## What this one does not do

- **Not every tool is in the core.** The catalog is larger than the port order; what is not ported is served by the host,
  and the split is visible: a tool the core does not carry answers `404 not in this core`.
- **A few arguments are refused rather than honoured by the core.** A named search root, a chosen shell, a working
  directory, a whole process tree to kill, a process name filter, and a hash inside `stat`. Each says so in a sentence
  instead of quietly doing something else; they are on the list for the next pass.
- **The name and the icon are still the owner's pick.** Nothing is renamed in the repository, the installer, the window
  title or the executable, and no icon is set.
- **The OpenAI door on the tunnel origin, phone-side changes to the confirmation gate, and a public address on by
  default** are all still in their safe state, waiting for his word.

# Release notes - v1.19.0

Published 2026-12-31 as tag `v1.19.0`, cut from `main`.

## What this one is for

One product to look at, and a conversation worth having.

- **A design system.** Every colour, font size, corner radius and padding in the window is a token now: two palettes
  (dark and light, switched from the header and remembered), one measurement scale, one elevation shadow tinted by the
  palette. Nothing in a view writes a value of its own, and tests fail the build when one tries. The light theme
  actually swaps - the first version moved the switch's own label and left the window dark, because a static resource
  is resolved once.
- **States.** Hover, pressed, disabled and selected already existed; the keyboard did not. Buttons and tabs draw a
  focus ring in the accent, from their own templates, so the approve and deny buttons say where Return will land.
- **The inputs stop drawing themselves.** Text boxes, the password box and every checkbox were stock Windows chrome:
  a white composer on a dark window, white squares beside each permission. They are palette-driven now.
- **The phone page on one palette.** One `:root` block of 40 variables, and every page asks it - the shell, the pairing
  page, the spent-link page, the error panel, the log box, the input, the skeleton. The manifest and the theme-color
  meta tags are the only literals left, held to the background by a test.
- **Chat, properly.** Threads: the rooms are on the left and picking one changes what a post is addressed to. Message
  states: what you typed is on screen, in "sending", before the first byte goes out, and a message that fails stays
  there with its reason and a Retry. Attachments: files stored content-addressed in the bridge's data directory, the
  same file twice is one file, and the shapes that turn "a file arrived" into "something ran" are refused before
  anything is copied. Unread: kept in the bridge, not the window, so a message that arrives while the dashboard is
  closed is still counted when you open it - the tab reads "Chat (3)" and the title bar carries the count.

## What the tests proved

- 751 unit tests. The design system's rules are tests: no colour literal outside the palettes, no measurement literal
  in a view, both palettes define the same keys, every interactive control draws a focus ring, the phone page writes no
  colour outside its token block, and the manifest's colour equals the page's background.
- Chat: threads are addresses (the route test posts into two rooms and reads one back), a failed send keeps its text
  and retries the same text, an attachment is found from its message and comes back as bytes, a program is refused,
  and unread survives the window being closed and reopened.
- The Windows probe photographs the window in both themes and drives the real confirmation flow, including the
  keyboard focus ring. It is what caught the focus-ring regression: `FocusVisualStyle` built, passed every test on
  Linux, and threw the moment a control took keyboard focus on Windows.

## What this one does not do

- The public address is still off by default, the OpenAI door is still closed on the tunnel origin, and the phone
  cannot change the confirmation gate. Those are the owner's decisions and they are waiting for him.
- The name and the icon are still his pick; nothing was renamed.
