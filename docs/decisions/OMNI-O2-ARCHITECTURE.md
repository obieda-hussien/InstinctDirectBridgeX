# O2 - a merge architecture, no code

The goal: one product where the phone (OmniDev), the SDK and the bridge agree on who is trusted, what a
peer may ask for, who answers, and how a file gets from one side to the other - without inventing a second
of any of those.

The owner's document sets the rules: explicit owner consent, no device impersonating another, no silent
trust, no secret on disk that the operating system can protect. The matrix (`OMNI-O2-COMPATIBILITY.md`)
says where the three codebases already follow them and where they diverge. This is the shape that follows
from both.

## Layers, and who owns each

```text
┌──────────────────────────────────────────────────────────────┐
│ OmniDev (phone)      tools, chat, agent, confirmation sheet   │  owns: what the owner sees and taps
├──────────────────────────────────────────────────────────────┤
│ OmniLinkSDK          handshake, frames, trust records,        │  owns: the wire, the keys, the ceilings
│                      data plane, consent primitives           │
├──────────────────────────────────────────────────────────────┤
│ Bridge host          MCP tools, confirmation gate, audit,     │  owns: what actually happens on the PC
│ (Bridge.Mcp)         permission profile, journal              │
├──────────────────────────────────────────────────────────────┤
│ Bridge sidecar       one desktop peer, capabilities,          │  owns: the transport's presence on the PC
│ (omni-sidecar)       admission, pending peers                 │
└──────────────────────────────────────────────────────────────┘
```

The rule that makes this a merge and not a bundle: **a layer may narrow what is below it, never widen
it.** OmniDev cannot grant itself a capability the bridge does not have; the SDK's ACL is a ceiling, not a
suggestion; the bridge's gate is the last word on anything irreversible.

## 1. Identity: one key, one store

The desktop keeps its P-256 transport key where only the operating system can unseal it (DPAPI on Windows,
`OmniIdentityVault`). The SDK's `EncryptedJvmIdentityStore` stays the portable fallback for platforms with
no DPAPI, and the two are never both live: the host picks one at startup and says which in `/admin/status`.

The phone keeps its key in AndroidKeyStore, which the SDK already does. Nothing about the key crosses the
wire; only public fingerprints do.

## 2. Pairing: consent is the bridge's, verification is the SDK's

Two things happen when a device pairs, and they are different:

- **Verification** - the SDK's derived six-digit code proves both ends are looking at the same two
  fingerprints. It is shown on the phone's confirmation sheet and in the dashboard, and it is checked.
- **Consent** - the owner approves *that fingerprint* in the dashboard, which is the only place a pin is
  written (`OmniPeerStore.Approve`). The phone cannot approve itself, and the code cannot approve anything.

The bridge's one-time page code stays, but only for what it actually is: a browser session for the phone
page. It is renamed in the UI and the docs so "pairing code" never means two things again.

## 3. Trust tiers: adopt the SDK's, map them once

| SDK level | What the bridge grants | How it is reached |
| --- | --- | --- |
| `UNTRUSTED` | nothing; connection refused and listed as pending | default for every unknown key |
| `PAIRED` | `desktop.status`, `desktop.tools`, `desktop.ping` - read-only reports | dashboard approval, no further questions |
| `TRUSTED_PARTNER` | the above plus named tools, each one explicit | a second, per-capability decision by the owner |
| `FIRST_PARTY` | not used by this product | would need signer verification the bridge cannot do today |

`PAIRED` is the ceiling the SDK already enforces for chat-only peers; the bridge's three capability names
sit under it, so nothing about today's behaviour changes. What changes is that "may this peer call
`filesystem.write_text`" becomes a *record*, not a hard-coded list.

## 4. Approvals: one ledger, per call, with grants as a shortcut

The bridge's confirmation gate is the record of truth: a request has an id, a nonce, a tool, a target, an
expiry, and an answer that is signed. The SDK's grant model is kept for what it is good at - a standing
"yes" for a narrow, named operation - but a grant is **materialised as an approval** the first time it is
used, so the journal shows every irreversible act and not only the first.

The phone answers by signing `id.nonce.decision`; the dashboard answers with the admin token; both write
the same row and the same journal entry. A cookie alone still approves nothing.

## 5. Files: use the SDK's data plane, gate it once

Large payloads move through `OmniFileTransferSender`/`Receiver` under `_transfer.*` capabilities, not
through tool arguments. The bridge adds two things the SDK leaves to the host:

- the **destination policy** (where a received file may land, and never outside it);
- a **gate entry per transfer**, so "a 40 MB file arrived" is as reviewable as "a file was deleted".

`filesystem.write_text` keeps working for small text and stays behind the gate; nothing new is added to it.

## 6. Network: loopback and the tunnel, nothing else

The bridge keeps refusing to bind anything but loopback or a private address (`TryValidateBind`), and the
tunnel remains the only way a phone reaches it from outside. The SDK supports LAN and ADB listeners; those
stay off unless the owner turns them on, and turning them on is a dashboard action with a journal entry.

## What this needs before it can be built

1. The six decisions on `OMNI-O2-DECISIONS.md`, answered.
2. The SDK's trust record type to be readable from the bridge (today the bridge reads three text files).
3. A capability-to-tool map: every `desktop.*` name the phone may ask for, and the MCP tool it maps to.
4. The data plane's destination policy, which does not exist yet on either side.
