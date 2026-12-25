# A screenshot, and ending a session

Two capabilities, both answers to the same question: what may a trusted partner reach, and how does the owner
stop it. Decided by the owner on 2026-12-25.

## A screenshot, once per request

A trusted partner may ask for `desktop.screenshot`. It is the only thing in the product that shows the owner's
screen to someone else, so it is the most tightly held capability in the set:

| Step | What happens |
| --- | --- |
| The ask arrives | The sidecar asks the host's confirmation gate first, tool `omni.screen.capture`, target `the screen`. |
| No answer yet | The peer is told `approval_required`. Nothing is captured, and no file is written anywhere. |
| The owner approves that request | The host takes one picture of the whole screen, saves it, and answers with the path, size and dimensions. |
| The owner declines | The peer is told the request was refused. The same request can be asked again; it is a new decision each time. |

There is no standing grant for a screenshot, and there is no way to make one: the capability asks every time,
because a picture of a screen is whatever happens to be on it - a bank page, a message from someone else, a
document that is not the owner's to share.

The picture is saved where he keeps his things, not streamed to the peer:

```
%LOCALAPPDATA%\InstinctDirectBridgeX\screenshots\screen-YYYYMMDD-HHMMSS.bmp
```

The peer is told the path and the size. It never receives the pixels, so what was seen stays a file he can
open, check, and delete. Each capture writes a journal row (`omni` / `screen` / `captured`).

A machine with no Windows desktop (a headless box, a Linux host) answers `no_screen` and writes nothing. The
capability is therefore safe to advertise on a machine that turns out to have no screen.

What it is not: no typing, no clicking, no window control, no command execution, no file read. A capability
that could do any of those would not be a screenshot.

## Ending a session, without unpairing

Removing a pin answers "may this key connect again". The dashboard's **PAIRED DEVICES** card answers a
different question: "stop talking to it right now".

- Each paired key has a **Close session** button. It ends that peer's live session immediately.
- The pin stays. The device may connect again on its next attempt, which is what makes this the reversible
  action and un-pairing the permanent one.
- The host writes a control frame to the sidecar (`{"kind":"control","op":"disconnect","peer":"<fingerprint>"}`);
  the sidecar closes the matching session and logs it on stderr.
- Every close writes a journal row (`dashboard` / `omni.session` / `disconnected`, target the fingerprint), so a
  connection that ended can be explained later.
- A fingerprint may be given in full or in the short form the dashboard shows; the match is a prefix.

Why separate: a partner left connected by accident should not have to be un-paired to be silenced, and
un-pairing to end one session throws away the approval he will want back in a minute.

## What is still refused

Unchanged by this release, and asked for by the owner in the same breath: no write capability for any partner,
no command execution, no file control, and no screenshot without a per-request approval. Inbox caps stay at
512 MB per file and 8 GB in total.
