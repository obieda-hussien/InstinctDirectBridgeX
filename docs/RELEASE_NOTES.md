# Release notes - v1.21.24

Published 2027-01-01 as tag `v1.21.24`, cut from `main`. Supersedes v1.21.23, which stays published as it was.

## What this one is for

The owner said a window showing an hour-old number is worse than one that admits it is stale, so the window reads
again on its own and says when it last did.

- **The window refreshes itself.** Every fifteen seconds it reads the bridge again and redraws the tab in front, so a
  task that starts, a connection that drops, or a tool that appears shows up without anyone pressing anything.
- **The read happens off the UI thread.** A slow or hanging route makes the numbers late, never the window frozen.
  Only one read is ever out; a tick that arrives while one is still running is dropped rather than queued behind it.
- **The footer says when the numbers were read.** `read at 13:59:38 UTC`, next to the existing line, so an old number
  cannot be mistaken for a current one.
- **A failed read keeps the last good numbers.** When the bridge cannot be reached the pill turns to `BRIDGE NOT
  ANSWERING` and the footer names both times: `the bridge could not be reached at 13:59:53 UTC - these are the numbers
  from 13:59:41 UTC`. The cards are not wiped to show the failure: the old numbers are still the best answer, and the
  line says how old they are.
- **The interval is a flag**, `--refresh=SECONDS`, default 15.

## Measured

- Against a bridge that counts its reads and moves its running-task count: eight reads served in sixteen seconds at
  `--refresh=5`, and the TASKS card moved from `1 running` to `7 running` on screen with no click.
- With that bridge stopped while the window was open: the pill reads `BRIDGE NOT ANSWERING`, every card still shows
  the values from the last read, and the footer names both times.
