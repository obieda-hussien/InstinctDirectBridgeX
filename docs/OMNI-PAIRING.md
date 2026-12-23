# Pairing a peer, and where the transport key lives

Two rules, both from the owner's OmniLink document, and both were broken until 1.5.0:

- **no device is trusted without the owner saying so** - and no device may present itself as another one;
- **the transport's private key is not a file anyone can read**.

## What "trust on first use" was doing

The sidecar decided admission like this:

```kotlin
val pins = Pins.read(pinFile)
if (pins.isEmpty() || candidate.publicKeySha256 in pins) {
    Pins.add(pinFile, candidate.publicKeySha256)   // the first peer to arrive is pinned
    ...
}
```

On a machine that had never paired anything the pin file was empty, so the **first** peer to connect was
pinned automatically and trusted from then on. Whoever connected first - a phone, a script on the LAN, a
program that had the port number - became the device this machine trusted. Nothing on screen asked the
owner, and nothing in the journal recorded that a decision had been made.

## What happens now

1. A peer connects. The sidecar reads the pin file.
2. **Not pinned?** The connection is refused, and the candidate is recorded in
   `omni/pending-peers.txt`: its fingerprint, its peer id, when it first tried, when it last tried, and how
   many times. The peer is told, in the protocol's own error, that its key has to be approved on this
   machine first.
3. The dashboard shows it under **Pairing & Access → Devices waiting to be paired**, with the full
   fingerprint and one answer per key: **Approve key** or **Refuse**.
4. Approving writes that one fingerprint to `omni/pinned-fingerprints.txt` - the only code path in the
   product that writes a pin - and records it in the journal as `omni.peer approved` with the fingerprint
   as the target. Refusing writes it to `omni/rejected-fingerprints.txt`, which the sidecar answers by
   name from then on, so a refused peer stops being a question.
5. The approved peer reconnects and is admitted.

The sidecar re-reads the pin file on every admission, so an approval takes effect on the peer's next
attempt without restarting anything. `Pins.add` is gone from the sidecar: the process that decides
admission cannot create a pin, which is what makes "explicit owner consent" a property of the code rather
than of a review.

Both files hold public values only - SHA-256 fingerprints and peer ids - and both are plain text on
purpose: the owner can read them without a tool, and neither is a secret.

## Two steps: verify, then approve

Pairing has two halves and they answer different questions.

**Verification** is the SDK's six-digit code, derived from both long-lived public keys (`TransportCrypto.pairingCode`).
It proves the phone and this machine are looking at the same two keys. The sidecar records it with the pending
peer, the dashboard shows it under the device name - "code 482913 - it must match the phone" - and the owner
compares it with what his phone displays before he approves anything.

**Consent** is the approval: pressing *Approve key* writes the pin. The code cannot approve, and a peer that
presents the right code and the wrong key is still refused.

## Tiers: a pin says how much, not only who

`pinned-fingerprints.txt` holds one line per approved key: `fingerprint` (a pin written before tiers existed,
which is `PAIRED`) or `fingerprint<TAB>tier`. Two tiers exist:

| Tier | What it buys | How it is reached |
| --- | --- | --- |
| `paired` | the read-only `desktop.*` trio | the default approval |
| `trusted_partner` | the same today; the place a named extra capability is added, one line at a time | an explicit approval at that tier |

`Capabilities.forTier` in the sidecar is the mapping, and it is deliberately a `when` over two names rather than
a wildcard: a new capability is a decision, not something that appears because a tier exists. The SDK's own
`chatSandbox` ceiling still applies underneath, so a mislabelled record cannot widen anything.

## Where the transport key lives

`identity.json` used to hold the P-256 private key as hex, with `setReadable`/`setWritable` as its only
protection. An ACL describes who may open a file. It says nothing about a backup, a sync client, a support
bundle or a copy of the file taken by anything running as that user.

From 1.5.0:

- the sidecar **never writes the key**. It receives it on stdin, as one JSON line, at startup
  (`--identity-stdin`), and holds it in memory for the life of the process.
- the bridge is the only thing that persists it, and it seals the bytes with **DPAPI**
  (`CryptProtectData`, current user, `CRYPTPROTECT_UI_FORBIDDEN`) into `omni/identity.dpapi`. Another
  account on the same machine cannot read it; the same account on another machine cannot read it.
- on a first run the sidecar generates the identity, prints it once on stdout as
  `{"kind":"identity","json":{...}}`, and the bridge seals that line and stores it. The line is taken out
  of the stream before anything else reads it and is never logged.
- an install upgrading from 1.4.0 or earlier has its `identity.json` read once, sealed, and then
  **overwritten with zeros and deleted**: deleting a file only drops its name.
- on a platform without DPAPI nothing is persisted at all. The identity is made per run and kept in
  memory, because the alternative - a key in a file - is the thing this change exists to remove.

## What this does not do

- It does not make the tunnel private. The tunnel provider still terminates TLS for the public side; the
  phone page's contents are sealed to the phone's own key, and that is a separate change (1.3.0).
- It does not stop a peer from *trying*. It stops a peer from being trusted because it tried first.
- It does not rotate a pinned key. Removing a pin is a file edit on the machine, and a rotation flow is a
  decision for the owner, not something to invent here.
