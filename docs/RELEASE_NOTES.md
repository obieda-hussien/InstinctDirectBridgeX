# Release notes - v1.21.26

Published 2027-01-01 as tag `v1.21.26`, cut from `main`. Supersedes v1.21.25, which stays published as it was.

## What this one is for

The owner said the zigzag is not a matter of taste: a log is read in time order, and two columns make the eye jump
back every second row. The Execution Log is now the one tab that differs.

- **The Execution Log is a single full-width column**, one row after another, newest first. The other seven tabs keep
  the grid, because they are for scanning and the grid is right for them.
- **The decision line is not cut any more.** The note wraps to a second line and elides at the end of it, and the
  program no longer trims it before it reaches the window. The clipped part is usually the reason: a refusal now
  reads `refused: owner confirmation required - blocked by the confirmation gate and never reached the machine` in
  full instead of stopping at `never r...`.
- **The scroll arithmetic follows the row.** A wide row is 112px plus the 10px gap, so the window is told the stride
  along with the row count, and the scroll range is exact for either layout. The list still stops at the last row.

## Measured

- Fifty rows against a bridge that returns them: the top of the list in one column, and the end of it with the oldest
  row visible and no empty pane past it.
- The Status tab in the same build: still the two-column grid, so the change is the log's alone.
