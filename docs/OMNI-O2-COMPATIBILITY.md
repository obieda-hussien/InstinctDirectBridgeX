# O2 - the three codebases, side by side

What the bridge, the OmniLink SDK and OmniDev each do today, where they agree, where they disagree, and
what is missing before a merge makes sense. Every row is read from the code or the document it cites, not
from memory.

- **Bridge** - this repository, `omni-sidecar/` (the desktop peer) plus `src/Bridge.Mcp` (the host).
- **SDK** - [OmniLinkSDK](https://github.com/obieda-hussien/OmniLinkSDK), `omni-link-transport` (JVM) and
  `omni-link-sdk` (Android), the `v3.0.0` artifacts the sidecar depends on.
- **OmniDev** - [OmniDev-Workspace](https://github.com/obieda-hussien/OmniDev-Workspace), the Android app
  that would be the phone half.

## 1. Protocol

| Thing | Bridge | SDK | OmniDev | Verdict |
| --- | --- | --- | --- | --- |
| Transport | TCP, `OmniTcpServer` from the SDK, bind refused unless loopback or private (`OmniSidecar.cs:301`) | TCP, symmetrical after handshake, either side may listen (`DESKTOP_TRANSPORT.md:11-37`) | client only; "Workspace runs no server" (`DesktopLinkPolicy.kt:23`) | **overlap** |
| Session | ECDH P-256 handshake + AES-GCM frames with sequence numbers (SDK) | same, plus replay/reorder termination (`DESKTOP_TRANSPORT.md:74-90`) | same, inherited | **overlap** |
| Message shape | capability + text + correlation id (`Sidecar.kt:59-78`) | `TransportMessage`, types REQUEST/RESPONSE/EVENT/STREAM (`DESKTOP_TRANSPORT.md:23-31`) | one request, one response, correlated | **overlap** |
| Capability names | `desktop.status`, `desktop.tools`, `desktop.ping` in; `desktop.notify` out (`Sidecar.kt:114-137`) | free-form names with exact/`*`/prefix patterns (`DESKTOP_TRANSPORT.md:99-107`) | explicit CSV, wildcards rejected (`DesktopLinkPolicy.kt:52-59`) | **conflict (small)**: the SDK allows `*`, OmniDev refuses it, the bridge uses a fixed set. The strictest rule wins, so this is a documentation problem, not a code one |
| Framing limits | SDK default frame ceiling; sidecar answers text only | 4 MiB default frame | 128 KiB encrypted frame, 64 KiB request, 16k chars response (`DesktopLinkPolicy.kt:12-16`) | **gap**: the bridge never states its own ceiling, so the phone's limit is the only one that exists |
| Versioning | `OmniTransportConstants.PROTOCOL_VERSION` reported in the hello (`Sidecar.kt:88`) | protocol vs SDK version are separate (`LINK_PROTOCOL.md:17-39`) | reads the hello, ignores the number | **gap**: no version negotiation, only a report |

## 2. Identity

| Thing | Bridge | SDK | OmniDev | Verdict |
| --- | --- | --- | --- | --- |
| Long-lived key | P-256 via `JvmEcSigningIdentity` | `JvmEcSigningIdentity` on JVM, `AndroidKeystoreSigningIdentity` on Android (`DESKTOP_TRANSPORT.md:171-194`) | AndroidKeyStore, never exported | **overlap** |
| Key at rest | DPAPI, `omni/identity.dpapi`, sidecar holds it in memory only (`OmniIdentityVault.cs:19-140`) | `EncryptedJvmIdentityStore`: PBKDF2-HMAC-SHA256 + AES-256-GCM, best-effort file mode (`DESKTOP_TRANSPORT.md:182-193`) | AndroidKeyStore | **conflict (duplicate)**: two protected stores for the same key class. DPAPI is stronger on Windows (no passphrase to derive from); the SDK store is portable. One of them has to own the file |
| Key transfer between processes | stdin line at sidecar start (`OmniSidecar.cs:218-235`) | not in the SDK's scope | n/a | **bridge-only** |
| Peer identity | SHA-256 fingerprint of the transport key | same | same, typed by the owner or read out of band (`DesktopLinkPolicy.kt:43-47`) | **overlap** |
| Platform signer claims | not used | signed APK signer metadata in the handshake, explicitly **not** proof (`DESKTOP_TRANSPORT.md:51-57`) | not sent | **gap**: the bridge neither sends nor checks it, so a future `FIRST_PARTY` mapping has nothing to check against |

## 3. Pairing and consent

| Thing | Bridge | SDK | OmniDev | Verdict |
| --- | --- | --- | --- | --- |
| Unknown peer | refused, recorded in `pending-peers.txt`, approved in the dashboard (`Sidecar.kt:36-60`, `OmniPeerStore.cs:69-99`) | `StrictPeerAdmission` rejects by default; a consumer supplies `PeerAdmissionHandler` (`DESKTOP_TRANSPORT.md:154-170`) | refuses unless the fingerprint was typed by the owner | **overlap in spirit, conflict in mechanism** |
| The code | 8-character one-time code for the *phone page*, minted by the dashboard (`MobilePage.cs`, `MobilePairingCodeStore`) | six-digit `pairingCode` derived from both fingerprints, present in `PeerCandidate` (`TransportCrypto.kt:51`, `TransportProtocol.kt:127`) | does not compute or check it | **conflict**: two unrelated codes with the same name. The SDK's code proves both ends see the same key pair; the bridge's code authorises a browser session. They must not be conflated |
| What the owner sees | full fingerprint in the dashboard, one answer per key | "show it on both endpoints or verify the full fingerprint out of band" (`DESKTOP_TRANSPORT.md:167-170`) | fingerprint typed on the phone | **overlap**, the dashboard is the stronger surface |
| Trust tier | none: a pin is a pin, capabilities are fixed in code | five levels, `PAIRED` capped at chat/search/summarize/translate/extract (`PeerTrust.kt:67-77`) | n/a | **gap**: the bridge has no tier concept, so `chatSandbox`'s ceiling never applies to it |
| Revocation | `rejected-fingerprints.txt`; no way to remove a pin from the UI | a trust record can be replaced; no UI | n/a | **gap** on both sides |

## 4. Approvals

| Thing | Bridge | SDK | OmniDev | Verdict |
| --- | --- | --- | --- | --- |
| Gate | `ConfirmationGate`: a call that needs consent is held, given an id and a nonce, and answered by signature (`ConfirmationGate.cs`) | `CapabilityConsentCoordinator` + `AuthorizedExternalAppExecutor`: exact operation and package, consent, then a scoped grant (`AUTHORIZED_EXTERNAL_EXECUTION.md`) | `desktop_link` shows a confirmation sheet before a destructive payload (`DesktopLinkPolicy.kt:30-32`) | **overlap**: all three have a human decision before an irreversible act |
| What is approved | one call, by id and nonce, from the dashboard or a signed phone answer (`MobilePage.cs:401`) | an operation + provider package + a grant that is consumed (`AUTHORIZED_EXTERNAL_EXECUTION.md:7-20`) | one request payload, reviewed in the sheet | **conflict**: per-call vs per-grant. A grant that is consumed is not the same object as a pending call |
| Record | `audit_event` row + `confirmation_request` table (`Migrations.cs`, `ConfirmationGate.cs`) | host-owned; the SDK says "the host still owns the audit" | app-side only | **gap**: the SDK explicitly leaves audit to the host, and OmniDev has no host ledger to write to |
| Expiry | nonce expires, request refused after (`ConfirmationGate`) | grant expiry in the record | timeout on the sheet | **overlap** |
| Phone answer | ECDSA P-256 over `id.nonce.decision`, cookie alone cannot approve (`MobileApproval.cs`) | not specified by the SDK | not implemented | **bridge-only**: this is the piece O2 gap 1 builds on |

## 5. File transfer

| Thing | Bridge | SDK | OmniDev | Verdict |
| --- | --- | --- | --- | --- |
| Mechanism | none: files move as tool arguments (`filesystem.write_text`) through the gate | `OmniFileTransferSender`/`Receiver`: bounded chunks, per-chunk and whole-file SHA-256, `.part` files, resume, size enforcement, path sanitisation, `_transfer.*` capabilities (`V2_ARCHITECTURE.md:40-61`, `ResumableFileTransfer.kt`) | none | **gap**: the bridge is missing the SDK's whole data plane |
| Big payloads | 1 MB cap on `/tools/call`, MCP server limit on `/mcp` (`SECURITY-ENDPOINTS.md`) | designed for images, video, archives, logs | 64 KiB request | **conflict**: three different ceilings and no shared notion of "too big" |
| Path safety | tool-level policy + the gate | receiver sanitises paths | n/a | **overlap** |

## What the matrix says

1. The **wire protocol is already shared** - the sidecar is built on the SDK, and OmniDev speaks the same
   handshake. Nothing in O2 needs a new transport.
2. The **identity layer is duplicated**: the bridge keeps its own key store (DPAPI) beside the SDK's
   `EncryptedJvmIdentityStore`. Two answers to "where is the key" is the kind of thing that is fine until
   one of them is stale.
3. **Pairing has two vocabularies for one word**: the SDK's derived six-digit code and the bridge's
   one-time page code. The owner's document asks for explicit consent, and the bridge's dashboard approval
   is the consent; the SDK's code is a *verification* that both ends hold the same keys. O2 should keep
   both and stop calling them the same thing.
4. **Approvals disagree on the unit**: per-call (bridge) vs per-grant (SDK). A merged product needs one
   ledger, and the per-call one is the one with an audit trail today.
5. **File transfer does not exist in the bridge** while the SDK ships a complete, resumable, hashing data
   plane. That is the largest single gap, and it is the one most likely to be needed next (logs, artefacts,
   screenshots).
6. **Trust tiers are unused by the bridge.** The SDK's `chatSandbox` ceiling is exactly the "a paired peer
   is not a trusted peer" rule the owner's document asks for, and the bridge currently reimplements a
   weaker version by hard-coding three capability names.
