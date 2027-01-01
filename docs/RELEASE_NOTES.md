# Release notes - v1.21.27

Published 2027-01-01 as tag `v1.21.27`, cut from `main`. Supersedes v1.21.26, which stays published as it was.

## What this one is for

Two things: the log row is as tall as a two-line row actually needs, and the log says how much of the journal it is
showing instead of leaving a reader to guess.

- **The row is 94px, not 112px.** 12px padding, the label, the value, and 30px for the note. The stride follows at
  104px, so the scroll range stays exact arithmetic and the list still stops at the last row. The note still wraps to
  two lines rather than being cut.
- **The bridge reports a real total.** `GET /admin/log/total` answers `{"total": N}` from `AuditJournal.Count()`, a
  count of the journal's own rows. It is a route of its own rather than a field on `/admin/log` because that endpoint
  answers with a plain array, and the WPF dashboard and the tests both read that array: folding a number into it would
  break two readers for a fact that is not about the rows themselves.
- **The first card says what the list is.** With a total: `50 of 128` and `showing the newest 50 of the 128 rows this
  journal holds`. A bridge that does not report a total falls back to the sentences from v1.21.25, which are still
  true: what was asked for came back whole, or it did not.

## Measured

- The host test `AdminLogTotalTests` against a real host: the total moves when a press the host records lands in the
  journal, and `/admin/log?limit=1000` still answers with an array exactly as long as that total.
- The window against a bridge reporting 128 rows: `50 of 128` in the first card, the two-line note unclipped, and the
  end of the list still the oldest row with no pane past it.
