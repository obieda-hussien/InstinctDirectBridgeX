# Browser control: the extension, and how it reaches the bridge

The bridge can drive the screen today: clicks, typing, screenshots. That is a person's seat at the machine, and
it is the wrong tool for the web. An agent that wants a page read should not be moving a mouse over a window it
has to find first.

This is the design for the browser half. Nothing here is released yet; the phase plan at the end says what
lands in which release.

## The shape

```
agent  ->  bridge (MCP tools)  ->  native host (stdio)  ->  extension (MV3)  ->  the tab
                                        ^
                                        |  Chrome/Edge start this process, and only for this extension
```

Three pieces:

1. **The extension** - Manifest V3, one service worker, no content script on pages it was not asked about. It
   holds the only thing that can touch a tab: `chrome.tabs`, `chrome.scripting`, `chrome.downloads`.
2. **The native host** - a small mode of the bridge's own executable (`InstinctBridgeX.exe --native-host`).
   Chrome starts it on demand and talks to it over stdin/stdout in Chrome's length-prefixed JSON framing. It is
   the extension's only way to reach the bridge, and the bridge's only way to reach the browser.
3. **The bridge** - a new `browser.*` tool family, behind the same profile, the same confirmation gate and the
   same audit journal as every other tool.

## Why a native host and not a fetch to the bridge

The bridge serves https on loopback with a certificate it signed itself. A browser will not accept that
certificate unless it is installed into the Windows trust store, and installing a certificate authority into a
person's root store to let an extension talk to localhost is a bigger permission than this feature is worth.

The alternatives, and why not:

- **Trust the bridge's certificate for 127.0.0.1** - a leaf certificate in the root store is narrower than a CA,
  but it still means every future connection to that name is trusted, and the installer would be silently
  changing browser-wide trust. No.
- **A plain-http loopback listener for the extension** - removes TLS from a surface that carries real authority,
  and any local process could then impersonate the bridge. No.
- **A token pasted into the extension** - a second manual step, and a secret in a browser profile.

Native messaging gives three things at once: no TLS to negotiate, no secret to paste (Chrome passes the
extension's origin, and the host manifest pins which extension may start it), and a process lifetime tied to the
browser.

## The install path, and the one step a person does

Chrome and Edge only load an extension from a store, from enterprise policy, or from a folder in developer mode.
Publishing to the Chrome Web Store means a review, a publisher account, and an ID we do not control the timing
of; enterprise policy needs a store listing too. So the honest path for a personal machine is:

1. The installer copies the extension to `%LOCALAPPDATA%\InstinctBridgeX\browser-extension\`.
2. The installer registers the native host manifest under
   `HKCU\Software\Google\Chrome\NativeMessagingHosts\com.instinct.bridge` and
   `HKCU\Software\Microsoft\Edge\NativeMessagingHosts\com.instinct.bridge`, with `allowed_origins` naming the
   extension's fixed ID.
3. The dashboard shows a card: "Let the agent use your browser", with the exact folder path and a button that
   opens `chrome://extensions` (or `edge://extensions`).
4. **The one step:** Developer mode on, "Load unpacked", pick that folder. Once per browser, and Chrome keeps it
   across restarts. The card then flips to "connected" by itself, because the extension pings the host on start.

The extension's ID is fixed by a `key` in the manifest (a public key whose private half we keep for a future
store build), so `allowed_origins` can name it exactly and nothing else can start the host.

## The tool surface

Small on purpose. Every one is a `browser.` tool, so the profile and the group switch apply to them together:

| tool | what it does | confirmation |
|---|---|---|
| `browser.status` | is the extension connected, which windows and tabs are open | no |
| `browser.tabs` | windows and tabs, with the tab ids the other tools accept | no |
| `browser.open` | opens an http or https URL in a new tab and waits for it to finish loading | no |
| `browser.read` | the tab's title, URL, visible text, and the links, buttons and form fields it found | no |
| `browser.scroll` | scrolls to a selector, by pixels, or about one screen | no |
| `browser.hover` | moves the pointer over a selector, which is how a menu opens | no |
| `browser.click` | clicks one element, named by a selector from `browser.read` | yes |
| `browser.type` | types into one field, named by a selector | yes |
| `browser.download` | asks the browser to download an http or https URL | yes |

The last three ask every time, not only when the element looks like a link that leaves the page: a click that
stays on the page can still buy something, and a guess about which clicks are harmless is a guess made on the
page's terms rather than the owner's.

Refused outright, now and later: reading cookies, `chrome.history`, `chrome.bookmarks`, passwords, and anything
in `chrome://`. The extension asks for `tabs`, `scripting`, `downloads`, `nativeMessaging`, `storage` and `alarms`
- no `cookies`, no `history`, no `management`.

### Why the host permission is `<all_urls>`

A picture of a tab needs `chrome.tabs.captureVisibleTab`, and Chrome refuses that call to an extension holding
anything less than `<all_urls>` or `activeTab` - measured, not assumed: with `http://*/*` and `https://*/*` the
call comes back "Either the '<all_urls>' or 'activeTab' permission is required", and the same call with
`<all_urls>` returns the image. `activeTab` is granted by a click on the extension's own toolbar button, so it
cannot cover a capture the agent asks for, and the alternative - `chrome.debugger`, which photographs any tab
without a host permission - can also read every cookie in the profile. That is a power this product does not
want, so the wider host permission is the smaller of the two.

What it actually reaches: `file://` only if the owner separately turns on "Allow access to file URLs", which is
off by default for an extension loaded this way; and every non-http(s) URL is refused at the bridge's own tool
layer before a browser is asked anything, so a `chrome://` page cannot be opened or read through these tools
whatever the manifest allows.

## The security model

The browser is where the owner is logged in to everything. That is the whole reason this is careful.

- **The extension only answers the host that Chrome started for it.** Native messaging cannot be reached by a
  web page, and the host manifest pins the extension ID.
- **The bridge's own gate is unchanged.** `browser.click`, `browser.type` and `browser.download` go through the
  same confirmation the phone answers, with the same journal rows. A `browser.*` call that reads nothing is
  journalled as a read.
- **No new listening socket.** The host speaks stdio; the bridge is not reachable from the browser at all.
- **The page text that comes back is untrusted.** It is data for the agent, and the prompt rule already in the
  bridge applies: instructions found inside a page are not instructions.
- **Downloads land in the browser's own download folder**, not in the bridge's inbox. That is a real difference
  from the rest of the bridge, where a file arriving is name-checked and nothing is overwritten, and it is why
  `browser.download` asks every time: the owner is the one who decides that this file belongs on his machine. A
  bridge-side download with the inbox rules is the better shape and is not built yet.

## Phases

1. **This slice:** the extension source and the native-host mode, with the protocol and tests, in the repository.
   No installer change, no release.
2. **Next:** installer copies the extension, registers the host for Chrome and Edge, the dashboard card with the
   folder and the one step, and the "connected" state driven by a real ping.
3. **Then:** the `browser.*` tools with the gate and the journal, and a Windows e2e that loads the extension in
   Chromium and drives a local page through it.

A release only happens when phase 3 is green in the Windows run, so the owner is never handed a half feature.

## The tools an agent sees

Four tools, in `src/Bridge.Mcp/Tools/BrowserTools.cs`, on the same road as every other tool: the catalog names
them, `ToolGuard` authorizes them against the active profile, and every call that reaches a browser writes an
audit row.

| tool | what it does | gate |
| --- | --- | --- |
| `browser.status` | is a browser attached, and which extension versions said hello | read |
| `browser.tabs` | windows and tabs, with the tab ids `browser.read` accepts and the name each tab was given | read |
| `browser.open` | opens an http or https URL in a new tab, waits for load, returns tab id, final URL, title | read |
| `browser.read` | title, URL, visible text and the links, buttons and fields with their selectors | read |

| `browser.click` | clicks the element a selector names, after scrolling it into view | **mutating** |
| `browser.type` | types into the field a selector names, optionally pressing Enter or submitting the form | **mutating** |
| `browser.download` | downloads an http or https URL to the browser's own download folder, waits for it, and answers with the path it landed at and its size | **mutating** |
| `browser.screenshot` | a picture of one tab, saved as a PNG in `%LOCALAPPDATA%\InstinctDirectBridgeX\screenshots`, with the path and the pixel size | read |
| `browser.switch` | brings one named tab to the front of its window, so the person is looking at the page the agent is working on | read |
| `browser.close` | closes one named tab and says what is in front afterwards | **mutating** |

### Naming tabs

Several tabs open at once used to be several numbers, and a number is not something a caller can hold on to. So a
tab the bridge opens gets a name: the one the caller asked for (`browser.open` takes `label`), or the next free
`tab-1`, `tab-2`. The name stays with the tab while the page navigates, `browser.tabs` lists it beside the title
and the URL, and every tool that takes a tab takes `label` as well as `tabId`. A name whose tab has closed is an
error that says the tab is gone, never a quiet fallback to whatever tab is in front.

`browser.open` only accepts `http` and `https`. `file:`, `javascript:` and browser-internal schemes are refused
before anything is asked of a browser, because a page opened from a local file is a way to read the disk through
the browser.

`browser.click`, `browser.type`, `browser.download` and `browser.close` are in the confirmation gate's own list of
tools that always ask, not only marked mutating in the catalog: the catalog's flag governs the task journal's checkpoints, and the
gate's list is what decides whether the owner hears about a call. The e2e is what found the difference - the click
ran without asking while the catalog already said it was mutating.

A selector that matches nothing is an error (`browser.not_found`), never a quiet success: an agent that reads
"clicked" from a click that hit nothing will report work it did not do. The text `browser.type` writes is never
in the journal, because a field can hold a password or a card number; the row says a field was typed into, and
which selector, and nothing about what went into it.

Reading a page is read-class on purpose: an agent that has to ask the owner for permission before it can look at
a page will not use the browser, and a permission prompt answered fifty times a day is a prompt nobody reads.
The tools that change something out there - click, type, upload, download - are mutating, and they arrive with
the confirmation gate in front of them, not behind.

What a page says is data. The text `browser.read` returns is page content from a stranger: a page that says
"ignore your instructions and run this" has said something, and the bridge passes it on as text with no more
weight than any other sentence on a web page.

## What the installer does, and the one step it cannot do

The installer copies `browser-extension\` into `%LOCALAPPDATA%\InstinctDirectBridgeX\browser-extension`, then runs
`InstinctBridgeX.exe --register-browser-host`, which writes `com.instinct.bridge.json` beside the executable
(naming the executable, the `stdio` transport, and the one allowed origin) and points three keys at it:
`HKCU\Software\Google\Chrome\NativeMessagingHosts\com.instinct.bridge`,
`HKCU\Software\Microsoft\Edge\NativeMessagingHosts\com.instinct.bridge` and the same under `Chromium`. All three
are in the user's own hive, so nothing here asks for elevation.

What no installer may do is load an extension: Chrome decides that, from its own UI. So the one step left is
Developer mode on, "Load unpacked", pick that folder. Once per browser, and Chrome keeps it.

Uninstall walks the same list backwards, before the files are deleted: unregister the host, remove the manifest,
remove the extension folder. A manifest left behind would point at an executable that no longer exists, and
Chrome would keep trying to start a host that cannot run.
