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

## What is not built yet

- **The sidecar does not answer the transfer capabilities.** The policy exists; the Kotlin side that would
  call it is the next piece, and it is the larger one.
- **No journal row per transfer.** `FileInbox.JournalDetail` produces the line (peer, file, bytes, path); the
  gate entry that writes it is not wired.
- **No tier binding.** When the capability is advertised it must be `trusted_partner` only, and each peer's
  transfer permission must be a named entry in `Capabilities.forTier` like every other capability - never
  something that appears because a tier exists.
- **No dashboard surface.** "A 40 MB file arrived" has to be visible where the owner looks, next to the
  confirmation gate's rows.

Until those exist the capability is not advertised at all, which is the same posture as discovery: absent,
not merely disabled.

## Discovery, for the record

There is no mDNS responder in either codebase. `BRIDGE_OMNI_ANNOUNCE` appears in the design document
(`docs/OMNI-DISCOVERY.md`) and nowhere in the source, and nothing binds a multicast listener: the only
multicast address in the product is `239.255.255.250` in `NetworkEngine`, which is an outbound SSDP query the
network tools make, not the bridge announcing itself. So the machine announces nothing to its LAN, and
turning discovery on later will be a new listener and a decision - not a flag being flipped.
