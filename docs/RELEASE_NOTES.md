# Release notes - v1.21.32

Published 2027-01-01 as tag `v1.21.32`, cut from `main`. Supersedes v1.21.31, which stays published as it was.

## What this one is for

The OmniLink vector fixture stays in the repository - throwaway test identities are ordinary practice, and the
alternative is a rework of a vector test that currently proves 28 things - but it is now unmistakable to anyone who
opens it, and the runtime is proven not to be able to reach it.

- **The file says what it is, in its own first key.** `_fixture` carries the sentence: throwaway keys generated for the
  proof, belonging to no machine, not this bridge's identity and never will be, and nothing outside
  `core/tests/omnilink_vectors.rs` may load them.
- **The test asserts that key is still there** and still says it, so the warning cannot be quietly dropped by a later
  edit.
- **`core/tests/fixtures/README.md`** states the rules beside the file, and `docs/OMNILINK.md` says the same where it
  already records where the crate came from.
- **No runtime path can reach it.** The fixture sits under `core/tests/`, is reached only through `include_str!` in that
  one test, and nothing in `core/src/`, `src/` or `ui/src/` names it. The core's identity comes only from the file
  `BRIDGE_OMNILINK_KEY` names - no fallback, no default, no fixture path - so an absent setting means nothing listens.

## Measured

- The release `bridge-core` binary does not contain the fixture's key bytes: both a private-key fragment and a
  public-key fragment from the fixture were searched for in it and are absent.
- The 28 vectors still pass, with the new assertion beside them.
