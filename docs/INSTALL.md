# Instinct Direct Bridge X - install and first run (Windows 11)

This is a **pre-release**. Read the "What is not verified yet" section at the bottom before you rely on it.

## Before you start

- Windows 11, 64-bit. Nothing else needs installing: the bridge and the dashboard are self-contained.
- You do **not** need administrator rights to install. The installer puts everything in your own user
  folder. A UAC prompt appears only later, and only if you use one of the three elevated tools.
- The download is an unsigned `.exe`. Windows will warn you. That is expected and explained below.

## 1. Install

1. Download `InstinctDirectBridgeX-0.1.0-pre-setup.exe`.
2. Double-click it. Windows SmartScreen shows **"Windows protected your PC"**.
   Click **More info**, then **Run anyway**. (This appears because the file is not code-signed.)
3. The installer offers a welcome page, then a folder page. The default folder is
   `C:\Users\<you>\AppData\Local\InstinctDirectBridgeX`. Leave it as it is.
4. Click **Install**. No UAC prompt appears at this point, by design.
5. Leave **"Open the dashboard now"** ticked and click **Finish**.

## 2. First run

The installer creates two desktop shortcuts:

- **Instinct Bridge** - the bridge itself. A console window opens and stays open. It prints the MCP
  endpoint and where the dashboard token lives. **Closing that window stops the bridge.**
- **Instinct Bridge Dashboard** - the window you look at.

Start **Instinct Bridge** first, then the dashboard. The dashboard polls the bridge every three seconds
and shows BRIDGE ONLINE in green when it is connected. If it shows BRIDGE OFFLINE, the bridge window is
not running or is on a different port.

On first start the bridge:

- creates its data directory at `%LOCALAPPDATA%\InstinctBridgeX`
- creates and migrates the SQLite database (`bridge.db`) - device row, permission profiles, audit
  journal, task tables
- generates a self-signed TLS certificate for `127.0.0.1` and pins it in `certs\bridge-thumbprint.txt`
- writes a random dashboard token to `dashboard.token`
- starts listening on `https://127.0.0.1:8787`

## 3. Pair a client

The bridge only accepts MCP calls with a valid bearer token. Two ways to get one:

**Pairing code (fastest):**

1. In the dashboard open the **Pairing & Access** tab.
2. Click **Create pairing code**. A short code appears with its expiry time.
3. Paste that code into the client once. It is single use and expires within minutes.

**Browser flow (OAuth 2.1 with PKCE):**

The client is pointed at `https://127.0.0.1:8787/mcp`. It discovers the authorization server at
`/.well-known/oauth-authorization-server`, registers itself, and opens
`https://127.0.0.1:8787/oauth/authorize`. Your browser will warn about the certificate (self-signed,
expected) - choose **Advanced**, **Proceed to 127.0.0.1**. Then click **Allow** on the consent page.

## 4. Permissions

The **Pairing & Access** tab also holds the permission profile:

- **Standard** (default) - runs as your Windows user. The three elevated tools are refused outright.
- **Elevated** - adds the elevated tools. Each first use raises a UAC prompt.
- **OwnerFullTrust** - no per-tool restriction. Still fully audited.

Every tool call, every refusal and every profile change lands in the **Execution Log** tab and in
`bridge.db`.

## 5. Where things live

| What | Where |
| --- | --- |
| Program files | `%LOCALAPPDATA%\InstinctDirectBridgeX` |
| Data directory | `%LOCALAPPDATA%\InstinctBridgeX` |
| Database (audit, tasks, permissions) | `%LOCALAPPDATA%\InstinctBridgeX\bridge.db` |
| Logs | `%LOCALAPPDATA%\InstinctBridgeX\logs\bridge-YYYYMMDD.log` |
| Screenshots taken by desktop tools | `%LOCALAPPDATA%\InstinctBridgeX\artifacts` |
| TLS certificate and its pin | `%LOCALAPPDATA%\InstinctBridgeX\certs` |
| Config | `%LOCALAPPDATA%\InstinctBridgeX\bridge.config.json` |

## 6. Uninstall

Settings > Apps > Installed apps > **Instinct Direct Bridge X (pre-release)** > Uninstall. Or run
`Uninstall.exe` in the program folder.

Uninstalling removes the program and shortcuts but **keeps your data directory**, because it holds the
audit journal and task history. Delete `%LOCALAPPDATA%\InstinctBridgeX` by hand if you want it gone too.

## 7. What is not verified yet

Be clear-eyed about this build:

- **The dashboard has never been rendered.** It compiles and its XAML is valid, but no one has seen it
  on a screen. Layout, colours and bindings are unproven.
- **The elevated paths have never run.** `shell.run_elevated`, `process.start_elevated` and
  `system.env_set_machine` need a UAC consent dialog, and a CI runner cannot click one.
- **The installer has never been run.** Nobody has clicked through this wizard or run the uninstaller.
- **Nothing is code-signed.** SmartScreen will warn on the installer and on every executable.
- **What has run on Windows:** a `windows-latest` CI runner builds this code, runs the 88 unit tests,
  starts the shipping host and calls 42 tools for real - screenshots, window enumeration, the
  clipboard, key chords, the applications engine, the session monitor, files, processes, shell,
  network and durable tasks. `tests/windows-verified.json` lists them and links the run.
- **The WPF dashboard's memory and CPU are unmeasured.** Only the bridge host has real numbers.
- Everything else - shell, filesystem, process, system, network, OAuth, permissions, durable tasks - has
  been exercised for real against a running bridge on Linux, with the results in `docs/TOOL_MATRIX.md`.

If something fails, the bridge's console window prints the reason, and
`%LOCALAPPDATA%\InstinctBridgeX\logs` has the same information with timestamps.
