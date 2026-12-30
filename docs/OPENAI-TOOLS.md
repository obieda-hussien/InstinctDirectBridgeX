# The OpenAI door

An agent that speaks OpenAI function-calling can use this bridge without speaking MCP. Two routes, both
authenticated with a token from `POST /pair` - the same token, from the same pairing, as every other client.

## `GET /v1/tools`

Returns the registry's tools in the shape a function-calling client validates:

```json
{ "tools": [ { "type": "function",
               "function": { "name": "browser.read",
                             "description": "Reads a tab: title, URL, visible text, ...",
                             "parameters": { "type": "object", "properties": { ... } } } } ] }
```

The definitions are read from the running server's own `tools/list`, not written down a second time. A copy of
the definitions is a second spec, and the first time the two disagree an agent sends arguments nothing accepts.
They are cached for ten minutes per process, because they change when the build does and not before.

## `POST /v1/tools/call`

```json
{ "name": "bridge.status", "arguments": {} }
```

The answer is the same envelope `/tools/call` returns: `{ok, tool, result}`, with a refusal lifted to the top as
`{ok: false, error: "<code>", reason: "<sentence>"}` rather than hidden inside a result the caller has to parse.

## One registry, three shapes

`/mcp`, `/tools/call` and `/v1/tools/call` are three spellings of one call. The request becomes the same JSON-RPC
the MCP client would send and is forwarded in-process with the caller's own bearer token, so authorization, the
permission profile, the elevation switch, the confirmation gate and the journal are one path. A denial on this
door is the same denial, for the same reason, from the same place - and the same tool that asks for the owner's
confirmation over MCP asks for it here.

## Where it is reachable

Loopback only. The tunnel origin's allow-list (`TunnelOriginAllowList`) names `/mcp` and `/tools/call`, not these
two routes, so an agent on this machine can use this door and the internet cannot.

Publishing it is the owner's decision, not a side effect, so it is one setting rather than a code path:
`Security.PublishOpenAiDoor` (off). Turning it on adds exactly these two routes to the origin's list - a test
asserts both the default and the difference, so the day he says yes it is a line in the config, not a refactor.

## What this is not

It is not a chat-completions proxy. The bridge does not talk to a model: it publishes what it can do and runs what
it is asked to run. A client that wants to drive a model does that on its own side and calls these two routes.

## Checking it by hand

```powershell
$admin = "http://127.0.0.1:8787/admin"
$token = (Invoke-RestMethod -Method Post -Uri "$admin/pairing" -Headers @{ "X-Bridge-Admin-Token" = (Get-Content "$env:LOCALAPPDATA\InstinctBridgeX\dashboard.token" -Raw).Trim() }).code
$pair  = Invoke-RestMethod -Method Post -Uri "http://127.0.0.1:8787/pair" -ContentType "application/json" -Body (@{ code = $token; client_name = "manual" } | ConvertTo-Json)
$auth  = @{ Authorization = "Bearer $($pair.access_token)" }
(Invoke-RestMethod -Uri "http://127.0.0.1:8787/v1/tools" -Headers $auth).tools.Count
Invoke-RestMethod -Method Post -Uri "http://127.0.0.1:8787/v1/tools/call" -Headers $auth -ContentType "application/json" -Body (@{ name = "bridge.status"; arguments = @{} } | ConvertTo-Json)
```
