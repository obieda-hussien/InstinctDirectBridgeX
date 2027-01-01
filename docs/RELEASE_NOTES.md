# Release notes - v1.21.25

Published 2027-01-01 as tag `v1.21.25`, cut from `main`. Supersedes v1.21.24, which stays published as it was.

## What this one is for

The Execution Log tab was the thinnest of the eight: a count and the newest line. It is now the one tab a person reads
rather than scans, and the window has a refresh control for the moment after something changes.

- **The log is the rows, not a count.** Every row the bridge returns is a card: the time and the actor in small type,
  the tool that ran as the value, and the decision plus its detail underneath. Refusals read as refusals, in the
  bridge's own words, including the ones the confirmation gate stopped before anything reached the machine.
- **The list says what it is showing.** The first card names the count and which case this is. Asking for fifty and
  getting fifty says `the newest 50 rows; the journal may hold older ones`; getting fewer says `all 6 rows the journal
  holds`. The endpoint reports no total, so this states which case it is rather than inventing a number.
- **The list scrolls**, on the same scroll region the Permissions tab proved, and it stops at the last row rather than
  past it.
- **A refresh control in the header.** A person who has just changed something should not have to wait out the
  fifteen-second timer. The press goes through the same read path as the timer, the footer says `reading the bridge...`
  at once so the press is answered even when the bridge is slow, and only one read is ever out.

## Measured

- Fifty rows against a bridge that returns them: the top of the list, and the end of it with the oldest row visible.
  Six rows in the same tab: the first card reads `all 6 rows the journal holds`.
- The refresh control, with the timer pushed out to ten minutes so any read after the first is the press: one press,
  one read taken by the bridge. A picture alone could not prove that, so the count is what the claim rests on.
