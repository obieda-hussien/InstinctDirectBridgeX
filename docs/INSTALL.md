# Instinct Direct Bridge X - install and first run (Windows 11)

This is a **pre-release**. Read the "What is not verified yet" section at the bottom before you rely on it.

## Before you start

- Windows 11, 64-bit. Nothing else needs installing: the bridge and the dashboard are self-contained.
- You do **not** need administrator rights to install. The installer puts everything in your own user
  folder. A UAC prompt appears only later, and only if you use one of the three elevated tools.
- The download is an unsigned `.exe`. Windows will warn you. That is expected and explained below.

## 1. Install

1. Download the installer for the current release from the releases page: `InstinctDirectBridgeX-<version>-setup.exe` (at the time of writing, `InstinctDirectBridgeX-0.7.2-pre-setup.exe`).
2. Double-click it. Windows SmartScreen shows **"Windows protected your PC"**.
   Click **More info**, then **Run anyway**. (This appears because the file is not code-signed.)
3. The installer offers a welcome page, then a folder page. The default folder is
   `C:\Users\<you>\AppData\Local\InstinctDirectBridgeX`. Leave it as it is.
4. Click **Install**. No UAC prompt appears at this point, by design.
5. Leave **"Open the dashboard now"** ticked and click **Finish**.

### Installing without a window (for an agent, or a script)

The installer is NSIS, so the silent switch is `/S`. It installs to the same place, writes the same
registry values, and exits with `0` on success and non-zero on failure - no window, no clicks.

```
InstinctDirectBridgeX-<version>-setup.exe /S
```

- `/D=<folder>` changes the install folder and **must be the last argument, unquoted**: `/S /D=C:\Tools\Bridge`.
- No elevation is needed or asked for. It installs into your own user folder and writes `HKCU` only.
- Inno Setup switches are not recognised: `/VERYSILENT`, `/SUPPRESSMSGBOXES`, `/NORESTART` and `/SP-` are
  ignored, and the installer opens its normal window instead. That is the usual reason a scripted install
  "hangs" on a welcome page.
- It stops a running bridge, dashboard and core first, so an update can be applied over a live install.
  Your data directory, pairing and tokens are not touched.
- **What it stopped, it starts again.** If the bridge was running when the installer arrived, it is running
  when the installer leaves, in the same order the guide gives: the bridge first, then the dashboard. If
  nothing was running, nothing is started - an installer that launches what nobody asked for is its own
  surprise.
- **If a silent install does nothing, read its log.** The installer writes every stage to
  `%TEMP%\InstinctDirectBridgeX-install.log` (it did not in earlier builds), and a failure writes its reason
  to `%TEMP%\InstinctDirectBridgeX-install-error.txt` and exits non-zero. The last line of the log is where
  it stopped.
- **A bridge running as administrator cannot be closed by an installer that is not.** Windows refuses the
  stop, and the installer now says so and exits instead of carrying on into a copy it cannot finish. Close the
  bridge by hand, or run the installer as administrator, then run it again.
- **Coming back after a restart is a separate switch**, off by default: *Start with Windows* in the dashboard,
  or from a command line `InstinctBridgeX.exe --register-startup` (`--startup-status` reads it,
  `--unregister-startup` removes it). It starts the bridge at sign-in and nothing else; the tunnel keeps its
  own switch, so starting the bridge never exposes the machine. An agent that updates the bridge over its own
  connection gets the bridge back from the install itself; a machine that reboots needs this switch to bring it
  back without a person.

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

Settings > Apps > Installed apps > **Instinct Direct Bridge X** > Uninstall. Or run
`Uninstall.exe` in the program folder.

Uninstalling removes the program and shortcuts but **keeps your data directory**, because it holds the
audit journal and task history. Delete `%LOCALAPPDATA%\InstinctBridgeX` by hand if you want it gone too.

## 7. Internet access (optional)

The bridge works without this. Everything above runs with the bridge reachable on this machine only.

If you want to reach the bridge from somewhere else:

1. Open the dashboard, `Internet Access` tab.
2. Press **Get the ngrok agent**. It downloads the agent once from ngrok's own release, checks it
   against the SHA-256 ngrok publishes, and refuses anything that does not match. If the download
   cannot happen, install ngrok yourself from ngrok.com/download and press Refresh; the bridge finds it
   on the PATH or in `%LOCALAPPDATA%\ngrok`.
3. Paste your ngrok authtoken (from dashboard.ngrok.com, "Your Authtoken") into the field and press
   **Save token**. It is stored encrypted and is never shown again. `Clear token` removes it.
4. Press **Connect to the internet**. A red strip appears across the top of the window with the public
   address; that strip stays for as long as the address works.
5. To let a client in from outside, use the **Pairing & Access** tab: press **Create pairing code** and
   paste the code into the client along with the public address. The code is single use and expires in
   five minutes. The browser OAuth flow is local only in this build, by design: its consent page is not
   strong enough to expose yet, so it is not mounted on the tunnel at all.

The address is your account's fixed dev domain, so it is the same every time you connect. To close it,
press **Disconnect**. That is a kill switch: it stops the agent and then checks the address. If the
check still gets an answer from the bridge, the window says the stop was **not** confirmed and tells you
to treat the machine as exposed - take that seriously, and check whether another ngrok session is
running on the same account.

Things worth knowing:

- The address is fixed, so it is not a secret. Your bearer token is what protects it.
- While it is on, anyone who has a valid token can use the bridge. The permission profile still applies.
- The free ngrok plan allows 20,000 HTTP requests and 1 GB of traffic a month, and 3 concurrent
  endpoints. The tab does not show a usage counter on purpose: reading usage needs an API key with more
  scope than the agent token. If the tunnel stops answering mid-month, check your ngrok usage page.
- The tunnel is closed when you close the bridge, when the bridge crashes, and when you uninstall.
- `docs/SECURITY-ENDPOINTS.md` lists every endpoint that becomes reachable and what protects it.

## 8. What is not verified yet

Be clear-eyed about this build:

- **The elevated paths have never run.** `shell.run_elevated`, `process.start_elevated` and
  `system.env_set_machine` need a UAC consent dialog, and a CI runner cannot click one.
- **Nothing is code-signed.** SmartScreen will warn on the installer and on every executable.
- **The tunnel has not been run from your network.** Everything around it is tested - the process is
  started, killed and confirmed gone, the address is parsed from the agent's own log, the hash check
  refuses a wrong file - but the ngrok handshake itself has not been exercised on a real machine. The
  first Connect is the real test of that part.
- **The new Internet Access tab has not been photographed on Windows.** The window builds and the
  existing dashboard probe still walks every tab, but that tab is new in this build.
- **What has run on Windows:** the installer has been installed, upgraded over itself and uninstalled
  on a real Windows 11 machine, the dashboard has rendered and the pairing button has issued a working
  code there, and a `windows-latest` CI runner builds this code, runs the unit tests, starts the
  shipping host and calls 42 tools for real. `tests/windows-verified.json` lists them and links the run.
- Everything else - shell, filesystem, process, system, network, OAuth, permissions, durable tasks, the
  rate limits and the tunnel lifetime - has been exercised for real against a running bridge on Linux,
  with the results in `docs/TOOL_MATRIX.md`.

If something fails, the bridge's console window prints the reason, and
`%LOCALAPPDATA%\InstinctBridgeX\logs` has the same information with timestamps.
