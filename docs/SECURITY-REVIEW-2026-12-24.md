# Self-review, 2026-12-24 (1.10.0 and the work after it)

A pass over what was built today, looking for ways it can be made to do something the owner did not ask for.
Written down because a finding that lives only in a conversation is a finding nobody can check later.

## Found and fixed

| Finding | Why it mattered | Fix |
| --- | --- | --- |
| The inbox quota counted only files that landed, not staged bytes | A peer could open transfers it never finished and fill the disk with `.part` files while the inbox stayed empty. A quota that the attacker chooses which side of to fill is not a quota. | Staging counts against `MaxInboxBytes`, and a `.part` older than a day is swept at startup. |
| `desktop.folders` returned the allowed root instead of the folder that was asked for | A listing of `Documents/reports` would have listed `Documents`: a peer asking for one thing and being shown another. | `resolve` returns the resolved candidate; the nested case has its own test. |
| `/admin/transfers` listed approval rows as if they were files | The dashboard would have shown "a file arrived" for a request that was merely approved. | The endpoint filters on the action, not only the tool name. |
| A trusted peer could open transfers as fast as it liked | The quota bounded what landed, not how often it was asked. | Ten opens a minute per peer; beyond that the answer is `too_many_transfers`. |
| A file transfer's approval was keyed by a transfer id that a retry changed | An approval the owner gave could never be spent, and a transfer would wait for sixty seconds with its answer already in the pipe. | The approval is keyed by transfer id, name, size and hash; the sender can name the transfer id so a retry is the same transfer. |

## Accepted, with the reason

- **`desktop.info` answers without a tap.** It reports platform, architecture, java version, machine name and
  user name - the same class of fact as `desktop.status`, which a paired peer already gets. It is not a
  listing of anything the owner owns.
- **A folder listing is approved per request.** The approval is bound to the resolved path, so approving a
  listing of `Documents` does not approve `Documents/taxes`.
- **A grant may cover `omni.file.receive` for a named file.** That is a deliberate hole in "every file is a
  tap": the owner can say "let `report.pdf` land without asking". It is bounded by the same rules as every
  other grant - four hours, a journal row per use - and it is a decision he makes by hand.
- **The sender's key in the end-to-end test is written in plain text.** It is a test peer's key in a
  temporary directory, made fresh for the test; the product's own key is DPAPI or the SDK's encrypted store.

## Decided since (2026-12-25), and what changed

Both of the items below were the owner's to decide. He decided both, and 1.11.0 implements them.

- **A screenshot is allowed, one approval per capture.** `desktop.screenshot` sits in the trusted-partner set
  and nowhere else. Every ask goes through the confirmation gate (`omni.screen.capture`, target `the screen`);
  an unapproved ask captures nothing and writes nothing. The picture is saved on the owner's disk and the peer
  is told where it is, never handed the pixels. No standing grant can cover it - the grant shape has no entry
  for it. A host with no desktop answers `no_screen`.
- **A live session can be ended without unpairing.** The dashboard writes a control frame to the sidecar, which
  closes the matching session; the pin stays. Each close is a journal row.

Still refused, and still the owner's call to change: no write capability for a partner, no command execution,
no file control. Those are not "not implemented yet"; they are not in any tier's set, so the transport refuses
them before any code runs.

## Open, and not mine to decide

- **Nothing open here.** The three capability questions this section used to hold (writes, command execution,
  screenshot) were answered on 2026-12-25, and the session-revocation gap is closed. A future capability still
  needs his word rather than an inference from "he asked for more".
