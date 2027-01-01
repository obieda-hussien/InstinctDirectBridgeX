# Release notes - v1.21.29

Published 2027-01-01 as tag `v1.21.29`, cut from `main`. Supersedes v1.21.28, which stays published as it was.

## What this one is for

The rule for a tab's shape is what its value is made of, not which tab it is: a tab whose value is prose is one
column, a tab whose value is values keeps the grid. A task's useful text is the error that stopped it, and an error cut
to one line in a card is a failure nobody can diagnose.

- **Tasks is a list.** One full-width row per task: when it was created and its state in small type, the tool as the
  value, and the error in full underneath with the attempt count after it. A task that has not failed says how many
  tries it has had instead, which is the same question asked of a task that is still going.
- **The row is taller than the log's**, 132px with 60px for the note, so an error gets four lines before it elides. A
  tab now carries its own row geometry, and the scroll range stays arithmetic over rows and stride.
- **The summary card counts by state**: running, pending, failed and done, so the tab answers "is anything stuck?"
  before a person reads a single row.
- Status, Connections, Permissions, Internet Access, Chat and Pairing & Access are values and keep the grid.

## Two bugs from the pairing slice, recorded because they are one class of mistake

The reader's vocabulary leaking onto the screen, in v1.21.28: the summary card read `13 with a live token` when 13 was
the number of tokens rather than the number of clients, and a client with no last-seen time showed the literal word
`null` because the field reader hands back the JSON word. Both are fixed there. A raw field is not a sentence.

## Measured

- Fourteen tasks against a bridge that returns them, one carrying an error long enough to need three lines: the top of
  the list with the error readable in full, and the end of it landing on the last task with no pane past it.
