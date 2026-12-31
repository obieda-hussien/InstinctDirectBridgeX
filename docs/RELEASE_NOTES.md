# Release notes - v1.21.0

Published 2026-12-31 as tag `v1.21.0`, cut from `main`.

## What this one is for

One defect, and it was his: he paired his phone to 1.20.0 and posted Arabic into the conversation. It came back as
`u0644u064Au0644u0649`.

The bridge's Rust core reads JSON with a small hand-written reader. That reader dropped the backslash of a `\uXXXX` escape
and kept the letters, and every writer that is not told otherwise uses those escapes for everything outside ASCII -
System.Text.Json escapes every non-ASCII character by default. So Arabic, Hebrew, Chinese, Cyrillic and every emoji typed on
a phone or written by an agent arrived at the core as escapes and was stored as the escape letters. It was not one route: it
was every string that crosses the core, in the conversation, in the notes a phone leaves and in the command queue.

- **The reader decodes `\uXXXX`.** And a character outside the first plane - an emoji - arrives as a surrogate pair; half a
  pair is not a character, so the two escapes are read together, and a lone half is refused rather than half-decoded.
- **Three tests pin it**, written the way the failure arrived: Arabic as escapes, an emoji split across two escapes, and a
  round trip through this crate's own writer.
- **Checked end to end before this build**, with the exact payload the host sends: `{"tool": "chat.post", "text":
  "\u0644\u064a\u0644\u0649"}` stores and reads back as `ليلى`.

## Also in this build, from the same day

The phone's own surface moved into the core, which is why this is a minor version rather than a patch. All of it is
behaviour-preserving: the paths, the statuses and the bytes are the ones the host served before, compared against captures
taken before each flip.

- **The pairing surface**: the pairing page, the page a pasted link opens, the spent-link page, its script, the install
  manifest, the service worker and the four icons. 115,156 bytes of page assets compiled into the core.
- **Spending a code** is the core's, so the code store has one writer; the host keeps the session and the two cookies.
- **The page itself** and its script are the core's bytes, and the host keeps the session gate and the 401.
- **A note from the phone** is written by the core, and the agent's own tool marks it read through the core.
- **The sealed page**: the contents are still rendered by the host and now encrypted by the core, with the primitives
  `ring` already carried for TLS - no new dependency, and the format proved against the browser's own WebCrypto rather than
  only against itself.

## The browser half now says why it is not connected

The extension was installed, enabled and running, the manifest was in the right place, and the dashboard still said no
browser was connected. Nothing anywhere said why: Chrome hands a native host stderr and no console, the extension's
`connectNative` failure was swallowed by an empty catch, and a registration that wrote no registry value looked exactly
like one that did.

- **`InstinctBridgeX.exe --browser-host-check`** answers the question in one command. It prints the manifest, the
  executable it points at (and whether that file is there), the origin it allows against the extension that is actually
  installed, and every registry key with the value it holds now. It exits non-zero when a browser cannot start the host,
  so a script can use it too.
- **Every Chromium channel gets a key**, not just stable Chrome: Chrome Beta, Dev and Canary, Edge Beta and Dev, Brave
  and Vivaldi. A browser reads the value under its own name only, so a Beta install with a stable-Chrome key finds
  nothing, and the symptom is identical to no install at all.
- **A key is read back after it is written**, and the install leaves `browser-host.json` beside the executable saying
  what it registered. A registration that wrote nothing now fails the install loudly instead of reporting success.
- **The native host keeps a log**: `logs/native-host.log` records the start (with its arguments), whether the bridge's
  pipe answered, every action the browser sent, and how it ended.
- **The extension keeps Chrome's own words.** A failed connect or a dropped port is recorded with the browser's message
  ("Specified native messaging host not found", "Access to the specified native messaging host is forbidden"), retried
  with backoff, and shown in the toolbar popup with a Test the connection button.

## Measured

| | This build |
|---|---|
| Rust core, Linux release binary | 2,938,136 bytes (2.80 MiB), assets included |
| Core tests | 153 |
| Host tests | 740 |
| Phone page assets in the core | 115,156 bytes |

The Windows numbers for this exact build are in the run that built this installer (`ci` and `windows e2e` on the tagged
commit): the same probes that produced the table in v1.20.0 report the binary size, the startup time and the idle memory of
both processes there.

## What is not done

The phone's remaining writes are still the host's: the composer's command queue, steering a running session, starting a
saved task, uploading a file, and answering a waiting request from the phone. The last one is the confirmation gate, and it
stays exactly as it is until he decides whether to change it.
