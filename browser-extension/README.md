# The browser extension

This folder is the extension the bridge loads into Chrome or Edge. It is not on the store and it is not signed:
it is loaded from this folder once, in developer mode, which is the only path a personal machine has.

## The one step

1. Open `chrome://extensions` (or `edge://extensions`).
2. Turn on **Developer mode** (top right).
3. **Load unpacked**, and pick this folder:
   `%LOCALAPPDATA%\InstinctBridgeX\browser-extension`

Once per browser. Chrome keeps it across restarts, and it keeps updating from the folder, so a bridge upgrade
that ships a newer extension is picked up on the next browser start.

## How it talks to the bridge

It does not open a socket. `chrome.runtime.connectNative` starts `InstinctBridgeX.exe --native-host`, which
Chrome is allowed to do only for the extension ID in `ID.txt`, because that ID is the one named in the native
host manifest the installer registers. Messages are Chrome's length-prefixed JSON on stdin/stdout.

If the bridge is not running, the host exits, the port disconnects, and the next request reconnects. The
dashboard's card is what says whether it is connected.

## What it may do

`tabs`, `scripting`, `downloads`, `nativeMessaging`, and host access to `http`/`https` pages. It does **not**
request `cookies`, `history`, `bookmarks`, `management` or `webRequest`: those permissions are absent, so the
extension cannot read a session, a saved password or a browsing history even if the bridge asked.

Actions: `hello`, `status`, `open`, `read`, `click`, `type`, `download`. Each is a thin wrapper over one
`chrome.*` call - there is no page script injected anywhere the bridge did not ask for, and nothing runs on a
timer.
