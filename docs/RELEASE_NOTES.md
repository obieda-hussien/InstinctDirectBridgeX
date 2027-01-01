# Release notes - v1.21.28

Published 2027-01-01 as tag `v1.21.28`, cut from `main`. Supersedes v1.21.27, which stays published as it was.

## What this one is for

The Pairing & Access tab answered with a count and the newest name. The question a person opens that tab with is which
clients can act through this bridge, and which of them is still holding a live token - so it is now a list.

- **Every client is a card.** The kind and whether it is active or revoked in small type, the client's name as the
  value, and underneath either its live tokens and when it was last seen, or the date it was revoked.
- **A client with no last-seen time says `never seen`** rather than showing the word `null`, and a client the bridge
  never named falls back to its id instead of a blank card.
- **The summary card counts both ways**: how many clients, how many live tokens across them, and how many are revoked.
- The tab stays a two-column grid: nothing on it is prose, so the grid is the right shape for scanning it, and the
  Execution Log remains the one tab that is a single column.

## Measured

- Twelve clients against a bridge that returns them, two revoked and one never seen: the top of the list, and the end
  of it landing on the last client with no pane past it.
