# Files arriving: the destination policy

Decision 5 of the O2 set said the bridge would take the SDK's file transfer, and that nothing would be
built before a destination policy existed. This is that policy, as built in `FileInbox`
(`src/Bridge.Core/Security/FileInbox.cs`). It is the receive side only: the transport already does the rest.

## What the transport already does, and what it does not

The SDK (`omni-link-transport`) speaks four capabilities for a transfer - `_transfer.open`, `_transfer.chunk`,
`_transfer.commit`, `_transfer.cancel` - carrying a `TransferManifest` (id, file name, MIME type, total bytes,
whole-file SHA-256, chunk size). It sends bounded chunks, hashes every chunk, resumes a `.part` file, enforces
a size limit and sanitises paths on its own side.

What it cannot decide is **where a file may land on this machine**, and that is the only part that can
overwrite something the owner cares about. So the bridge owns the destination and nothing else.

## The rules, and why each one exists

| Rule | Why |
| --- | --- |
| One directory: `%LOCALAPPDATA%\InstinctBridgeX\inbox\` | A receiver that can write anywhere is a receiver that can write over anything. One folder the owner can open, empty or delete. |
| A name with a separator, drive letter, `..`, control character or device name (`CON`, `LPT1`, ...) is **refused**, not cleaned up | A name that had to be repaired was a name that was trying something. Repairing it hides the attempt. |
| Executable shapes are refused by extension (`.exe`, `.dll`, `.msi`, `.bat`, `.ps1`, `.js`, `.vbs`, `.lnk`, `.reg`, ...) | The inbox is a folder the owner opens. A double click on the wrong thing is the whole risk, and it costs nothing to refuse the shape. |
| Nothing is ever overwritten: a second `report.pdf` becomes `report (2).pdf` | An incoming file must not be able to destroy an earlier one, whatever the peer says its name is. |
| The size limit is checked against the manifest **before** a byte is written, and against the bytes received as they arrive | A manifest is a claim from the peer. |
| Bytes land in `.staging/<transferId>.part`; only a commit whose SHA-256 matches moves it into the inbox | A transfer that stops half way leaves a `.part`, never a truncated file with a real name. |
| A chunk whose hash does not match, or that arrives at the wrong offset, writes nothing and reports the offset the receiver is actually at | A corrupted chunk costs one retry, not the file, and a refused chunk costs one round trip, not a second open. |
| A commit whose bytes do not match the announced hash deletes the staging file | Resuming a file that is already wrong is resuming a wrong file. |
| Defaults: 512 MB per file, 8 GB inbox, 4 MB per chunk | A phone's video fits. A disk image does not. Refusing at the door is kinder than a full disk. |

All of it is enforced inside `FileInbox`, not by its callers: `Open`, `Chunk`, `Commit` and `Cancel` are the
only ways in, and `NameRefusal` is pure so every refusal is pinned by a test.

## Who may send one: the door

`TransferAdmission` (`src/Bridge.Core/Security/TransferAdmission.cs`) is the door in front of the inbox, and it
is where the owner's standing rule - no new write path from a phone without a confirmation gate and an audit
trail - is enforced:

| Check | Result |
| --- | --- |
| Peer tier is `trusted_partner` | A `paired` peer reads; it does not send files. `tier_refused`. |
| Confirmations are switched on | Off is a preference about being interrupted, not consent to a write path: `confirmations_off`. |
| The name passes the inbox's rules | A name that would be refused is refused before the owner is asked about it. |
| The owner approved **this** transfer | The request is keyed by a fingerprint of transfer id, name, size and hash, so approving `report.pdf` cannot be spent on a different file with the same name. `approval_required` carries the request id. |

Approval is per transfer, per the owner's decision on 2026-12-24: every file is a tap. A named grant for a
folder is possible later under decision 3 and would still write a journal row per use.

## The frame protocol between the sidecar and the host

The sidecar owns the transport; the host owns the policy, the gate and the journal. `OmniTransferBridge` is
the host's side of that boundary: one JSON frame in, one out, no state of its own.

```json
{"kind":"transfer","op":"open","transferId":"...","fileName":"report.pdf","totalBytes":123,
 "sha256":"...","peerId":"phone-1","tier":"trusted_partner"}
{"kind":"transfer","op":"chunk","transferId":"...","offset":0,"chunkPath":"<staging>/chunk-1.bin","chunkSha256":"..."}
{"kind":"transfer","op":"commit","transferId":"...","fileName":"report.pdf","totalBytes":123,"sha256":"..."}
{"kind":"transfer","op":"cancel","transferId":"..."}
```

Every reply is `{"ok":bool,"code":"...","message":"...","nextOffset":n,"path":"..."}`.

Chunk bytes are handed over as a file in the staging directory, not as base64 in the frame: a 4 MB chunk would
become a 5.6 MB line held twice in memory, and the host checks the resolved path is inside staging before it
reads a byte. A malformed frame, an unknown operation, a chunk path outside staging and a commit with no
transfer all come back as a refusal - a peer cannot take the host down with a line.

## What is not built yet

- **The sidecar does not answer the transfer capabilities.** The policy, the door and the frame protocol exist;
  the Kotlin side that would send these frames - and the host loop that reads them off the pipe - is the next
  piece, and it is the larger one.
- **No journal row per transfer.** `TransferAdmission.Journal` produces the line (tool, target, peer, file,
  bytes, path); the call that writes it is not wired to the gate yet.
- **No tier binding in the sidecar.** `TransferAdmission` enforces `trusted_partner`, but the capability is
  still not in `Capabilities.forTier`, so nothing advertises it yet.
- **The dashboard surface exists, unverified visually.** `/admin/transfers` reads arrivals back out of the
  journal and the dashboard shows them in the card where the owner answers requests: the name it landed
  under, the size, the device, and when. It has not been seen with a real arrival yet - the probe can only
  capture the empty state until a transfer has actually run.

Until those exist the capability is not advertised at all, which is the same posture as discovery: absent,
not merely disabled.

## Discovery, for the record

There is no mDNS responder in either codebase. `BRIDGE_OMNI_ANNOUNCE` appears in the design document
(`docs/OMNI-DISCOVERY.md`) and nowhere in the source, and nothing binds a multicast listener: the only
multicast address in the product is `239.255.255.250` in `NetworkEngine`, which is an outbound SSDP query the
network tools make, not the bridge announcing itself. So the machine announces nothing to its LAN, and
turning discovery on later will be a new listener and a decision - not a flag being flipped.
