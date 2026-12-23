# Finding the bridge without typing an address

Today a phone reaches this machine in two ways: a tunnel URL that the owner copies, or an address and port
he types by hand. The second one is the reason nobody pairs the phone from the sofa. This is the design for
removing it, written before any code because it changes what the machine announces.

## What the phone needs, and what it must not get

To open a session the phone needs three things: an address, a port, and the fingerprint of the transport key
it should expect. The fingerprint is the only one that matters for trust - an address found by discovery is
still just a claim until the key matches a pin the owner approved.

So discovery may hand over **where**, never **who**. A discovered peer is unknown until the dashboard
approves its key, exactly like a typed address is.

## The mechanism

mDNS (DNS-SD) on the LAN, service type `_omnilink._tcp`:

- the sidecar answers queries with `host`, `port`, and one TXT record: `fp=<first 16 hex of the fingerprint>`
  - a hint the phone can show as "bridge on DESKTOP-7 at 192.168.1.20 (9f2c1b7e...)", never a substitute for
  the full fingerprint the handshake carries;
- the phone browses for the service and offers what it finds; the owner still picks, and still approves the
  key in the dashboard;
- nothing about the owner, his files or his sessions is in the advertisement: a service type, a port, and a
  truncated public fingerprint.

## Why it is off by default

An mDNS responder is a listener on every interface that tells the LAN "a bridge is here". That is a smaller
surface than a TCP port - it answers queries, it does not accept connections - but it is still the machine
saying something to a network it did not choose, and the owner's rule is that surfaces are his decision.

So: `BRIDGE_OMNI_ANNOUNCE=1` turns it on, the dashboard shows the state next to the peer fingerprint, and
the journal records the change. Off, the sidecar answers no queries and the phone falls back to the tunnel
URL or a typed address, which is what it does today.

## What it does not solve

- **A phone on mobile data cannot see mDNS.** That is what the tunnel is for, and the two are complements,
  not alternatives.
- **A network that blocks multicast** (many corporate wifi setups) gets nothing. The typed address and the
  tunnel stay.
- **It is not a trust mechanism.** A hostile device on the same wifi can advertise the same service type and
  a copied fingerprint; the pin is what refuses it, and the pin is approved on the machine.
