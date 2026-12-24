# Self-review, 2026-12-24 (1.10.0 and the work after it)

A pass over what was built today, looking for ways it can be made to do something the owner did not ask for.
Written down because a finding that lives only in a conversation is a finding nobody can check later.

## Found and fixed

| Finding | Why it mattered | Fix |
| --- | --- | --- |
| The inbox quota counted only files that landed, not staged bytes | A peer could open transfers it never finished and fill the disk with `.part` files while the inbox stayed empty. A quota that the attacker chooses which side of to fill is not a quota. | Staging counts against `MaxInboxBytes`, and a `.part` older than a day is swept at startup. |
| `desktop.folders` returned the allowed root instead of the folder that was asked for | A listing of `Documents/reports` would have listed `Documents`: a peer asking for one thing and being shown another. | `resolve` returns the resolved candidate; the nested case has its own test. |
| `/admin/transfers` listed approval rows as if they were files | The dashboard would have shown "a file arrived" for a request that was merely approved. | The endpoint filters on the action, not only the tool name. |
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

## Open, and not mine to decide

- **A trusted partner's capabilities are still read-only plus files.** Writing to a folder, running a
  command, or capturing the screen are all capability decisions with a much larger blast radius, and each one
  needs the owner's word, not an inference from "he asked for more capabilities".
- **No rate limit on transfer opens.** A peer that is trusted can open many transfers; each is refused when
  the quota is full, but the attempts themselves are not limited. The per-device rate limit that guards `/m`
  does not cover the transport.
- **The sidecar has no way to revoke a peer's session.** Removing a pin stops the next connection; it does not
  close a session that is already open. Worth deciding whether that matters for the transport the way it did
  for the phone page.
