# Release notes - v1.21.31

Published 2027-01-01 as tag `v1.21.31`, cut from `main`. Supersedes v1.21.30, which stays published as it was.

## What this one is for

The bridge speaks OmniLink's desktop transport itself, in Rust, instead of carrying a JVM sidecar. The transport is
folded into the core as a module and it is **off by default**: nothing binds, no port opens, until a machine asks.

- **The proven crate, unchanged.** Its files moved to `core/src/omnilink/` and their internal paths were rewritten;
  nothing else in them was edited. It is not re-expressed on `ring`, which the core already uses, because
  re-expressing proven crypto is how a byte-for-byte proof stops being one.
- **The 28 SDK vectors run as a test.** `core/tests/omnilink_vectors.rs` holds the bytes the real SDK produced and
  checks every one of them, and the count too: a proof that quietly covers 27 of 28 is not the proof that was made.
- **Off, and two defaults that matter.** `BRIDGE_OMNILINK_ENABLED` must be `1`, `true` or `on`; the address defaults
  to loopback rather than every interface, because publishing an address is the tunnel's job; and there is no
  generated-on-first-use key, because a key that changes at restart is a phone that has to be paired again after every
  reboot.
- **Proven on Windows**, which is the one part of the crate's proof that did not exist: the windows e2e job now runs
  those vectors and the two default tests on the Windows runner.
- **The rest of the bridge is untouched.** No door, no tool, no route and no setting changed. The listener is the only
  new thing and it is closed.

## Cost

Measured on the release binary with `opt-level = "z"` and LTO: 3,115,416 bytes before, 3,272,952 after. **+157,536
bytes**, about 154 KB, 5.1% of the core binary, against a 214 MB installer.

## What it does not prove

A real OmniLink client on Windows: the SDK harness is Kotlin on the JVM and it drove the server from Linux. And the
layers above the secure session - multiplexing, reliability, file transfer, the policy surface - are not implemented;
`docs/OMNILINK.md` lists them as the proof did.
