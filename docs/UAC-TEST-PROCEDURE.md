# Elevated tools: manual test procedure

Three tools need a UAC consent dialog: `shell.run_elevated`, `process.start_elevated` and
`system.env_set_machine`. A CI runner cannot click a consent dialog, and a tool that answers
without one is not the same tool, so these three are tested by hand and recorded as
**UAC_VERIFIED** only when someone has done the runs below on a real Windows machine.

Until then they are **NOT_VERIFIED** and the matrix says so. Nothing about them is inferred from
the fact that the project builds.

## What the code does, so you know what to look for

The host never elevates itself. It starts `Bridge.Elevated.exe` with `runas`, the helper connects
back over an ACL-restricted named pipe, and the two authenticate with an HMAC over a shared secret
and a nonce before any request is accepted. The consent dialog belongs to Windows, not to us.

Error codes the host returns, which the tests below expect:

| What happened | Error code |
| --- | --- |
| The user clicked No on the consent dialog | `elevation.declined` |
| The helper could not be started at all | `elevation.launch_failed` |
| The helper started but never connected back | `elevation.connect_failed` |
| The helper connected but the HMAC did not match | connection refused, no response |
| The helper refused the operation | `elevation.<code from the helper>` |
| Not Windows | `elevation.windows_only` |

## Before you start

1. Install the bridge and open the dashboard. Note the permission profile; elevated tools need
   **Elevated** or **OwnerFullTrust**, so switch the profile in the dashboard first.
2. Pair a client (dashboard → Connections → new pairing code).
3. Have the client ready to call a tool by name with JSON arguments.
4. Turn on the audit journal view in the dashboard; every one of these calls must appear there.

## Test 1 - approve

1. Call `shell.run_elevated` with `{"command": "whoami /groups | findstr /i mandatory"}`.
2. A UAC dialog appears. Click **Yes**.
3. **Expected:** the call returns ok with the output of `whoami`; the text contains
   `Mandatory Label\High Mandatory Level`; the dashboard's execution log shows one entry with the
   tool name, the duration and the exit code.
4. Record: pass or fail, the exact output, and a screenshot of the log entry.

## Test 2 - deny

1. Call `shell.run_elevated` with the same command.
2. Click **No** on the UAC dialog.
3. **Expected:** the call fails with `elevation.declined` and the message "the UAC consent prompt
   was declined on the machine". No process is left running. The audit journal records the refusal.
4. Record: pass or fail, and the exact error envelope.

## Test 3 - cancel

1. Call `process.start_elevated` with `{"path": "notepad.exe"}`.
2. Press **Esc**, or click the X on the UAC dialog.
3. **Expected:** the same refusal as Test 2 - `elevation.declined`. Windows treats cancel and deny
   identically, so an identical answer is the correct answer, not a bug.
4. Record: pass or fail, and whether Notepad opened (it must not).

## Test 4 - timeout

The consent dialog itself has no timeout that we control; what we control is the wait for the
helper to connect back.

1. Call `shell.run_elevated` with `{"command": "echo timeout-test", "timeout_seconds": 1}`.
2. Leave the UAC dialog on screen without answering for about 40 seconds.
3. **Expected:** the call fails with `elevation.connect_failed` (the helper never connected back in
   time). The consent dialog is still on screen and still belongs to Windows; dismiss it.
4. Record: pass or fail, the error code, and roughly how long the call took.

## Test 5 - the pipe is cut mid-request

This is the one that proves the helper is not trusted blindly.

1. Call `shell.run_elevated` with `{"command": "timeout /t 30"}` and approve the UAC dialog.
2. While it runs, end `Bridge.Elevated.exe` from Task Manager (or `taskkill /f /im Bridge.Elevated.exe`).
3. **Expected:** the call fails rather than returning a fabricated success. No half-written result
   is recorded as ok, and the task, if it was started as a durable task, ends up `Unknown` rather
   than `Completed`.
4. Record: pass or fail, the error code, and the task state.

## Test 6 - the profile gate

1. Switch the dashboard profile to **Standard**.
2. Call `shell.run_elevated`.
3. **Expected:** refused before any UAC dialog appears, with an authorization error naming the tool
   and the profile. No consent prompt is shown.
4. Record: pass or fail, and the exact error.

## Recording the result

Fill in `tests/uac-verified.json` with the tools that passed every applicable test and the date,
the Windows build, and who ran it:

```json
{
  "verified": ["shell.run_elevated", "process.start_elevated", "system.env_set_machine"],
  "run_by": "name",
  "date": "YYYY-MM-DD",
  "windows_build": "10.0.xxxxx",
  "notes": "what passed, what did not, and anything surprising"
}
```

Then regenerate the matrix:

```
python3 scripts/generate_matrix.py --capabilities tests/capabilities.snapshot.json \
  --trx /tmp/trx/bridge.trx --integration /tmp/bridge-integration.json \
  --windows tests/windows-verified.json --uac tests/uac-verified.json \
  --dashboard tests/dashboard-verified.json --installer tests/installer-verified.json \
  --build-ok true --out docs/TOOL_MATRIX.md
```

A tool listed in that file is the only way the matrix will ever say UAC_VERIFIED. A failure in any
test above means the tool stays NOT_VERIFIED and the failure is written down in `notes`.
