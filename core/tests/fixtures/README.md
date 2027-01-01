# Test fixtures

## `omnilink-vectors.json`

**These are throwaway identities, not anybody's key.**

The file holds 28 byte-level vectors that the real OmniLink SDK generated, and the test identities that produced them
in PKCS#8. They were made for the transport proof, they belong to no machine, and they are not this bridge's identity
and never will be.

The rules that go with that:

- **Nothing outside `core/tests/omnilink_vectors.rs` may load this file.** It is compiled into that one test and into
  nothing else: it is under `core/tests/`, it is reached only through `include_str!` in the test crate, and no library
  or binary code references it.
- **The core's own identity comes only from `BRIDGE_OMNILINK_KEY`.** There is no fallback, no default and no fixture
  path in the runtime: if that setting is absent, or the file it names cannot be read, the core prints a refusal and
  listens on nothing.
- The file carries the same warning in its own first key, `_fixture`, so a reader who opens it sees it there too.

If GitHub's secret scanning flags it, that is noise to answer then; deleting it would weaken a proof that currently
checks 28 things.
