---
status: future-directive
activated: false
captured: 2026-12-22T01:23:00+02:00
source: Telegram chat with the Instinct bot, 22 Dec 2026, 01:22-01:23 EET
author: Abdulrahman Hussein
related: docs/MOBILE-COMMAND-CENTER-READINESS.md
note: >
  A future product directive for a mobile command center over this bridge. Section 0 of the
  directive itself gates it: no implementation starts until this bridge is completed, reviewed,
  released and its acceptance criteria are met. The text below the front matter is the author's,
  captured verbatim and unedited. This file records the directive; it does not activate it.
---

# Instinct Mobile Command Center — product directive

**Source:** عبدالرحمن حسين (عبّودي) in the Instinct Telegram chat, 22 Dec 2026, 01:22-01:23 EET.
**Captured:** verbatim from his messages, in order, with no edits.
**Status:** FUTURE PROJECT - not activated. Section 0 of the directive itself gates it behind the
Instinct Direct Bridge X project being completed, reviewed, released and its acceptance criteria met.

Related: `InstinctDirectBridgeX` (the Windows bridge and MCP server this builds on).

---

ADVANCED PRODUCT DIRECTIVE

INSTINCT MOBILE COMMAND CENTER

Secure Mobile Companion, Remote Agent Control, Live Monitoring & Human Takeover

---

0. EXECUTION TIMING — CRITICAL

This is a FUTURE PROJECT DIRECTIVE.

Do NOT begin implementation until the existing Instinct Direct Bridge X project has been completed, reviewed, released, and its current acceptance criteria have been satisfied.

The existing Windows application and bridge are the foundation of this project. Do not destabilize, replace, or interrupt their current development.

When this directive is activated:

1. Inspect the latest repository state, release, architecture, APIs, security model, and test evidence.
2. Verify the actual implementation instead of relying on previous progress reports.
3. Produce a technical discovery report and architecture proposal.
4. Identify missing capabilities and compatibility requirements.
5. Establish a phased implementation plan with measurable acceptance criteria.
6. Begin implementation only after the architecture and critical design decisions are documented.

The goal is to build a complete, production-quality mobile command center for Instinct.

Do not treat this as a prototype, demo, mockup, or disposable companion application.

---

1. PRODUCT VISION

Build a complete mobile application that allows an authenticated user to interact with, monitor, supervise, and control their Instinct AI agent running on a Windows computer.

The mobile application must allow the user to:

- Sign in securely.
- Pair a mobile device with a Windows computer.
- Connect using a secure QR-based pairing flow.
- View registered computers and their connection status.
- Send natural-language instructions to Instinct.
- Create, inspect, monitor, pause, resume, and cancel tasks.
- Follow task progress in real time.
- Receive notifications about important events.
- Review and approve sensitive operations.
- Take manual control of the computer.
- View the computer's desktop remotely.
- Interact with the computer using touch, mouse, keyboard, and supported gestures.
- Browse and transfer authorized files.
- Manage running applications and processes.
- Inspect execution history, errors, and audit records.
- Disconnect, revoke, or terminate sessions.
- Recover task visibility after losing connectivity.
- Switch between multiple registered computers.

The application must feel like a complete command center for a real autonomous desktop agent.

It must not become a second agent runtime or duplicate the existing Windows execution engine.

The Windows computer remains the execution authority.

The mobile application is the remote control, monitoring, and supervision interface.

---

2. NON-NEGOTIABLE ARCHITECTURAL PRINCIPLES

2.1 Preserve the existing Windows system

Before making changes, inspect the current Instinct Direct Bridge X implementation.

Preserve and reuse existing functionality wherever appropriate:

- MCP server and transport.
- OAuth 2.1 / PKCE authentication infrastructure.
- Device identity and authorization mechanisms.
- Persistent task IDs.
- SQLite task persistence.
- Checkpoint and recovery mechanisms.
- Idempotency.
- Execution leases.
- UNKNOWN side-effect state handling.
- Audit logging.
- Permission enforcement.
- UAC helper.
- HMAC-based IPC authentication.
- Windows shell and process tools.
- Filesystem operations.
- Desktop automation.
- Network diagnostics.
- Existing security boundaries.

Do not create duplicate implementations of functionality already available.

Do not replace a working component merely to use a different framework.

Any required modifications to the Windows application must be backward-compatible unless a migration is explicitly designed, tested, and documented.

2.2 Separation of responsibilities

The system must have clear boundaries:

A. Windows Agent Runtime

- Executes tasks.
- Controls applications.
- Performs filesystem operations.
- Executes shell commands.
- Maintains persistent task state.
- Enforces local security policies.
- Handles privileged operations through the existing UAC architecture.

B. Windows Mobile Gateway

- Exposes a narrowly scoped, authenticated mobile-facing API.
- Manages mobile sessions.
- Streams task events.
- Handles mobile pairing.
- Applies authorization policies.
- Routes requests to the existing runtime.
- Does not bypass existing permission checks.

C. Mobile Application

- Displays state.
- Sends authorized instructions.
- Manages pairing and sessions.
- Handles approvals.
- Receives events and notifications.
- Provides human takeover interfaces.

D. Optional Coordination Services

- Used only when a specific feature genuinely requires them.
- Must not become mandatory for local-network or direct-connect functionality.
- Must never become an undisclosed dependency.

2.3 Direct-first networking

Preserve the Direct Bridge philosophy.

Preferred connection order:

1. Direct local-network connection.
2. Direct authenticated internet connection when network topology allows it.
3. An explicitly configured secure VPN/overlay network, if the user chooses.
4. Optional relay fallback only if separately designed, explicitly enabled, and transparently disclosed.

Never silently introduce:

- Mandatory VPS infrastructure.
- Third-party remote desktop services.
- Publicly exposed unauthenticated endpoints.
- Automatic router configuration.
- Automatic UPnP port forwarding.
- Unnecessary cloud execution infrastructure.

IMPORTANT NETWORK LIMITATION:

Direct connectivity cannot be guaranteed across every NAT topology.

CGNAT, symmetric NAT, restrictive firewalls, and network isolation can prevent direct inbound connections.

Do not claim that direct remote access works universally.

Detect and report:

- Local connectivity.
- Public reachability.
- NAT classification where possible.
- CGNAT indicators.
- Double NAT.
- Firewall restrictions.
- Failed direct connection attempts.

Clearly distinguish:

- Connected.
- Locally reachable.
- Potentially reachable.
- Externally verified reachable.
- Unreachable.
- Unknown.

Never confuse a successful local test with proof of external reachability.

---

3. MOBILE PLATFORM STRATEGY

3.1 Initial target

Start with Android.

Recommended stack:

- Kotlin.
- Jetpack Compose.
- Material 3.
- Coroutines and Flow.
- ViewModel.
- Repository pattern.
- Room for appropriate local state.
- DataStore for non-secret settings.
- Android Keystore for cryptographic key protection.
- CameraX or an appropriate camera integration for QR scanning.
- ML Kit Barcode Scanning where justified.
- WorkManager for deferrable background synchronization.
- Foreground Services only for genuinely user-visible ongoing activities that meet Android requirements.

Support Android 11 / API 30 as the minimum initial compatibility target unless repository inspection reveals a compelling reason to change it.

The application must be tested on a physical Android 11 device, including a low-memory device.

Do not assume that emulator success proves real-device compatibility.

3.2 Future iOS compatibility

Do not block the Android release by implementing iOS simultaneously.

However, keep domain models, protocol definitions, API contracts, and backend-independent business logic sufficiently separated to allow a future iOS client.

Do not force a premature cross-platform framework decision.

Provide a future iOS feasibility assessment covering:

- Authentication.
- Device pairing.
- Notifications.
- Background execution.
- Remote desktop interaction.
- Secure storage.
- App integrity.
- Platform-specific restrictions.

---

4. ACCOUNT, AUTHENTICATION AND DEVICE PAIRING

Implement two complementary entry paths.

4.1 Account sign-in

The application must support a secure account-based identity system.

Requirements:

- OAuth 2.1-compatible authorization.
- PKCE.
- Short-lived access tokens.
- Refresh token rotation where supported.
- Token revocation.
- Session expiration.
- Secure logout.
- Multi-device account management.
- Optional biometric re-authentication.
- Optional MFA.
- No passwords stored in plaintext.
- No permanent secrets embedded in the APK.
- No shared universal pairing secret.

The account identity and the individual computer identity must remain separate.

A logged-in account must not automatically grant access to every computer.

Each computer must have an explicit trust relationship.

4.2 QR-based computer pairing

Build a complete QR pairing flow.

Windows Dashboard:

1. User opens Pair Mobile Device.
2. Windows generates a short-lived pairing challenge.
3. Dashboard displays a QR code.
4. QR contains only the necessary temporary pairing information.
5. The challenge expires automatically.
6. User can cancel or regenerate it.

Android:

1. User selects Scan Computer QR.
2. Camera opens.
3. Application scans the code.
4. Application validates its structure and expiration.
5. Application establishes a secure pairing request.
6. The computer displays the identity of the requesting device.
7. User explicitly approves the request on the computer.
8. Both devices complete cryptographic identity verification.
9. A device-specific credential is established.
10. The mobile application stores the appropriate protected credential.

Security requirements:

- QR codes must never contain permanent access tokens.
- Pairing challenges must be random, short-lived, and single-use.
- Prevent replay attacks.
- Bind the pairing challenge to the intended computer.
- Protect against QR substitution.
- Display a human-verifiable computer identity.
- Require visible confirmation on the Windows side.
- Support cancellation and revocation.
- Rate-limit failed pairing attempts.
- Log pairing and revocation events.
- Do not expose privileged Windows capabilities during pairing.

Implement secure handling of camera permissions and QR input.

Never automatically open arbitrary URLs obtained from scanned codes.

4.3 Device management

Create a device management screen showing:

- Computer name.
- Device identity.
- Operating system.
- Bridge version.
- Last successful connection.
- Current connectivity state.
- Current user session.
- Active tasks.
- Trusted mobile devices.
- Pairing status.
- Revocation status.

Allow the user to:

- Rename a computer.
- Rename a mobile device.
- Revoke a mobile device.
- Terminate active sessions.
- Remove a computer from the account.
- Inspect recent access history.

---

5. MOBILE COMMAND CENTER

The home screen must provide an immediate operational overview.

Display:

- Selected computer.
- Connection status.
- Agent status.
- Bridge status.
- Current task.
- Active task count.
- Pending approvals.
- Recent activity.
- Last synchronization time.
- Network quality.
- Battery-conscious connection mode.

Possible agent states:

- Offline.
- Connecting.
- Connected.
- Idle.
- Planning.
- Executing.
- Waiting for approval.
- Paused.
- Recovering.
- Failed.
- Unknown.

Do not display a misleading healthy state when the actual state is unknown.

Provide clear separation between:

- Agent execution state.
- Network connection state.
- Mobile synchronization state.
- Desktop availability.

---

6. NATURAL-LANGUAGE COMMAND INTERFACE

Build a polished conversational command interface.

The user must be able to send instructions such as:

- Open Visual Studio.
- Inspect the latest build.
- Fix the failing test.
- Find a file in Downloads.
- Explain the current error.
- Continue the interrupted task.
- Check the computer's performance.
- Take a screenshot.
- Open a specific application.
- Review the last execution report.

Requirements:

- Text input.
- Voice input.
- Optional speech-to-text.
- Clear send and cancel controls.
- Conversation history.
- Task references.
- Tool execution visibility where appropriate.
- Attachment support where safe and justified.
- File and image attachment support.
- Command confirmation when required.
- Clear error reporting.

The application must submit instructions through the existing authorized runtime interface.

Do not implement a second independent agent planner.

Do not send raw shell commands directly from the mobile UI around the existing policy engine.

Preserve the existing distinction between:

- User intent.
- Planned action.
- Proposed tool call.
- Authorized execution.
- Verified result.

The mobile interface must never claim that an operation succeeded merely because a request was sent.

---

7. TASK MANAGEMENT AND LIVE MONITORING

This is one of the most important parts of the product.

The application must provide a complete task lifecycle interface.

For each task display:

- Persistent task ID.
- Task title.
- Original instruction.
- Current status.
- Creation time.
- Last activity.
- Current execution stage.
- Progress information when measurable.
- Latest event.
- Relevant logs.
- Errors.
- Approval requirements.
- Result summary.
- Artifacts.
- Recovery status.

Support:

- Create task.
- View task.
- Pause task when supported.
- Resume task when supported.
- Cancel task.
- Retry only when safe.
- Inspect execution history.
- Retrieve completed results.
- Recover task visibility after reconnection.

Use the existing persistent task infrastructure.

Do not invent percentage progress when the runtime does not provide meaningful progress information.

A task should be represented by truthful states such as:

- QUEUED.
- RUNNING.
- WAITING_FOR_APPROVAL.
- PAUSED.
- COMPLETED.
- FAILED.
- CANCELLED.
- RECOVERING.
- UNKNOWN.

Preserve UNKNOWN semantics for uncertain side effects.

If a connection disappears during an operation, do not automatically execute the same operation again.

The mobile app must retrieve the existing task state and reconcile events after reconnecting.

Implement event sequencing, event IDs, deduplication, and cursor-based synchronization.

The mobile client must handle:

- Duplicate events.
- Out-of-order events.
- Missed events.
- Temporary disconnects.
- Application process death.
- Device restart.
- Server restart.

The server remains the source of truth.

---

8. NOTIFICATIONS AND APPROVAL WORKFLOW

Implement user-controlled notifications for:

- Task completed.
- Task failed.
- Task requires approval.
- Agent disconnected.
- Computer unavailable.
- Recovery required.
- Security event.
- New device pairing request.
- Important system warning.

Notifications must not expose sensitive command content by default.

Allow the user to configure notification categories.

Approval notifications must open the exact pending approval record.

The approval interface must show:

- Requested operation.
- Requesting task.
- Target resource.
- Expected side effects.
- Risk category.
- Required permission.
- Expiration.
- Relevant context.
- Approve.
- Reject.

Sensitive approvals must be authenticated and bound to the exact request.

Prevent replay and stale approvals.

An approval must never be transferable to another operation.

If the request changes, its previous approval becomes invalid.

Support additional confirmation for high-risk actions.

---

9. HUMAN TAKEOVER — REMOTE DESKTOP CONTROL

Implement a complete remote desktop experience.

This feature must be designed as a distinct subsystem.

9.1 Viewing mode

Allow the user to view the Windows desktop from Android.

Requirements:

- Live screen capture.
- Efficient video encoding.
- Adaptive resolution.
- Adaptive frame rate.
- Network-aware quality.
- Rotation support.
- Full-screen mode.
- Pause and resume viewing.
- Connection quality indicators.
- Reconnection handling.

Avoid unnecessarily high CPU and memory usage on the Windows host.

Provide configurable quality levels:

- Low bandwidth.
- Balanced.
- High quality.

9.2 Interactive control mode

Support:

- Tap to click.
- Double tap.
- Long press.
- Drag.
- Scroll.
- Mouse movement.
- Right click.
- Keyboard input.
- Text entry.
- Clipboard transfer with explicit permission.
- Touch-to-mouse mapping.
- Zoom and pan.
- Keyboard shortcuts where appropriate.

Provide a visible indicator that remote control is active.

The user must be able to stop remote control immediately.

9.3 Human takeover protocol

When the user takes control:

1. Establish an authenticated control session.
2. Verify that the selected computer is correct.
3. Display current agent activity.
4. Inform the runtime that a human takeover session has started.
5. Apply the selected takeover policy.
6. Route authorized input events.
7. Record the session.
8. End the session cleanly.

Support three configurable modes:

A. View Only

- The user watches the desktop.
- The agent continues normally.

B. Collaborative

- The user can interact while the agent remains active.
- Conflicting input must be handled safely.

C. Exclusive Human Control

- The agent's conflicting desktop automation is paused.
- The human takes control.
- The agent can continue unrelated safe background work if explicitly allowed.

When human control ends:

- Reconcile desktop state.
- Inform the agent.
- Reassess pending actions.
- Never blindly replay actions that may have been affected by manual input.

Do not assume that the agent can safely continue a desktop sequence after a human has changed the UI.

9.4 Windows security boundaries

Remote desktop control must not bypass:

- UAC.
- Windows secure desktop.
- User account permissions.
- Existing permission policies.
- Existing UAC helper boundaries.

Administrative operations must remain subject to the local Windows approval mechanism.

Do not create a hidden remote UAC bypass.

Do not make the mobile device a privileged Windows administrator merely because it is paired.

---

10. FILE MANAGEMENT

Create a mobile file management interface.

Capabilities:

- Browse authorized directories.
- Navigate folders.
- Search filenames.
- View metadata.
- Download files.
- Upload files.
- Rename files when authorized.
- Delete files only with explicit permission.
- Preview supported file types.
- View transfer progress.
- Cancel transfers.
- Resume interrupted transfers safely.

Security:

- Enforce directory scope.
- Prevent path traversal.
- Validate destination paths.
- Prevent unauthorized access to protected directories.
- Use explicit confirmation for destructive operations.
- Record file operations in the audit log.

Do not expose the entire Windows filesystem by default.

---

11. APPLICATION AND PROCESS MANAGEMENT

Provide a mobile interface for:

- Listing installed applications where supported.
- Viewing running processes.
- Opening an application.
- Closing an application.
- Inspecting process metadata.
- Viewing CPU and memory usage where available.
- Inspecting application launch failures.

Potentially destructive operations must require appropriate authorization.

Never confuse process termination with safe application shutdown.

---

12. SECURITY ARCHITECTURE

Security is a core product requirement.

Use a Zero Trust approach.

Never trust a request solely because:

- It originates from a paired device.
- It comes from the same Wi-Fi network.
- It has an authenticated account.
- It was sent through an existing connection.

Every sensitive operation must be authorized independently.

12.1 Cryptographic identity

Use:

- Unique device identities.
- Device-specific key pairs.
- Secure key storage.
- Challenge-response authentication.
- Short-lived sessions.
- Secure transport.
- Replay protection.
- Token revocation.
- Key rotation.

Use Android Keystore where available.

Never invent custom cryptographic algorithms.

Use established cryptographic libraries and protocols.

12.2 Authorization model

Implement granular permission scopes.

Examples:

- agent.read
- agent.command
- task.read
- task.create
- task.cancel
- task.approve
- desktop.view
- desktop.control
- files.read
- files.upload
- files.modify
- process.read
- process.manage
- system.admin.request

Permissions must be enforced on the Windows side, not merely hidden in the Android UI.

A modified APK must not be able to bypass server-side authorization.

12.3 Risk categories

Define an operation risk model.

Examples:

LOW:

- Read task status.
- View authorized logs.
- List authorized files.

MEDIUM:

- Open an application.
- Upload a file.
- Change ordinary application settings.

HIGH:

- Delete files.
- Terminate important processes.
- Modify system configuration.
- Execute potentially destructive commands.

CRITICAL:

- Administrative system changes.
- Security configuration changes.
- Credential or identity modifications.
- Operations with irreversible consequences.

Risk classification must be based on the actual operation and context, not merely the tool name.

12.4 Security controls

Implement:

- Session expiration.
- Remote revocation.
- Rate limiting.
- Request signing where appropriate.
- Nonce and replay protection.
- Secure transport.
- Certificate validation.
- Safe token storage.
- No secrets in logs.
- No credentials in QR codes.
- No hardcoded master keys.
- Audit trail.
- Device authorization.
- Explicit consent.
- Security event reporting.

Do not expose the Windows gateway publicly by default.

Do not enable insecure fallback modes.

Do not automatically disable firewall protections.

---

13. CONNECTION AND SYNCHRONIZATION ENGINE

Design a dedicated connection manager.

Responsibilities:

- Discover available connection paths.
- Establish authenticated sessions.
- Maintain connection state.
- Detect stale connections.
- Reconnect safely.
- Synchronize missed events.
- Handle server restarts.
- Handle mobile network changes.
- Handle Wi-Fi to cellular transitions.
- Detect incompatible protocol versions.

Support:

- WebSocket or an equivalent authenticated event channel for real-time task events.
- HTTPS for ordinary API operations.
- A suitable secure real-time transport for desktop streaming.
- Versioned API contracts.

Use WebRTC only where it provides a real benefit for real-time media or interactive control.

Do not force every feature through WebRTC.

For remote desktop streaming, assess:

- WebRTC.
- Secure WebSocket-based streaming.
- Other appropriate media transport approaches.

Compare them based on:

- Latency.
- Bandwidth.
- NAT traversal.
- Security.
- Complexity.
- Windows compatibility.
- Android compatibility.
- Resource consumption.

Document the final decision.

Reconnection rules

After reconnection:

1. Reauthenticate if necessary.
2. Validate session state.
3. Retrieve current task states.
4. Fetch missing event ranges.
5. Deduplicate events.
6. Reconcile approvals.
7. Refresh desktop session state.
8. Report unresolved operations honestly.

Never automatically replay a side-effecting operation because the client did not receive its response.

---

14. USER EXPERIENCE AND DESIGN

Build a polished, premium, responsive Android interface.

Design principles:

- Professional command-center aesthetic.
- Clear information hierarchy.
- Minimal unnecessary decoration.
- Smooth but lightweight animations.
- Dark and light themes.
- Accessible typography.
- Clear status indicators.
- Useful loading states.
- Honest error messages.
- Responsive layouts.
- Touch-friendly controls.
- Good one-handed operation.

Required screens:

1. Splash / initialization.
2. Sign in.
3. Account setup.
4. Device discovery.
5. QR scanner.
6. Pairing confirmation.
7. Computer selector.
8. Home dashboard.
9. Agent conversation.
10. Task details.
11. Task history.
12. Pending approvals.
13. Live desktop.
14. Remote keyboard.
15. File browser.
16. Application manager.
17. Process monitor.
18. Notifications.
19. Device management.
20. Security and permissions.
21. Connection diagnostics.
22. Settings.
23. About / version information.

Every screen must have a real implementation.

Do not leave buttons as decorative placeholders.

Do not ship mock task data in production builds.

Do not simulate a connected computer.

Provide empty states and honest unavailable states.

---

15. PERFORMANCE REQUIREMENTS

The mobile application must be efficient.

Target devices include Android 11 devices with approximately 4 GB RAM and modest processors.

Requirements:

- Avoid unnecessary background services.
- Avoid permanent high-frequency polling.
- Use event-driven updates.
- Reduce network traffic.
- Use pagination for large histories.
- Stream large files.
- Avoid loading entire directories into memory.
- Use adaptive image and video quality.
- Release camera resources when scanning ends.
- Release desktop streaming resources when viewing ends.
- Avoid excessive wake locks.
- Avoid unnecessary CPU-intensive animations.

Measure:

- Cold startup.
- Warm startup.
- Memory use.
- CPU use.
- Battery impact.
- Network traffic.
- Reconnection time.
- Desktop streaming latency.
- Rendering performance.

Do not claim performance targets were met without measurements.

---

16. BACKEND AND API CONTRACT

Before implementation, define a versioned API contract.

Potential logical API groups:

- Authentication.
- Device registration.
- Pairing.
- Session management.
- Computer status.
- Agent status.
- Commands.
- Tasks.
- Task events.
- Approvals.
- Desktop sessions.
- Input events.
- File operations.
- Process management.
- Notifications.
- Audit events.
- Diagnostics.

Every API operation must specify:

- Request schema.
- Response schema.
- Authentication requirements.
- Permission scope.
- Failure behavior.
- Idempotency behavior.
- Timeout behavior.
- Version compatibility.

Use typed contracts.

Avoid exposing internal database structures directly to the mobile client.

Do not let the Android application depend on unstable internal implementation details.

Generate or maintain shared API schema definitions where appropriate.

Provide compatibility tests between Windows and Android versions.

---

17. TESTING AND VERIFICATION

Testing must be evidence-based.

Do not report a test as successful unless it was actually executed.

17.1 Android testing

- Unit tests.
- Repository tests.
- ViewModel tests.
- API contract tests.
- Authentication tests.
- QR parsing tests.
- Pairing tests.
- Session expiration tests.
- Permission tests.
- Event synchronization tests.
- Reconnection tests.
- Task lifecycle tests.
- Approval tests.
- File transfer tests.
- UI tests.
- Accessibility checks.
- Performance tests.

17.2 Windows testing

- Mobile Gateway tests.
- Authentication tests.
- Device revocation tests.
- Pairing tests.
- Permission enforcement tests.
- Task integration tests.
- Approval integration tests.
- Desktop control tests.
- File transfer tests.
- Process management tests.
- Recovery tests.
- UAC boundary tests.

17.3 End-to-end testing

Test the complete workflow:

1. Install Windows Bridge.
2. Start the Windows application.
3. Install Android application.
4. Sign in.
5. Pair using QR.
6. Approve pairing on Windows.
7. Verify computer identity.
8. Send a command.
9. Observe task creation.
10. Monitor task progress.
11. Receive completion notification.
12. Inspect the result.
13. Trigger a protected operation.
14. Receive an approval request.
15. Approve or reject it.
16. Start desktop viewing.
17. Take manual control.
18. Release manual control.
19. Disconnect the mobile device.
20. Reconnect.
21. Verify task and session reconciliation.
22. Revoke the mobile device.
23. Confirm that its old credentials no longer work.

Also test:

- Expired QR codes.
- Reused QR codes.
- Replayed requests.
- Revoked devices.
- Stale sessions.
- Network interruption.
- Application process death.
- Windows service/application restart.
- Simultaneous mobile sessions.
- Duplicate task submissions.
- Unknown side effects.

17.4 Real hardware requirements

Do not treat CI compilation as proof of real-world functionality.

Required evidence:

- Android emulator tests.
- Physical Android device tests.
- Windows machine tests.
- Windows Dashboard visual tests.
- Installer tests.
- Real network tests.
- LAN tests.
- External-network tests where available.
- Remote desktop interaction tests.

Maintain separate verification categories:

- Compiled.
- Unit tested.
- Integration tested.
- Windows runner verified.
- Physical Windows verified.
- Physical Android verified.
- End-to-end verified.
- Security reviewed.

Never merge these categories into a single generic PASS.

---

18. DEVELOPMENT PHASES

Implement this project in controlled phases.

Phase 0 — Discovery and architecture

- Inspect current repository.
- Inspect actual Windows architecture.
- Inspect current authentication.
- Inspect task runtime.
- Inspect networking.
- Inspect desktop capabilities.
- Identify reusable components.
- Identify required changes.
- Produce architecture diagrams.
- Produce threat model.
- Produce API contract.
- Produce data-flow diagrams.
- Produce phased delivery plan.

Deliverable: Architecture and implementation plan.

Phase 1 — Secure pairing foundation

- Account authentication.
- Mobile identity.
- QR pairing.
- Computer approval.
- Device revocation.
- Session management.

Deliverable: A real Android device can securely pair with a real Windows Bridge.

Phase 2 — Read-only command center

- Computer dashboard.
- Agent status.
- Task list.
- Task details.
- Event synchronization.
- Execution history.
- Connection diagnostics.

Deliverable: The user can monitor the real Windows agent.

Phase 3 — Remote command execution

- Text commands.
- Voice input.
- Task creation.
- Task cancellation.
- Task monitoring.
- Result retrieval.
- Error handling.
- Recovery synchronization.

Deliverable: The user can operate the agent from the phone.

Phase 4 — Approval and security center

- Approval notifications.
- Approval details.
- Approval decisions.
- Risk levels.
- Permission management.
- Audit history.
- Session revocation.

Deliverable: The user can securely supervise sensitive operations.

Phase 5 — File and process management

- File browser.
- Transfers.
- Process listing.
- Application launching.
- Authorized process management.

Deliverable: A functional mobile administration interface.

Phase 6 — Remote desktop

- Desktop streaming.
- Adaptive quality.
- Touch mapping.
- Keyboard.
- Mouse.
- Clipboard.
- Session control.
- Human takeover.

Deliverable: Real interactive remote desktop control.

Phase 7 — Notifications and reliability

- Notification infrastructure.
- Reconnection.
- Offline state.
- Event reconciliation.
- Multi-device sessions.
- Recovery testing.

Deliverable: Reliable operation under realistic network conditions.

Phase 8 — Hardening and release

- Full security review.
- Performance review.
- UI polish.
- Accessibility.
- Compatibility.
- Installer and distribution strategy.
- Release documentation.
- Reproducible builds.
- Final verification.

Deliverable: Production-ready Android application.

Phase 9 — Future expansion

Evaluate:

- iOS application.
- Tablet layouts.
- Wearable notifications.
- Multiple computers.
- Multi-user collaboration.
- Remote approval workflows.
- Advanced desktop sessions.
- Optional VPN integration.
- Optional relay fallback.
- Enterprise deployment.

Do not implement speculative features before the core product is stable.

---

19. AUTONOMOUS DEVELOPMENT RULES

You are expected to work independently through the development process.

However, autonomy does not mean uncontrolled modifications.

Requirements:

- Use dedicated feature branches.
- Keep main stable.
- Split work into reviewable changes.
- Write tests alongside implementation.
- Run relevant tests before committing.
- Inspect CI results.
- Investigate actual failures.

- Fix root causes.
- Do not weaken assertions to obtain green tests.
- Do not suppress failing tests.
- Do not use continue-on-error to hide real failures.
- Do not claim that a Windows-only feature works based on Linux compilation.
- Do not claim physical device testing without physical device evidence.
- Do not fabricate screenshots.
- Do not fabricate benchmark numbers.
- Do not silently skip unfinished features.
- Do not publish a release containing unverified functionality.

If a required environment or physical device is unavailable:

1. State the limitation.
2. Complete all possible automated verification.
3. Identify the exact unverified behavior.
4. Provide reproducible manual verification steps.
5. Do not mark the feature fully verified.

Maintain a durable development ledger containing:

- Current phase.
- Completed work.
- Open issues.
- Architecture decisions.
- Changed files.
- Commits.
- Test evidence.
- Known limitations.
- Next actionable task.

Recover this state from the repository and durable records after interruptions.

Never rely exclusively on conversation context.

---

20. DELIVERABLES

The completed project must include:

1. Android source code.
2. Build configuration.
3. Windows integration changes where necessary.
4. Versioned API documentation.
5. Architecture documentation.
6. Security threat model.
7. Pairing protocol documentation.
8. Permission model documentation.
9. Network architecture documentation.
10. Installation guide.
11. User guide.
12. Troubleshooting guide.
13. Test reports.
14. CI workflows.
15. Screenshots of real application screens.
16. Real end-to-end evidence.
17. Release notes.
18. Checksums.
19. Known limitations.
20. Future iOS compatibility assessment.

Provide a complete APK for testing.

Prepare a signed production-ready release only when the signing and distribution strategy has been explicitly established.

Never include private signing keys or credentials in the repository.

---

21. FINAL ACCEPTANCE CRITERIA

The project is not complete merely because it compiles.

It is complete only when all critical capabilities have real evidence.

Minimum acceptance:

- Real account authentication.
- Real QR pairing.
- Explicit Windows pairing approval.
- Secure device revocation.
- Real computer status.
- Real task monitoring.
- Real command submission.
- Real task result retrieval.
- Real approval workflow.
- Correct UNKNOWN state handling.
- Real notifications.
- Working file transfer.
- Working process management.
- Real desktop streaming.
- Real manual input control.
- Safe human takeover.
- Secure session termination.
- Reconnection and recovery.
- No authorization bypass.
- No hidden relay dependency.
- No false success reporting.
- No unresolved critical security issue.
- Successful physical Android verification.
- Successful physical Windows verification.
- Complete documentation.

Any capability that is not implemented or verified must be explicitly labeled.

---

22. FIRST RESPONSE WHEN THIS DIRECTIVE IS ACTIVATED

Do not immediately generate thousands of lines of code.

Start with:

1. A verified repository and architecture audit.
2. A list of reusable existing components.
3. A list of required Windows changes.
4. A mobile architecture proposal.
5. A network connectivity decision matrix.
6. A pairing and authentication protocol.
7. A security threat model.
8. A complete API contract proposal.
9. A phased implementation plan.
10. A list of external dependencies and infrastructure costs.
11. A test and verification matrix.
12. A risk register.

Then begin implementation in controlled phases.

The final objective is:

A secure, reliable, low-latency mobile command center that allows the user to control, monitor, supervise, and manually take over their Instinct AI agent from anywhere the configured network architecture permits.

The Windows machine remains the execution authority.

The mobile device remains an authenticated, revocable control surface.

Security, truthful state reporting, recoverability, and real-world verification take priority over feature count or development speed.
