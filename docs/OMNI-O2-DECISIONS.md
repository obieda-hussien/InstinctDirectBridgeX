# O2 - the six decisions, on one page

**Decided 2026-12-23.** The owner delegated these to the bridge, so each one below is now a decision, not a
recommendation: the line at the top of each section is what will be built, and the reason and the cost stay
so the choice can be argued with later. What has actually shipped of them is noted under each.

## 1. Which identity store owns the desktop key?

**Decided: DPAPI on Windows, the SDK's `EncryptedJvmIdentityStore` elsewhere, chosen at startup and reported
in `/admin/status`. Never both.**

*Shipped:* the DPAPI half (1.5.0), and now the portable half: off Windows the sidecar keeps the key in the
SDK's `EncryptedJvmIdentityStore`, with the path passed as an argument and the passphrase arriving in
`BRIDGE_OMNI_IDENTITY_PASSPHRASE` (never a command line, which every process on the machine can read).
No passphrase means no store and an ephemeral key, reported as `ephemeral` in `/admin/status` - a lock with
the key taped to it is worse than saying the key is not being kept. `identityStore` in `/admin/status` says
which of the three is in use, so the two stores can never both be on.

Why: DPAPI binds the key to the Windows account with no passphrase to derive from, which is the strongest
thing available on the platform the product ships on. The SDK's store needs a passphrase or a derived
secret that the bridge would then have to keep somewhere, which moves the problem rather than solving it.
Keeping both would mean two files that can disagree.

Cost: one more branch in the host, one status field, and a migration for anyone who ran a non-Windows build
before 1.5.0 (nobody has). Roughly half a day, already half done.

## 2. Is pairing one step or two?

**Decided: two. Verification (the SDK's derived six-digit code) is checked on both ends; consent (approving
that fingerprint) happens only in the dashboard.**

*Shipped:* both halves. Consent since 1.5.0; the derived code since 1.9.0 - the sidecar records it with the
pending peer and the dashboard shows it beside the key to compare with the phone.

Why: the owner's document says a device must not be able to impersonate another, and a code derived from
both fingerprints is what makes "the phone and the PC are looking at the same two keys" checkable. But a
code is not consent - whoever reads it can approve. Keeping them separate is what makes the phrase "explicit
owner consent" mean something.

Cost: one field in the handshake to surface, one line in the dashboard, one in the phone's sheet. Small -
but it changes the wording of the pairing UI, which is why it is a decision and not a patch.

## 3. Per-call approval, or standing grants?

**Decided: per-call is the record of truth; a standing grant is allowed only as a named, narrow, expiring
permission that still writes a journal row every time it is used.**

*Shipped:* per-call, with a server-side list of what a phone may never answer (1.6.0), and now grants
(`GrantStore`, 1.9.x on `main`): per-call stays the default, and a grant names one tool and one target, ends
within four hours, and writes a journal row on every use. A grant never covers a delete, a command, or a write
with no named target.

Why: per-call is what the bridge has and it is what an audit needs - every irreversible act, one row. The
SDK's grant ledger is genuinely useful for "let this peer read status for an hour", and refusing it outright
would mean the owner taps the same button fifty times. Writing a row per use keeps the audit complete while
keeping the taps low.

Cost: a grant table, an expiry sweep, and a rule that a grant can never cover a delete or a write outside a
named directory. A few days.

## 4. Do we adopt the SDK's trust tiers?

**Decided: yes, and mapped to capability sets rather than to trust in the abstract: `PAIRED` = the three
read-only `desktop.*` names the sidecar already answers; `TRUSTED_PARTNER` = named extra tools, each approved
on its own; `FIRST_PARTY` unused.**

*Shipped:* the advertisement half (1.8.0) and the tier half (1.9.0): a pin carries `paired` or
`trusted_partner`, and `Capabilities.forTier` decides what that peer may ask for. Moving the pins into the
SDK's trust records is open.

Why: the SDK already enforces a ceiling for paired peers, and the bridge reimplements a weaker version by
hard-coding names. Adopting the tiers makes "a paired peer is not a trusted peer" a property of the SDK
instead of a comment in the sidecar.

Cost: the trust record moves from three text files to the SDK's store, which means a migration and a way for
the bridge to read it. One to two days.

## 5. Do we take the SDK's file transfer?

**Decided: yes, and not before the destination policy exists.** *Shipped:* the destination policy
(`FileInbox`, 1.9.x on `main`, `docs/OMNI-FILE-TRANSFER.md`) - one inbox directory, names refused rather than
repaired, executable shapes refused, nothing overwritten, staging `.part` files, whole-file hash checked
before a file lands. The sidecar does not answer the transfer capabilities yet, and the capability is not
advertised until it does.

Why: the SDK ships bounded chunks, per-chunk and whole-file SHA-256, resumable `.part` files, size
enforcement and path sanitisation. Writing that again would be the worst kind of duplication. But a receiver
that writes files needs to know where it may write, and today nothing in either codebase says. "A 40 MB file
arrived" also has to be reviewable, so the gate needs a transfer entry.

Cost: the data plane is the big one - a week of integration, plus the destination policy (a day) and the
gate entry (half a day). It is the largest item in O2 and the one most likely to be wanted first.

## 6. Does the bridge ever listen beyond loopback?

**Decided: no by default; a LAN listener is an explicit dashboard action with its own journal entry and a
visible state, and the tunnel stays the normal way in.** The same rule now applies to discovery: announcing
the machine on the LAN is off unless the owner turns it on.

Why: a LAN listener is a new inbound port on the owner's machine. The SDK supports it, the bridge's
`TryValidateBind` already refuses anything that is not loopback or private, and the owner's document treats
a listening socket as a decision, not a default. Making it visible and journalled keeps it a decision.

Cost: a switch, a state field, an audit row, and the "what is exposed" line in the dashboard. Half a day.

## 7. Does a partner get to write, run, or look at the screen?

**Decided by the owner (2026-12-25): no writes, no command execution, no file control. A screenshot is allowed,
one approval per capture, and nothing else.** *Shipped in 1.11.0:* `desktop.screenshot` in the trusted-partner
set only, gated by the confirmation gate every time, saved under `%LOCALAPPDATA%\InstinctDirectBridgeX\screenshots`,
journalled, and refused cleanly on a host with no desktop. See `docs/OMNI-SCREEN-AND-SESSIONS.md`.

Why: a screenshot is the smallest capability that still answers "what is he looking at", and it is bounded -
it produces one file, on his disk, that he can see. A write, a command, or a file handle is a different kind of
thing: it changes his machine.

## 8. How does the owner stop a partner that is already connected?

**Decided by the owner (2026-12-25): a button that ends the live session, separate from removing the pin.**
*Shipped in 1.11.0:* **PAIRED DEVICES** on the dashboard, one **Close session** per key, a control frame to the
sidecar, a journal row per close, and the pin left in place.

Why separate: removing a pin is "never again" and is the wrong tool for "not now" - it loses the approval he
will want back, and it does not stop a session that is already open.

---

## Order I would build them in

1. **6** (a switch and a journal entry; it unblocks testing on a real phone without the tunnel).
2. **2** (pairing verification, because it is the smallest change that makes the consent story true).
3. **4** (trust tiers, which turns the capability list into data).
4. **3** (grants, which only matter once tiers exist).
5. **1** (the identity store, which is a tidy-up once the tiers live in the SDK's records).
6. **5** (file transfer, which needs all of the above to be safe).
