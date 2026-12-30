# The phone

The same product, opened from the owner's phone: he sees what the agent is doing, answers what is waiting, and
starts work. This is the second pillar in `PLAN.md`, and the base of it is already in the repository rather than
in an experiment - the LAN-served page, the command queue, approvals, notifications, `/install.md` and the
progress view.

## What the phone does today

| he wants to | on the phone | where |
| --- | --- | --- |
| see the bridge is up | endpoint, profile, tools, tunnel, uptime, last action | State card |
| see whether the agent can drive a browser | `connected (0.1.0)` or the one step to take | State card |
| see what is guarded | confirmations on/off, administrator tools, tool groups that are off | What is guarded |
| see what he already answered | live standing grants, what they cover and when they end | Already answered |
| answer a waiting call | approve or deny, with the tool and what it is pointed at | Waiting for you |
| start work | type an instruction, or start one of his saved tasks | Composer / Start something |
| watch it | state, tool, how long ago it moved, the error if it failed | Sessions |
| read what came back | the answer written back to his instruction | Commands |
| send a file | one file per request, executable names refused, 64 MB | Files received |
| hand the bridge to an agent | `/install.md` plus a one-time client code | Setup line |
| install it as an app | PWA manifest, icons, a service worker that caches nothing | home screen |

## What is deliberately read-only here

Changing the confirmation switch, the tool groups or the administrator switch is a decision made at the machine.
A phone is a device that can be lost, and the confirmation gate's whole value is that it cannot be turned off by
accident - so the phone states these and the dashboard changes them.

## How it is reached

Two paths, and they are not the same trust:

- **On the same network**: `http://<machine>:<lan port>/m`. Nothing leaves the house. This is the default.
- **Through the tunnel**: the same page on the public address, with a session of its own. The page shows less
  there on purpose - a provider terminates TLS and reads the traffic, so the setup line and the details of a
  waiting call stay at home.

Making the tunnel the default is a product decision that widens what is reachable from the internet. It needs the
owner's word before it happens; the page works either way today.

## What still needs his machine

Nothing in the code: open the page once on the current build, press "Turn on notifications", and let one task
finish so the notification is proven on his device. The build and the CI run cover the rest.
