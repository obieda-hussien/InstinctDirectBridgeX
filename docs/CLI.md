# The command line door

`InstinctBridgeX.exe` is the bridge, and it is also a client of it. Nothing here starts a server unless the mode
needs one, and nothing here can reach a tool without the same profile, confirmation gate and journal every other
door uses.

## What can this build do?

```powershell
InstinctBridgeX --tools            # grouped by category, with * for mutating and ^ for elevation
InstinctBridgeX --tools --json     # the same, machine-readable
InstinctBridgeX --skill            # the generated SKILL.md: doors, tools, and how to work with it
```

None of those three needs the bridge to be running, a token, or a network: they read the registry the build was
compiled with.

## Call one tool

```powershell
InstinctBridgeX --tool bridge.status
InstinctBridgeX --tool filesystem.read_text --args '{"path":"C:\\Users\\me\\notes.txt"}'
InstinctBridgeX --tool bridge.status --port 8799 --https
```

`--data <dir>` points at a data directory other than the default (where the admin token lives).

The call is a normal client call: the CLI mints a one-time pairing code with the admin token, redeems it at
`/pair` as a client named `cli`, and posts to `/tools/call`. Both the mint and the redemption are journalled, so a
call from a shell is as traceable as one from an agent - and a tool that asks the owner for confirmation asks here
too, in the same words.

Exit codes: `0` the tool answered `ok: true`, `1` the bridge refused it (the reason is printed), `2` the arguments
were wrong, `3` the bridge was not reachable.

## Why it is a client and not a shortcut

A command line that could reach the tools directly would be the one place where the rules do not apply, and the
first thing anyone would use to get around them. The CLI goes over the same HTTP door an agent does, with a real
token, so there is exactly one path to the tool surface and the journal can prove what happened.
