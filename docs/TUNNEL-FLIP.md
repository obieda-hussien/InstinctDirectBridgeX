# Moving the tunnel into the core

The supervisor is ported. This is the order the rest of it moves in, written down before anything is flipped, because
the failure this part can cause is a machine reachable from the internet with nobody watching it - and that is not a
thing to discover halfway through.

## What is already in the core

`core/src/tunnel.rs`, with tests that run the real thing rather than describe it:

- the provider choice (ngrok by default, Tailscale Funnel as the swap-in), the public-address parse for both, and the
  rejection parse;
- the arguments, as a list rather than a line, because the client is started without a shell;
- the config file the token reaches the agent through;
- the start: both streams read, the wait bounded, a client that exits told apart from one that is merely slow, and the
  rejection it printed carried into the failure;
- the stop: the client killed, then the public address asked, and the stop confirmed only when the bridge is not
  answering there;
- the kill-on-close guard, attached before anything waits on the client, and reported honestly when the platform has
  none;
- the clock: the four-hour cap and the health check as one turn of the watch, and the thread that repeats it;
- the settings, read the way the host reads them, with the 1.15.0 refusal kept as a refusal;
- the client lookup, in the host's own order of looking.

## What has to exist before the flip

1. The core builds the supervisor at startup, from `BRIDGE_CORE_DATA` and the config file in it, and holds it whether or
   not a client was found. No routes yet: the host still owns the tunnel and a second answer to "is it running" would be
   worse than no answer.
2. The core serves the three routes on its admin door: status, start, stop. They are reachable only with the admin token,
   which the host holds; the dashboard never talks to the core directly.
3. The host's own `/admin/tunnel` routes delegate to those three, the way the chat paths already delegate to the core's
   door: the host keeps the URL the dashboard calls, the core becomes the only writer of the tunnel.
4. The host stops constructing `TunnelService` at all, in the same commit that delegates - not before, or there are two
   supervisors and one of them is a process nobody can stop from the dashboard.
5. `TunnelService` and the provider classes are deleted, and the release note carries the measured before and after.

## What stays with the host, and why

The origin listener. The tunnel points at a loopback port that serves the MCP and OAuth endpoints only; the admin API is
not mounted there, which is what stops a public visitor reaching the dashboard's token surface. That listener is the
host's today and stays the host's until the routes themselves move - the tunnel does not care who serves the port it
forwards to.

## What the host keeps composing, and what it takes from the core

The dashboard reads about twenty fields from `/admin/tunnel`, and most of them are not the tunnel's state at all - they
are the machine's: whether an authtoken is stored, which agent version the installer pins, the certificate's thumbprint,
the auto-connect flag, the configured hostname, the origin port. Those stay the host's, because the host owns the config,
the certificate store and the installer.

Six fields become the core's, because they are the tunnel's own state:

| Field the dashboard reads | Where it comes from after the flip |
|---|---|
| `Running` | the core's `running` |
| `PublicUrl` | the core's `publicUrl` |
| `StartedAt` | the core's `startedAt` |
| `LastError` | the core's `lastError` |
| `CrashGuardActive` | the core's `crashGuard` - and it is reported honestly when the platform has no job object |
| `AddressAnswering` | the core's `reachable` |

The host keeps its route and its shape, and asks the core for those six. A core that is not answering is not a tunnel
that is down: the route says the state could not be read rather than showing a stopped tunnel, because those two are
different sentences to the person deciding whether his machine is reachable.

`ClientFound`, `AgentPath` and `Provider` come from the core's settings and lookup once the host stops resolving them,
but they can stay the host's for one release without anybody being misled - they describe the machine, not the tunnel.

## The token stays the host's

Found while reading the start path, and it changes the shape of the flip: the agent's authtoken is stored through
`SecretStore`, which is DPAPI on Windows and an AES seal elsewhere. The core cannot read it, and it should not - a second
place that can open the owner's secrets is a second place that can leak them.

So the host keeps writing the agent's config file, and the core is started with `--config <path>` pointing at it. The
core's `ngrok_config` stays as the shape of that file and is proven by a test, but the host is the one that writes it,
because the host is the one holding the secret. Nothing about the token travels through the core, its environment, its
journal or its routes.

That also means deleting `TunnelService` does not delete the config write: it becomes a small host-side writer that runs
when the token is set and when the tunnel is started, and the core is told the path as an argument.

## The admin token rotates, and the core's copy does not

The second thing found before writing the delegation, and it would have been a silent failure in the field: `AdminTokenRing`
rotates the dashboard's token and keeps the old one answerable for five minutes. The core is given its copy once, in the
child's environment, at start. So after the first rotation the host would call the core's admin door with a token the
core has never seen and get a 401 - which, on this route, would read as "the tunnel state could not be read" while the
tunnel is running perfectly.

The fix belongs in the first commit of the flip, not after it: when the ring rotates, the host tells the core the new
value over the door the core already trusts - `X-Bridge-Core-Token`, which never rotates because the host generates it at
start. One small route, `POST /admin/token`, authenticated by that token, that swaps the admin token the core accepts.
Nothing new is exposed: the value being passed is the one the host already holds, and the caller is the only process that
has the core token.

Until that exists, the delegation would work for five minutes after a rotation and then stop, which is the kind of bug
that looks like an intermittent tunnel problem and gets blamed on the provider.

## Done: TunnelService is deleted

The host no longer has a tunnel implementation. `TunnelService`, `TunnelSupervisor`, `TunnelProbe`, `NgrokProvider` and
the provider factory are gone, with the tests that covered them; their rules live in the core now, with tests of their own
(`a_supervisor_starts_reads_and_confirms_a_stop`, `a_stop_that_cannot_be_confirmed_is_a_failure_and_says_so`,
`a_turn_of_the_watch_closes_a_tunnel_that_has_been_open_too_long`, `the_job_object_holds_a_child_on_windows`).

What the host kept: `TunnelState` as its cached view of the core's answer, `TunnelMemory` for the last public address the
window shows when nothing is running, `TunnelAutoConnect` for the flag the dashboard reads, and the installer's download
of the agent. What the host can no longer do is start a client itself - which is the point: one owner of the public
address, and it is the core.

The `tunnel` workflow job now builds the core and copies it beside the host, because that job is the one that proves the
start, the stop and the kill switch against a real public address, and after this it is proving the core's.

## What is left before TunnelService can be deleted

The delegation is in: the six state fields and both commands are the core's. The class itself is still constructed, for
the facts about the machine that the dashboard also shows. Before it goes, those have to have a home:

| What the dashboard reads | Where it goes |
|---|---|
| `Provider` | the core's status already names it |
| `ClientFound`, `AgentPath` | the core resolves the client, so its status reports whether it found one and where. The host stops looking: two lookups in the host's order is two answers to one question |
| `TokenConfigured` | stays the host's: it is one `SecretStore.Exists` on a path the host owns |
| `ConfigurationHint` | stays the host's: a sentence about what to do when the token is missing |
| `LastKnownAddress` | the host records the address from each successful start it relays. It is a convenience, and dropping it would be a small regression in the window for no gain |
| `AgentVersion` | stays the host's: it is the version the installer pins, not something the core knows |

So the deletion commit is: add `clientFound` and `clientPath` to the core's status, read them in the host's route, move
`LastKnownAddress` to a record the route writes on a successful start, then delete `TunnelService`, `TunnelSupervisor`, the
two provider classes and `NgrokAgentInstaller`'s runtime half - keeping the installer's download path, which is how an
owner without a client gets one.

## What has to be proven at each step

- **The kill switch.** Kill the core process outright and assert the tunnel client is gone and the public address stops
  answering. On Windows that is the job object and it is already proven in the crate; the e2e proves it end to end, and
  the release note quotes the run id.
- **The stop.** Stop from the dashboard and assert the address no longer answers - not that the process exited.
- **The cap.** A tunnel left open past the cap closes itself, and the journal says why.
- **The door.** The tunnel origin still answers 404 for every admin path, before and after the flip, from outside.
- **The window.** The Internet Access tab reads the same state it read before, with the same words for a refusal at the
  edge (quota) and for a dropped tunnel.

## The one thing that must not happen

Two supervisors. The host's `TunnelService` and the core's `Supervisor` must never both be able to start a client: the
first is a public address the dashboard cannot see, and the second is a stop that does not stop what is actually
running. That is why step 4 is in the same commit as step 3, and why the flag that delegates is also the flag that stops
the host from constructing its own.
