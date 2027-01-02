# Release notes - v1.21.55

Published 2027-01-02 as tag `v1.21.55`, cut from `main`. Supersedes v1.21.54, which stays published as it was.

## What this one is for

One reader for the queue file instead of two.

The owner's instructions live in a file the core writes. The agent's tools read it through the core. The phone page read
it through the host's own parser of the same file - two readers of one store, agreeing today and drifting whenever a field
is added on one side. That is the shape that goes wrong quietly, so the page now asks the core for the list it renders,
through the same `commands.list` the agent uses, and falls back to reading the file itself only on a machine where the
core never started, where that fallback is the only reader there is.

`commands.list` also carries `by` now - the label of the session that queued the instruction. The page does not show it,
but a mapping that drops a field the store has is how a mapping starts lying.

## What he sees

Nothing different. The same instructions, in the same order, with the same states and answers. The page's list is now
built from the agent's own view of the queue rather than a second parse of the same bytes.

## Proven

The windows end-to-end run drives the same page checks it always has - an instruction typed on the phone appears with its
text, the count of what is waiting is right, the waiting chip carries it, the agent claims it and the answer comes back -
now over the core's reader rather than the host's.

# Release notes - v1.21.54

Published 2027-01-02 as tag `v1.21.54`, cut from `main`. Supersedes v1.21.53, which stays published as it was.

## What this one is for

The rest of the audit the last two versions started: what the surfaces say when the core is gone.

Nothing in the product changed this time. What changed is that the claim is now a test on a real machine instead of a
reading of the code. The windows end-to-end run kills the core and then asks each surface:

- **The phone page** answers 503 with the sentence saying the Rust core is not answering and to start the bridge again -
  not a blank page, not a spinner, not a 200 that pretends.
- **The confirmations card** still reads its own store, so it answers 200 with the requests that really are pending. It
  neither goes blank nor claims nothing is waiting.
- **The tasks card** reads the database it always read, and answers 200 with the rows.

## Why nothing needed fixing

Those two cards read stores rather than a cached view of the core, which is the distinction that mattered in 1.21.52 and
1.21.53: a cache can be stale, a store cannot be. The tunnel was the one surface holding a cache of the core's answer, and
it is the one that needed the two fixes. The phone page is served by the core, so when the core is gone it can only say
so - and that is what it does.

# Release notes - v1.21.53

Published 2027-01-02 as tag `v1.21.53`, cut from `main`. Supersedes v1.21.52, which stays published as it was.

## What this one is for

The same class of stale claim, one step further: what the surfaces that cannot ask the core say when the core exits.

1.21.52 stopped the phone being offered a tunnel address while the core could not be asked. Two surfaces cannot ask at all
- the install document and the page's own render - and both read the host's cached view, which kept saying "running" after
the core was gone. The tunnel client is the core's child and the kernel kills it when the core's job closes, so that
address is dead the moment the core exits.

- `CoreProcess` now raises `Exited` with the exit code, and the host subscribes to it before anything serves, so a core
that dies in the first second is covered.
- `TunnelState.MarkCoreGone(code)` says the fact rather than the doubt: not running, no address, not reachable, and a
sentence naming the exit code. The install document and the phone page read that and stop offering the address.

## The two states, kept apart

- **The core is silent but alive** - a restart, a slow answer: the dashboard shows the last state it knew beside the
  sentence saying it cannot be vouched for, and the phone is offered no tunnel address. Nobody claims the tunnel is down.
- **The core has exited**: the tunnel went with it, so every surface says so, and none of them keeps handing out the
  address.

## Proven

Unit tests drive both: the rule that offers an address only when the core answered and says the tunnel is up, and the
exit itself - a started tunnel, then `MarkCoreGone(3)`, then no address anywhere and a sentence that names the code. The
windows end-to-end run keeps the restart proof from 1.21.52: it kills the core and reads both surfaces back.

# Release notes - v1.21.52

Published 2027-01-02 as tag `v1.21.52`, cut from `main`. Supersedes v1.21.51, which stays published as it was.

## What this one is for

What a phone is offered while the core is restarting.

The tunnel moved to the core, and the host's `TunnelState` became a cached view of the core's answer - but the phone's
status was built from that cache before the core was asked, so for the length of a core restart the page could offer a
public address nobody could vouch for. The tunnel client is the core's child and dies with it, so that address is dead,
and a phone opening it waits on a page that never loads. The local-network address, or the loopback one, is a worse
address but a true one.

- The core is now asked **before** the page is built, and whether it answered is part of the page.
- `TunnelState.TunnelOrigin(coreAnswered, running, publicUrl)` is the rule, in one place: an address is offered only while
  the core answers and says the tunnel is up. It also keeps the trailing-slash trim that stops `/m` becoming `//m`.
- The status carries `tunnelUnconfirmed`, so the page can say why no public address is being offered instead of leaving the
  owner to wonder why the tunnel he can see in the window is missing from his phone.

## Proven

- Unit tests drive the rule at every end: answered and up, answered and down, answered with no address, and the case this
  exists for - the core silent with a cached address still in hand.
- The windows end-to-end run kills the core at the end of the phone test and then reads both surfaces: the phone status
  comes back with `tunnelUnconfirmed` true and no tunnel address, and the dashboard's tunnel route answers with the
  sentence saying the state can no longer be vouched for rather than claiming the tunnel is down.

## What this does not change

The dashboard keeps showing the last state it knew, beside that sentence. That is deliberate: a window that flips to
"off the internet" because the core restarted is a claim nobody can make either. The phone is the surface with no room
for the nuance, so it is the one that stops being offered an address.

# Release notes - v1.21.51

Published 2027-01-02 as tag `v1.21.51`, cut from `main`. Supersedes v1.21.50, which stays published as it was.

## What this one is for

The one case 1.21.50 could not cover: a peer that sends half a frame and then neither continues nor hangs up.

A half-open socket never reports an error by itself - the read blocks and the thread that owns it waits. 1.21.50's notes
said the heartbeat is what notices, and that the session sets no read timeout of its own. This version turns that sentence
into a test rather than leaving it as a claim: a real connection, half a frame written into it, the peer silent, a
heartbeat with a test-sized policy, and the assertion that the link closes within interval plus timeout, that the reading
thread ends with it, and that the half frame was never counted as received.

## The answer to the question behind it

It is already bounded, and by a number a person would accept. The heartbeat's default policy is the SDK's: a ping every
15 seconds, a 5 second wait for the answer, and `close()` on the miss, which shuts the socket and unblocks the reader. So a
peer that goes quiet is called dead within about 20 seconds and holds nothing after that. No timeout was added and no
default changed - a read timeout on the session would only duplicate the heartbeat with a number nobody chose.

## What this does not prove

That a healthy link survives the heartbeat. That is the end-to-end harness, which runs sessions with the heartbeat on and
prints `HEARTBEAT ok` with a round-trip time for each one; a test here that answered its own pings would be proving the
test's own reply path.

# Release notes - v1.21.50

Published 2027-01-02 as tag `v1.21.50`, cut from `main`. Supersedes v1.21.49, which stays published as it was.

## What this one is for

The socket under the transport. The earlier passes drove the rules inside the session - the frame cap, the sequence, the
AEAD open - as functions. This one puts a real loopback connection under `SecureSession::receive` and drives what a peer
can actually send down it.

- **300 random byte strings**, each on its own connection: every one refused, no panic.
- **A length that lies** - 4 GiB, one byte over the cap, zero - refused before anything is allocated for it; and the
  smallest length the rule allows (the sequence header alone, no ciphertext) ends in an authentication error rather than
  a wait.
- **A frame at the wrong position** - 0, 2 and `u64::MAX` where 1 was expected - is a replay, and the counter does not
  advance for a frame that was refused.
- **A frame with the right shape and the wrong tag** is refused as authentication, not as a decode failure.
- **The same frame cut at every offset** a peer could hang up at - a length with no body, a sequence with no ciphertext,
  half a tag - ends in an error rather than a wait or a panic.
- **And a correctly sealed frame opens and decodes.** Without that control, every refusal above would pass just as
  happily against a session that refused everything.

## What it found

Nothing. Every hostile case ended in the error it should have, and the control frame opened.

## What this does not cover yet

A peer that sends a partial frame and then neither continues nor hangs up is ended by the socket's read timeout, which is
the handshake's; the post-handshake session sets none, because the multiplexer's heartbeat is what notices a dead link.
That path is covered by the end-to-end harness rather than by this file.

# Release notes - v1.21.49

Published 2027-01-02 as tag `v1.21.49`, cut from `main`. Supersedes v1.21.48, which stays published as it was.

## What this one is for

A refused instruction must not cost the owner what he typed.

1.21.48 gave the queue a cap of 25, and the refusal was correct but clumsy: the form posted, the server answered 429 with
the sentence, and the browser replaced the page with it. Going back to the composer lost the draft - so reaching the cap
cost him the paragraph he was writing, which is a worse outcome than the cap was protecting against.

The composer now posts itself, in the page's own script:

- **A taken instruction** behaves as before: the answer is a redirect to `/m` and the page follows it, so the instruction
  appears in the list it is now waiting in.
- **A refused one** leaves the page where it is, keeps the text in the box, and shows the sentence beside it in
  `#command-refusal`. The Telegram link is rebuilt from the restored text, so the second way out still works with the
  same words.
- **A bridge that does not answer** keeps the draft too, with a sentence saying the instruction was not sent.

## Proven

The windows end-to-end run fills the queue to 25, sends the 26th, and then reads the page back: still `/m`, the textarea
still holding the refused text, and the sentence visible beside it. The 429 and the sentence are asserted as before; what
is new is that the draft is checked after the refusal rather than assumed.

# Release notes - v1.21.48

Published 2027-01-02 as tag `v1.21.48`, cut from `main`. Supersedes v1.21.47, which stays published as it was.

## What this one is for

The limit on what the phone can push at the bridge, chosen by the owner: **25 instructions waiting at once**, and the
inbox capped at **1 GiB in total**, with 64 MiB per file unchanged.

Before this, neither existed. An instruction was capped at 2,000 characters but nothing capped how many could wait, and
the phone's upload route wrote files up to 64 MiB with no total - the inbox's own 8 GiB limit was only checked by the
transfer path, not by the phone. A phone sending files all day with nobody clearing them filled the disk quietly.

- **The queue cap.** `queue::MAX_WAITING` is 25, counted immediately before the write so the check and the push are one
  decision. The 26th instruction is refused with the sentence the owner approved - "25 are already waiting for the agent;
  answer one and this box will take another." - returned by the core as a refusal rather than an error, printed by the
  page as it comes, and journalled as `mobile.command / refused` rather than as a queued instruction.
- **A queue that cannot be written is not a full queue.** The add now distinguishes four outcomes: added, nothing to add,
  full, and the file could not be written. Before, all but the first came back as one `null`, so a disk error would have
  read to the phone as an empty box.
- **The inbox cap.** 1 GiB in total, checked before the file is written, with its own sentence and a `mobile.upload /
  refused` journal line. Exactly 1 GiB is accepted and one byte past it is not.

## Proven

- The core's queue test drives it to the boundary: 25 added, the 26th refused with the number and the sentence, nothing
  stored for it, and completing one makes room for exactly one more.
- The host's test drives the inbox rule at its boundary in both directions.
- The windows end-to-end run fills the queue from the real page to 25, sends the 26th, and asserts the page shows the
  sentence with a 429 and that the queue still holds exactly 25 - the refusal is something the owner reads, so it is
  proven where he reads it.

## What this does not do

It does not rate-limit: 25 is a count of what is waiting, not a budget per hour. An agent that answers them makes room
for 25 more immediately, which is the behaviour the owner chose.

# Release notes - v1.21.47

Published 2027-01-02 as tag `v1.21.47`, cut from `main`. Supersedes v1.21.46, which stays published as it was.

## What this one is for

The handshake as a sequence of frames, rather than the rules inside it. The two earlier passes drove the clock skew, the
frame length, the sequence, the AEAD open, the key parsing and the hello decoding as functions. This one puts a peer on a
real loopback socket and drives the order, because a rule that is correct on its own is not a handshake that survives a
peer that says things in the wrong order.

Six properties, each a test:

- **A peer that says nothing** ends in the handshake timeout rather than holding a thread for free.
- **A peer that says a length and no body** ends the same way, and so does a peer that connects and closes.
- **A length that lies** - 4 GiB, one byte over the cap, zero - is refused before anything is allocated for it.
- **300 random byte strings**, each on its own connection, never panic the accept side.
- **A valid hello followed by garbage** where the proof belongs is refused at the proof, 100 generated bodies.
- **A hello that breaks exactly one rule** is refused at that rule: a protocol version this build does not speak, one
  from the future, a timestamp an hour out on either side, `i64::MIN`, `i64::MAX`, a key that is not hex, a key that is
  not a point, an empty nonce, an empty peer id.

The invariant in all of them is the same: the accept side returns - no panic, no hang - within its own handshake timeout.

## What it found

Nothing. Every case was refused, at the rule that should have refused it, and the accept side always came back.

## What this proves and what it does not

It does not prove that a good handshake succeeds. That is the end-to-end harness's job, against the real client, and the
test file says so at the top rather than leaving a reader to assume the accept path was exercised. A test that only ever
drives hostile input would pass just as happily against a handshake that refused everything.

# Release notes - v1.21.46

Published 2027-01-02 as tag `v1.21.46`, cut from `main`. Supersedes v1.21.45, which stays published as it was.

## What this one is for

The second fuzzing pass: the two things a hostile peer sends that are parsed before anything is trusted - the sealed
frame, and the key material in the hello. Same rule as the first pass: a seeded generator, and an invariant that is the
point rather than a coverage number.

- **The AEAD open, on 20,000 random keys, prefixes, positions, associated data and ciphertexts.** Every one refused, and
  no panic. A panic here is a peer that kills the process by sending a frame.
- **A frame that was sealed, opened only where it was sealed.** 2,000 random plaintexts up to 4 KiB, each sealed and
  opened; then every one of eight flipped bits in its ciphertext (tag included) refused, and the same bytes refused under
  a different position, a different direction, a different session id, a different nonce prefix and a different key. The
  frame is bound to all of them, and this is the test that says so rather than the comment that claimed it.
- **A peer's public key.** `check_peer_public_key` is the rule the handshake applied inline to `ephemeralPublicKeyHex`
  and `identityPublicKeyHex`, pulled out so it can be driven: 20,000 random DER strings and 20,000 mutations of a real
  P-256 key (flipped bits, replaced bytes, truncations). Every one either refused or a key that re-encodes to exactly the
  bytes it came from - a point off the curve, a key claiming another curve and a lying length field all come back as
  errors, not panics.
- **The ClientHello.** 10,000 random byte strings and 10,000 mutations of a valid hello, decoded with the same serde type
  the handshake uses. Anything accepted has to survive a round trip, because the transcript is rebuilt from the bytes the
  peer sent: a hello that decodes one way and re-encodes another is a signature check that can never pass. A document
  nested 100,000 deep is refused rather than followed.

## What it found

Nothing this time. The AEAD, the key parsing and the hello decoding held for every generated case, which is the answer
these tests can give: they prove the shapes that were tried, and they do not prove the absence of a shape nobody tried.

## What this does not cover yet

The handshake as a whole is still exercised by its own tests and by the end-to-end harness rather than by generated
input - the rules inside it are fuzzed, the sequence of four frames is not. And the socket itself is not fuzzed.

# Release notes - v1.21.45

Published 2027-01-02 as tag `v1.21.45`, cut from `main`. Supersedes v1.21.44, which stays published as it was.

## What this one is for

The fuzzing pass over the paths that take bytes from the other side, the fix for what it found, and one false alarm it
exposed on the way. No fuzzing crate: a seeded generator, so a failure is reproducible from its seed, and invariants that
are the point rather than coverage numbers.

- **The codec, from random bytes and from mutations of a valid frame.** 40,000 cases. The invariant is that it returns -
  a panic is a peer that kills the process with one frame - and that anything it accepts re-encodes and decodes again.
- **A frame that claims a four-gigabyte length.** Refused, not allocated.
- **Transfer manifests, ids and file names built to escape.** 2,000 cases of `..`, absolute paths, NUL bytes, Windows
  device names, 400-character names and 200-character ids: every one refused or stored under a hashed name inside the
  destination, and nothing written outside it.
- **Chunk requests with hostile offsets and hashes.** 5,000 cases with offsets of `u64::MAX`, negative, empty and
  hexadecimal, and hashes that are 64 zeros or 64 `z`s: none accepted, and no byte written for a refused chunk.
- **The audit trail against a hostile peer id.** Quotes, newlines, backslashes, NUL and unicode: one JSON object per
  line, still parseable.

- **The frame cap and the sequence rule**, pulled out of the socket into `check_frame_length` and `check_sequence` so
  they can be driven with hostile numbers: 50,000 cases each, including a length of zero, a length one byte over the cap,
  a repeated sequence, a gap and a value from the far future.
- **The clock-skew rule**, pulled out of the handshake into `check_clock_skew`. This is where the fuzzing found something
  real: the rule computed `(now - timestamp).abs()` in `i64`, and a hello carrying `timestampEpochMs: i64::MIN` - which a
  peer chooses - overflows that subtraction. A debug build panics on it, and a release build wraps to a meaningless
  number. The subtraction is now done in `i128`, so the comparison is exact for every value a peer can send. 50,000
  generated pairs, including `i64::MIN`, `i64::MAX` and the exact boundary on both sides, agree with the exact distance.

## The false alarm this exposed

While these runs were being taken, the windows end-to-end run failed on the check "the page contents arrive sealed, not
as readable HTML" - twice in a row on this version, and seven more times across the previous days, always on the state
request made immediately after a phone registered its key, while every other request in the same run went through. The
phone read "The Rust core is not answering. Start the bridge again and this page will open", which was not true: the
core was answering every other call in that same second.

The cause is one refused read: the host's door to the core keeps connections alive, the core closes an idle one, and the
first read after that is refused at send time. The door turned that into the same sentence it uses for a core that is
gone. A read is now tried twice, 150 ms apart, before the sentence is used. A POST is not retried, because the phone's
scanned code is spent by the first attempt whether or not its answer comes back, and a read that times out is not retried
either - the door already waited the whole timeout. Four tests cover it: a refused read that succeeds on the second
try, a core that refuses every read and still ends in the sentence after two tries, a timed-out read that is read once,
and a code-carrying POST that is never sent twice.

## What this does not cover yet

The handshake's hello *decoding* and the encrypted-frame AEAD path are still only covered by their own tests and by the
end-to-end harness rather than by generated input. The socket itself is not fuzzed: the rules on it are, the transport
under it is not.
# Release notes - v1.21.44

Published 2027-01-02 as tag `v1.21.44`, cut from `main`. Supersedes v1.21.43, which stays published as it was.

## What this one is for

Two caps, and a defined answer when either is reached - visible to the client rather than a connection that disappears.

- **A session cap.** `limits.maxSessions` (default 16) bounds how many sessions run at once. A connection over the cap
  is turned away inside the handshake: the core reads the ClientHello under a two-second read timeout and the frame cap,
  and answers with the protocol's own rejection shape, `rejectionCode: "server_overloaded"`, so a client gets a code it
  can branch on and retry against rather than an EOF it has to guess about. A peer that connects and says nothing costs
  a second and nothing else.
- **A request cap.** `limits.maxInFlight` (default 64) is how many requests one session may have waiting for the
  application. A request that arrives when that queue is full is answered with `_transport.refused` on its own
  correlation id and a payload naming the reason and a retry hint, and the session stays open. Before this, a full queue
  closed the session - correct as backpressure, but the caller learned about it by losing the connection.
- **Both are counted and logged.** `LIMITS maxSessions=… maxInFlight=…` at start, and `OVERLOADED …` for every refusal,
  so an operator can see the cap being hit rather than inferring it.

## Proven end-to-end?

This version touches the transport, so `omnilink e2e` is a gate on it, and it runs a sixth harness against a core
configured for one session and one request in flight: the first session connects and is answered, the second is refused
with `server_overloaded`, the first still answers afterwards, a burst of six on one session ends in answers or refusals
with none dropped, and the session survives the burst. Three unit tests cover the refusal's shape, the case with no
correlation id to answer, and a capability name that tries to break the refusal payload.
# Release notes - v1.21.43

Published 2027-01-02 as tag `v1.21.43`, cut from `main`. Supersedes v1.21.42, which stays published as it was.

## What this one is for

The SDK's 3.1.0 adds a transport capability the core did not answer, and a stricter handshake. Both are settled here.

- **A peer can ask to be forgotten.** `_transport.unpair` and `_transport.unpaired` are now transport-level
  capabilities in the core's trust rules, authorised by trust level rather than by an application ACL - "forget me" must
  not depend on the grants it is asking to drop, which is the SDK's own reasoning for the same rule. The core answers
  `_transport.unpaired` on the correlation id first, while the record still authorises the write, then removes the
  peer's record and closes the session. A store that cannot forget says so and the line reports it rather than
  pretending.
- **The proof now runs against 3.1.0.** The omnilink e2e harness pins the SDK at `0105605` instead of `0a0607a0`, so
  every harness - the proof's own, multiplexing, reliability, file transfer and the new unpair one - is a 3.1.0 client
  against this core.
- **The canonical-hello question, answered by running it.** SDK 3.1.0 refuses a server whose hello is not byte-identical
  to its own encoding of it. The core's hello was already that encoding - same fields, same order, the same defaults
  omitted, the same feature list - and a 3.1.0 client completing a handshake in every harness above is the proof, not
  the inspection.
- **The pairing rule costs this bridge nothing.** 3.1.0's pairing helper refuses `*` and `prefix.*` in a pairing's
  capability names. The bridge pairs through that helper only in the sidecar, and every list it passes is exact names;
  the core's own trust records use `chat.*` and `desktop.*`, are read by the core's ACL alone, and are not SDK grants.

## Proven end-to-end?

This version touches the transport, so `omnilink e2e` is a gate on it, and it runs a fifth harness: a 3.1.0 client asks
the core to forget it, gets `_transport.unpaired` on the correlation id, cannot connect again, and a second paired peer
stays connected and answered throughout. Three unit tests cover the trust-level rule, that forgetting removes one peer
and not another, and that a store which cannot forget says so.
# Release notes - v1.21.42

Published 2027-01-02 as tag `v1.21.42`, cut from `main`. Supersedes v1.21.41, which stays published as it was.

## What this one is for

The third and last of the three layers above the secure session: file transfer, and the confirmation gate the owner
required in front of it.

- **A receiver, in the wire shapes the SDK already speaks.** `core/src/omnilink/transfer.rs` answers `_transfer.open`,
  `_transfer.chunk`, `_transfer.commit` and `_transfer.cancel`, with the same replies the SDK's `TransferProtocol.kt`
  defines, so the SDK's own sender drives it in the proof.
- **A file that arrives does not land.** Every byte and the whole file are checked against the manifest's SHA-256, and
  then the commit is refused with `awaiting_confirmation`. The bytes stay a `.part` file until this machine confirms the
  transfer locally, and only then are they renamed into the destination - a rename, never a copy, because a copy that
  fails halfway leaves a file that looks stored.
- **An audit trail.** Every open, chunk, commit, cancel and confirm is appended to a JSONL file with the peer, the
  transfer id, the byte count and the outcome. A file that landed has a record of who sent it and what was decided.
- **Off unless configured.** No `transfers` section in the config means this bridge does not accept files at all. The
  listener a client meets today is unchanged.
- **Names and ids cannot reach outside the destination.** The transfer id is validated and both it and the peer are
  hashed into every path; the file name is stripped of separators and characters before use.

## Proven end-to-end?

This version touches the transport, so `omnilink e2e` is a gate on it, and it now runs a fourth harness: the SDK's own
`OmniFileTransferSender` opens a transfer, sends 300 KB in chunks, commits, and is refused with `awaiting_confirmation` -
with nothing in the destination, the bytes held as a partial of the promised size, and the decision in the audit file.
Seven unit tests cover the gate, the offset and hash refusals, the size cap, path traversal in the id and in the file
name, an incomplete commit, and cancel.
# Release notes - v1.21.41

Published 2027-01-02 as tag `v1.21.41`, cut from `main`. Supersedes v1.21.40, which stays published as it was.

## What this one is for

The second of the three layers above the secure session, in the order asked for: multiplexing, then reliability, then
file transfer.

- **Retry with backoff and jitter.** `core/src/omnilink/reliable.rs` carries the same policy the SDK's client does:
  500 ms doubling to 30 s, 20 % jitter, clamped. Each attempt gets its own correlation id, because the id names the
  attempt and not the intention.
- **A circuit breaker.** Five consecutive failures open it for thirty seconds; a success closes it. Its job is not to
  protect the peer, it is to stop this side turning a dead link into a busy loop.
- **A heartbeat.** A ping every interval, and a session closed when a pong does not come back in time. A half-open
  socket never reports an error by itself - the machine slept, the network went away, writes buffer and reads block - so
  the ping is the only thing that notices.
- **A refusal is not retried.** An answer that came back saying no is a sentence the caller sees. Only a transport
  failure is retried; asking again would make the same no arrive later.
- **Off unless asked for.** The heartbeat is a config field (`heartbeat: {intervalMs, timeoutMs}`) and the proof's
  fixtures do not have it, so the listener behaves exactly as it did for the proof: no pings a client is not expecting.
- **No trust decisions.** Nothing in this layer reads or writes the trust surface. It decides how long to wait and when
  to stop, nothing about who may connect.

## Proven end-to-end?

This version touches the transport, so `omnilink e2e` is a gate on it, and it now runs a third harness: the SDK's own
`OmniReliableClient` connects, is answered, sees the core's heartbeat answered on an idle session, has its session
killed from the client side, backs off, reconnects on a new session, and gets an answer there. Five new unit tests cover
the delay curve, its clamps, the jitter bounds and the breaker's transitions.
# Release notes - v1.21.40

Published 2027-01-02 as tag `v1.21.40`, cut from `main`. Same code as v1.21.39, cut again for one reason: the tag has
to name the commit that was built and proven, and v1.21.39's did not.

## What this one is for

- **A tag that names the build.** v1.21.39's tag was created at main's head because the annotated tag object was
  refused a short sha and the release step let GitHub create the tag from the branch. Nothing in the repository tied
  that asset to a green run, which is the one thing the release path exists to prevent. This version is cut from a
  commit whose three runs are green and whose tag names it, and the release is created as a draft until the tag is
  proven to point there.
- **The gate that would have caught it.** `release.py verify` now refuses when main is not the commit whose runs are
  green, instead of resolving and carrying on. The single drift it accepts is CI's own bookkeeping commit, which the
  windows run writes after it goes green and which no gate can ever run on.
- **The multiplexer, unchanged from v1.21.39**: one reader on the session, responses matched to their caller by
  correlation id, requests to the application through a bounded queue, events to a listener, `_transport.ping`
  answered by the transport. No trust model, and no trust decisions.

## Proven end-to-end?

This version touches the transport, so `omnilink e2e` is a gate on it: the proof's own harness, and the second harness
that puts four requests in flight on one session while answering the core's own request and pinging the transport.
# Release notes - v1.21.39

Published 2027-01-02 as tag `v1.21.39`, cut from `main`. Supersedes v1.21.38, which stays published as it was.

## What this one is for

More than one thing at a time over one session - the first of the three layers above the secure session, in the order
asked for: multiplexing, then reliability, then file transfer.

- **One reader, many callers.** `core/src/omnilink/multiplex.rs`: responses are matched to the request waiting for them
  by correlation id, incoming requests go to the application through a bounded queue, events and stream chunks go to a
  listener, and `_transport.ping` is answered by the transport itself.
- **The session splits into a reader half and a writer half.** `SecureSession::into_halves` clones the socket and gives
  each direction its own key, nonce prefix and sequence, so a write never waits behind a read. That is what makes
  concurrent requests possible at all.
- **Two rules from the SDK, kept deliberately**: a response nobody is waiting for is an event rather than an error, and
  an incoming request that finds the queue full closes the connection rather than blocking the reader - a reader stuck
  on a slow consumer also stops delivering responses and pings, which turns one slow handler into a dead session.
- **No trust decisions.** The trust surface is untouched: the multiplexer carries what the session has already
  authorised in both directions and asks it for nothing else.
- **A second harness proves it with the SDK's own client.** `tests/omnilink-harness/MultiplexHarness.kt` opens an
  `OmniMultiplexedConnection`, puts four requests in flight on one session, answers the core's own request while those
  are still waiting, and pings the transport. The proof's original harness is untouched.

## Proven end-to-end?

This version touches the transport, so `omnilink e2e` is a gate on it and both harnesses run there.
