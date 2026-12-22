# What still needs a real Windows machine

Everything else is done and checked on Linux: the solution builds, 263 unit tests pass, the installer
script compiles, the mobile page was exercised against a live host. This is the list that a Linux box
cannot answer. Each line has the exact step, what counts as success, and how long it takes.

Total, with the owner at the keyboard: about 50 minutes, and most of that is waiting.

## 1. The Windows e2e suite (no owner needed, needs Actions minutes)

- **Step:** dispatch `windows-e2e.yml` on `feature/omni-o3` with the GitHub API, then `ci.yml`. If Actions
  minutes are still exhausted the jobs die in seconds with zero steps and this item waits.
- **Success:** both runs green, with run ids. Specifically the step "install, verify, start, uninstall,
  verify, reinstall" must print `install dir removed: True`, `cleaned up: True` and no `left behind:` line,
  and the step "nothing outlives the bridge" must print an empty process list.
- **Time:** 8 minutes for e2e, 5 for ci, plus the watch.

## 2. Install 1.0.0 over 0.7.2 on the laptop (owner present)

- **Step:** build and publish 1.0.0, download the setup to the laptop, then from an elevated PowerShell:
  `powershell -ExecutionPolicy Bypass -File scripts\windows-gate.ps1 -Setup "$env:USERPROFILE\Downloads\InstinctDirectBridgeX-1.0.0-setup.exe"`
- **Success:** the script ends with `RESULT: all checks passed`, which means: all three binaries report
  1.0.0.0, the sidecar jar is present, the admin token is byte-identical, no journal row was lost, the host
  answers `/health` over TLS, the dashboard stays up, nothing outlives a hard kill of the bridge, the
  uninstall leaves no install directory, and the data directory is kept.
- **Time:** 6-8 minutes, mostly the silent install and the waits.
- **Note:** this is the upgrade gate and the uninstall gate in one pass, on his machine, with his real data.

## 3. Look at the pixels (owner present, 3 minutes)

- **Step:** open `bridge-dashboard.png` that step 2 saved to the Desktop. Look at the Status tab and at
  Pairing & Access, where the new card is: "READ-ONLY PAGE FOR A PHONE", its state, the link, and the two
  buttons.
- **Success:** the card is legible, nothing overlaps, the link wraps instead of pushing the window wider,
  and the state reads `off` before the setting is turned on.
- **Time:** 3 minutes.

## 4. The mobile page from the phone (owner present)

- **Step:** set `mobile.enabled` to true in `%LOCALAPPDATA%\InstinctBridgeX\bridge.config.json`, restart the
  bridge, open the dashboard's Pairing & Access tab, press "Copy the link", send it to the phone, open it.
  Then press "New link" and reload the old link.
- **Success:** the page opens on the phone and shows state, devices and last actions; the old link answers
  404 after "New link"; with `mobile.enabled` back to false the address answers 404 on the phone too.
- **Time:** 8 minutes, including the tunnel if it is used from outside the house.

## 5. A real external client works, and is refused once (owner present)

- **Step:** connect a real client (the prompt the dashboard copies, or `/install.md`) over the tunnel. Ask
  it to run a read tool, then a write tool.
- **Success:** the read tool returns a result; the write tool is refused with a confirmation id; the row
  appears in the dashboard with tool, target and expiry; pressing Approve lets the same call run and the
  row leaves.
- **Time:** 15 minutes with the client's own setup time.

## 6. A clean machine with no developer tools (owner present)

- **Step:** on a Windows VM that never had .NET, install the published 1.0.0 setup, run the bridge and the
  dashboard, then uninstall.
- **Success:** the same checks as item 2 pass, on a machine where nothing was built.
- **Time:** 20 minutes including the VM boot and the download.

## What is already proven, so nobody repeats it

| Gate | Evidence |
| --- | --- |
| Compiles, 263 unit tests, version gate, installer script compiles | Linux, this branch |
| Mobile page behaviour (401 / 404 / 302 + cookie / 200, off means 404 on both ports) | live host on Linux |
| Confirmation gate end to end with pixels | run 51066071787 |
| Admin switch, `/tools/call`, upgrade keeps the data | runs 51061617775, 51061622367, 51071021793 |
| Version check refuses a wrong-version installer | runs 51001497291, 51034779595 |

## What is NOT proven and this list cannot fix

The sidecar kill-on-close job object and the new installer checks have never run on Windows: they are
written against the same mechanism the tunnel client already uses and they compile, and item 1 or item 2
is what turns that into evidence. Until then, do not call them green.
