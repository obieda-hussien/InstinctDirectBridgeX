# Release notes - v1.21.23

Published 2027-01-01 as tag `v1.21.23`, cut from `main`. Supersedes v1.21.22, which stays published as it was.

## What this one is for

The owner said make it scroll and show all ninety-four tools, so the counter is gone and the list scrolls.

- **Permissions lists every tool in the profile**, not the first eight with a count. The count was honest but it was
  still a list that stopped; the tools are the thing he wants to see.
- **The cards scroll inside the window.** The content of a scroller sizes to what it holds unless it is told its
  width, and two columns that size to their contents shrink to two thirds of the window and leave the right third
  empty - that is what the first attempt did. The content is now pinned to the scroller's own width, so only the
  height moves and the two columns keep their width at any length.
- **The scroll range is arithmetic, not a layout question.** Asking a layout for its preferred height inside the
  scroll binding gave a number that scrolled past the end and showed an empty pane, twice, with two different
  spellings. The window now knows how many rows it holds, and a card is 96px with a 10px gap, so the range is that
  arithmetic: exact, and checkable in a picture.
- **The runner photographs the Permissions tab twice**, at the top and scrolled to the end, so the last tool being
  reachable is in the run's evidence rather than asserted.

## Measured

- Captured here against a bridge answering twenty tool rows: the top of the list, and the end of it, the last card
  reading `filesystem.list_directory`.
- The windows job's captures now include both, on the runner.

# Release notes - v1.21.22

Published 2027-01-01 as tag `v1.21.22`, cut from `main`. Supersedes v1.21.21, which stays published as it was.

## What this one is for

The tab that fills up: Permissions lists the profile's tools, one card each, and the layout is shown at capacity.

- **Permissions answers "which ones", not only "how many".** A count tells the owner nothing he can act on. The tab now
  shows the profile card, then one card per tool with its category above, the tool's name as the value, and its
  permission underneath - allowed, allowed and needs elevation, or not allowed in this profile.
- **The list stops at what the window holds, and says so.** Eight tools plus the profile card and a last card reading
  "12 more tools / the window shows the first ones; /admin/permissions has the whole list". A list that silently stops
  is a list that lies about being complete.
- **The first attempt at this broke, and the fix is in the layout's shape, not in a smaller number alone.** With twelve
  tools the sixth row ran off the bottom of the window and clipped a card halfway down. Scrolling inside the window was
  tried and did not take: the content of a Slint ScrollView sized to its contents, so the two columns shrank to
  two-thirds of the width and left the right third empty. What ships is the version that fits: five rows of two, full
  width, with the count of what is not on the screen.

## Measured

- Captured here against a bridge answering twenty tool rows: five rows of two, the last one reading "NOT ON THIS
  SCREEN / 12 more tools", with no card clipped and no empty column.
- The windows job's eight captures are the evidence that counts, and the Permissions tab is one of them.

# Release notes - v1.21.21

Published 2027-01-01 as tag `v1.21.21`, cut from `main`. Supersedes v1.21.20, which stays published as it was.

## What this one is for

The dashboard redesign the owner picked from two rendered options: two columns, and the value is the biggest thing on
a card.

- **Two cards per row instead of one.** The old card was a row: label on the left, value in the middle, detail on the
  right - the shape the WPF window had. It reads fine for six rows and badly for twelve, because everything is the
  same size and the eye has nothing to land on.
- **Inside a card: a small label, the value as the largest thing, and the detail underneath** as a note about that
  value rather than a third column to compare across rows. The value is what a person scans for, so it is what the
  card is built around.
- **The reading order is the order the cards were built in**: down the left column, then down the right. The split is
  done in the program, because Slint cannot filter a list into two halves, and both columns are drawn by one card
  component so the two halves cannot drift apart.
- **A tab with two cards fills one row of two**, which is what Internet Access shows, rather than leaving half a row of
  empty space in a column layout.

## Measured

- Captured here against a bridge answering those routes: the Status tab as three rows of two, and Internet Access as
  one row of two, both reading live values.
- The windows job's eight captures are the evidence that counts: every tab, on the runner, in this layout.

# Release notes - v1.21.20

Published 2027-01-01 as tag `v1.21.20`, cut from `main`. Supersedes v1.21.19, which stays published as it was.

## What this one is for

The window can read a list that sits under a named field, which is the shape two of the bridge's own answers have.

- **Pairing & Access was wrong and is now right.** `/admin/clients` answers `{"clients": [...]}`, and the window only
  read a top-level list, so it counted the enclosing object and said "1 paired" for any bridge at all - the right
  number on the runner by accident, the wrong number for anyone with two clients. It reads the list under the field
  now: two paired clients read as two, and the newest is named.
- **Chat reads the conversation.** `/admin/chat` answers `{"threads": [...], "messages": [...], "unread": n}`, and the
  tab now reads the messages list and the unread count: how many messages, how many unread, and the newest one with
  its author and its first sixty characters. Before this it said it was not ported, on purpose: a count that would be
  wrong is worse than a sentence.

## Measured

- Captured on a Linux box against a bridge answering both shapes: Pairing & Access reading `2 paired` with
  `newest: phone`, and Chat reading `2 messages, 1 unread` with `newest from agent: the build is green and the
  installer is up`.
- The windows job's own eight captures are the evidence that counts, and every tab is in them.

# Release notes - v1.21.19

Published 2027-01-01 as tag `v1.21.19`, cut from `main`. Supersedes v1.21.18, which stays published as it was.

## What this one is for

Three more of the phase-2 window's tabs read the live bridge, and the runner photographs all eight.

- **Execution Log reads `/admin/log`**: how many rows are in the last fifty, and the newest one in words - who acted,
  what they did, and what the journal recorded. A count alone would leave the reader opening something else.
- **Internet Access reads `/admin/status`** and answers the question the tab's name asks: is this bridge on https or
  plain http on loopback, where is it listening, and is any public address reported at all. With no public address it
  says so in a sentence - nothing of this bridge is published, only this machine can reach it.
- **Pairing & Access reads `/admin/clients`**: how many clients are paired, and the newest one by name.
- **Chat still says it is not ported yet**, and why: its answer is one object holding a list of messages, and this
  window has no reader for a nested list. Saying that is better than a count that would be wrong.
- **The runner now photographs all eight tabs**, one launch each, so the strip and every tab's own face are in the run's
  evidence rather than only the first four.

## Measured

- Captured on a Linux box against a bridge answering those routes: Execution Log reading `2 in the last 50` with
  `newest: client:paired-1 tool_call ok`, and Internet Access reading `https on loopback` with its listening address and
  `PUBLIC ADDRESS none` - "nothing of this bridge is published: only this machine can reach it".
- The windows job's own eight captures are the evidence that counts.

# Release notes - v1.21.18

Published 2027-01-01 as tag `v1.21.18`, cut from `main`. Supersedes v1.21.17, which stays published as it was.

## What this one is for

The phase-2 window's tab strip works, and three of its tabs read the live bridge.

- **The strip is clickable.** A tab changes colour when it is clicked and the cards below change with it. Before this,
  the strip was a picture of eight names: every tab looked like a tab and none of them did anything.
- **Connections reads `/admin/connections`**: how many connection events there are in the last fifty, and the newest
  one with its kind, its outcome and the client's name rather than an identifier.
- **Permissions reads `/admin/permissions`**: how many of the active profile's tools are allowed, out of how many, and
  which profile that is.
- **Tasks reads `/admin/tasks`**: how many tasks are recorded, how many are running, and the newest one with its tool
  and its state.
- **The other four say they are not ported yet, and which route they will read.** An empty frame that looks like a
  bridge with nothing to say is worse than a sentence that says the tab is still the WPF one.
- **The runner photographs every tab it can show.** `tests/ui_shot.py` takes a name, and the windows job opens the
  window on each of the first four tabs and photographs it, so a strip that only looks right on its first tab cannot
  pass.

## Measured

- Captured on a Linux box against a bridge answering those four routes: the Status tab as before, Connections reading
  `2 in the last 50` with `newest: tool_call ok from phone`, Tasks reading `3 recorded, 1 running` with
  `newest: browser.screenshot is running`, and Permissions reading its profile's allowed count.
- The windows job's own four captures are the evidence that counts, and they are attached to the run.

# Release notes - v1.21.17

Published 2027-01-01 as tag `v1.21.17`, cut from `main`. Supersedes v1.21.16, which stays published as it was.

## What this one is for

The rest of the tab work: put a named tab in front of the person, and close one when he says so.

- **`browser.switch` brings one named tab to the front of its window** and the window to the front, so the person is
  looking at the page the agent is working on instead of being told about it. It answers with the tab, its url, its
  title and whether it is still loading. Read-class: it moves the view, it changes nothing on the page.
- **`browser.close` closes one named tab and says what is in front afterwards.** It is in the confirmation gate's own
  list, not only marked mutating in the catalog, because a tab can hold a draft, a half-filled form or a checkout and
  nothing in a tab id says which. The tab's name goes with it, so a later call that used the name is told the tab is
  gone rather than landing on another tab.
- **`browser.tabs` is how an agent sees what he has open without reading his pages**: window, tab, name, title, url,
  which tab is in front, and nothing of the content.

## Measured

- The browser e2e drives a real Chromium and checks: switching to a named tab answers with that tab and its own url;
  closing a named tab through the owner's own confirmation says which tab it closed; the closed tab is gone from the
  list; and the closed tab's name comes back as an error that says the tab is gone.
- Host: the C# suite green on the same commit.

# Release notes - v1.21.16

Published 2027-01-01 as tag `v1.21.16`, cut from `main`. Supersedes v1.21.15, which stays published as it was.

## What this one is for

Several tabs open at once, and a picture of one of them, and a download that says where the file landed.

- **Tabs have names.** A Chrome tab id is a number that means nothing an hour later, and a page that navigates keeps
  its id while changing everything a caller would have used to recognise it. So a tab the bridge opens gets a name:
  the one the caller asked for (`browser.open` takes `label`), or the next free `tab-1`, `tab-2`. The name stays with
  the tab while the page navigates, `browser.tabs` lists it beside the title and URL, and every tool that takes a tab
  takes the name as well as the id. A name whose tab has closed is an error that says the tab is gone - never a quiet
  fallback to whatever tab is in front, which would act on the wrong page.
- **`browser.screenshot` photographs one tab.** Chrome only photographs the tab its window is showing, so the tab is
  brought to the front, captured, and the tab that was in front is put back; the answer says whether the view had to
  move. The PNG is saved to `%LOCALAPPDATA%\InstinctDirectBridgeX\screenshots` beside the desktop screenshots, and
  the answer carries the path, the byte size and the pixel size read from the file's own header.
- **`browser.download` says where the file landed.** It waits for the download to finish and answers with the path,
  the folder, the bytes and the type, with `uniquify` so a second copy of a name arrives beside the first instead of
  replacing it. A download the browser reports as interrupted is an error, not a "started".
- **The extension's host permission is now `<all_urls>`, and that is Chrome's rule, not a preference.** A picture of a
  tab needs `chrome.tabs.captureVisibleTab`, and Chrome refuses that call to an extension holding `http://*/*` and
  `https://*/*`: with those it answers "Either the '<all_urls>' or 'activeTab' permission is required", and with
  `<all_urls>` it returns the image. Measured both ways. `activeTab` is granted by a click on the extension's own
  toolbar button, so it cannot cover a capture an agent asks for, and the alternative - `chrome.debugger` - can also
  read every cookie in the profile, which this product has refused from the start. `file://` is reached only if the
  owner turns on "Allow access to file URLs" himself, which is off by default, and every non-http(s) URL is still
  refused at the bridge's own tool layer before a browser is asked anything. The extension is version 0.2.0.

## Measured

- The browser e2e drives a real Chromium and checks, on a page this repository serves: three tabs open at once - two
  named, one named by the bridge - each listed with its own id and its own url; a call by name reading the tab it
  names rather than whichever tab is in front; a name no tab holds coming back as an error that names it; a
  screenshot that is a file on disk at the size the answer claims, with a PNG signature and a pixel size; and a
  download through the owner's own confirmation whose reported path exists with exactly the bytes that were served,
  finished rather than only started, at the size it claims.
- Host: the C# suite green on the same commit.

# Release notes - v1.21.15

Published 2027-01-01 as tag `v1.21.15`, cut from `main`. Supersedes v1.21.14, which stays published as it was.

## What this one is for

The phase-2 window now reads the status answer the bridge actually sends, and shows nothing it did not get.

- **The colon after the endpoint is gone.** The card printed `https://127.0.0.1:8787:` because the reader kept the quote
  that ends the field. The reader now returns the value without it, so the endpoint reads as the bridge wrote it, and the
  card carries the MCP endpoint beside it as its detail line.
- **The transport is no longer "unknown".** It was unknown because the window looked for a field the bridge does not send.
  It reads the fields the answer has - `httpsEnabled`, `oauthEnabled`, `activeProfile`, `listeningOn`, `mcpEndpoint`,
  `toolsTotal`, `tasksRunning`, `tasksPending`, `connectionsActive`, `bridgeVersion` - and the transport card says `https`
  with the sentence that the certificate is this bridge's own, made on this machine.
- **A field that is not in the answer says so.** A card whose field is absent reads "not reported" instead of a blank, a
  zero, or a guess. The reader takes the top-level field of that name and only that one: a status answer carries a device
  object and a network object, and a reader that took the first match would show a nested value as if it were the bridge's.
  A window that shows a plausible wrong number is worse than one that says the bridge did not report it.
- **A value is never cut in half.** The value column holds the longest thing the Status tab prints ("oauth for clients +
  dashboard token") instead of eliding it at the old width.

## Measured

- The window is built in the windows job against a live bridge and photographed through the bridge's own
  `desktop.screenshot_window` (`tests/ui_shot.py`), with a frame under six thousand bytes counted as a failure.
- The capture shows ENDPOINT `https://127.0.0.1:8787` with the MCP endpoint beside it, TRANSPORT `https`, AUTH
  `oauth for clients + dashboard token` with the permission profile, TOOLS `104`, TASKS `1 running, 2 waiting`,
  CONNECTIONS `3` with the bridge's own version - every value read from the status answer, none of them clipped.

# Release notes - v1.21.14

Published 2027-01-01 as tag `v1.21.14`, cut from `main`. Supersedes v1.21.13, which stays published as it was. (1.21.13
was cut and built and never published: its windows run failed on a probe that photographed the dashboard before it had
repainted, not on the product. That probe is fixed here, and the checksums line it left behind stays as it is.)

## What this one is for

The extension can see inside frames, and the probe that photographs the dashboard waits for the picture.

- **`browser.frames`.** Lists every frame in a tab with the id the other tools take, its url, its title and how much text
  it holds, and says which one is the top document. A checkout, a docs site or an embedded form keeps its content in an
  iframe, and until now all of it read as an empty page. Read-only.
- **Every browser action can be aimed inside one.** `browser.read`, `browser.text`, `browser.click`, `browser.type` and
  `browser.wait` take an optional frame id, and the answer says which frame it came from. Without one they behave exactly
  as before, on the top document.
- **The dashboard probe waits for the change it is looking for.** It photographed the confirmation card once and failed
  when the frame was still the previous one - with the row already in the automation tree, which is the product working
  and the probe reading too early. A capture that expects a change now looks again, up to six times, and only the last
  look is recorded: a retry that succeeded is not a failure to report.
- **Phase 2 has a window, and the runner photographs it.** The `ui/` crate is built in the windows job against a live
  bridge and captured through the bridge's own `desktop.screenshot_window`, with a blank frame under six thousand bytes
  counted as a failure. (It did not get to run on 1.21.13; this release is where it does.)

## Measured

- Host: 781 tests green.
# Release notes - v1.21.13

Published 2027-01-01 as tag `v1.21.13`, cut from `main`. Supersedes v1.21.12, which stays published as it was.

## What this one is for

Phase 2 of the port has a window, and the runner proves it with a picture.

- **`ui/` is the dashboard as a Rust program.** A crate `bridge-ui`, drawn with Slint: the window at the dashboard's own
  size, the header with the product name and the bridge pill, the eight-tab strip, a RUNNING NOW section and the footer.
  It asks the bridge over the same loopback admin API the WPF window asks, with the same token, so the port has no private
  road into the product.
- **What it says when the bridge is not there is the part that matters.** The pill reads BRIDGE NOT ANSWERING and the card
  carries the reason, instead of an empty window that looks broken.
- **The evidence is a frame, not a claim.** A new windows-e2e step builds the window, runs it against a live bridge on the
  runner, and photographs it through the bridge's own `desktop.screenshot_window` tool. A frame under six thousand bytes
  counts as blank and fails the step, because a window that never rendered screenshots "successfully" too.

Nothing in the solution references `ui/`, nothing in the installer ships it, and the WPF dashboard is untouched: this is a
second thing that runs, not a replacement. The tabs move one at a time, and the WPF one stays until they have all moved.

## Measured

- Host: 780 tests green.
# Release notes - v1.21.12

Published 2027-01-01 as tag `v1.21.12`, cut from `main`. Supersedes v1.21.11, which stays published as it was.

## What this one is for

The browser extension stops being a list of tools and starts behaving like something that drives a browser.

- **`browser.wait`.** Waits for an element to appear, checking every quarter second up to a timeout, and answers with
  what it saw and how long it took. A page that renders its content after a fetch used to read as "nothing matches that
  selector"; now the tool sits there until it exists, and a wait that runs out is an error that says how long it waited.
  Read-only.
- **`browser.text`.** The page's readable text: the content root - main, article, or the body when there is neither - with
  navigation, headers, footers, scripts and hidden blocks removed, and paragraphs kept. `browser.read` still returns
  everything there is to click; this returns what a person would read. A selector that matches nothing is an error, not an
  empty string. Read-only.
- **A click now says what happened.** It fingerprints the page before and after, so "the click landed and the page
  changed" and "the click landed and nothing changed" are different answers with different notes. A click on an element
  that is present but hidden or disabled never reaches the page: it is refused with that reason, instead of reporting a
  click that did nothing.

## Proved where it matters

The windows end-to-end run drives all of it on a real page in a real Chromium: a button that answers 700ms late, a wait
that has to sit there for it, a wait that runs out and says so, the readable text without the page's navigation and
footer, a text selector that matches nothing, a click that changes nothing (reported as such), and a click on a disabled
button (refused). The unit tests cover the same answers through the tool layer, including that neither tool is marked
mutating.

## Measured

- Host: 780 tests green.
# Release notes - v1.21.11

Published 2027-01-01 as tag `v1.21.11`, cut from `main`. Supersedes v1.21.10, which stays published as it was.

## What this one is for

Phase 1 closes, and the uninstaller stops leaving its own runtime behind.

- **The admin door is split where it can be.** Thirteen of the dashboard's fifty-three routes are now answered by the Rust
  core and one more has its write there: the confirmation switch, the administrator switch's write, the conversation's
  three (read, mark-read, and the bytes of an attachment), on top of health, browser status, tasks, the phone's status and
  pairing, and the tunnel's three. The host keeps serving the rest and asks the core for these.
- **One writer per store, which is what decides the rest.** Thirty-nine routes stay the host's because their store has a
  second writer, or because they read the tool catalog: the gate spends a grant's use on the hot path, the host creates
  phone sessions and writes their state keys, the pairing code is cleared where it is spent, and the tunnel's settings live
  in a config file the running host holds in memory. `docs/MIGRATION.md` names every one of them with the reason, so phase
  3 starts from a list.
- **The switch stays the owner's.** Both switch routes are on the admin door, which takes the dashboard's token, and a
  client token opens no admin route whatever scope it carries. A test starts the real core, mints a local client with full
  scope through the product's own door, presents that token at the core's own switch route, and gets 401 with the row
  unmoved.
- **The uninstaller stops its own sidecar before deleting.** An upgrade that left the bridge's OmniLink sidecar holding
  `omni\omni-runtime` made the uninstaller finish with exit code 0 and leave eighteen files behind - `jvm.dll` and
  `lib\modules` among them - and the install directory with them. The uninstaller now stops the `java.exe` that lives
  inside its own runtime folder, scoped by path, and nothing else: a Java the owner runs for anything else is not its to
  kill, and the windows end-to-end run proves that with a second java, started from another folder, that has to survive the
  uninstall.
- **The upgrade step measures the product again.** It prints what is still running after the upgraded bridge stops, prints
  the uninstaller's presence, exit code and the listing of anything left in the install directory, and checks that the java
  outside the install is still alive afterwards.

## Also in this build

- The conversation's unread count is measured against the host's own watermark row, written in the host's own timestamp
  format, so the count and the mark cannot disagree about what "now" looks like.
- An attachment whose row exists but whose bytes are gone answers 404 rather than an empty file.

## Measured

- Core: 207 library tests and every suite green. Host: 778 tests green.

# Release notes - v1.21.10

Published 2027-01-01 as tag `v1.21.10`, cut from `main`. Supersedes v1.21.7, which stays published as it was. (1.21.8 and
1.21.9 were cut and built and never published: their runs failed - on the seal intermittent and on two of the core's own
tunnel tests sharing a file - so their work ships here with the fixes. Their lines in `docs/SHA256SUMS.txt` name builds
that were never released; nothing was rewritten to hide them.)

## What this one is for

There was one list of what is waiting for the owner and two places it could be kept. Now a question is visible and
answerable wherever it was asked - on the dashboard and on the phone - and the sentence that tells the owner his bridge
is down is no longer said on a single missed answer.

- **The core writes its questions down.** Its own gate kept requests in memory only, so a write asked for through the
  core's door waited for an answer the owner could never give. Every request it asks now leaves the same row the host's
  gate leaves - tool, target, arguments hash, state, expiry and a nonce - in the table the dashboard and the phone
  already read.
- **The ids no longer repeat.** The counter started at one in every process, so a restarted core could name a second
  question `ask-0001` while the first was still on screen. Ids come from random bytes now, and each request carries its
  own nonce for a phone to sign.
- **The dashboard shows both and answers both**, and so does the phone. Pressing approve sends the answer to the process
  holding the question, journalled with the same words as any other answer; a core that is not running says so rather
  than reporting an answer that did not land. Nothing about what the owner sees or approves changed: same card, same
  button, same signature over the same request.
- **The phone's approval path got its first end-to-end test before it was changed.** A real P-256 key, a registered
  session, the device cookie, the same-site header, a row with its nonce and a signature over `id.nonce.decision`. Three
  tests hold the path: a core-asked request answered from the phone and forwarded to the core, a signature over another
  request refused, and a host-asked request still answered here.
- **One missed answer is retried.** The windows end-to-end run failed on the same check four times and passed it on the
  same code eight times: the seal request made just after a phone registers its key returns nothing, the page says "the
  Rust core is not answering", and every other request in that run goes through. That sentence has to mean what it says,
  so a single miss is tried once more. Writing the test for it found a real bug in the retry - an `HttpRequestMessage`
  cannot be sent twice - so each attempt builds its own.

204 core tests and 775 host tests pass.

# Release notes - v1.21.8

Published 2027-01-01 as tag `v1.21.8`, cut from `main`. Supersedes v1.21.7, which stays published as it was.

## What this one is for

There was one list of what is waiting for the owner and two places it could be kept. Now a question is visible and
answerable wherever it was asked - on the dashboard and on the phone.

- **The core writes its questions down.** Its own gate kept requests in memory only, so a write asked for through the
  core's door waited for an answer the owner could never give. Every request it asks now leaves the same row the host's
  gate leaves - tool, target, arguments hash, state, expiry and a nonce - in the table the dashboard and the phone
  already read.
- **The ids no longer repeat.** The counter started at one in every process, so a restarted core could name a second
  question `ask-0001` while the first was still on screen. Ids come from random bytes now, and each request carries its
  own nonce for a phone to sign.
- **The dashboard shows both and answers both.** Pressing approve sends the answer to the process holding the question,
  journalled with the same words as any other answer. A core that is not running says so rather than reporting an answer
  that did not land.
- **The phone shows both and answers both.** Its list carries what this host holds and what the core asked; its signed
  answer reaches the right process. Nothing about what the owner sees or approves changed: same card, same button, same
  signature over the same request.

The change to the phone's approval path was written only after the test that proves it existed, because there was no
end-to-end signed-approval test before this release. It now has one: a real P-256 key, a registered session, the device
cookie, the same-site header, a row with its nonce and a signature over `id.nonce.decision`. Three tests hold the path -
a core-asked request answered from the phone and forwarded to the core, a signature over another request refused, and a
host-asked request still answered here.

204 core tests and 773 host tests pass.

# Release notes - v1.21.7

Published 2027-01-01 as tag `v1.21.7`, cut from `main`. Supersedes v1.21.6, which stays published as it was.

## What this one is for

The task store belongs to the core. Every transition of every durable task is the core's to write, and the host asks.

- **The runner writes through the core.** Create, lease, transition, attempts, checkpoint, complete, fail, step and the
  startup reconciliation all go to the core when one is running, and the host writes nothing; with no core at all the
  host keeps its own path, because a bridge with no core still has to run the work. There is no per-call fallback: a
  core that will not take a write throws, because a task that was not written down cannot be reported on and one that
  was not moved cannot be finished. Reads stay local - the runner reads its own task after every transition.
- **The two decisions an owner makes are the store's too.** `tasks.cancel` and `tasks.resolve` are on the core's
  registry, which is 39 tools. Resolve was the last write still reaching the table itself: its retry decision reset the
  row with its own UPDATE, which would have written locally while everything around it went to the core. It is one
  write on the door now.
- **A repair that cannot run no longer stops the bridge.** The startup reconciliation runs while the host is being
  built, and it goes to the core, so a core that was not answering made the whole host fail to start. It now says so
  once as a warning, leaves the tasks exactly as they are - a Running task still reads as Running - and reconciles on
  the next start, or as soon as a core answers.

The task tools that run work - start, start_async, batch - stay in the host, which is where the tools are. 202 core
tests and 769 host tests pass, and the host-beside-a-real-core path is green in the windows end-to-end run.

# Release notes - v1.21.6

Published 2027-01-01 as tag `v1.21.6`, cut from `main`. Supersedes v1.21.5, which stays published as it was.

## What this one is for

A tool argument can no longer be decided by the tool's own content, the core can read the task store, and a
delegation that cannot read the core's answer says so instead of answering from the host's copy.

- **Every argument is read from the key, not from the first place the name appears.** The core's JSON reader looked for
  the first occurrence of a quoted name anywhere in the body, and a value can spell a field's name. A call whose content
  mentioned `path` could decide which path a tool used: the core would resolve, check and write the path named inside the
  content instead of the one the caller sent, and the confirmation the owner sees would name the same wrong file,
  because both reads agreed with each other. It was bounded - the pre-flight still refused anything outside the folder
  the core owns - but a write landing on a file the agent never named is the quiet kind of wrong this product cannot
  ship. `field` now reads from the key first and falls back to the old search only when the name never appears as a key,
  so every existing caller keeps working and none can be steered by its own content.
- **The door fails loudly.** When a tool asks the core and the answer cannot be read, the host used to treat that as
  "there is no core" and answer from its own copy - which is how a phone's instruction was once consumed by the core
  while the agent was told nothing was waiting. A configured core now means the core's answer or a sentence: an ok with
  nothing in it, or no answer at all, is a failure the caller can see.
- **The task store is readable from the core.** `tasks.list`, `tasks.status` and `tasks.result` read the host's own
  table through the same settings and answer with the host's field names key for key. The registry is 37 tools.
- **The task store's write side exists and nothing calls it yet.** One route, `/core/tasks/write`, naming its action:
  create, lease, transition, attempts, checkpoint, complete, fail, step, recover, cancel, resolve. An action it does not
  know is refused. The host's runner still writes, deliberately - a table with two writers loses one of them - and the
  wiring is the next slice.

202 core tests and 762 host tests pass. The reader's fix was proved against a running core: a write whose content said
`{"path":"/tmp/pwned.txt"}` wrote `notes.txt` inside the core's own folder, with the content it was given, and nothing
appeared at `/tmp/pwned.txt`.

# Release notes - v1.21.5

Published 2027-01-01 as tag `v1.21.5`, cut from `main`. Supersedes v1.21.4, which stays published as it was.

## What this one is for

The phone's queue and the notes it leaves are the core's tools now, three more questions about the machine are answered
by the core, and a version number that was wrong is right.

- **The queue became tools.** `commands.list`, `commands.claim` and `commands.complete` are on the core's registry, which
  is 34 tools. The core owns the queue file, the claim lock and the completion record; the host's tools ask it instead of
  reading and writing their own copy.
- **The delegation that was not delegating.** The first version of that port looked right and was not: it read the core's
  answer one level too deep, found nothing, and quietly served the host's own copy - invisible, because both sides read
  the same folder and answered the same thing. It also nested the core's envelope inside the host's, so the data arrived
  as a quoted document instead of an object. Both are fixed, and four tests name a value only the core could have
  produced, so a fallback that pretends to be a port fails instead of hiding.
- **The registry's queue entries were not schemas.** They were written as `{"id":"string"}`, and the core served that as
  the tool's input in `tools/list`, leaving a client with nothing to go on. They are proper object schemas now, and a
  test fails if any tool's input stops being one.
- **Three more tools on the core.** `bridge.ping` answers from the process alone, so a busy disk cannot make a live
  bridge look dead. `bridge.health` makes the checks it can and names each one: that the core is answering, that its data
  folder is there, and that the queue and the notes read back cleanly - a file that stopped parsing is the failure that
  looks healthy from outside, so both are read rather than assumed. `notes.read` lists the owner's notes and marks them
  read in one call, because the file is the core's; the door's single-note call had no caller left and is gone.
- **The version the core reported was the crate's.** It said `0.1.0` while the installer said `1.21.4`, because
  `CARGO_PKG_VERSION` is the version of the Rust crate and not of the product. The host now hands its own version to the
  core in the environment it starts it with, so a tool asked which version this bridge is answers with the one the owner
  installed. The crate's version is the answer only when there is no host at all, which is exactly when it is honest.

186 core tests and 760 host tests pass, and the core's new tools were proved against a running core before the release:
`bridge.status` answering `1.21.5` when the host hands the version in, a note listed once and gone the second time, and
the health checks reading the queue and the notes they name.

# Release notes - v1.21.4

Published 2027-01-01 as tag `v1.21.4`, cut from `main`. Supersedes v1.21.3, which stays published as it was.

## What this one is for

The OAuth store changes hands. Every write to the clients, codes, tokens and pairing codes is the Rust core's now, and the
host asks instead of writing.

- **The core owns the OAuth tables.** `core/src/oauth.rs` grew registration, one-time pairing codes and the client's
  access setting, so the routes on the core's door cover every write: `/core/oauth/client/register`,
  `/core/oauth/client/access`, `/core/oauth/client/revoke`, `/core/oauth/pairing`, `/core/oauth/pairing/redeem`,
  `/core/oauth/code`, `/core/oauth/token`, `/core/oauth/validate`, `/core/oauth/revoke`.
- **The host delegates, in one step.** `OAuthWrites` decides once per installation, from whether the core came up with
  the host: if it did, register, consent, token exchange, refresh, revoke, both pairing calls and the client card's two
  buttons all go through the core, and the host writes nothing. With no core at all the host keeps its own path, because
  a bridge with no core still has to let its owner in. A per-request fallback is exactly what would make two writers.
- **Reads stay local.** Reading a table is not writing it, and a bearer check on every request must not become an HTTP
  round trip.
- **Refusals keep their protocol codes.** The core maps its sentences to the codes the endpoints already answered with -
  `code_already_used`, `code_expired`, `client_mismatch`, `redirect_uri_mismatch`, `invalid_code_verifier`,
  `token_expired`, `token_revoked`, `pairing_code_already_used`, `pairing_code_expired`, `invalid_pairing_code`,
  `invalid_redirect_uri` - and a test fails if a new refusal sentence lands without a code of its own instead of quietly
  becoming a generic error. The ci run caught the first version of this getting it wrong and answering a client with a
  sentence; that is what the host tests are for.

186 core tests and 756 host tests pass, and the ci workflow's OAuth consent and token flow - which runs with the core
beside the host - exercises the delegated path end to end.

# Release notes - v1.21.3

Published 2027-01-01 as tag `v1.21.3`, cut from `main`. Supersedes v1.21.2, which stays published as it was.

## What this one is for

The dashboard stops being a set of bare grids, the client record gets a card where the owner already looks, and the
OAuth logic starts moving into the Rust core.

- **Every list tab says what it is.** Connections, Tasks and the Execution Log open with a heading and one sentence that
  says what the rows mean - for Tasks, that a row stuck in running is a call that has not come back; for the log, that a
  refusal is in there with its reason. Tasks and Connections have a quiet state ("NOTHING HAS RUN YET", "NOTHING HAS
  CONNECTED YET") instead of an empty rectangle that reads as a broken table.
- **The Connections row names the client.** It used to show the MCP session id, because the row was written by the
  session middleware before the bearer check. It is written from the bearer check now, once per session, and
  `/admin/connections` resolves the client id to its name; a client the bridge does not know keeps its identifier rather
  than being given a guessed name.
- **CLIENTS on the Permissions tab**, first, above administrator actions: one row per client with its kind, what it may
  do, live tokens, when it was last seen, and its own Revoke button. The answer says what the revoke stopped - how many
  calls were in flight, that the write did not finish, how many waiting requests were closed.
- **Pairing & Access reads as one column**: its four cards share a width instead of four ragged blocks against an empty
  half-window.
- **The OAuth logic moves into the Rust core.** `core/src/oauth.rs` carries PKCE S256 only, single-use codes bound to
  their client and redirect, tokens stored as lowercase hex SHA-256 in the same `bridge.db` the host made, refresh
  rotation where a replayed token ends the family, and `validate` answering token_expired, token_revoked or
  client_revoked. Five routes on the core's door - `/core/oauth/code`, `/core/oauth/token`, `/core/oauth/validate`,
  `/core/oauth/revoke`, `/core/oauth/client/revoke` - proved against a running core and a real database before anything
  called them. The host does not call them yet: that delegation has to move issue, refresh and revoke together.

182 core tests and 756 host tests pass.

# Release notes - v1.21.2

Published 2026-12-31 as tag `v1.21.2`, cut from `main`. Supersedes v1.21.1, which stays published as it was.

## What this one is for

Two phone writes and the first half of the per-client slice: the bridge can now say who is calling, narrow what a
client may do, and cut one client off without cutting the others.

- **The steering store is the core's.** `/m/steer` wrote `mobile.steering.json` from the host while the agent's own
  tools read it - one file, two writers, and a stop that lands during a host restart is a stop that disappears. The
  store lives in the core now (`core/src/steer.rs`), the route is `POST /core/mobile/steer`, and the host keeps what it
  serves: the session cookie, the same-origin check and the journal row. A core that does not answer says so instead of
  pretending the note landed.
- **The push subscription list is the core's.** Same seam, same fix (`core/src/push.rs`, `POST /core/mobile/push`). The
  refusals - https only, an exact list of push-service hosts, the browser's key shapes, four per device, thirty-two in
  total - come back as the sentence the page prints, and a core that does not answer is a 503 rather than a phone that
  believes it is registered and is never woken.
- **A client is a named thing that may act.** The record now carries kind (remote, local, owner), access (ask, or
  read-only), when it was revoked and when it was last seen. The migration is additive and silent: a live token whose
  client id was never written down resolves to one "owner" client called "this machine", so nothing a working
  connection depends on changes and nothing is asked of the owner.
- **`/admin/clients`** lists them with live token counts; `/admin/clients/{id}/revoke` cuts one off and reports what it
  stopped; `/admin/clients/{id}/access` narrows one to read-only and refuses any other word with the sentence.
- **Revocation stops work that is already past the door.** A token check cannot stop a call that is inside a tool, so
  every call registers under its client and revoking cancels exactly those. A request that client left waiting for the
  owner is closed as `revoked` rather than vanishing, so the record says the write did not finish and why, and the
  confirmations payload now names the client and carries each request's state.
- **A read-only client reads.** Its writes are refused before the confirmation gate is consulted, in words that name
  the client. A client whose reach was narrowed and then quietly asks the owner to widen it again is not narrowed.
- **The refusal a caller sees is a sentence**: a revoked client is told it was revoked, that nothing was run, and to
  ask for a new pairing code; an expired token is told to refresh. The code stays in its own field for the logs.
- **The machine's own client.** `POST /admin/clients/local` issues one long-lived pair for the bridge's own machine -
  thirty days of access, a year of refresh - into `local-client.json` in the data directory, `0600` where the platform
  has modes, never into a response body or a log. The loopback line is checked on every call, not at issue time.

755 host tests and 176 core tests pass.

# Release notes - v1.21.1

Published 2026-12-31 as tag `v1.21.1`, cut from `main`. Supersedes v1.21.0, which stays published as it was.

## What this one is for

Three agents were pointed at the bridge and all three failed to connect, and the reason was the same each time: the
document that exists to onboard an agent could not be read by an agent, and the flow inside it assumed the reader had a
shell.

- **A free tunnel answers a non-browser client with its own warning page** - HTTP 200, HTML, none of the setup text. So
  the one document whose whole job is onboarding was the least reliable route in. The paste-ready prompt now tells the
  agent to send `ngrok-skip-browser-warning: true` on the fetch and on every call after it, and what it means when HTML
  comes back instead; the dashboard's pairing hint says the same thing to the person when the prompt uses the tunnel
  address.
- **`GET /install.txt`**: the same public facts, shorter, as `text/plain` - the header line first, four capability
  questions, the decision keyed on them, the pairing call, and the one rule that matters. Same facts as the long
  document; nothing about the machine, no schema, no count, no path, no secret.
- **The document opens with a capability test, not a product name.** Can you make an HTTP request to a URL, send a
  custom header, keep a value between turns, act later without the person typing. All four yes: use the MCP route.
  HTTP without header control: say so and stop. HTTP without persistence: pair per session and say the session ends with
  the conversation. No HTTP: one sentence and point at a client on the machine. The per-client snippets are an appendix
  now, and the flow says the appendix changes none of the four answers.
- **The only proof of connection is a tool call that returned a result.** Said once before the flow, and repeated in the
  ordered steps: no 200, no successful pairing, no token counts as connected.
- **ChatGPT is plan limits, not "not usable"**: Developer mode, Settings > Apps > Advanced settings, Plugins, +, Add
  custom MCP server; full on Business/Enterprise/Edu, read-only on Pro, impossible on Plus/Free, and ask before walking
  someone through a menu that will refuse them.
- **`docs/INSTALL.md` documents the silent install**: `/S`, exit codes, `/D=` last and unquoted, no elevation, and the
  paragraph that says Inno Setup switches are ignored by this installer - which is why a scripted install with
  `/VERYSILENT` opens the welcome page instead.
- **The document's title was a leftover expression inside a raw string literal**, so it shipped as the literal text
  `# " + Bridge.Core.Runtime.BridgeIdentity.DisplayName + ...`. It is the product name now.

- **A silent install no longer leaves the machine with no bridge.** It stops a running bridge and dashboard to
  replace their files, and it now starts them again when it finishes, bridge first. An agent that updates the bridge
  over its own connection used to cut the only line it had and leave it cut until a person opened the app.
- **Coming back after a restart is a switch, off by default**: *Start with Windows* in the dashboard, or
  `InstinctBridgeX.exe --register-startup` (`--startup-status`, `--unregister-startup`). It starts the bridge at
  sign-in and nothing else; the tunnel keeps its own switch, so starting the bridge never exposes the machine.

- **A silent install no longer hangs on a file it cannot replace.** NSIS's "Error opening file for writing" dialog is
  modal, and in a silent run it has nowhere to draw: the install waits on it for ever, after it has already stopped the
  bridge. Every copy is `File /nonfatal` now, so a locked file fails quietly, the shipped-version check catches it, and
  the reason goes to `%TEMP%\InstinctDirectBridgeX-install.log`, the error file beside it, and a non-zero exit.
- **The installer keeps a log.** Every stage, silent included: version and mode, install directory, each process found
  and each taskkill exit code, "files copied", each verification, the browser-half registration, the relaunch.
- **The public address is only taken from a host ngrok publishes on.** The reader used to take the first `https://` URL
  on any announcement line, and ngrok prints `visit https://dashboard.ngrok.com/signup` in exactly that shape when it
  cannot open a session - so the signup page became the public address and the prompt copied it.
- **Reachable is earned.** The Internet Access tab has three states, not two: local only, reachable, and tunnel up but
  the address is not answering. The third says the address may not work and tells him not to hand it out, and the agent
  prompt copies the tunnel address only while the bridge's own probe says it answers.

## Also in this build

Carried from v1.21.0, which was published the same day: the phone page keeps its own status line across a redraw and
treats a 503 from the core as "starting up" rather than painting a failure over a working page; the browser host
registers under every Chromium channel and browser, reads every key back, writes a receipt, logs its own life to
`logs/native-host.log`, and the extension shows Chrome's own error in a toolbar popup instead of swallowing it;
`InstinctBridgeX.exe --browser-host-check` answers "why is the browser card grey" in one command.

## Measured

| | This build |
|---|---|
| Rust core, Linux release binary | see the run that built this installer |
| Core tests | 153 |
| Host tests | 741 |

## What is not done

Per-agent identity, scope and activity is next: a client record with a name, a kind, a scope profile and a revoke
button; tokens that resolve to a client so identity survives a reconnect; a read-only-and-ask profile for anything new;
a card that names the client on every open call instead of counting connections; and a long-lived local client that only
answers on loopback. The phone's remaining writes are still the host's, and the confirmation gate stays exactly as it is
until he decides whether to change it.
