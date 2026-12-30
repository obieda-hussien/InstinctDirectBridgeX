# Release notes - v1.18.0

Published 2026-12-31 as tag `v1.18.0`, cut from `main`.

## What this one is for

The window behaves like a product instead of a set of executables.

- **The launcher.** Opened while the bridge is not running, the dashboard no longer just says it cannot reach it.
  A card at the top of the Status tab starts the host that shipped beside it, with the same data directory the
  window is already reading, and says what happened in the same place: started and reconnecting, refused by
  Windows, or no host beside this window. Then it retries the admin API a dozen times rather than giving up after
  one call.
- **The first run.** An install whose journal is empty leads with START HERE and three steps in the order that
  works: pair an agent, open the phone page once from a phone on the same WiFi, turn on internet access only if it
  is needed. One recorded tool call ends the first run for good - a restart does not bring it back.
- **The phone page** carries a sticky bar of section chips, built from the cards that actually rendered, with the
  waiting count on its own chip. The bar sits under the header when the page scrolls, measured rather than guessed.
- **A banner that could hide.** The public-address card used to be nested inside the "something is waiting" branch,
  so a bridge reachable from the internet with an empty queue said nothing about being exposed. It renders whenever
  the tunnel is up.

## What the tests proved

- 714 unit tests, including the launcher's sentences, the first-run rule, and a new check that every `{Binding}`
  in the dashboard window names a property that exists - WPF resolves bindings at run time and says nothing when
  the name is wrong, so a card could ship with a binding typo and still build green.
- The phone page is photographed by CI for the first time, at 360 pixels wide, and the browser test asserts what
  only a browser can: every chip resolves to an element, the waiting chip carries its count, a press moves the
  page, and the bar clears the header when scrolled.
- The launcher card and the first-run card are photographed too: the job stops the host and drives the window with
  UI Automation to capture the launcher, and captures the first-run card in the first seconds of the run, before
  the probe's first tool call ends it for good.
- The Windows job now pins the version it builds before building, so a checksum commit landing on `main` mid-run
  can no longer make a correct installer look stale. That failure happened once and cost a run.

## Still open, by the owner's decision

The product name and icon. Nothing has been renamed: the installer, the window title, the executable and the
installer's Start-menu entry all still read Instinct Direct Bridge X, and no icon is set. The shortlist with
meanings, collisions and domain state is with him.

# Release notes - v1.17.0

Published 2026-12-30 as tag `v1.17.0`, cut from `main`.

## What this one is for

One registry, four doors, and a phone that can see it.

1.16.0 gave the bridge a browser. This one makes the same tools reachable the ways people actually reach them,
and puts the state of the machine on the owner's phone.

- **The OpenAI door.** `POST /v1/tools` and `POST /v1/tools/call` speak the function-calling shape an OpenAI
  client already understands, over the same registry the MCP door uses. Both go through `ListToolsAsync` and
  `CallToolAsync`, so a tool cannot exist on one door and not the other: a tool added to the catalog appears
  everywhere, and a tool that needs the owner's confirmation asks for it on every door.
- **The CLI door.** `--tools` lists, `--tools --json` lists machine-readably, `--skill` prints a generated
  SKILL.md built from the live catalog, and `--tool <name> --args <json>` runs one call. Calls from the CLI are
  journalled under the client name `cli`, so the log says which door a call came through.
- **The journal says which door.** Every tool call records `door openai`, `door cli` or `door http`. When the
  owner asks what the agent did, the answer now includes how it got in.
- **The phone page** carries the browser line, a "what is guarded" card, an "already answered" grants card and a
  conversation card. The guarded card is read-only on purpose: a phone that can switch off the gate is a worse
  gate. The waiting list still shows each request and lets him approve the ones that are a phone decision, with
  a signature from the paired device and an audit row for every answer.
- **Chat.** Messages from the phone or the dashboard go through `chat.post`, `chat.read` and `chat.threads`,
  land in the `chat_message` table (migration 9) and show up in the dashboard's new Chat tab. Posting is a
  write, so it is in the catalog as mutating and in the journal like everything else.

## What is closed and stays closed

- **The OpenAI door is off on the tunnel origin by default.** `Security.PublishOpenAiDoor` is `false`, the
  tunnel allow-list does not carry the route, and three config tests fail if either changes without the other.
  Turning it on later is one setting and a test, not a refactor.
- **`scripts/secrets_tree.py`** runs in CI over the whole tree. It reads every file it can open, refuses a
  credential-shaped string, and fails the build instead of reporting a count.
- **The rate limiter** covers the OpenAI pair and the phone page's script, manifest, service worker and icons,
  so a caller cannot dodge the bucket by moving to a static path.

## The one step that is not automatic

Nothing. This release has no step that needs the owner's machine: the installer, the extension and the phone
page all come from the same install, and the two switches that were left alone stay where they were.

## What the tests proved

- The full unit suite, green, plus the Windows job that builds the installer, installs it, upgrades it and
  uninstalls it.
- The dashboard pictures: the probe now selects the Chat tab by name and photographs it, so a tab the walk
  misses cannot quietly go unchecked, and the comparison is layout-only (a coarse grid over the top band), so
  live values and variable-length lists stop reading as changes.

# Release notes - v1.16.0

Published 2026-12-30 as tag `v1.16.0`, cut from `main`. `Directory.Build.props` says 1.16.0 / 1.16.0.

## What this one is for

The bridge gets a browser.

Until now the agent could see the machine but not the thing the owner actually works in. 1.16.0 adds a Chrome
and Edge extension, a native host that Chrome starts itself, and seven `browser.*` tools behind the same
catalog, the same permission profile, the same confirmation gate and the same audit journal as every other tool.

- **The extension** is MV3 with a pinned key, so its id is fixed and the host can name it exactly. It asks for
  `tabs`, `scripting`, `downloads` and `nativeMessaging`, and nothing else: no cookies, no history, no
  bookmarks, no passwords. It answers `hello`, `status`, `open`, `read`, `scroll`, `hover`, `click`, `type` and
  `download`.
- **The native host** is the same signed executable in `--native-host` mode. Chrome's framing on stdin/stdout,
  a named pipe only this account can open, and a second pipe the bridge speaks first on, so a tab can be opened
  without waiting for a poll.
- **The tools**: `browser.status`, `browser.tabs`, `browser.open`, `browser.read`, `browser.scroll`,
  `browser.hover` are reads; `browser.click`, `browser.type` and `browser.download` are mutating and ask the
  owner first. A selector that matches nothing is `browser.not_found`, never a quiet success, and the text
  `browser.type` writes is never in the journal.
- **The installer** copies the extension into `%LOCALAPPDATA%\InstinctDirectBridgeX\browser-extension` and runs
  `InstinctBridgeX.exe --register-browser-host`, which writes the native-host manifest and points the Chrome,
  Edge and Chromium keys at it. Uninstall walks the same list backwards.
- **The dashboard** shows a BROWSER card and, under it, the folder to pick and the one step to take. The state
  comes from the status call the dashboard already makes, so the card costs no extra requests.

## The one step that is not automatic

Chrome decides what it loads. Open `chrome://extensions`, turn on Developer mode, press **Load unpacked** and
pick `%LOCALAPPDATA%\InstinctDirectBridgeX\browser-extension`. Once per browser; it stays after that, and the
card turns green by itself because the extension says hello when the browser starts.

## What the tests proved

- 677 unit tests, including the gate's approve-then-run path over the same routes the dashboard's confirmation
  card uses, and the manifest the browser actually reads.
- A Windows job builds the installer, installs it, upgrades it and uninstalls it, and checks that all three
  registry keys point at the manifest.
- A Windows job loads the extension into a real Chromium and drives a page through the bridge: open, read,
  click (waiting for the owner's confirmation and approving it mid-call), type, and the journal rows.

# Release notes - v1.15.9

Published 2026-12-28 as tag `v1.15.9`, cut from `main`. `Directory.Build.props` says 1.15.9 / 1.15.9.

## What this one is for

One correction to the shell rule in 1.15.8, and it is the owner's own bug report.

The rule "a line whose effect cannot be read asks first" was right; the list of lines it could read was too
short, and one comparison was wrong. In practice:

- `printf`, `sed`, `awk`, `tee`, `sort`, `wc`, `jq`, `npx`, `ForEach-Object` and every tool spelled with its
  extension - `where.exe`, `curl.exe` - counted as verbs nobody had written down, so ordinary work asked for
  approval. `printf '%s\n' '<Arabic>'` came back as a confirmation request instead of output, which is how
  the Linux CI run found it.
- `Get-Content -Encoding UTF8` asked, because the switch test looked for `-enc` anywhere inside a word.
- `python3 -c "print(1)"` asked, because the line was split on the parentheses inside the quoted code and the
  verb came out as `1`.

What changed: a verb is normalised before it is compared (path stripped, `.exe`/`.cmd`/`.bat`/`.com`/`.ps1`
removed, lowercased); the everyday verbs are all on the list; a switch has to be the word `-enc` or a prefix
of `-encodedcommand`, never a fragment of `-Encoding`; and a quoted argument stays part of the word it belongs
to, so a command's verb is the command.

The rule itself is unchanged: a verb nobody wrote down, a variable, a call operator, `iex`, or a decoded
command still asks first.

## What the tests proved

- Fifteen everyday lines - Arabic through `printf`, `sed -e`, `awk`, `tee`, `jq`, `npx`, `python3 -c`,
  `node -e`, `where.exe`, `curl.exe`, `Get-Content -Encoding UTF8`, `ForEach-Object` - ask for nothing.
- `$c='Remove-Item'; & $c path`, `iex`, `-EncodedCommand`, `& $env:TEMP\x.ps1` and an unknown verb all ask.
- The Linux encoding probe that caught this runs green, along with the rest of the suite.

## Still yours to do

Nothing. If a line you use every day still asks, tell me the verb and it goes on the list.

---

# Release notes - v1.15.8

Published 2026-12-28 as tag `v1.15.8`, cut from `main`. `Directory.Build.props` says 1.15.8 / 1.15.8.

## What this one is for

Five defects, four of them found by reading the code rather than by using it. None of them had been noticed
in a release because none of them leaves a mark: they fail quietly.

**A request the gate could not read ran unguarded.** The tool guard is the only thing between a paired client
and every tool on this machine, and it works by reading the request body. It read bodies up to two megabytes
and passed anything larger straight to the transport - so a three-megabyte `tools/call` naming
`filesystem.write_text` executed with no profile check, no confirmation and no journal row, and Kestrel's own
default would have accepted thirty megabytes of it. Now: `Server.MaxRequestBodyBytes` (8 MiB) is enforced by
Kestrel itself, so an oversized body never reaches the application; every body that does reach the guard is
parsed; and a body the guard cannot parse is refused in the same `isError` envelope as every other refusal,
with a journal row. The two-megabyte number was the guard's own parse limit, never the product's, so nothing
legitimate that worked before is refused now - the phone's file upload raises the limit for itself, by name.

**A corrupt command queue was read as an empty one.** If `mobile.commands.json` could not be parsed, the read
answered "nothing waiting", and the next instruction the phone sent wrote that empty list over the file: every
waiting instruction and every answer gone, without a word. Now a file that cannot be parsed is set aside under
a name that says what it is (`mobile.commands.corrupt-<time>.json`), the queue starts again, and the page and
the dashboard say what happened. If the file cannot even be moved, the write is refused and the bytes stay
where they are - overwriting them is the one outcome that destroys the owner's instructions.

**An instruction that was taken and dropped disappeared.** A claimed command was deleted after a day. It is
now closed as `abandoned`, with the reason on the phone: "Whoever took this never finished it, so it was
closed after a day." A queue and a fault look different now, which is the point.

**Only the session that claimed an instruction can answer it.** `commands.complete` now takes the name of the
worker and refuses an answer from anyone else - the phone was otherwise readable as answered work that the
answering session never did.

**The shell analyser's dead rule, and the rule that replaces it.** `UnambiguousDestructiveTokens` held the
entry `"-recurse -force"`, which could never match: the line is split on spaces before comparison. The
comment above it claimed `echo rd` would ask; the code never asked. Both are fixed, and the rule is now the
one the owner asked for: a line whose verb this file cannot read - a variable, a call operator, a decoded
blob, a verb nobody wrote down - asks first, instead of passing because it does not look like a delete.

Also: a task started from the phone that throws now records the failure instead of going silent, and
`docs/SHA256SUMS.txt` is written by the release that builds the installer, so the README's verification step
has a line for the version it just handed you.

## What the tests proved

- A three-megabyte `tools/call` for `filesystem.write_text` is read and held for confirmation, and no file
  appears on disk; a nine-megabyte one is refused before the application sees it; `initialize` and a body that
  is not JSON-RPC are answered as they should be.
- A corrupt queue file is set aside with its bytes intact and the next instruction lands; a corrupt file that
  cannot be set aside stops the write and keeps its bytes; a claimed-and-dropped command is closed with a
  reason and still shown; an answer from a session that did not claim the command is refused.
- `$c='Remove-Item'; & $c path`, `iex`, `-EncodedCommand` and an unknown verb all ask; `echo hello`,
  `git status` and `Get-ChildItem -Recurse` do not.
- 625 unit tests, the browser run, the dashboard probe and the silent installer, all green.

## Still yours to do

Nothing for this release. If a shell line you use every day starts asking for approval, that is the new rule
working; tell me the verb and it goes on the list of ones the analyser can read.

---

# Release notes - v1.15.7

Published 2026-12-28 as tag `v1.15.7`, cut from `main`. `Directory.Build.props` says 1.15.7 / 1.15.7.

## What this one is for

Two changes to the block the owner copies into his agent, and one of them is the reason for the release.

**The prompt says how often to look at the queue.** The pasted block now ends with:

> The queue: I type instructions on my phone and they wait here. If you have no always-on connection
> or push to this bridge, call commands.list every 5 minutes and answer what is waiting with
> commands.claim and then commands.complete. If you do have one, no polling is needed.

It is short enough to paste and it says the condition plainly: poll only when there is no persistent
connection or push, and then every five minutes. The same sentence is in the setup document an agent
fetches instead, step 5 under "If you are an agent, do this in order", so an agent following either one
gets the same instruction.

**Five minutes, and nothing says two.** There was no two-minute interval anywhere in the bridge to
change: the cadence was never stated before this release. It is stated once now, at five, in the two
places an agent reads it.

## What the tests proved

- The dashboard probe presses "Copy agent prompt" and reads the clipboard back: the block arrives whole,
  with the cadence line and the install document address in it, and it is not a stale clipboard.
- The prompt is asserted as text in the unit tests, including that it says five minutes and never two.
- The setup document is asserted to carry the same instruction.

## Still yours to do

Paste the new block into your agent once. An agent that already has a live connection does not need to
poll, and the line says so.

---

# Release notes - v1.15.6

Published 2026-12-28 as tag `v1.15.6`, cut from `main`. `Directory.Build.props` says 1.15.6 / 1.15.6.

## What this one is for

Three things the phone page was missing.

**Send the same text on Telegram.** Under the composer, next to Send, there is now a second way out: a
link that opens the agent's Telegram chat with what you typed already in the message box. It appears
when there is text and disappears when there is not. The address is built in the browser from the text
alone - nothing else travels in it, no token, no session, no key - and it is cut at the URL's own ceiling
on whole characters, so Arabic and emoji are never split and the page says how much of a long message
Telegram takes. The queue still keeps all of it.

**The queue says what is waiting.** A count above the list - "1 instruction is still waiting for the
agent" - and the same count in the dashboard's phone card, with how long the oldest has been there. What
the agent answers still comes back to the page the way it did; nothing about that changed.

**A real Windows toast when an instruction arrives.** The person at the machine may have the page closed.
A new instruction now raises a Windows notification with the text. The script that raises it is a fixed
file and the text arrives in a file of its own, so nothing typed is ever part of a command line, and a
toast Windows refuses is journalled with the reason instead of failing silently.

## What the tests proved

- The browser run against a live bridge on Windows: 75 checks, including that the link carries
  `راجع البريد\nوابعتلي ملخص ✅` back out of the href byte for byte, that it holds the message and no other
  parameter, that a 900-character Arabic message is cut with a stated limit, and that the toast attempt
  lands in the journal - Windows took it there (`mobile.toast shown`).
- 608 unit tests, including the page shipping the button hidden with a dead href, and the script naming
  exactly one outside address, as a link, never as somewhere it sends data.
- The silent install, start, uninstall, reinstall and upgrade-over-previous runs, all green.

## Still yours to do

Open the phone page and press Send with something typed, then long-press the Telegram button and look at
the address: it starts `https://t.me/instinct_telegram_bot?text=` and the rest is your own words, encoded.
If Windows does not show the toast, the journal says why - Windows notifications for PowerShell are off.

---

# Release notes - v1.15.5

Published 2026-12-28 as tag `v1.15.5`, cut from `main`. `Directory.Build.props` says 1.15.5 / 1.15.5.

# Release notes - v1.15.5

Published 2026-12-28 as tag `v1.15.5`, cut from `main`. `Directory.Build.props` says 1.15.5 / 1.15.5.

The dashboard is a WPF window, so "does it still render" is not a unit test. Until now the only record of what
it looked like was a CI artifact, which expires - and a layout that changed by accident looked exactly like a
layout that changed on purpose.

## Every tab is a picture in the repository

The probe walks the dashboard's tabs and captures each one; those captures are now saved as
`docs/dashboard/<tab>.png` and committed on `main`, so what the window looked like at a commit is in the
repository. `tests/dashboard_shots.py` compares each new capture with the committed one and fails when a tab
moved more than the threshold - 3% on a branch, 15% on `main`, where the pictures are committed anyway so the
next run compares against what this one saw.

## The handoff is one tap on a phone

The pairing line the page shows now has a button that uses the phone's share sheet when the browser has one -
the share sheet has the chat with the agent in it, so the line goes straight there - and falls back to the
clipboard where it does not.

The page cannot send the line by itself: it has no account, no address for the agent and no channel that is not
the person holding the phone. One tap into a share sheet is as close to "nothing from him" as a page can get.

## Nothing left that asks him to open a file

The one message in the dashboard that said "set Tunnel:PublicHostname" now points at the Connect button
instead. Nothing in the window tells him to edit a config file or read a log.

## Verified on this build

Windows end-to-end on `34ef761`, all three jobs green, and the run committed the twelve tab captures as
`docs/dashboard/01-tab.png` … `12-tab.png` (commit `e3386fc`). Unit tests: 607 on Linux, 602 on Windows.
Installer `InstinctDirectBridgeX-1.15.5-setup.exe`, 212,601,234 bytes, sha256
`860b23eb9bacc696aa360b7b605e2f1b652a2ec5c663818ca774aa152b5ec547`.

## Still open on the owner's side

- Open the address the dashboard shows, on the same WiFi, and tap the handoff button. One certificate warning
  the first time, Advanced then Proceed.
- Press **Turn on notifications** and let a task finish.

---

# Release notes - v1.15.4

Published 2026-12-27 as tag `v1.15.4`, cut from `main`. `Directory.Build.props` says 1.15.4 / 1.15.4.

# Release notes - v1.15.4

Published 2026-12-27 as tag `v1.15.4`, cut from `main`. `Directory.Build.props` says 1.15.4 / 1.15.4.

Pairing was four steps: open the dashboard, press **Create pairing code**, copy the code, copy the address -
and the code he did copy at midnight had expired by the time it was used. The page he already has open now
carries the whole thing.

## One line, one paste

The phone page shows a card with a single line:

```
https://192.168.1.7:8788/install.md
code: 4f1c9a7e2b6d8035aa (one use, expires 14:52)
```

One button copies it. The agent reads the document and redeems the code once.

- The plaintext code lives on disk for its five minutes - the hash is what `/pair` redeems, and a hash cannot
  be shown to anyone - and it is deleted the moment the code is redeemed or a newer code replaces it, so the
  page never shows a code that would be refused.
- Not through the tunnel: there a provider terminates TLS and reads the traffic, and a live code is a
  credential for as long as it lives. On his own network the page is sealed to his phone's key.
- It is a read, not a new write path from the phone. Nothing on that page can mint a code, pair a client or
  start anything.

## Why not a private handoff file in his Drive, or a status URL on his ngrok domain

Both were considered first, and neither works without him doing something.

- **Drive:** the bridge has no Google client and no Drive credentials of its own - there is no Drive code in
  the repository at all. Adding one needs an OAuth consent on his machine, which is the manual step this is
  trying to remove.
- **A stable URL:** his ngrok dev domain is stable, so the address is findable. But anything served there is
  readable by whoever finds it, and a one-time code read by a stranger is a stranger who pairs first. A
  secret path does not fix it either: the tunnel provider logs every request path, so the secret would sit in
  its request log - the same leak the design avoids everywhere else.

## Verified on this build

Windows end-to-end on `21a2b8f`, all three jobs green. The browser test now does what he will do: mint a
client code, open the page on the local-network address, read the handoff line off the page, press the copy
button, and check the clipboard holds exactly that line - 64 checks in total. Unit tests: 607 pass on Linux,
602 on Windows. Installer `InstinctDirectBridgeX-1.15.4-setup.exe`, 212,601,258 bytes, sha256
`37d182048de474738f291fcc97494cb1103a5ae14606f95a21d22b6188a102ff`.

## Still open on the owner's side

- Open the address the dashboard shows, on the same WiFi, and press **Copy the line** on the page. One
  certificate warning the first time, Advanced then Proceed.
- Press **Turn on notifications** and let a task finish.

---

# Release notes - v1.15.3

Published 2026-12-26 as tag `v1.15.3`, cut from `main`. `Directory.Build.props` says 1.15.3 / 1.15.3.

# Release notes - v1.15.3

Published 2026-12-27 as tag `v1.15.3`, cut from `main`. `Directory.Build.props` says 1.15.3 / 1.15.3.

Two small things that were dead ends, and one that was a lie.

## The agent prompt no longer refuses when the tunnel is off

The button that copies a paste-ready prompt needs an address for the agent to fetch. It only ever used the
tunnel's, so with the tunnel never connected it answered "no public origin for an agent to fetch" - which
reads as a bridge that cannot do this, on a machine that has an address on the local network an agent on the
same WiFi can reach directly.

- The tunnel is still preferred, because an agent may be anywhere.
- The local-network address is the fallback, and the line under the button names the address it copied, so
  the owner can see which one he is handing over.

## The pairing card is shorter, and the probe stops stepping over the QR

The hint under the phone card grew to four clauses when it started naming the local address, and on a small
window that pushed the pairing code below the fold. It is two sentences now: the address, and the one
certificate warning to expect. The dashboard probe also swept the tab in 240-pixel steps and never captured
the 200-pixel QR whole, which it reported as "the camera could not read it"; the sweep moves 160 pixels at a
time over thirty steps.

## Verified on this build

Windows end-to-end on `d2ed669`, all three jobs green: the mobile page (62 checks in a real browser, including
the local-network pass and the setup document read there), the dashboard (including the pairing QR decoding to
the address the bridge hands out), and the installer. Unit tests: 604 pass on Linux, 599 on Windows.
Installer `InstinctDirectBridgeX-1.15.3-setup.exe`, 212,600,206 bytes, sha256
`915245d2b4cd23d388f93341e63e9573e7408b4605db96746e05af54140529e8`.

## Still open on the owner's side

- Open the address the dashboard shows, on the same WiFi. One certificate warning, Advanced then Proceed.
- Press **Turn on notifications** and let a task finish.

---

# Release notes - v1.15.2

Published 2026-12-26 as tag `v1.15.2`, cut from `main`. `Directory.Build.props` says 1.15.2 / 1.15.2.

# Release notes - v1.15.2

Published 2026-12-27 as tag `v1.15.2`, cut from `main`. `Directory.Build.props` says 1.15.2 / 1.15.2.

The tunnel's door and the phone's door were the same port, and every agent-facing path answered 404 from
outside because of it.

## Two doors on one port

`Tunnel:OriginPort` defaulted to 8788, and so did `Mobile:LanPort`. Both doors are loopback on the same port,
and the route gate is chosen by port - so the phone page's gate, which allows `/`, `/m` and `/install.md` and
nothing else, caught every request the tunnel client forwarded. From the internet: `/pair`, `/mcp`, `/health`
and `/install.md` all 404, while the phone page worked perfectly. An agent following a setup document the
bridge was generating correctly the whole time could not get in, and the failure looks exactly like a tunnel
fault.

- `Tunnel:OriginPort` is 8790 now. The config file never wrote it, so no install needs a migration.
- If the two ever collide again, the bridge repairs itself at startup: it moves the origin to the first free
  port from 8790, writes it into `bridge.config.json`, and logs one line saying what it was, what it is now
  and why. Nothing for the owner to edit, and the next start reads the repaired value.
- A `Server:Port` collision is repaired the same way. A bridge that will not start is worse than one on a
  different port.

## The setup document reaches both addresses

- `/install.md` is served on the tunnel origin and on the local-network address. It was refused on the local
  one, which is the address the dashboard now hands out.
- A request on the local-network port is answered with that port's address, not the tunnel's: an agent on
  this network told to configure itself against a public address it does not need cannot connect.
- The document now says which address to use, what the certificate warning on the local address means, the
  401 and 409 the phone page answers with, and what is not supported.
- It also says the two kinds of code are not interchangeable: the 18-hex **client code** redeemed at `/pair`
  (five minutes, one use, for an agent), and the 8-character **phone code** opened at `/m/pair` (ten
  minutes, one use, for the phone page).

## The test that keeps the document honest

It boots the host, fetches the real document, then asks that same host for every path the document names -
`/health`, `/mcp` without a token, `/pair` with a code that was never minted, `/pair` with a real one and then
again, `/m`, `/m/state.json` - and compares each answer with the status and the error string the document
prints. A second test walks the port the tunnel client actually knocks on and asserts `/install.md`,
`/health`, `/mcp` and `/pair` all answer there and only `/admin` is refused. A third proves the repair: two
doors on one port, the host starts anyway, and the config carries the new value.

## Verified on this build

Windows end-to-end on `055d7a9`, all three jobs green:

- the mobile page, 62 checks in a real browser: the local-network pass reads `/install.md` there and asserts
  the address it states, the port refuses `/admin/mobile`, `/mcp`, `/health` and `/pair`, and the phone pairs
  and draws its page on that address.
- dashboard renders, drives the bridge, and its cost is measured.
- installer installs, upgrades over a running build and uninstalls; user data survives both.

Unit tests: 604 pass on Linux, 599 on Windows. Installer `InstinctDirectBridgeX-1.15.2-setup.exe`,
212,600,231 bytes, sha256 `6cdf04536c44a595a1105fe821299fdd1d3a83a7732692567905bee595293d7d`.

## Still open on the owner's side

- Open the address the dashboard shows, on the same WiFi. One certificate warning, Advanced then Proceed.
- Press **Turn on notifications** and let a task finish.

---

# Release notes - v1.15.1

Published 2026-12-26 as tag `v1.15.1`, cut from `main`. `Directory.Build.props` says 1.15.1 / 1.15.1.

# Release notes - v1.15.1

Published 2026-12-26 as tag `v1.15.1`, cut from `main`. `Directory.Build.props` says 1.15.1 / 1.15.1.

Two questions a phone exists to answer, and the page answered neither: how far along is the thing that is
running, and what happened to what I asked for.

## A running task says how many steps it is through

The steps were already drawn as a list, which tells the owner whether a job is moving only if he counts them
himself. Each task now carries the counter - **2 of 3 steps** - and a bar beside it.

- The bar is a real `progressbar`: `aria-valuenow`, `aria-valuemax` and a label, so a screen reader gets the
  same fact a glance gets.
- It goes green when the task completes and red when it fails, and the header's own bar is untouched: the
  progress bar is called `pbar` on purpose, because the page header is the element called `bar` and a
  progress rule on that name would have shrunk the header to six pixels and hidden the device name.

## A command from the phone shows where it got to

"waiting for the agent" does not say whether that is ten seconds or ten minutes, and that difference is the
whole question when the owner is away from the machine. Every instruction he sends now has a line under it:

- **waiting for the agent** · sent 3m ago
- **the agent is on it** · started 2m ago
- **done** · finished in 2m
- **failed** · failed after 3m

The words are the store's own states, and the times come from the three timestamps it already keeps, so the
line is a fact rather than an impression.

## Verified on this build

Windows end-to-end on `5bbda16`, all three jobs green:

- the mobile page, 61 checks in a real browser, including the local-network pass from 1.15.0.
- dashboard renders, drives the bridge, and its cost is measured.
- installer installs, upgrades over a running build and uninstalls; user data survives both.

Unit tests: 601 pass on Linux, 596 on Windows. Installer `InstinctDirectBridgeX-1.15.1-setup.exe`,
212,600,585 bytes, sha256 `d22de4a62909ef919ccc3b44ed3f4259e554f8df4bb23efa4904955a5250e988`.

## Still open on the owner's side

- Open the address the dashboard shows, on the same WiFi, and confirm it fills in. One certificate warning,
  Advanced then Proceed.
- Press **Turn on notifications** and let a task finish.

---

# Release notes - v1.15.0

Published 2026-12-26 as tag `v1.15.0`, cut from `main`. `Directory.Build.props` says 1.15.0 / 1.15.0.

# Release notes - v1.15.0

Published 2026-12-26 as tag `v1.15.0`, cut from `main`. `Directory.Build.props` says 1.15.0 / 1.15.0.

Two things here. The phone page can now be reached on his own WiFi, without the tunnel - and the reason the
page never filled in turned out to be in the bridge, not in the tunnel.

## The page never filled in because it could not register its key

The page draws nothing until the bridge accepts the key it makes for itself. Three routes read the session
cookie by its unprefixed name whatever the scheme was. Over https the cookie is `__Host-bridge_mobile`, so
the session was found on one line and not found on the next: the key registration answered
`401 no session to attach the key to`, and the page sat on its skeleton. The page said so itself once the
browser test started printing what it had written: *"This page did not load: the page key was refused:
HTTP 401"*.

Every origin the owner actually uses is https - the tunnel always was, and the local network is now - so this
is the "page does not fill in" he reported from the beginning, and it survived 1.14.1 because the browser
test ran with TLS off, where the unprefixed name is the right one. The test now runs the bridge with TLS on,
which is the shape he runs.

- One helper reads the session token under the name the cookie actually has, and a test pins that to the
  scheme.

## The phone page on his own WiFi, with the tunnel as the way in from outside

A phone on the same network can talk to this machine directly. That is the path the dashboard now hands him,
because it needs no account, no provider, and has nothing in the middle that can rewrite a resource.

- A third listener on port **8788**, serving the phone page and nothing else. The route check is
  segment-aware, because a plain prefix would let `/mcp` through; the admin API, the setup document and the
  health endpoint are not on this port at all.
- It answers only clients on this machine's own subnet - the request's addresses are compared against the
  adapter's own mask - and a foreign or public address gets 404.
- It serves **https** with the bridge's own certificate, and the certificate now carries this machine's
  local-network addresses in its subject alternative names, so a stored certificate that does not cover the
  current address is replaced. A plain-http page on `192.168.x.y` is not a secure origin: no WebCrypto, no
  service worker, no Secure cookie, and the page is built on all three. The cost is one certificate warning
  on the phone, once - **Advanced**, then **Proceed** - and the dashboard says so.
- The dashboard shows the address to open as `https://192.168.x.y:8788/m`, in the same line it used to fill
  with a tunnel link, and the sentence under it starts with that address. The tunnel card now says what it
  is: the way in from outside this network, and optional.
- The listener exists whether the page is on or off, so turning the page on needs no restart; while it is
  off every request on that port answers 404, exactly as the page's own path does.

## Verified on this build

Windows end-to-end on `05e0eb1`, all three jobs green, and the browser test now runs the bridge with TLS on:

- the mobile page, 61 checks in a real browser: pairing over the link and over the QR, the address bar left
  clean, the key registered, the sealed payload, approving and denying a held write, the composer round
  trip, the upload, and the local-network pass - a private https address handed out, `/admin/mobile`, `/mcp`,
  `/install.md` and `/health` all refused on that port, a phone-shaped browser pairing there, generating its
  key, and drawing the page instead of a skeleton.
- dashboard renders, drives the bridge, and its cost is measured.
- installer installs, upgrades over a running build and uninstalls; user data survives both.

Installer `InstinctDirectBridgeX-1.15.0-setup.exe`, 212,600,562 bytes, sha256
`a604e69ef25e28e3d5274cbc3814344040296c4741b85f6e1038f6b5896ff924`.

Unit tests: 599 pass on Linux, 594 on Windows.

## Still open on the owner's side

- Open the address the dashboard shows, on the same WiFi, and confirm it fills in. One certificate warning,
  Advanced then Proceed.
- Press **Turn on notifications** and let a task finish.

---

# Release notes - v1.14.3

Published 2026-12-26 as tag `v1.14.3`, cut from `main`. `Directory.Build.props` says 1.14.3 / 1.14.3.

# Release notes - v1.14.3

Published 2026-12-26 as tag `v1.14.3`, cut from `main`. `Directory.Build.props` says 1.14.3 / 1.14.3.

This one is about the phone page reaching the computer, and about nothing opening or spending itself. What a
partner may reach did not change.

## The page's own script was being refused by the page's own policy

The page's script and the watchdog ride in the document instead of as files, because a tunnel answered the
script file with its own warning page. Inline scripts are allowed by hash, and the hash was taken over the
bytes in the source file. An HTML parser turns every newline into LF before it builds a script's text, so on a
checkout with Windows line endings - which is how the installer is built - the policy named a hash of
different bytes and the browser refused the script exactly as it would refuse an injection.

That is the "skeleton that never fills in" from the owner's phone, arriving by a second route: the tunnel was
fixed in 1.14.1, and the script that would have drawn the page was still being blocked.

- Every inline script now goes through one helper that normalises to LF before it is hashed and before it is
  written into the document, so the two can only agree.
- A test walks every inline script in every document a phone can be handed and hashes the text the way the
  browser will. On the Windows runner it failed before the fix with the CRLF hash printed in the message.

## The page a QR code opens has its script

The route for a scanned code served the page with the script placeholder still in it: the link page got its
script, the QR page got nothing. A scanned code only exists in the fragment the browser keeps to itself, so
that document is the only thing that can post it - and it sat on "Reading the code you scanned" for ever.
Both pairing documents are now built by the same pair of methods.

## A pairing link cannot be spent by a prefetch

Chrome prefetches a URL pasted into the address bar. The link used to spend its code on the GET, so the
prefetch ate it and pressing Enter landed on "that code has expired" with minutes still left on it.

- Opening the link renders a confirm page and spends nothing; the page's own POST spends the code.
- A spent or expired link is not a dead end: it says what happened, where to press **Create pairing code**, and
  offers the page again.
- The link and the QR page both end at the same place: one POST, one session, one redirect.

## Connect is a press, not a setting

The dashboard offered "Reconnect automatically after a restart", already ticked. Pressing Connect is what
recorded it, so the switch was effectively on without anyone choosing it.

- The switch is gone from the window.
- Pressing Connect no longer records anything for the next start. The tunnel opens when it is pressed and
  closes itself after four hours; nothing brings it back on its own.

## A refused key registration says so, and stops

A phone that registered its key while the bridge refused it retried nine times in ninety seconds and then
showed nothing. Now a refused registration ends in one sentence with the status and the bridge's own words,
and a 409 gets exactly one retry instead of a loop.

## Verified on this build

Windows end-to-end on `fddc43f`, all three jobs green:

- mobile page, real browser, 51 checks, including the four that reproduce the tunnel (a script answered with
  HTML, a data call answered with HTML, a blocked key registration, the skip header on every call) and the
  pairing paths: the link spends nothing on the GET, the page's POST lands on the bridge, a scanned code pairs
  and lands, the code leaves the address bar, and a used code is refused the second time.
- dashboard renders, drives the bridge, and its cost is measured.
- installer installs, upgrades over a running build and uninstalls; user data survives both.

Unit tests: 584 pass on Linux, 579 on Windows. Installer `InstinctDirectBridgeX-1.14.3-setup.exe`,
212,598,115 bytes, sha256 `f959b4b8d8ac3f99c2ea0fecbf4e5ef6af9dc3fc8558018ed1988d8836a5a191`.

## Still open on the owner's side

- Open the phone page once and confirm it fills in, on this build.
- Press **Turn on notifications** and let a task finish, so the notification path is proven on his phone.

---

# Release notes - v1.14.1

Published 2026-12-26 as tag `v1.14.1`, cut from `main`. `Directory.Build.props` says 1.14.1 / 1.14.1.

# Release notes - v1.14.1

Published 2026-12-26 as tag `v1.14.1`, cut from `main`. `Directory.Build.props` says 1.14.1 / 1.14.1.

Two things from the owner's phone: a page that never filled in over the tunnel, and a public address that
could open itself. Nothing about what a partner may reach changed.

## The page over a tunnel fills in

Opened through the public address, the phone page showed its skeleton and stayed there. The tunnel in front of
it - a free-tier one - answers any browser request that does not carry its skip header with **its own warning
page, HTTP 200, text/html**. The first call the page makes is the one that registers its state key, so the
warning page arrived instead of JSON, the key was never registered, every later call answered 409, and the
page sat there for ever.

- Every call the page makes carries that header now, through one helper, including the service worker's.
- A reply that is HTML instead of JSON says so on the phone instead of being swallowed.
- The shell carries a watchdog: if nothing has drawn after six seconds it says the page did not finish
  loading and offers a reload. It is the one inline script on the page and its hash is in the policy, because
  a script whose job is to report a script that never arrived cannot be a file that can fail to arrive.
- The bare tunnel host answers with a redirect to the page now. It used to be a 404, which read as "the
  bridge is broken" to the person who tried it.

## A public address never opens by itself, and it closes by itself

The bridge recorded when the owner had connected the tunnel by hand and used that record to bring the tunnel
back at every start - including after an upgrade, with nobody at the keyboard. That is how a machine is still
reachable from a hotel room three days after it was left.

- It never opens itself now. The record produces one journal row: it was on last time, it needs a press.
- A public address closes itself after four hours (`Tunnel.AutoCloseHours`, `0` turns that off), with a journal
  row when it does.
- The phone page says it at the top: the host, since when, and the time it closes.

## Verified on this build

Windows end-to-end on `3ba8b5b`. The mobile job drives a real browser through 44 checks, including the four
that reproduce the tunnel: a script answered with HTML, a data call answered with HTML, a blocked key
registration, and the presence of the skip header on every call - each ends in a sentence on the page, not a
skeleton. Pairing, approving, denying, the composer round trip, the upload and the QR path all still pass.
The installer installs, upgrades over itself and uninstalls; the dashboard renders and drives the bridge; 581
unit tests pass.

---

# Release notes - v1.14.0

Published 2026-12-26 as tag `v1.14.0`, cut from `main`. `Directory.Build.props` says 1.14.0 / 1.14.0.

# Release notes - v1.14.0

Published 2026-12-26 as tag `v1.14.0`, cut from `main`. `Directory.Build.props` says 1.14.0 / 1.14.0.

A file can go from the phone to the computer now. Nothing about what a partner may reach changed: read,
folders, files into the inbox, and a screenshot with your approval for each one.

## Send a file from the phone

The page could ask for work and answer a request. It could not hand over a file, which is the other half of
doing anything real from a phone. There is a card now: pick a file, send it, and it lands in the same inbox a
partner writes to, with the newest five listed back on the page so you can see it arrived.

What the inbox already enforced, it enforces here too:

- **One directory, one file per request.** A name carrying a separator, a drive letter, a traversal, a
  control character or a device name is refused, not cleaned up. A name that had to be repaired was a name
  that was trying something.
- **Nothing is overwritten.** A second file called the same thing becomes "report (2).pdf".
- **Nothing executable is accepted.** `.exe`, `.bat`, `.ps1`, `.js`, `.msi` and the rest of that family are
  refused by extension, with the reason on the page.
- **Whole or not at all.** The bytes are written to a `.part` and moved into place only when they are all
  there, so a dropped connection never leaves a truncated file with a real name.
- **64 MB per file**, and every upload is a journal row naming the file and the phone that sent it.

Nothing that arrives is opened or run. It is a file in a folder you open.

## Verified on this build

Windows end-to-end on `61c3abc`: the mobile job drives a real browser through pairing, approving a held write,
denying another, the composer round trip (write, claim once, answer, read it back), the notifications card, the
upload (a file lands and is listed; a `.exe` name is refused with its reason) and the QR path - 40 checks, all
green. The installer installs, upgrades over itself and uninstalls; the dashboard renders and drives the
bridge; 577 unit tests pass.

---

# Release notes - v1.13.1

Published 2026-12-26 as tag `v1.13.1`, cut from `main`. `Directory.Build.props` says 1.13.1 / 1.13.1.

# Release notes - v1.13.1

Published 2026-12-26 as tag `v1.13.1`, cut from `main`. `Directory.Build.props` says 1.13.1 / 1.13.1.

The phone's notifications, made honest. Nothing about what a partner may reach changed: read, folders, files
into the inbox, and a screenshot with your approval for each one.

## A notification that says which case it is

There was one sentence for everything - "something on the bridge is waiting for you" - and it opened the page
at the top whatever had happened. Now:

- **Needs your approval** - a request is held, and tapping it lands on the card that holds it (`/m#waiting`).
- **The computer answered** - the answer to something you asked from the phone is ready (`/m#commands`).
- **A task finished** - work on the machine reached a final state.

The push still carries no text. The worker opens the sealed page with the key this browser made and never
exported, reads a small hint inside it, and says what it found. The push service learns that a phone was told
something happened, and nothing about what.

## Turning it on is a press

Notifications used to be requested on the first visit. There is a card now: what state the phone is in - on,
off, or refused by the browser and how to undo that - and a button that asks. On an iPhone it says what iOS
requires: add the page to the Home Screen first.

## The page's own writes were being refused

The guard that decides a write came from this page compared the whole `Origin` string, scheme included, and
Chromium sends `Origin: null` for a form post from this page. A phone on the tunnel - https in the browser,
http at the origin port - was refused with "that request came from another site", which would have broken the
composer, the notes and the redirect buttons on a real phone. The guard compares the host now, and when the
browser has no usable origin it reads `Sec-Fetch-Site`; the SameSite=Strict session cookie remains the thing
that actually stops another site.

## Verified on this build

Windows end-to-end on `ea3ddc5`, 38 browser checks in the mobile job: pairing, approving a held write, denying
another, the composer round trip (write, claim once, answer, read it back on the page), the notifications card
and its state line, and the QR path. The installer installs, upgrades over itself and uninstalls; the
dashboard renders and drives the bridge; 577 unit tests pass.

What a runner cannot prove: that a push actually arrives and what it says on a lock screen. That needs a real
phone with a push service.

---

# Release notes - v1.13.0

Published 2026-12-26 as tag `v1.13.0`, cut from `main`. `Directory.Build.props` says 1.13.0 / 1.13.0.

# Release notes - v1.13.0

Published 2026-12-26 as tag `v1.13.0`, cut from `main`. `Directory.Build.props` says 1.13.0 / 1.13.0.

Work can start from the phone now. Nothing about what a partner may reach changed: read, folders, files into
the inbox, and a screenshot with your approval for each one. There is still no write path from the phone.

## The phone can ask the computer for something

The phone page had two verbs: approve a request, and leave a note for a session already running. Starting
anything new meant picking an entry from a list saved on the machine first.

There is a box on the page now. Type what you want - "how much space is left on C:", "summarise today's
inbox" - and it goes into a queue on the bridge. The agent on this machine claims it with `commands.claim`,
does the work with the tools it already has, under the profile and the confirmation gate it already has, and
writes the answer back with `commands.complete`. The page shows each instruction with its state - waiting for
the agent, the agent is on it, done, failed - and the answer underneath it.

The bridge never interprets that text and never turns it into a tool call. A phone can ask; only the gate can
let the answer touch the machine. Anything that writes, deletes or changes a setting still waits for your
approval, and the phone is one of the places you can give it.

A command is claimed once, so two sessions cannot do the same instruction twice, every step is a journal row,
and the queue file keeps open work plus the last fifty answers so it cannot grow without limit.

## The page's own writes were being refused

The guard that decides a write came from this page compared the whole `Origin` string, scheme included, and
Chromium sends `Origin: null` for a form post from this page. A phone on the tunnel - https in the browser,
http at the origin port - was refused with "that request came from another site" on its own composer. The
guard compares the host now, and when the browser has no usable origin it reads `Sec-Fetch-Site` instead; the
SameSite=Strict session cookie remains the thing that actually stops another site.

## Verified on this build

Windows end-to-end on `78e6a24`. The mobile job drives a real browser: it pairs, it approves a held write, it
denies another and the caller is told, it types an instruction into the composer, the agent claims it once
(a second claim is told nothing is waiting), the answer is written back, and the page the phone is holding
shows that answer. The installer installs, upgrades over itself and uninstalls; the dashboard renders and
drives the bridge.

---

# Release notes - v1.12.3

Published 2026-12-26 as tag `v1.12.3`, cut from `main`. `Directory.Build.props` says 1.12.3 / 1.12.3.

# Release notes - v1.12.3

Published 2026-12-26 as tag `v1.12.3`, cut from `main`. `Directory.Build.props` says 1.12.3 / 1.12.3.

One fix, on the phone card. Nothing about what a partner may reach changed: read, folders, files into the
inbox, and a screenshot with your approval for each one. There is still no write path from the phone.

## The card says a time a person can read

The hint under the pairing link printed the raw stamp the bridge sends:

> the code works one time and expires 2026-12-26T05:39:59.5068438+00:00

It reads `expires 26 Dec 05:49` now, the same friendly time the line above it uses, and so does the sentence
the **Copy the link** button writes. When the bridge sends no time at all, the sentence says "expires shortly"
instead of leaving a hole where a time belongs.

## Verified on this build

Windows end-to-end on `558da73`: the mobile page pairs, signs and approves in a real browser; the installer
installs, upgrades over itself and uninstalls; the dashboard renders, drives the bridge, its pairing QR decodes
to the link the phone needs, and the pairing card shows both a real expiry and the whole QR.

---

# Release notes - v1.12.2

Published 2026-12-26 as tag `v1.12.2`, cut from `main`. `Directory.Build.props` says 1.12.2 / 1.12.2.

# Release notes - v1.12.2

Published 2026-12-26 as tag `v1.12.2`, cut from `main`. `Directory.Build.props` says 1.12.2 / 1.12.2.

Two fixes on the Permissions tab. Nothing about what a partner may reach changed: read, folders, files into the
inbox, and a screenshot with your approval for each one. There is still no write path from the phone.

## The tool-group switches are where you would look for them

They shipped in 1.12.0 on the Status tab, below the device card, where nobody looks for a permission. The
endpoints existed and the window did not offer them. They are on the Permissions tab now, under the
administrator switch: one button per group - bridge, system, shell, filesystem, process, desktop,
applications, tasks, network - each saying the group's name and whether it is on, and each writing a journal
row when pressed.

The switch only subtracts. A group that is off refuses its tools by name, and every write and every delete
still waits for your approval below it.

## "Valid until -" shows its time

The one-time pairing code card printed a dash where the expiry belonged. The route sent `expires_at` and the
window's record is `ExpiresAt`, so the field never bound and the sentence kept its slot with no fact in it. The
route sends `expiresAt` like the rest of this API, the card shows the time, and the end-to-end probe now fails
the run if a dash comes back.

## Verified on this build

Windows end-to-end on `0b023b2`: the mobile page pairs, signs and approves in a real browser; the installer
installs, upgrades over itself and uninstalls; the dashboard renders, drives the bridge, its pairing QR decodes
to the link the phone needs, and the Permissions frame shows the group switches above a waiting request.

---

# Release notes - v1.12.1

Published 2026-12-25 as tag `v1.12.1`, cut from `main`. `Directory.Build.props` says 1.12.1 / 1.12.1.

## The tool group switches, where you can reach them

v1.12.0 added the groups and the endpoints behind them, but nothing in the window showed them. The Permissions
tab now lists every group - files, shell, desktop, network and the rest - with its state, how many tools it
covers, and one button that turns it off or back on.

The label says what the switch does: "off - refused by name". It can only subtract. The group is checked before
every profile including OwnerFullTrust, the per-tool setting is checked after it, so turning a group on never
re-enables a tool you turned off. Writes and deletes still need the confirmation gate, and no group switch
bypasses it.

---

# Release notes - v1.12.0

Published 2026-12-25 as tag `v1.12.0`, cut from `main`. `Directory.Build.props` says 1.12.0 / 1.12.0.

A security release. Nothing about what a partner may reach changed: read, folders, files into the inbox, and a
screenshot with your approval for each one. What changed is how the bridge keeps its own secrets, and how you
can see that nothing was rewritten behind you.

## The admin token lives in the Windows vault

The token the dashboard uses was a plain hex file, readable by anything running as you. It is now a DPAPI blob
bound to your Windows account, in the same place. An upgrade adopts the token you already have instead of
rotating it, so nothing logs out. Where DPAPI does not exist (Linux), it stays a 0600 file, and the tests say
so rather than pretending otherwise.

There is now a **Rotate the admin token** button on the Status tab. The previous value keeps working for five
minutes, so pressing it does not log out the window that asked.

## Two tokens that expire

- **A phone session lives one hour**, not twelve. It renews itself at half its lifetime while the page is in
  use, so a phone in your hand never notices and a phone in a pocket stops working.
- **Identity rotation** is now a signed handover: the new key is signed by the old one, and a peer accepts it
  only because the signer is the key it already pinned. Peers keep working on the old key for a 30-day grace
  window. Nobody re-pairs.

## The journal can be checked, not just read

Every journal row now carries the hash of the row before it and its own hash, and the end of the chain is
signed with a key kept in the vault. `/admin/audit/verify` recomputes the chain; the Status tab shows the
verdict: "Journal verified: N rows chain back to the start", or **JOURNAL BROKEN at row N** with the reason.

An edited row, a deleted row, and a fully rewritten tail are each caught, and each is a test.

## Permissions one group at a time

A tool now belongs to its category's group: files, shell, desktop, network and so on. `/admin/groups` lists
them and `/admin/groups/{name}` turns one on or off, with a journal row each time. A group that is off refuses
its tools by name.

The switch can only ever subtract: it is checked before every profile including OwnerFullTrust, and the
per-tool setting is still checked after it, so turning a group on never re-enables a tool you turned off.

Writes and deletes still need the confirmation gate. That did not change, and no group switch can bypass it.

---

# Release notes - v1.11.0

Published 2026-12-25 as tag `v1.11.0`, cut from `main`. `Directory.Build.props` says 1.11.0 / 1.11.0.

## A trusted partner can ask to see the screen - once, with your approval

`desktop.screenshot` is the one capability that shows someone else your screen. It goes through the
confirmation gate every time: the first ask is refused with `approval_required` and captures nothing, and the
picture only happens after you approve that specific request. The file is saved for you at
`%LOCALAPPDATA%\InstinctDirectBridgeX\screenshots\screen-YYYYMMDD-HHMMSS.bmp` and the partner is told where it
is - never handed the pixels. Every capture is a journal row. A machine with no desktop answers `no_screen`
and writes nothing.

There is no standing grant for a screenshot, on purpose: a screen is whatever happens to be on it.

## Close a session without unpairing

The dashboard's **PAIRED DEVICES** card lists the keys you approved, each with **Close session**. It ends that
partner's live connection now and keeps the pairing, so "stop talking to me" no longer means "forget you". Each
close is written to the journal. Un-pairing still exists and still means never again.

## Still refused, on purpose

No write capability for any partner, no command execution, no file control, and no screenshot without your
approval for that capture. Inbox caps are unchanged: 512 MB per file, 8 GB in total.

---

# Release notes - v1.10.0

Published 2026-12-24 as tag `v1.10.0`, cut from `main`. `Directory.Build.props` says 1.10.0 / 1.10.0.

## A trusted partner can send you a file

Files arrive the way everything else does: through the confirmation gate. A trusted partner may send a file;
a paired peer may only read. Every file is one tap - confirmations must be on, and switching them off does not
wave a transfer through, it refuses it.

Where a file may land is decided before a byte is written:

| Rule | What it means |
| --- | --- |
| One inbox | `%LOCALAPPDATA%\InstinctBridgeX\inbox\`, and nothing outside it. |
| A name is refused, not repaired | A path, a drive letter, `..`, a control character or a device name (`CON`, `LPT1`) is a refusal. |
| Executable shapes are refused | `.exe`, `.dll`, `.msi`, `.bat`, `.ps1`, `.js`, `.vbs`, `.lnk`, `.reg` and friends never land. The inbox is a folder you open. |
| Nothing is overwritten | A second `report.pdf` becomes `report (2).pdf`. |
| Bytes are staged, then proven | Chunks land in a `.part` file; only a commit whose whole-file SHA-256 matches moves it into the inbox. |
| Every arrival is a row | `/admin/transfers` and the dashboard's **FILES RECEIVED** list read back from the journal. |

It is not announced on trust: it was tested end to end with two real processes over a real socket - a 1 KB file
landing with the hash it was sent with, an `.exe` refused by name, and a second file with the same name landing
beside the first (`tests/transfer_e2e.sh`, green 2026-12-24).

## Standing grants, and where a grant may not go

Per-call approval is still the default. A grant is the exception: one tool, one named target, at most four
hours, and a journal row every time it is used. A grant never covers a delete, a command, or a write with no
named target. The dashboard has a **STANDING GRANTS** card with a revoke on every row.

## The pins moved into the SDK's trust records

Pairing used to be a text file beside the sidecar. At startup the pins are migrated into the transport's own
trust records, at the tier they were approved at, and the old file is renamed to `.migrated` rather than
deleted. A pin with no peer id is counted and left alone rather than guessed at.

## The identity, off Windows

DPAPI still owns the key on Windows. Elsewhere the sidecar keeps it in the SDK's encrypted store, with the
passphrase arriving in `BRIDGE_OMNI_IDENTITY_PASSPHRASE` and never on a command line. No passphrase means no
store and a key that is not kept - `/admin/status` says which of `dpapi`, `sdk-encrypted` or `ephemeral` is in
use, so the two stores can never both be on.

## Also in this release

- The upgrade from 1.9.0 is tested: the host boots over a 1.9.0 data directory and `/admin/status` answers.
- `/admin/transfers` lists arrivals; `/admin/grants` lists, creates and revokes grants.
- mDNS discovery stays designed and **off**: there is no responder in either codebase.

## If something is wrong after the upgrade

The installer keeps user data across versions. To go back: quit the bridge from Task Manager
(`InstinctBridgeX.exe` -> End task), run the 1.9.0 installer over it, and start it again. The data directory,
the paired devices and the tunnel settings are untouched. The inbox folder is untouched too.

---

# Release notes - v1.9.0

Published 2026-12-24 as tag `v1.9.0`, cut from `main`. `Directory.Build.props` says 1.9.0 / 1.9.0.

This release builds on 1.8.1, so the sidecar fix and the dashboard's certificate pin are in it. If you are
coming from 1.8.0 or earlier, read the 1.8.1 notes too.

## Pairing is two steps, and a pin says how much

Pairing used to be one decision: approve a fingerprint and the peer is trusted. That answered "who" and
never "how much", and it left the SDK's derived code - the one thing that proves both ends are looking at
the same two keys - unread.

**Verification** is now visible. The sidecar records the SDK's six-digit code with the pending peer, and the
dashboard shows it beside the device: "code 482913 - it must match the phone". The owner compares it with
what his phone displays before he approves anything. The code cannot approve; a peer that presents the right
code and the wrong key is still refused.

**Consent** writes a tier. `pinned-fingerprints.txt` holds `fingerprint` (a pin from before tiers, read as
`paired`) or `fingerprint<TAB>tier`:

| Tier | What it buys | How it is reached |
| --- | --- | --- |
| `paired` | the read-only `desktop.*` trio | **Approve key** |
| `trusted_partner` | the same today; where a named extra capability is added, one line at a time | **Approve as partner** |

`Capabilities.forTier` is the mapping, and it is a `when` over two names rather than a wildcard: a new
capability is a decision, not something that appears because a tier exists. The SDK's `chatSandbox` ceiling
still applies underneath, so a mislabelled record cannot widen anything.

## A finished task rings the phone too

The notification channel had one event - a request waiting for an answer. It now has two: a top-level task
that reached `Completed`, `Failed` or `Canceled` and was not final at the previous sweep is news as well.
Keyed by id and state, so a failure retried into a success is news twice, and a batch's steps are not
separate news. Same doorbell: no payload, the page fetches the sealed state and says what happened.

## The upgrade from 1.8.1 is tested, not hoped for

`UpgradeFrom181Tests` boots the whole host over a data directory that 1.8.1 left behind - phone page on,
the identity on disk, a pin that already carries its tier, and a phone that agreed to be woken - and
requires three things: `/admin/status` answers, the pairing is still there at the tier it was approved at,
and the push subscription survives. `UpgradeBootTests` still covers the 1.7.0 shape, where the pin has no
tier at all.

## Also in this release

- 462 tests pass on this build.
- `docs/OMNI-PAIRING.md` and `docs/MOBILE-NOTIFICATIONS.md` describe both changes; `OMNI-O2-DECISIONS.md`
  marks decisions 2 and 4 as shipped.
- mDNS discovery stays designed and **off**: `BRIDGE_OMNI_ANNOUNCE=1` is still the only way it would turn on.

## If something is wrong after the upgrade

The installer keeps user data across versions. To go back: quit the bridge from Task Manager
(`InstinctBridgeX.exe` -> End task), run the 1.8.1 installer over it, and start it again. The data directory,
the paired phones and the tunnel settings are untouched.

If the dashboard cannot reach `/admin`, the newest file in `%LOCALAPPDATA%\InstinctBridgeX\logs\` names the
failure - send that rather than a guess.

---

# Release notes - v1.8.1

Published 2026-12-23 as tag `v1.8.1`, cut from `main`. `Directory.Build.props` says 1.8.1 / 1.8.1.

## The sidecar could not read its own startup lines

1.8.0 handed the sidecar two lines on stdin: the transport identity, then the catalogue of what the machine
can do. The sidecar read them with **two** `bufferedReader()` calls - two wrappers over the same stream. The
first one buffered whatever was already in the pipe, so the second `readLine()` waited for a line that had
already been consumed. The sidecar never printed its hello, and the bridge reported, correctly:

> the OmniLink sidecar started but never reported a usable identity

It read one pipe with one reader now. The identity and the catalogue are read through the same
`BufferedReader`, which is what the host has been writing to all along.

## The dashboard called a running bridge "unreachable"

The dashboard talks to the host over HTTPS on loopback and trusts the certificate only when its thumbprint
matches the one the host writes to `certs/bridge-thumbprint.txt`. After an upgrade that file and the running
host can briefly disagree, and the dashboard turned that into a single generic line - "Cannot reach
https://127.0.0.1:8787/admin" - about a process that was up and answering in a millisecond. It now re-reads
the pin once before giving up, and when the pin still does not match it says so, with both short thumbprints,
instead of reporting an offline bridge.

If the admin API is still unreachable after this build, the newest file in
`%LOCALAPPDATA%\InstinctBridgeX\logs\` names the failure.

## An upgrade is now a test, not a hope

`UpgradeBootTests` boots the whole host over a data directory left by 1.7.0 - mobile enabled, a plaintext
`omni/identity.json`, a pin with no tier - and requires `/admin/status` to answer. An upgrade that breaks the
admin listener fails here instead of on your desktop.

## 409 and 401 on `/m` are not failures

`/m/state.json` answering `409` means the session exists and no state key is registered yet.
`/m/statekey` answering `401` means the request carried no device cookie - expected for a phone paired
before 1.4.0 hardened sessions. Re-pairing the phone clears it.

## Rolling back, if it is still wrong

The installer keeps user data across versions, so going back loses nothing:

1. Quit the bridge: Task Manager -> `InstinctBridgeX.exe` -> End task.
2. Run `InstinctDirectBridgeX-1.7.0-setup.exe` (from the 1.7.0 release) - it installs over 1.8.x and leaves
   the data directory, the paired phones and the tunnel settings alone.
3. Start it again from the Start menu.

## Also in this release

- 461 tests pass on this build.

---

# Release notes - v1.8.0

Published 2026-12-23 as tag `v1.8.0`, cut from `main`. `Directory.Build.props` says 1.8.0 / 1.8.0.

## The phone can be woken

The page told the truth while it was open. Now it can tell the owner something happened while it is not:
**Web Push with VAPID, sent by this bridge**, with no Firebase project, no account and nothing to pay for.

The push carries **no payload**. A notification with text in it would mean either encrypting that text to
the push service's key - a second crypto path to get wrong - or sending it in the clear. So the push is a
doorbell: the service worker wakes, shows "something on the bridge is waiting for you", and the page fetches
the sealed state and decrypts it in the browser. The push service learns that a phone was told something
happened, and nothing about what.

- The VAPID key pair is sealed with DPAPI (`push-vapid.dpapi`), the same protection the transport identity
  has; on a platform without DPAPI the key is per run and nothing is written.
- `GET /m/push/key` hands the page the public half, session-gated like everything else on the page.
- `POST /m/push` registers a subscription **on the session's own device**, never on a device id the caller
  names, and journals it.
- `PushNotifier` sweeps every ten seconds: a request that is waiting and was not waiting before is one push
  to every subscription. A `404`/`410` means the phone is gone, and the subscription is dropped.
- An endpoint is a URL this bridge will POST to, so it is accepted only when it is `https`, on an exact host
  from the push services browsers use, and on no custom port. `127.0.0.1`, `169.254.169.254` and
  `fcm.googleapis.com.evil.example` are refused, with tests.

## The peer advertises what it can actually do

`desktop.tools` answered with an empty array, so a phone had to be told out of band what the bridge could do,
and a hard-coded list on the phone drifts from the catalogue the moment a tool is added. The sidecar now
answers from the same catalogue the MCP surface serves: name, category, whether a call is held for the
owner's answer, whether it needs elevation. No description, no arguments, no schema - a paired peer needs to
know what exists, not how to fill it in.

## Decisions and designs

- `docs/OMNI-O2-DECISIONS.md` - the six O2 decisions, taken, each with the reason and the cost kept so the
  choice can be argued with later.
- `docs/OMNI-DISCOVERY.md` - finding the bridge without typing an address: mDNS `_omnilink._tcp`, designed,
  **off by default** (`BRIDGE_OMNI_ANNOUNCE=1` turns it on), because announcing the machine on the LAN is the
  owner's decision and not an update's.
- `docs/MOBILE-NOTIFICATIONS.md` - the flow above, and what is refused where.

## Also in this release

- 454 tests pass on this build, including a stub push service that proves the request shape and what each
  answer means. Real delivery to a phone is the one thing a test cannot prove.

---

# Release notes - v1.7.0

Published 2026-12-23 as tag `v1.7.0`, cut from `main`. `Directory.Build.props` says 1.7.0 / 1.7.0.

## The phone can steer a session, and start what the owner wrote down

Two things the phone could not do, and the rule that makes both safe: it may change work that is already
running, and it may start work the owner defined on the machine - it may not invent either.

## Steering: three verbs, read between steps

`POST /m/steer` takes a task id, one of **note**, **redirect** or **stop**, and up to 500 characters. That
is the whole schema - anything else is a `400` and is not stored - because a queue that takes arbitrary
JSON is a second tool API with none of the gate's checks.

The run loop reads it **between steps**, which is the only place a person can still change the outcome:
a stop ends the batch there (`Canceled`, "stopped from the phone before step N"), a redirect becomes the
next step's instruction, a note travels with it. An entry is consumed when read, so nothing runs twice, and
a stop still arrives if two readers race for it.

Every entry is journalled: `mobile.steer` with the verb, the task, and the device it came from.

## Saved tasks: the phone chooses, the laptop decides

The only way the phone can start work is a list the owner writes **on the machine**:
`GET/POST /admin/saved-tasks` and `POST /admin/saved-tasks/{id}/remove`, and a card in the dashboard's
Pairing & Access tab. A saved task is a name, a tool, and a JSON object of arguments, bounded and shown
back to the owner before it is saved.

The phone sends one thing: `POST /m/start` with `saved=<id>`. It never sends a tool name and never sends
arguments.

The refusals are in the server, in one function both callers use (`ConfirmationGate.CanStartFromPhone`):

- a tool the phone may not answer for (shell, tunnel, firewall, environment, profile) can never be saved;
- a tool the gate would **hold** can never be saved either - otherwise the phone would create the very
  request it would then approve, which is the one thing this design exists to prevent.

So the saved list is made of read-only work: reports, reads, lookups. Anything that changes the machine is
started, and answered, on the machine.

## Also in this release

- 421 tests pass on this build.
- `docs/SECURITY-ENDPOINTS.md` lists the two new routes and what they can and cannot do.

---

# Release notes - v1.6.0

Published 2026-12-23 as tag `v1.6.0`, cut from `main`. `Directory.Build.props` says 1.6.0 / 1.6.0.

## Turning the phone page on is a button

It was a hand edit: open `%LOCALAPPDATA%\InstinctBridgeX\bridge.config.json`, find
`"Mobile": { "Enabled": false }`, change it to `true`, quit the bridge from Task Manager and start it
again. That is a developer's instruction, not a product's, and it was the first thing anybody had to do.

**Enable phone page**, in the dashboard's Pairing & Access tab, does the whole thing:

- writes `Mobile.Enabled` and nothing else - every other key in the file is carried through untouched,
  and a file the build cannot parse is refused rather than replaced;
- applies the value to the running host, so the page answers immediately. The phone routes are now mapped
  whether the page is on or off and gated on every request: while it is off, everything under `/m`
  answers 404 exactly like a path that was never mapped, and the tunnel's allow-list still refuses it;
- journals the change (`mobile.setting`) with the file it wrote;
- mints a pairing code straight away, so the link and the QR appear in the same press.

The line that used to say "edit bridge.config.json and restart" now says what the button does.

## The first visit to the page does not answer 429

The phone bucket was 120 requests a minute, counted per source address. A first visit asks for the shell,
the script, the manifest, the worker, two icons, the state key and the state payload, and then polls every
five seconds; an installed page adds a second copy of that on every launch, and through the tunnel every
request arrives from the same loopback hop, so a phone shared one window with itself. A real first visit
answered `429`, and the page painted it as an error.

Three changes, and the arithmetic no longer reaches the limit:

- the page's own bytes - the script, the worker, the manifest, the icons - are not counted at all: they
  carry no session, no crypto and no database read;
- the phone bucket is keyed by the **device cookie**, not the address, so two phones behind one address do
  not share a window and a reload is not a flood;
- the ceiling is **600 a minute per device**, which is fifty live pages, and still bounds a flood.

The page also backs off instead of failing: a `429` with `Retry-After` makes it wait that long and try
again, and says "catching up in a moment" rather than showing an error over a page that is about to work.

## A phone answers only what a phone should answer

Approving from the phone is real authority: an ECDSA signature over `id.nonce.decision`, bound to the
device's own session and device cookie, with an Origin check, written to the journal and to the
`confirmation_request` table. That is exactly why the set of things it may authorise has to be a rule in
the server and not a list of buttons in a template.

`ConfirmationGate.PhoneAnswerable` refuses a request for `shell.run`, `shell.run_elevated`, `tasks.start`,
`tunnel.start`, `tunnel.stop`, `network.firewall`, the port-map tools, `system.env_set`,
`ngrok.authtoken`, `profile.set`, `elevation.set`, and any tool whose name carries credential, secret,
token, password, elevation, firewall or tunnel. The check runs in the route **before** the signature is
verified, so it holds whatever the page renders and whoever holds a valid key: the answer is `403` and the
attempt is journalled as `mobile.approval refused` - "answered on the machine only".

The page says so instead of drawing a button that could only fail.

What a phone can still do: read state and progress, answer ordinary changes (write, move, delete a file,
create a directory), leave a note, pair. What it cannot: start a shell, move the tunnel, change a firewall
rule, set an environment variable, or change the profile.

## Also in this release

- `docs/OMNI-O2-COMPATIBILITY.md` - the bridge, the OmniLink SDK and OmniDev side by side, row by row,
  with the conflicts and the gaps named.
- `docs/OMNI-O2-ARCHITECTURE.md` - the merge shape: identity, pairing, trust tiers, approvals, files,
  network.
- `docs/OMNI-O2-DECISIONS.md` - the six decisions O2 needs, each with a recommendation, the reason and
  the cost.
- 388 tests pass on this build.

---

# Release notes - v1.5.0

Published 2026-12-23 as tag `v1.5.0`, cut from `main`. `Directory.Build.props` says 1.5.0 / 1.5.0 for this
build.

## Pairing is a decision, and the transport key is sealed

Two defects from the OmniLink review, both in the sidecar, both real.

**The sidecar trusted whoever connected first.** On a machine that had never paired anything the pin file
was empty, and the admission check read `pins.isEmpty() || candidate in pins` - so the first peer to arrive
was pinned automatically and trusted from then on. A phone, a script on the LAN, anything that knew the
port became the device this machine trusted, with nothing on screen asking the owner and nothing in the
journal recording that a decision had been made.

The check is now pinned-only: an unknown key is refused, and recorded in `omni/pending-peers.txt` (public
fingerprint, peer id, first and last attempt, count). The dashboard shows it under **Pairing & Access →
Devices waiting to be paired**, one answer per key - **Approve key** or **Refuse**. Approving is the only
code path in the product that writes a pin, and it journals `omni.peer approved` with the fingerprint as
the target. The sidecar's own `Pins.add` is gone, so the process that decides admission cannot create a
trust decision. `docs/OMNI-PAIRING.md` describes the flow and what it does not do.

**The transport private key was a hex string in a JSON file**, protected by `setReadable`/`setWritable`
and nothing else. An ACL describes who may open a file; it says nothing about a backup, a sync client or a
support bundle. The sidecar no longer writes the key at all: the bridge hands it over on stdin at startup
(`--identity-stdin`) and the sidecar keeps it in memory. The bridge is the only thing that persists it, and
it seals the bytes with **DPAPI** (`CryptProtectData`, current user, UI forbidden) into
`omni/identity.dpapi`. A first run generates the identity and prints it once on stdout, where the bridge
takes it out of the stream before anything reads it and seals it. An install upgrading from 1.4.0 has its
`identity.json` read once, sealed, then overwritten with zeros and deleted. On a platform without DPAPI
nothing is persisted at all.

## The phone page that feels like an app

The page was a stack of tables. It is now an app-shaped surface, with the same data and the same four
POSTs and no new write path anywhere:

- a sticky bar with the device name, the version and uptime, and a counter that appears only when
  something is waiting for an answer;
- **Waiting for you** first, because it is the reason to open the page: the sentence about the machine, the
  request id, how long ago it was asked, and Approve/Deny;
- **What it is doing** with a step rail per task, a state pill, and the last lines folded behind a
  `<details>` - no script, nothing to allow;
- cards for state, notes, sessions, devices and the journal, with empty states that read like sentences
  instead of an empty table;
- safe-area padding for a notched phone, 44px minimum targets, 16px inputs (so iOS does not zoom on focus),
  a stacked layout under 400px, and animations that stop under `prefers-reduced-motion`;
- a skeleton while the first sealed payload is on its way, instead of the word "opening...".

The install surface is real now too: a 192 and a 512 icon drawn for the home screen, a **maskable** 512 for
the shape Android crops to, a 180 apple-touch icon, `id`/`lang`/`dir`/`display_override` in the manifest,
the standard `mobile-web-app-capable` flag beside Apple's, and the same worker that caches nothing.

## The rest of this release

- `main` is the release branch from here on: `feature/omni-o3` was fast-forwarded into it, and `v1.4.0` is
  an ancestor of `main` (checked with `git merge-base --is-ancestor` before this tag was cut).
- `docs/OMNI-PAIRING.md` is new; `docs/SECURITY-ENDPOINTS.md`, `docs/MOBILE-SURFACE-REVIEW.md` and
  `docs/MOBILE-MISSION-CONTROL.md` are updated for the icons, the new admin routes and the pairing flow.
- 371 tests pass on this build (`dotnet test tests/Bridge.Tests`), plus the sidecar's Kotlin tests for the
  pending-peer list.

---

# Release notes - v1.4.0

Published 2026-12-23 as tag `v1.4.0`. `Directory.Build.props` says 1.4.0 / 1.4.0 for this build.

## The phone shows what is happening, and it still cannot start anything

1.4.0 is three changes to the same idea: the phone surface should tell the owner the truth about the
bridge without becoming a second keyboard for it.

## What it is doing, without what it is reading

The page had a journal and a list of sessions, and neither answered the question a person actually asks:
what is happening right now, and how far along is it. `GET /admin/progress` now projects that from the
bridge's own task, step and journal rows, joined on the correlation id the caller already carries. Each
entry says what the task is, which step it is on, whether it is running or finished, and the last few
journal lines for it.

The projection is sanitized before it leaves the process, and the sanitizer is one function shared by the
HTML page and the JSON route (`Bridge.Core/Logging/LogSanitizer.cs`), so a leak cannot survive by changing
content type: credential-shaped lines are dropped entirely, key-shaped strings are redacted, a path
becomes its file name, and a URL becomes its host. The page refreshes it every five seconds. A test opens
the page, lets it poll, and asserts that no path and no token is on the screen.

## What is waiting for an answer, in one list

A confirmation request used to exist only in memory for as long as it was pending, so "what is waiting for
me" had no answer that survived a restart. Migration 6 adds a `confirmation_request` table, and the gate
writes a row when a request is created, approved or declined. `GET /admin/confirmations` lists them, the
page has a section with a counter, and there is one new MCP tool, `bridge.pending_confirmations`, that is
read-only: it takes no parameters, returns no nonce, and reduces each target to its file name.

This is a list, not a lever. Nothing on the phone answers a request; the answer is still the owner's
signature over `id.nonce.decision`, or the dashboard on loopback.

## A phone session that ends

The old session was a 30-day cookie, and the token alone was the whole credential. From 1.4.0:

- **12 hours, sliding.** A session lives 12 hours from its last accepted use, and every accepted request
  slides it forward. An abandoned phone expires; a phone in use does not.
- **Bound to a device.** Pairing mints a second cookie alongside the session token, and the session record
  holds it. A request carrying the token without that device cookie is not a session - the token alone
  reads nothing.
- **Rotated on use.** Each accepted request rotates the session token and sets the new cookie in the same
  answer. The page polls every few seconds, so a copied cookie is stale almost immediately.
- **`__Host-` on https.** Both cookies take the `__Host-` prefix whenever the browser is on https, which
  means no sibling subdomain can set or overwrite them. On plain loopback they keep their plain names so a
  local test still works.
- **Sign out every phone.** One button in the dashboard, and `POST /admin/sessions/signout-all` behind it,
  revokes every mobile session at once - the case where the phone is lost rather than idle.
- **One rate-limit bucket for the whole surface.** Anything under `/m` now lands in the `mobile` bucket.
  Until now only the paths an explicit list named were counted; a test walks the /m paths one by one and
  fails if one falls through.

## The rest of this release

- `docs/SECURITY-ENDPOINTS.md`, `docs/MOBILE-SURFACE-REVIEW.md` and `docs/MOBILE-MISSION-CONTROL.md` are
  updated for all of the above, including what the phone still cannot do.
- 360 tests pass on this build (`dotnet test tests/Bridge.Tests`).

---

# Release notes - v1.3.0

Published 2026-12-23 as tag `v1.3.0`. `Directory.Build.props` says 1.3.0 / 1.3.0 for this build.

## The tunnel provider stops seeing the page

The provider terminates TLS for the public side, so everything the page displayed used to pass through it
in the clear: the device name, the sessions, the file a waiting request is pointed at, the notes the owner
typed on his phone. 1.2.0 reduced that by redacting the page over the tunnel. 1.3.0 removes it.

The page is now two pieces. `GET /m` serves a **shell** - head, styles, an empty container and the script -
which is the same bytes for every phone at every moment. The contents come from `GET /m/state.json` as an
**`ECDH-ES-256-GCM` envelope**: the bridge makes an ephemeral P-256 key for each response, derives a shared
secret against a key the phone generated in its browser and never exports, runs it through HKDF-SHA256, and
seals the server-rendered contents with AES-256-GCM. The phone registers that key through `POST /m/statekey`,
which is bound to its own session and accepts only a point on P-256. The page decrypts in the browser and
draws what it was given.

There is **no plaintext variant**. A session that has not registered a key gets `409` and nothing else: a
fallback would be the door a stolen cookie walks through, and a fallback nobody uses is still a fallback
somebody can use.

What this changes for the provider: it can still drop the traffic - it could always do that - and it can
see that a phone is talking to a bridge and roughly how much is coming back. It cannot read the device
name, the sessions, the waiting request, the target it is pointed at, or the owner's notes. The approval
side was already out of its reach: a signature over a nonce, made by a key it never sees.

## The rest of this release

- **`POST /tools/call` is bounded.** It had no rate-limit bucket and no body cap while the security
  document said it was limited with `/mcp`. It now shares that bucket and refuses a body over 1 MB.
- **The OAuth JSON reader is capped** at 16 KB for `/pair` and `/oauth/register`.
- **The page explains a waiting request in a sentence**: "هيتمسح ملف: notes.txt" instead of a tool name over
  a full path, with the file named and its directory left out.
- **The page and the card stop claiming the phone can only read.** They said "read-only" and "nothing on
  that page can approve"; both were false since 1.1.0 and both are now accurate.
- **A phone that paired through the tunnel gets a `Secure` cookie.** The cookie was marked Secure only when
  `Request.IsHttps` was true, which is never true behind a provider that terminates TLS.
- **Bounds are tests now**: every route on the public origin must land in a rate-limit bucket or be listed
  as unbounded on purpose, and every route that reads a body must have a sane cap.
- Every route on the internet-facing origin is in one table in `SECURITY-ENDPOINTS.md` with its limit and
  its cap.

# Release notes - v1.2.0

In progress on `feature/omni-o3`. **Not published:** no tag, no release, no installer for this version.

## The name in Apps and Features, and the machine that already has the old one

Since 0.7.x the product has been listed as **Instinct Direct Bridge X (pre-release)**. The suffix was honest
when it was written and is wrong now: 1.1.0 is published, installed and running, and the word "pre-release"
in the list of installed programs tells the person uninstalling it that this is a test build they can throw
away.

1.2.0 renames the entry to **Instinct Direct Bridge X**. The part that makes this a migration rather than a
string change is the machine that already has the old name: the uninstall key is the same key it has always
been, so simply writing the new name over it would leave whatever else the old version wrote in place - a
stale `UninstallString`, `NoModify`/`NoRepair` flags, no `InstallLocation`. The installer now reads the
existing entry, and if it carries the old name it deletes the key and writes one clean entry: one name, one
version, one uninstall string, and an `InstallLocation` that points where the product actually is.

The upgrade test that proves it now runs. It used to point at the 0.7.2-pre release, which was deleted, so
it reported SKIP on every run since 1.0.0. It now upgrades from **the last published build, whatever that
is**, and after the upgrade it asserts three things about Apps and Features: exactly one entry for this
product, that entry carrying the clean name, and it reporting the new version. The upgrade path therefore
stops being a gap that gets written down each release and becomes something every release proves.

# Release notes - v1.1.0 (published 2026-12-23)

Published 2026-12-23 as tag `v1.1.0` on commit `72b88f0`, with `InstinctDirectBridgeX-1.1.0-setup.exe`
attached to the release. `Directory.Build.props` said 1.1.0 / 1.1.0 for that build.

## What 1.1.0 is

The release where the phone stops being a page you look at and becomes the place you answer from. 1.0.0 put
a confirmation gate in front of every write; 1.1.0 gives that gate a second door, on the phone in your
pocket, with a signature behind it. Nothing about the gate's rules changed: it still stops, it still asks,
and a cookie still cannot say yes.

## Pairing: a code, or a QR

The dashboard's mobile card shows a one-time code - eight characters, ten minutes, single use, with a "New
code" button - and, next to it, the same code as a QR. Point the phone's camera at the window and the phone
pairs without anyone typing eight characters off a laptop screen.

The QR is drawn on your machine: the library is compiled into the dashboard, there is no image service and
no network call, and nothing about the code leaves the machine to become a picture. What the QR carries is
`<your address>/m/pair#p=<code>`. The code rides in the fragment, and a browser never sends a fragment
anywhere: it is in no log of ours and no log of the tunnel provider's. The page that reads it clears it
from the address bar before it does anything else, so the code cannot be read off the screen afterwards or
found in the phone's history.

The link people open by hand (`/m/pair/<code>`) still exists and still works. Neither path puts the session
token in a URL: what a link or a QR carries dies the moment it is used.

## Every phone is its own session

Pairing used to mean "a phone", singular. Now each phone gets its own session with its own name - iPhone,
Android, the browser string it arrived with - and its own row in the dashboard with a Revoke button. Cutting
off a phone you no longer have does not sign out the phone in your hand. A session lives 30 days by default
and the dashboard shows when the soonest one expires.

## Approving and denying from the phone

When a call is held for confirmation, the phone shows it: the tool, what it is pointed at, and how long it
has been waiting. Pressing Approve signs the request with a key the phone's browser generated and will not
hand back - not to this page, not to anything else - and the bridge verifies that signature against the key
that session registered. The cookie is never the answer: an approval that arrives without a signature over
that request's own nonce is refused.

Deny is the same signature with the other word in it, and the session that asked is told the owner declined
instead of being asked again. That distinction matters: a session that keeps asking is a session that looks
broken, and the person waiting on it has no way to tell whether the request was seen at all.

## Notes the owner leaves for a session

The page has one write of its own: a note. It is for the case where the thing you want to say is not a yes
or a no - "use the other folder", "stop after the third file". The bridge exposes the unread notes through a
read-only tool (`notes.read`, in the normal read profile), and the tool's own description says what they
are: the owner's words, guidance from a person, not orders to execute literally. It returns at most 20
notes and marks them read; a note is capped at 500 characters.

## Installed like an app

The page installs to a phone's home screen and opens without browser chrome: a manifest, two icons, the
meta tags iOS insists on, and a service worker - which exists only because no browser will offer "install"
without one. It caches nothing, ever. A page whose whole job is to show what is true right now must never
serve a stored copy of it, and a cached session page would be a session still on the device after it was
revoked. On a 360-pixel screen the page fits without a sideways scroll, and every button is at least 44
pixels so a thumb can hit it.

## What the tunnel provider can see, and what it cannot

The approval itself is out of the provider's reach: it is a signature over a nonce whose key never leaves
the phone. The read side is not - the provider terminates TLS, so what the page displays passes through it
in the clear. That is why a page reached through the tunnel shows less than the same page on loopback: a
waiting request's target is reduced to a file name, with no full path and no user name in it. One function
does that reduction for both the HTML and the JSON, because a field hidden in one and printed in the other
is the same leak with a different content type.

## Off by default, and the shape of the surface

`mobile.enabled` is false in a fresh config. While it is off the path is not mounted and answers 404 like
any other unknown path. Turning it on adds exactly one entry to the tunnel origin's allow-list - `/m` -
and a test pins that list so a route cannot appear on the internet-facing origin without someone deciding
it should. Everything under `/m` follows the same rules: a strict policy that allows script from this
origin and nothing else (no inline script, no eval), a body cap of 8 KB, and a rate limit of 120 requests a
minute.

## The upgrade path, stated plainly

The upgrade from 0.7.2 is **not tested automatically in this release**, for the same reason it was not in
1.0.0: the 0.7.2-pre installer is no longer published, so the windows-e2e step that would install it and
upgrade over it reports SKIP instead of running. What did run on Windows: a clean install of
`InstinctDirectBridgeX-1.1.0-setup.exe`, the bridge and dashboard starting, all three binaries reporting
1.1.0.0, an uninstall that left nothing behind, and a reinstall. An in-place upgrade over an older install
has to be run on a machine that has one, and it is not being called green.

## Carried to the next release

- **The uninstall entry still says "(pre-release)".** The name is fixed in `installer/InstinctDirectBridgeX.nsi`
  and has been carried since 0.7.x, so 1.1.0 installs as "Instinct Direct Bridge X (pre-release)" in Apps and
  Features. It is deliberately not renamed in this release: renaming the key without a migration would leave
  the old entry behind on every machine that already has the product, pointing at a path that no longer
  exists. The next release renames it **and** deletes the old registry key before writing the new one, with a
  test that proves one entry exists after an upgrade rather than two.

## Not in this release

- **WebRTC instead of the tunnel for approvals.** Planned, not built; the TURN question it depends on is
  still open, and it is a decision about money and infrastructure before it is a decision about code.
- **Encrypting the page's own payload to the phone's key.** Designed and written up, not built: it changes
  how the page is served and it is waiting on that same decision.
- **A native app.** The phone page and the install-to-home-screen version are what exists.

# Release notes - v1.0.0 (published)

Released 2026-12-22 as tag v1.0.0 on commit 2f56cc1. `Directory.Build.props` says 1.0.0 / 1.0.0, and the
installer published with the tag was built and tested by the windows-e2e run on that same commit.

## What 1.0.0 is

The first build that says what it is allowed to do and stops when it is not: a confirmation gate in front
of every write and every destructive call, an administrator switch that the dashboard owns, one HTTP path
(`/tools/call`) that re-enters `/mcp` in-process so a plain client and an MCP client pass the same token
check, profile, switches and journal, and an uninstaller that leaves nothing behind.

## The defect this release is named for

The uninstaller left `%LOCALAPPDATA%\InstinctDirectBridgeX` behind on every uninstall, and had done for
months: an earlier version printed "install dir removed: False" and carried on, so nobody saw it. The
cause was the OmniLink sidecar - a java process the bridge starts - outliving the bridge and holding
`omni\omni-runtime` open. The tunnel client has been in a kill-on-close job object since it existed; the
sidecar was not. It is now, so the kernel reaps it whatever kills the bridge, and the uninstaller also
stops the dashboard and the elevated helper before deleting.

The same hole existed on the upgrade path, where it was worse because it was silent: the install section
killed the three binaries by image name, nothing stopped a running sidecar, and NSIS `File` skips a file
it cannot replace without saying so. An upgrade from 0.7.2 could therefore finish with the previous
`omni-sidecar.jar` in place and the new bridge running it. The jar is now renamed into place rather than
copied over, the old one is opened for writing before anything is copied, and the runtime's `java.exe` is
read back by file version afterwards. Each of those fails loudly instead of half-updating.

## New: a read-only page for a phone

`/m` shows bridge state, paired devices and the last actions, and has no POST route at all - nothing on
that page can approve, stop or change anything. It is **off by default** (`mobile.enabled`, false): while
it is off the path is not mounted and answers 404, and turning it on adds exactly one route to the public
origin. It has its own token, expires after 30 days, is revocable from the dashboard, and is handed over
once in the link and then kept in an HttpOnly, SameSite=Strict cookie.

## New: the reserved domain is set in the window

The dashboard's Internet Access tab now has a domain box with Save and Clear, next to the authtoken. It
writes `Tunnel:PublicHostname` in `bridge.config.json`, so the next connect asks the tunnel provider for
that address instead of a new one each start. It is not a secret and is read back, so the box shows what
is actually configured; the authtoken keeps its own rule and is never shown again. `POST
/admin/tunnel/hostname` and `POST /admin/tunnel/hostname/clear` are loopback-only like every other admin
route and carry the same admin token, and a host name that is not a host name (a scheme is stripped, an
IP address, a port, a path, a bare word) is refused with a reason instead of being written to the file.
The value is validated in `Bridge.Core/Configuration/TunnelHostname.cs` and persisted by
`BridgeConfigWriter`, which rewrites only that one key and refuses to touch a config file it cannot parse.

## The upgrade from 0.7.2, and what is still not verified

The in-place upgrade from 0.7.2 to 1.0.0 was run on the owner's own machine, over his real install and his
real data, and the data survived: after the upgrade the execution log still held the rows written before
it, and the install reported 1.0.0. That result is evidence the binaries were replaced in place rather
than a second copy landing beside the old one - the installer checks the version of all three shipped
binaries after the copy and refuses to finish if one of them is still the old one.

The automated version of that check is still **not** green. CI cannot fetch the 0.7.2-pre installer any
more, because it is no longer published, so the windows-e2e step that installs it and upgrades over it
reports SKIP instead of running. The assertions it would have made - a marker file in the data directory,
the admin token, the database and an old journal row all surviving - were not made by it. The evidence
above comes from one real upgrade on one machine, not from that gate, and the gate is not being called
green.

Everything else in the installer gate did run on Windows: fresh install, start, uninstall with nothing
left behind, reinstall, and the refusal of a deliberately wrong installer version.

## Not in this release

No approve-from-phone, no remote start or stop, no Omni Mobile app. Those need their own decision about
what a phone is allowed to do to the machine, and the page is deliberately built so that adding one is a
change to the surface rather than a setting.

## Before it ships

`docs/WINDOWS-RUNBOOK-1.0.0.md` is the list of what still needs a real Windows machine, with the command,
the success criterion and the minutes for each. Nothing in this entry is claimed as proven until that
list is empty or the release says which item is not.

# Release notes - v0.7.1-pre

Pre-release. Two small things, both about a failure that told nobody anything useful.

## The token endpoint now says what it wanted

`POST /oauth/token` with a JSON body answered `invalid_request` and the words "the token request was
refused" - which is true, and useless. It cost a real client several attempts and a lockout risk at the one
moment a client author has no other way in, and the next person to hit it will be someone else's agent with
nobody to ask.

Now the refusal names the fix:

```
{"error":"invalid_request",
 "error_description":"the token request was refused: send the body as application/x-www-form-urlencoded,
  with grant_type, refresh_token and client_id as form fields; a JSON body is not read here"}
```

The same treatment for the two grant errors: `unsupported_grant_type` on the tunnel origin says that only
`refresh_token` is accepted there and that the authorization-code exchange happens on the machine, and the
loopback refusal names both grants it does accept. The base sentence is unchanged, so a client that matches
on it keeps working.

## The version gate proves itself on every run

`scripts/check_version.py` reads `Directory.Build.props` and fails when a version is missing or the
installer version does not start with the assembly version. That exists because twice in one night a bump
was written to the worktree and did not reach the commit - once through git's stat cache, once as 648 bytes
of NULs - and both would have shipped an installer stamped with the previous version while every test
passed.

A gate that has only ever been seen to pass is decoration, so the CI step now runs it four times: once on
the real file, and once each on a copy with an empty version, a copy whose installer version does not
match, and a file of NUL bytes. It must pass the first and fail the other three, or the step fails.

## Verified

Installer: `InstinctDirectBridgeX-0.7.1-pre-setup.exe`, 191,800,669 bytes, SHA-256
`cf57cf99c2603c44345998d59a8c7b32645a2977b38f206f031f1a3acb7ad4dc`. Unsigned, built by the windows e2e job
from `78718de`, uninstall entry reads 0.7.1-pre. Windows e2e run 50989413751 both jobs green; linux green on
the same commit, with the version gate and its three deliberate failures running as their own step.

- `tests/oauth_origin_e2e.py`, now 12 checks: the JSON-body refusal is asserted to name
  `x-www-form-urlencoded`, on the tunnel origin, alongside the refresh, rotation, reuse-detection and
  404 assertions it already made.
- The version gate, run locally against the real file (pass) and the three broken copies (fail, with a
  message naming what is wrong each time).

## Still not proven

- That the new error text reaches a client that is not mine. It is a string in a JSON body; the shape is
  asserted, the usefulness is not.

# Release notes - v0.7.0-pre

Pre-release. The bridge can now start itself when you sign in to Windows, and only when you tick the box.

## "Start the bridge when I sign in to Windows"

A checkbox on the Status tab, off by default. It writes one per-user value,
`HKCU\Software\Microsoft\Windows\CurrentVersion\Run` -> `InstinctDirectBridgeX`, holding the quoted path
of the host binary and nothing else. No administrator rights, no service, no scheduled task.

**Starting the bridge is not exposing it.** The value launches the host; the tunnel keeps its own flag, so
a machine that has never been connected does not become reachable because of this. The line under the
checkbox says so in the same words.

**Sign-in, not boot, and that is deliberate.** A Run entry starts in the owner's interactive session, which
is the only place this product works: screenshots, clicks and UI automation need a desktop. A service or a
scheduled task would run in session 0 with no desktop, and would give a bridge that answers shell but
cannot see the screen - worse than one that is honestly not running. That reasoning is in the code comment
so it does not get "fixed" into a service later.

**Uninstall removes it**, so a machine cannot keep launching a program that is no longer installed
(`InstinctDirectBridgeX.nsi`, `DeleteRegValue` in the uninstall section).

## Verified

Installer: `InstinctDirectBridgeX-0.7.0-pre-setup.exe`, 191,800,082 bytes, SHA-256
`7a2e76fbc29c4713cd6bfc0d180e223723d38acf0c47582795a9b80570b6b8ad`. Unsigned, built by the windows e2e job
from `9fe13ea`, uninstall entry reads 0.7.0-pre. Windows e2e run 50956584118, both jobs green, linux green on
the same commit with 160 unit tests and every e2e.

- 160 unit tests, including that the Run command quotes a path with spaces and adds no arguments, that the
  value name is the one the uninstaller deletes, and that a platform without a Run key reports unsupported
  instead of throwing.
- The dashboard probe asserts the checkbox is on the Status tab with its plain-words label, and captures
  the frame as `start-with-windows.png` in the dashboard evidence.

## Still not proven

- The sign-in itself. Nothing here can log in to a machine; what is proven is the value written, the value
  read back, the label, and the uninstaller deleting it.
- That the host starts cleanly at login on his machine. The upgrade path and a manual launch are proven;
  a login is not.

# Release notes - v0.6.1-pre

Pre-release. One defect, found from outside the machine: a paired client could not renew itself, so a
bridge whose access token expired while the machine slept was unreachable until somebody pressed a button
on it.

## The bridge told the client where to look, then answered 404 there

`/mcp` refuses an expired token with `WWW-Authenticate: Bearer resource_metadata=".../.well-known/oauth-protected-resource"`.
That document was mapped, but the tunnel-origin allowlist did not admit it, so the one URL this bridge
advertises answered 404 from the internet. The token endpoint was admitted there, but only for the refresh
grant, and the client could not get far enough to use it.

Fixed: `/.well-known/oauth-protected-resource` and `/.well-known/oauth-authorization-server` are admitted
on the tunnel origin. Both are static, derived from the request's own origin, and carry no secret.

What did not change: the token endpoint on the origin accepts `refresh_token` only, is rate-limited per
source with a lockout, and returns nothing useful to a bad token. The admin API and pairing management
still answer 404 on the origin.

## The token lifetimes, for the record

- **Access token: 3600 seconds.** `BridgeOptions.AccessTokenLifetimeSeconds`.
- **Refresh token: 2,592,000 seconds (30 days).** `RefreshTokenLifetimeSeconds`.
- **Refresh rotates on every use**, and a refresh token presented twice revokes the whole family - the
  reuse detection in `OAuthService.Refresh`. A stolen copy is worth one attempt, not thirty days.

## Verified

Installer: `InstinctDirectBridgeX-0.6.1-pre-setup.exe`, 191,793,954 bytes, SHA-256
`ca3747b195e064c63bf93e21a6242f2ba66041e954f9f25566826de9e1dc5f2b`. Unsigned, built by the windows e2e
job from `06fd266`, uninstall entry reads 0.6.1-pre. Windows e2e run 50954190539, both jobs green, and the
linux job on the same commit green with the 157 unit tests and every e2e.

`tests/oauth_origin_e2e.py`, 11 checks, every one of them on the tunnel-origin port rather than loopback:
both discovery documents answer; the authorization-code grant is refused there; a refresh token renews the
session and the renewed token initializes `/mcp`; a replayed refresh token is refused and takes the
rotated one with it; the admin API and pairing management still 404.

## Still not proven

- Anything about his machine until it is upgraded. It runs 0.2.4, whose origin allowlist admitted only
  `/mcp`, `/pair` and `/health` (`git show v0.2.4-pre:src/Bridge.Mcp/BridgeHost.cs`), which is exactly why
  `/oauth/token` and both discovery documents answered 404 there.

# Release notes - v0.6.0-pre

Pre-release. A long task can now tell the client that started it that it finished, instead of leaving
the client to poll for it.

## `tasks.start_async`

Starts any tool as a durable task and returns the task id at once. The task row is still written before
the work starts, exactly as `tasks.start` does. When the task reaches a state, the bridge sends a logging
notification (`notifications/message`) to the session that started it, carrying the task id, the tool, the
state, and the error if there was one.

The level is not decoration: a failed task arrives at `error`, and a task whose outcome is `Unknown` - the
machine may or may not have done the thing - arrives at `warning`. Neither is allowed to look like
success.

The notification is a courtesy, not the record. `tasks.status` is still authoritative, and a client that
never receives a notification is still correct as long as it asks.

## The transport is stateful now, and that is the reason

The SDK's default since the 2026-07-28 protocol revision is stateless, and in stateless mode the transport
refuses to send anything the client did not ask for: an `InvalidOperationException`, not a silent drop. A
task finishing after its own request ended is exactly that case, so the endpoint now runs with
`Stateless = false`. This bridge is one process on one machine, so session affinity costs nothing here. A
client that keeps its `Mcp-Session-Id` gets the GET stream that makes a notification deliverable; a client
that does not is unaffected apart from polling.

When a notification cannot be delivered, the bridge journals `task_notify` with decision `dropped` and the
task carries on - a courtesy must never decide whether the work happened. The journal is how you tell
"pushed and lost" from "never pushed".

## What being stateful costs, and what bounds it

**Sessions are bounded, and the bounds are set here rather than inherited.** An idle session is dropped
after 30 minutes without a request (the SDK default is 2 hours) and at most 64 are tracked at once (the
default is 10,000, which on a machine that stays up for days is a bound in name only). A dropped session
costs a client one re-initialize; an unbounded dictionary costs the owner memory for as long as the
machine is on.

**A client must echo the session id.** `initialize` with no header is answered and the server returns an
`Mcp-Session-Id`; every later request has to send it back, which the MCP specification requires of
clients. A request without it is refused with 400 and a message that says why. That is asserted in the
tests rather than discovered in the field.

**The cold path still works, and it is tested.** An agent that has never seen this bridge, following
`/install.md`, initializes with no session of its own, receives an id, and completes a tool call with it.
An abandoned session - initialized and then dropped - does not block the next client.

## Verified

Installer: `InstinctDirectBridgeX-0.6.0-pre-setup.exe`, 191,793,824 bytes, SHA-256
`9db15ddfa5d19471789bd48882d0f687717d1c6e8cabee4764884ad00015ba1a`. Unsigned, built by the windows e2e
job from `224e2e5`, uninstall entry reads 0.6.0-pre. Windows e2e run 50944940575, both jobs green on that
commit - the installer job (silent install, health from the installed host, uninstall keeping user data,
reinstall, upgrade over 0.5.0-pre with the data marker intact) and the dashboard job, which now also runs
the dashboard-first cold start against the stateful endpoint. The linux job on the same commit ran the 157
unit tests and every e2e, green.

- `tests/task_notifications_e2e.py`, 9 checks against a started host with the real Python MCP client, in
  the linux CI job: `tasks.start_async` returns in 0.06s for a command that runs for 4s; the notification
  arrives after that request has ended, naming the task, the tool and `Completed`, at `info` level;
  `tasks.status` agrees with it; a task that fails arrives at `error` with state `Failed`; both are
  journalled as `task_notified`.
- `tests/mcp_session_e2e.py`, 6 checks: a cold initialize is answered and issues a session id; the cold
  client calls a tool with it; a call without it is refused with 400; an abandoned session does not block
  a fresh one, which then works.
- 157 unit tests, including the level for every task state and the assertion that `Unknown` is never
  reported as success.
- The three probes that talk JSON-RPC by hand (`dashboard_probe`, `windows_smoke`, `shell_encoding_e2e`)
  now initialize and carry the session id, because they are clients too and the endpoint no longer
  pretends otherwise.

## Still not proven

- A client that opens no GET stream. The drop is journalled and the task is unaffected, which is the
  designed behaviour, but no real client of that shape has been run here.
- Windows. The transport change is exercised on Linux so far; the Windows job runs the dashboard probe
  and the installer, not this test.

# Release notes - v0.5.0-pre

Pre-release. The bridge speaks more of MCP than tools now: four read-only resources and three prompts.

## Resources: the facts an agent should be able to read without spending a call

- `bridge://status` - version, uptime, profile, counters, device facts.
- `bridge://capabilities` - every tool with its category and elevation requirement.
- `bridge://permissions` - the active profile and, for every tool, whether that profile allows it and
  why not.
- `bridge://audit/tail` - the most recent audit entries.

Every resource that has a tool twin returns that tool's own output: the resource method calls the tool
method rather than rebuilding the payload. Two code paths would eventually answer two different things,
and an agent reading one answer while another calls a tool that gives a different one is worse than
having no resource at all.

`bridge://permissions` is new information rather than a copy. It resolves each tool through the same
authorizer the MCP endpoint uses, so an agent can read what it may do instead of finding out by being
refused.

Nothing readable here is not already answerable through the tools: no token, no secret, no path outside
the data directory, and no machine identity beyond what `bridge.status` already prints to a paired
client.

## Prompts: the order to ask things in

`bridge.diagnose` (optional `symptom`), `bridge.run-long-command` (optional `command`) and
`bridge.summarise-audit` (optional `limit`). Each is text that names tools; none of them calls anything.
Every argument is optional, so a client that gets a prompt with no arguments still receives something
usable. A test asserts that every tool a prompt names exists in the catalog, because a prompt that sends
an agent to a tool this bridge does not have is a support ticket written in advance.

## Reads are journalled

`resources/read` and `prompts/get` now leave audit rows - action `resource_read` and `prompt_get` - with
the client id, the token fingerprint, and the resource URI or prompt name in the target column. Before
this the journal only saw `tools/call`, which meant a client could read this machine's facts without
leaving a trace, in the one record the owner has. `tools/call` rows are unchanged: same action, same
`tool_name` column, so the dashboard and every existing query read exactly the rows they always did.

## Verified

Installer: `InstinctDirectBridgeX-0.5.0-pre-setup.exe`, 191,787,692 bytes, SHA-256
`8f0861a751b7687f837c5c9bcd7895ff6af282e51dc5017bf2ce9abed9d65e47`. Unsigned, built by the windows e2e
job from `02bfff6`, uninstall entry reads 0.5.0-pre. Windows e2e run 50939041632, both jobs green on that
commit: the installer job (silent install, health from the installed host, uninstall keeping user data,
reinstall over the same version, upgrade over 0.4.1-pre with the data marker intact) and the dashboard
probe, which is also the check that registering resources and prompts did not disturb the tool surface or
the frame. The linux job on the same commit ran the 149 unit tests and every e2e, green.

`tests/resources_prompts_e2e.py`, 20 checks against a started host with the real Python MCP client, in
the linux CI job:

- `initialize` advertises both capabilities; `resources/list` returns exactly the four URIs.
- `bridge://status` and `bridge://capabilities` return the same version and the same tool count as their
  tool twins (70 tools).
- `bridge://permissions` resolves all 70 against the Standard profile: 67 allowed, 3 denied, every
  denial carrying its reason.
- The three prompts return text, work with no arguments, honour their arguments, and name 11 tools that
  all exist.
- The journal shows 4 `resource_read` and 4 `prompt_get` rows, attributed to the client with a token
  fingerprint.
- No resource body contains the dashboard token.

## Still not proven

- Resource subscriptions. The bridge does not push updates; a client reads again when it wants to.
- Any client other than the Python one. Discovery is the SDK's, so a client that lists resources should
  see them, but that is inference from the protocol rather than something that was run.

# Release notes - v0.4.1-pre

Pre-release. One defect fix over v0.4.0-pre, and it is a visible one.

## Switching tabs showed two tabs at once

The tab content host had a transparent background (`App.xaml`, the `TabControl` style), so the area
under the selected tab was never painted over. When the window was partly off screen - which is where
the test runner leaves it - the compositor did not repaint that area, and the previous tab's cards
stayed in the frame underneath the new tab's content. On a machine where the window is fully on screen
it usually repaints and looks correct, which is why this survived until now: it is not a layout bug, it
is a missing opaque background.

Fixed by giving the tab content the window's own background colour. The dashboard probe also moves the
window to 0,0, fits it inside the primary screen and prints the size it used, so a stale-pixel artifact
cannot be mistaken for a rendering bug again - but the opaque background is the fix, not the move.

## The probe reads pixels now, and its first two runs failed on itself

Every text assertion in the probe passed while the frames were wrong, because UI Automation reports only
the selected tab's elements even when the window still shows the previous tab underneath. So the probe
now decodes the capture and asserts on a rectangle that a correct frame leaves uniformly empty: the body
of the **Tasks** tab, which the probe never fills because it never runs a task. A stale frame paints the
previous tab's rows into exactly that space.

That check failed its first two Windows runs, and both failures were the check rather than the dashboard.
The first measured a band of desktop, because the window (1030x781) is larger than the runner's screen
(1024x768) and moving it to 0,0 still left part of it outside the display. The second measured the
Execution Log body, which looks like the ideal empty witness and is not: the probe's own tool calls fill
it before the walk arrives, so it read 743 colours and 0.449 coverage on a frame whose log rows were all
real. Asserting on the Tasks body instead reads 101 colours and 0.981 coverage on a correct frame, against
351 colours and 0.475 for the same rectangle over the Permissions tab, which is what a stale Tasks frame
would be carrying.

The check is a gate, not advice: the probe exits 6 when the empty body is not empty.

## Verified

Installer: `InstinctDirectBridgeX-0.4.1-pre-setup.exe`, 191,771,510 bytes, SHA-256
`8d9566b04626b64c303343d980f0b1b8832e1b9bc712629d0eb096f30f2990cd`. Unsigned, built by the windows e2e
job from `4f14743`, uninstall entry reads 0.4.1-pre. I hashed the downloaded asset again after publishing
and compared it with the file the job produced.

- Windows e2e run 50937257304, both jobs green on `4f14743`. The installer job: silent install, the
  installed host answers health, the dashboard stays up, uninstall removes the install and keeps user
  data, reinstall over the same version keeps it, and the upgrade over 0.4.0-pre replaces the binaries,
  stops the old host, keeps the data marker and leaves one install directory and one uninstall entry.
- The dashboard probe on the same run: twelve tab captures plus the Internet Access states, the empty
  Tasks body uniform at 101 colours / 0.981 coverage, and the reconnect checkbox photographed on its tab.
- The unit suite was last run at 149 tests on `f067662`. Nothing since then touches product code: the
  changes are the probe, `scripts/secrets_sweep.py` and this documentation.

**If you installed v0.4.0-pre, upgrade to this one.** v0.4.0-pre is left in place and unchanged.

## Still not proven

- The paint fix on his machine. What is proven is the frame on a runner whose window was partly off
  screen, which is the condition that reproduced the defect. A correct frame there is strong evidence;
  it is not his display.
- The stale-frame assertion covers the Tasks tab only. It would not catch a stale frame on a tab whose
  body is supposed to be full of content, which is why the Execution Log is captured and not asserted.
- Nothing here was run against a real ngrok agent or a real token; that gap is unchanged from 0.4.0-pre.

# Release notes - v0.4.0-pre

Pre-release. Three things in one install: one-prompt setup for any MCP client, a button that copies
that prompt for you, and a tunnel that comes back by itself after a restart.

## The tunnel now reconnects by itself - and it starts OFF

**It is off until someone presses Connect once.** That first press is you saying this machine may be
reachable from the internet. From then on the bridge brings the tunnel back by itself whenever it
starts, including after an upgrade, with nobody at the keyboard. To stop that, untick the box next to
Connect; the machine then stays local after a restart until Connect is pressed again.

It reconnects **only if the ngrok agent is on the machine**. If the agent is missing, the reconnect
fails, the window says so, and the journal records the attempt - it does not sit in a retry loop.
The red reachability banner is unchanged: an automatic tunnel is exactly as loud as a manual one.
Every reconnect is journalled as `auto-start` (actor `host`), separate from a manual connect
(actor `dashboard`), so the journal can always answer "who opened this machine".

The setting lives in `<data>/tunnel/auto-connect` rather than in the database, because it is read
while the host is starting, before anything opens the database - and because deleting that file is
the fix on a machine whose window cannot be opened.

## One prompt, any MCP client

`GET /install.md` on the bridge's own public origin: a plain markdown document that states the origin,
how to pair, the configuration for the client being used, and a failure table with the real error
strings this bridge returns. It carries no dashboard token, no bearer value, no machine identity and
no tool count - it tells a stranger how to ask for a pairing code, not how to get one.

The dashboard's Pairing & Access tab now has **Copy agent prompt** next to Create pairing code. It
mints a fresh code at click time (a code from an earlier visit is spent or expired) and puts the whole
paste-ready prompt on the clipboard. Before this the user assembled that prompt by hand from the
document, which was the friction the feature exists to remove.

## Verified

Installer: `InstinctDirectBridgeX-0.4.0-pre-setup.exe`, 191,771,231 bytes, SHA-256
`ae6f6a55fafb49123f0840c861f2fdea9b8076683dca94a29570e8f85b613d50`. Unsigned, built by the windows e2e
job from `f067662`, uninstall entry reads 0.4.0-pre.

- 149 unit tests, including the prompt text, the UTF-8 shell contract and the probe classifier.
- `tests/tunnel_restart_e2e.py` 25 checks: the flag starts off; switching it on makes the host try by
  itself; a failed reconnect is journalled, leaves the tunnel off and leaves no process; switching it
  off stops the attempt entirely.
- `tests/install_md_e2e.py` 14 checks against a running host: the document served on the tunnel origin
  and on loopback, no token in it, the admin API still 404 there, then the document's own flow -
  mint a code, pair on the origin, `initialize`, `tools/list`, and a 401 without a token.
- The Windows dashboard probe and the installer job run on this commit; their artifacts are the
  evidence, and the probe photographs the new checkbox and the new button.

## Still not proven

- The reconnect with a real ngrok agent and a real token: the CI runner has neither, so what is proven
  is the decision path and the failure path. His machine is the first real reconnect.
- Anything in this release on Windows beyond the dashboard probe and the installer: the document
  endpoint and the reconnect were exercised on Linux against `Bridge.TestHost`.
- The kill switch against a real public address, and the free plan's ceiling with real traffic.

# Release notes - v0.3.1-pre

Pre-release. This one is stability and honest instrumentation: what happens on a restart, what the
address looks like when the free plan runs out, and a way to prove the kill switch from outside.

## Restart with the tunnel configured

`tests/tunnel_restart_e2e.py`, 16 checks, wired into the linux CI job. Three restarts against one data
directory, with `Tunnel.Enabled=true`:

- the host comes up with the tunnel enabled and does not start it without a token, and says why in the
  token's own words (`TunnelService.cs` -> `ConfigurationHint`, surfaced by `/admin/tunnel`)
- a stored token survives the restart (`SecretStore`, `TunnelService.IsConfigured`)
- a token alone still does not start anything on boot
- a start attempt with no agent is refused with a reason and leaves the tunnel off
- no `ngrok` process is spawned in any of those states, checked in the process list rather than assumed
- clearing the token and stopping leaves nothing running

That is the restart half of the feature proven without an ngrok account. What it cannot prove is the
handshake itself, which needs a real token - see the honest gap at the bottom.

## The free-plan ceiling

`Runtime/TunnelProbe.cs` classifies what a request to the public address actually reached, and the
watchdog now says which of two different things happened:

- the bridge answered its own health payload: the machine is reachable
- something else answered - ngrok's edge with an `ERR_NGROK_...` page, a 429, a 402: the machine is not
  reachable, and if the agent is still alive the message names the likely cause (the monthly request or
  traffic ceiling) instead of "the tunnel may have dropped", which sends the user looking in the wrong
  place
- nothing answered at all

The kill switch is unchanged in the direction that matters: a stop is confirmed only when the bridge
itself is not answering. An edge refusal is not the bridge, so an exhausted plan does not turn a
confirmed stop into a false "treat the machine as exposed".

Seven unit tests cover the classifier with the exact shapes the free plan produces - an
`ERR_NGROK_4004` page on a 200, a bare 429, a 402, a 502, and a browser interstitial - because spending
20,000 real requests to find out what a quota error looks like is not a test anybody can run.

## The kill switch, provable from outside

`tests/kill_switch_probe.py <public-url>` samples the address every two seconds and prints a timeline
with a verdict. It is the instrument for the one proof that cannot be automated here: a real tunnel, a
real public address, and a person pressing Disconnect. It counts only the bridge's own health payload
as an answer, so an edge error page cannot be mistaken for a live machine. Run it from outside, press
Disconnect, and the verdict is either "confirmed from outside" or "still answering".

## The AGENT card's installed text

The copy moved out of the WPF view model into `Bridge.Core.TunnelAgentCopy`, so it can be asserted on
any platform: three unit tests cover the missing state, the installed state with a path, and the
installed state with no known path. The dashboard probe additionally asserts, on the Windows runner
that has no agent, that the tab shows the download sentence and never the installed one. The installed
sentence itself has still never been seen on a machine that has the agent - it is asserted, not
observed, and that stays in this file until a real machine shows it.

## Verified

- 134 unit tests (7 new for the probe classifier, 3 for the agent copy).
- `tests/tunnel_restart_e2e.py` 16/16 against a running host on Linux.
- The Windows dashboard and installer jobs re-run on this commit; their artifacts are the evidence.

## Still not proven

- The ngrok handshake, the kill switch against a real public address, and the plan ceiling with real
  traffic. All three need the owner's machine and his ngrok account; the first Connect on 22 December
  2026 proved the handshake once, and the other two are what `kill_switch_probe.py` is for.
- The job-object crash path: unit tests only.

# Release notes - v0.3.0-pre

Pre-release. Not a finished product. This one is about a defect the first real remote client hit
within an hour of connecting: it could not renew itself.

## The defect

Pairing issued an access token that died after 3600 seconds and a refresh token good for 30 days - and
the token endpoint was not reachable on the tunnel origin at all, so there was nothing to refresh
against. `/pair` did not name the client either, and `/oauth/token` requires a `client_id`. A remote
client's only way to continue was a fresh one-time code from the dashboard, which needs the owner
sitting at the keyboard. That defeats remote access.

## What changed

- **`/oauth/token` is now on the tunnel origin, for the `refresh_token` grant only** (`BridgeHost.cs:160`,
  `Security/OAuthEndpoints.cs:197-203`). Every other grant answers `400 unsupported_grant_type` there,
  so the authorization-code exchange and the consent page stay loopback-only. `tests/remote_refresh_e2e.py`
  drives a pair, a refresh, a replay and both refusals against a running host: 15 checks.
- **`/pair` now returns `client_id`** (`OAuthEndpoints.cs:275`, `TokenResult.ClientId`), so the
  client it just paired can actually use the token endpoint.
- **Refresh reuse now revokes the whole token family** (`OAuthService.cs:148-164`). A replayed refresh
  token means a copy leaked or the client is confused; either way the family dies and the client pairs
  again. That is the theft detection OAuth 2.1 asks for, and it replaces "the old token stops working
  but the new one keeps working", which left a thief holding a live token.
- **The audit journal names who acted** (`Security/ToolGuard.cs:54-59`, `BearerAuth.ClientItem` at `Security/OAuthEndpoints.cs:452-453`). Rows read
  `client:paired-...` and carry a 12-character SHA-256 fingerprint of the token in the detail, instead
  of the flat `mcp-client` every row used to share. Measured on a live host: actor
  `client:paired-70e3aad777508c1f`, action `tool_call`, tool `bridge.ping`, detail `102ms, token 08ba63f54de1`.
- **The AGENT card tells the truth in both states** (`MainWindow.xaml:279-293`, `TunnelAgentInstalledText`).
  It used to say "press the button to download it" whether or not the agent was installed, which read as
  "not downloaded" on a machine where the tunnel had just run. It now shows where the agent was found
  (`TunnelService.ClientPath`, `AdminEndpoints.cs:172`) when it is present, and only explains the
  download when it is missing. The `%LOCALAPPDATA% grok.` typo - a real line break where `\ngrok`
  belonged - is fixed.

## Already covered, checked rather than assumed

`/pair` brute force: the limit and the lockout already existed (`Security/RateLimitMiddleware.cs:70-79`,
`RateLimitOptions.PairPerMinute = 5`, lockout after failures), and `tests/rate_limit_e2e.py` already
proved the 429 and the `Retry-After` against a running host. Nothing was added; the evidence was
pointed at.

## Verified

Installer: `InstinctDirectBridgeX-0.3.0-pre-setup.exe`, 191,753,791 bytes, SHA-256
`4d5b02b85124df68684f2c61a4afb784dfcfc039eb9acb31e69a0e43d3ba0148`. Unsigned, built by the windows e2e
job from commit `c6c4c2d`, uninstall entry reads 0.3.0-pre.

- 124 unit tests, including two new ones: a replayed refresh token kills the family including the
  newest access token, and a token result names the client it was issued to.
- `tests/remote_refresh_e2e.py`, 15 checks against a running host, all passing on Linux: pair over the
  origin port, refresh over the origin port, rotation, replay refusal, family death on both ports, and
  the authorization-code grant refused there.
- The dashboard, installer and Windows jobs re-run in CI on this commit; the artifacts are the evidence,
  as before.

## Still not proven

- The ngrok handshake from his network is now proven once, by his own first Connect on 22 December
  2026 (a paired client called 70 tools and read a file through the public address). The CI job that
  would repeat it still skips without `NGROK_AUTHTOKEN`; its name says so.
- The kill switch against a real public address, from outside.
- The job-object crash path: unit tests only.
- Behaviour at the free plan's 20,000 requests / 1 GB ceiling.

# Release notes - v0.2.4-pre

Pre-release. Not a finished product. The sections below separate what was run and passed from what has
only been compiled, and from what has to be checked on the real machine.

This build adds the thing he asked for after the pairing question: the bridge can be reached from the
internet through an outbound tunnel, and the security around that is the point of the release.

Installer: `InstinctDirectBridgeX-0.2.4-pre-setup.exe`, 191,756,262 bytes, SHA-256
`cc5ed23a16ad9608c8cd3465475819fc7ab1344c3d5d602cb3f8304e44dc0a91`. Unsigned. Built by the windows e2e
job from commit `0df91e5`, where the installer takes its version from `Directory.Build.props` instead of
a string typed into the workflow.

## What is new

- **Internet access, off by default.** A new tab in the dashboard, `Internet Access`, switches an
  outbound tunnel on and off. The bridge still listens on `127.0.0.1`; nothing about how it listens
  changed. The tunnel client is ngrok, chosen because its free plan gives the account one fixed dev
  domain that survives restarts and because its edge passes Server-Sent Events, which the MCP transport
  requires. A quick Cloudflare tunnel was built first and abandoned: it does not carry SSE, so every MCP
  call through it would have failed. That is documented rather than hidden.
- **The agent is fetched, not bundled, and checked.** `Get the ngrok agent` downloads ngrok 3.39.17 from
  ngrok's own release, verifies the archive against the SHA-256 ngrok publishes for that version
  (`b0d75fed...`), and refuses and deletes anything that does not match. ngrok's terms require their
  written consent to redistribute the agent to people who keep their own account, so it is not in the
  installer.
- **The authtoken is a secret, treated as one.** Pasted once into the tab, stored encrypted in the data
  directory (DPAPI on Windows), never shown again, never logged, never in the audit journal, never on a
  command line. `Clear token` removes it in one action, and with no token the tunnel cannot start.
- **The window says when it is exposed.** While the tunnel is up there is a red strip across the top of
  every tab with the address that is reachable. There is no state where the tunnel is up and the window
  looks calm.
- **A kill switch that proves itself.** `Disconnect` kills the agent's process tree, waits for the exit,
  and then requests the public address. Because the dev domain is fixed, the hostname keeps resolving
  after the agent stops, so the test is "does the bridge answer there", not "does the name answer". If
  it does, the window says the stop was **not** confirmed, names the likely cause (another ngrok session
  on the account), and tells the user to treat the machine as exposed. The tunnel is also torn down on
  host shutdown, on a crash (Windows job object, `KILL_ON_JOB_CLOSE`, so the kernel does it), and on
  uninstall.
- **The tunnel serves three routes only: `/mcp`, `/pair` and `/health`.** The admin API and the whole
  OAuth surface answer 404 on the tunnel origin. The browser consent flow stays local because its consent
  page had no owner session behind it: a POST carrying `decision=approve` from anyone issued a code, and
  with dynamic registration open that was a complete bypass. It now requires a single-use nonce minted
  with the page, bound to every parameter and expiring in five minutes, and it is not exposed at all. The
  remote path is a pairing code from the dashboard.
- **The tunnel cannot reach the admin API or the OAuth surface.** The tunnel points at a second
  loopback listener that serves only `/mcp`, `/pair` and `/health`; every other path answers 404 there.
  That was measured on a live host, not assumed: on the tunnel port `/oauth/register`,
  `/oauth/authorize`, `/oauth/token`, `/.well-known/oauth-authorization-server` and `/admin/status` all
  returned 404 while `/health` returned `{"status":"ok"}`, and the same host served `/oauth/register`
  normally on the loopback port. The guard is a port-level allowlist (`BridgeHost.cs:156-157`), so a new
  public route has to be added there or it will 404 on the tunnel.
- **Rate limits and lockouts** on the endpoints that are now public: see
  `docs/SECURITY-ENDPOINTS.md` for the numbers and the reasoning behind each one.
- **TLS without skipping verification.** The agent runs with `--upstream-tls-verify
  --upstream-tls-verify-cas <bridge.crt>`, so the hop from the agent to the bridge is verified against
  the bridge's own certificate instead of being accepted blindly (ngrok does not verify its upstream by
  default). The dashboard pins the same certificate by thumbprint. There is no skip-verification path
  anywhere, including the probe that confirms a stopped tunnel is gone, which also sends
  `ngrok-skip-browser-warning` so ngrok's free-plan interstitial can never be read as an answer.
- **The provider is one interface.** `ITunnelProvider` with ngrok as the default and Tailscale Funnel
  behind the same interface, chosen by `Tunnel:Provider`. The kill switch, the origin port, the limits
  and the dashboard do not know which client runs.

## Tested, and how

Run and passed in this build:

- 123 unit tests, 25 of them new for this feature: the rate limiter (limit, window rollover, per-source
  isolation, lockout and expiry, success clears failures, sweep), the kill switch against a real child
  process (pid gone after the stop, not just a flag), the ngrok provider (address parsed from the
  agent's own JSON log and not from ordinary lines, error lines recognised, `--upstream-tls-verify` and
  our CA present with no skip-anything flag, the token absent from the command line, a missing token
  reported instead of starting), the encrypted token round trip, and the agent download (a file that
  does not match the published hash is refused and deleted, a matching one is installed where the
  provider looks for it), plus the consent nonce (single use, bound to its request, an invented or missing
  one approves nothing) and the forwarded-source keying (two forwarded addresses count separately, and
  headers are ignored when the tunnel is down or the peer is not loopback).
- `tests/oauth_e2e.py` (15 checks): a forged approval produces no code, an invented consent nonce
  produces no code, a consent nonce cannot be replayed, the real page-then-approve flow still issues a
  code, and `/health` says only that the bridge is up.
- `tests/rate_limit_e2e.py` (13 checks, against a running host): the origin port serves `/health` and
  OAuth metadata and returns **404** for `/admin/status` and `/admin/tunnel`; `/pair` refuses with `429`
  plus `Retry-After` once the limit is passed; registration and token are limited in their own buckets;
  a JSON body on the token endpoint is a 400, not a 500; the admin API still answers on the main port.
- The Windows jobs in this build's own CI, all green on commit `0df91e5`: the dashboard was launched
  next to a live bridge and driven through UI Automation (every tab screenshotted, both Internet Access
  states captured - no token and token configured - with the provider, the fixed address and the token
  status read out of the window, and a check that every button the tab's text names actually exists in
  the window); and the installer installed, started, uninstalled, reinstalled and upgraded over an
  existing install.
- The previous build's real-tunnel CI job passed on commit 0401b42 with a Cloudflare quick tunnel: a
  public address was issued, answered `/health` from the runner, refused `/admin/status` with 404, and
  the kill switch confirmed the stop. That proves the tunnel lifetime, the origin separation and the
  stop-confirmation probe against a real public address. It does not prove the ngrok path, and it did
  not carry an MCP call - which is exactly why the provider changed.

Not tested here, and needing the real machine:

- The ngrok handshake from his network. No authtoken exists on the build machine, so no ngrok address
  was ever obtained here.
- The Windows job object kill-on-crash path. It is Windows-only code that never ran here; it is asserted
  by unit tests only and marked as needing Windows in the tool matrix.
- A real install on a real Windows machine. The install, upgrade and uninstall evidence above is a
  GitHub Actions `windows-latest` runner's, not a person's machine, and the build is unsigned, so
  SmartScreen will warn the first user who runs it.
- The ngrok handshake from his network. The CI job that would exercise a real public address skips
  when the repository has no `NGROK_AUTHTOKEN`, and it skipped in this build's run - it is a skip, not a
  pass. The first Connect on his machine is the real test.
- The 20,000 requests / 1 GB monthly ceiling of the free plan. No usage counter is shown because
  reading it needs an API key with more scope than the agent token; the tab and the docs say so instead
  of showing a number that cannot be verified.

# Release notes - v0.2.3-pre

Pre-release. Not a finished product. Read the sections that follow: what works, what is proven on
Windows, and what has never run at all.

This build adds two things he asked for: the installer now upgrades an existing install in place,
and the dashboard waits for the bridge host before it asks it anything.

It also fixes the second half of that defect: the call that issues a pairing code is a POST, and the
previous build's per-request token was only attached to GETs, so pairing returned 401 on a machine
where everything else looked healthy. Every admin call now goes through one path that attaches the
token, and two tests cover it: one asserts the route answers with a code and refuses without the
token, the other drives the Pairing & Access tab in the real window and fails if it reports an error.

The build before that fixed the defect that made v0.2.0-pre and v0.2.1-pre unusable on a real machine: if the
dashboard was opened before the bridge host had ever run, it never picked up the admin token, so every
request came back 401 and the window sat at BRIDGE OFFLINE with empty lists. The dashboard now reads
the token on every request and retries once on a 401, and there is a CI test that opens the dashboard
first and starts the host afterwards to prove it recovers on its own.

Installer: `InstinctDirectBridgeX-0.2.3-pre-setup.exe`, 191,771,393 bytes, SHA-256
`b523e669c3b4875a940500ce9e34ef8f6bb55addd839da94f1e2d2fcc5704281`. Unsigned.

## Implemented

- MCP server over Streamable HTTP on `127.0.0.1:8787`, HTTPS with a self-generated loopback certificate
  that is pinned by thumbprint.
- 70 tools: `bridge.*` (5), `system.*` (8), `shell.*` (2), `filesystem.*` (13), `process.*` (6),
  `desktop.*` (19), `applications.*` (3), `network.*` (6), `tasks.*` (8).
- Engines: shell (bounded output, hard timeout, tree kill), filesystem (root allow-list, hash, tail,
  glob search), process (list/details/start/kill/wait), system (info, drives, adapters, env, services,
  clock), network (adapters, gateway, public IP probes, UPnP IGD discovery and port mapping, firewall,
  CGNAT and double-NAT classification), desktop (screenshots, window control, UI Automation, input,
  clipboard), applications (registry inventory, Start Menu, launch).
- Desktop session lifecycle: WTS-based session detection, lock detection via the Winlogon desktop,
  logon/logoff/lock events, session-0 refusal, and a clear refusal reason instead of a black screenshot.
- Permissions: Standard, Elevated, OwnerFullTrust, per-tool rows in SQLite, elevated tools refused under
  Standard, profile switching from the dashboard, every decision audited.
- UAC helper: separate process, ACL-restricted named pipe, HMAC-SHA256 handshake over a fresh nonce,
  fixed operation set, one-shot secret passed in a user-only file.
- OAuth 2.1 PKCE: authorization-server and protected-resource metadata, dynamic client registration,
  S256-only code flow, consent page, refresh rotation, revocation, and a single-use pairing code.
- Durable tasks: rows written before execution, leases, checkpoint before every side effect, batch with
  one child task per step, idempotency keys, and recovery that turns an interrupted mutating task into
  `Unknown` rather than replaying it. `tasks.resolve` is the only way an uncertain task runs again.
- Dashboard (WPF): status, device, network, connections, permissions, tasks, execution log, pairing code
  and profile switching, reading a token-gated local admin API.
- Audit journal, rolling file log, and an admin API that refuses requests without the dashboard token.

## Proven by execution (on Linux, against a real running host)

- 88 unit tests pass: schema and migrations, config defaults, device identity, key-chord parsing,
  authorization across all three profiles, OAuth (PKCE, replay, rotation, revocation, pairing), the
  elevated IPC protocol over a real named pipe, session policy, and the task state machine.
- Live MCP runs: 28 checks, including shell stdout/stderr separation, a 2-second timeout killing a
  sleeping process, filesystem round-trips with SHA-256, error envelopes, network diagnosis with real
  addresses, and desktop tools degrading cleanly on a host without them.
- OAuth end to end: 10 checks from discovery through registration, authorize, token, replay refusal,
  401 without a token, 200 with one, refresh rotation, and revocation.
- Reliability: five concurrent calls from separate sessions all return in about 0.2 s each; a batch
  records two child tasks; a task killed mid-flight by `kill -9` comes back as `Unknown` after restart
  with an explanation, and is not replayed.
- Performance: bridge host idles at about 96 MB resident and 0.1% CPU; 60 sequential calls at about
  100 calls/second peak near 105 MB and 58% of one vCPU.

## Verified on Windows

**The dashboard.** Launched on a Windows runner next to a live bridge, found by its window title,
screenshotted on all six tabs, its Refresh button pressed, and its pairing button pressed until it
issued a code. The captures are committed under `docs/evidence/dashboard/`. It has also been seen on
his own screen in v0.2.0-pre and v0.2.2-pre - he reported the BRIDGE OFFLINE window with empty lists
in the first and populated Status, Permissions and device panels in the second. The layout was never
the problem; the data reaching it was, and that is what this release fixes. Its cost is measured:
125.0 MB resident and 8.91% of one core with the bridge running beside it, in `docs/PERFORMANCE.md`.

**The installer.** A `windows-latest` runner built it from this code and ran it silently: five files in
place, the desktop shortcut, the start-menu folder, the registry entry with the version, the installed
host answering health, the dashboard running from the install, the uninstaller removing the directory
while the data directory survived, a reinstall over the same version, and a clean uninstall. It also
installed the previous published build first, ran it, wrote a marker into the data directory, then ran
this installer over it: the binaries were replaced, the old process was stopped by the installer
itself, the marker survived, and there was still exactly one install directory. That is not a pristine
VM image, and the copy it tested was built on the runner, so its bytes differ from this asset - same
sources, a different NSIS. One real defect was found this way: the uninstaller showed a modal message
box that would hang a silent uninstall, fixed before this build.


A GitHub Actions `windows-latest` runner now builds this code, runs the same 88 unit tests, starts the
shipping host (`InstinctBridgeX`) with its default configuration, and calls 42 of the 70 tools against
it for real. All 42 answered. The evidence file is committed at `tests/windows-verified.json` and the
run is linked from it. What that run actually did:

- a real screenshot: a 1024x768 PNG, 89 KB, with its SHA-256
- `desktop.session_state` reporting an interactive desktop in session 2, unlocked, automation allowed
- three top-level windows enumerated with handles, class names, process names and bounds
- the clipboard written and read back
- a key chord sent (`ctrl+shift+t`), and text typed
- 300 installed applications read from the registry
- `shell.run` through `cmd.exe`, exit code 0, stdout captured
- a durable task started, polled to completion, its result read back

That run also found and confirmed a real defect, which is why it mattered: the host could not serve
TLS on Windows at all, because the certificate's private key was loaded as ephemeral and SChannel
refuses to hand a server certificate a key it cannot reach. Fixed in the same commit series; the fix
is what the 42-tool run is standing on.

## Not verified - the honest list

- **The elevated paths have never run.** `shell.run_elevated`, `process.start_elevated` and
  `system.env_set_machine` need a UAC consent dialog, and a CI runner cannot click one. The transport
  underneath them is unit tested; the consent flow is not. On his machine they will refuse under the
  default Standard profile and raise the Windows prompt once he switches to Elevated.
- **Unsigned.** SmartScreen will warn on the installer and on every executable.
- **Inbound reachability is untested on his network.** The bridge is loopback-only by design; reaching
  it from outside needs a tunnel or a port mapping, and his router is suspected of CGNAT. The network
  tools will classify that once they run on the machine.
- **UPnP port mapping has never reached a real router** - the code path is exercised only against a
  simulated absence.

`docs/TOOL_MATRIX.md` carries this per tool, generated from the test results rather than written by hand.
