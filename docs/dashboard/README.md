# The dashboard, as it actually renders

One picture per tab, captured from the real WPF window on a Windows machine by
`tests/dashboard_probe.py`, and compared on every run by `tests/dashboard_shots.py`.

- On `main` the run **updates** these files and commits them, so this is what the window looked like at that
  commit.
- On any other branch the run **compares** against them and fails when a tab moved more than 3% of its pixels -
  a card that lost its padding, a tab that came up empty, a table that moved under the fold.
- A change that is intended is made by running `python tests/dashboard_shots.py --evidence <probe-dir> --out
  docs/dashboard --update` and committing the result.

The pictures are named after the tab, not after the order the probe walked them in, because the walk is a
cycle: `tab 3` is a picture nobody can compare with anything six months later.
