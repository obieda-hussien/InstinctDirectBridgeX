#!/usr/bin/env python3
"""Save one real screenshot per dashboard tab into the repository, and compare it with the last one.

The dashboard is a WPF window, so "does it still render" is not a unit test: it is a window drawn by the
machine and captured by the probe. That capture used to live only in a CI artifact, which expires - so the
only record of what the window looked like was a run nobody could open a month later, and a layout that
changed by accident looked exactly like a layout that changed on purpose.

This takes the probe's own captures and puts them where a person can look at them: docs/dashboard/<tab>.png,
one per tab, named after the tab. Then it compares the new capture with the one already committed and says how
much moved.

Usage:
  python tests/dashboard_shots.py --evidence <probe-dir> --out docs/dashboard --update
      write the captures into the repository (what CI does on main)
  python tests/dashboard_shots.py --evidence <probe-dir> --out docs/dashboard
      compare with what is committed, and fail when a tab moved more than the threshold

The threshold is deliberately generous. A font that renders a pixel differently on a new Windows image is not
a regression; a card that lost its padding, a tab that came up empty or a table that moved under the fold is.
"""

import argparse
import json
import os
import shutil
import sys

try:
    from PIL import Image, ImageChops
except ImportError:  # pragma: no cover - the CI image has Pillow, a bare machine may not
    print("Pillow is not installed; nothing to compare with")
    sys.exit(2)

# Above this share of pixels, the picture changed in a way worth looking at.
THRESHOLD_PERCENT = 3.0


def slug(name):
    cleaned = "".join(c.lower() if c.isalnum() else "-" for c in name).strip("-")
    while "--" in cleaned:
        cleaned = cleaned.replace("--", "-")
    return cleaned or "tab"


def tab_shots(evidence):
    """The tab captures, named by the tab they show. The probe records the name next to the capture."""
    report_path = os.path.join(evidence, "dashboard-report.json")
    named = {}
    if os.path.exists(report_path):
        try:
            with open(report_path, "r", encoding="utf-8") as handle:
                rows = json.load(handle)
            captures = rows.get("captures") if isinstance(rows, dict) else rows
            for row in captures if isinstance(captures, list) else []:
                path = row.get("copied_to") or row.get("screenshot") or ""
                name = (row.get("tab_name") or "").strip()
                if path and name and "dashboard-" in os.path.basename(path) and "-tab" in os.path.basename(path):
                    named[os.path.basename(path)] = name
        except (ValueError, OSError):
            named = {}

    shots = {}
    for entry in sorted(os.listdir(evidence)):
        if not entry.startswith("dashboard-") or not entry.endswith(".png"):
            continue
        if "-tab" not in entry:
            continue
        name = named.get(entry) or entry[len("dashboard-"):-len(".png")]
        shots[slug(name)] = os.path.join(evidence, entry)
    return shots


# The comparison is done on a coarse grid, not pixel by pixel.
#
# These tabs show live values - the clock, an uptime, a port, how many requests are waiting - so two runs of the
# same unchanged layout differ in a few hundred characters. At full resolution that is enough to move a tab 30%
# and turn a green product red for a reason nobody can act on, which is what happened on 30 December
# (run 52837879555: tabs 04, 07, 08, 09, 10 and 12 "moved" while the layout was identical).
#
# Downsampled by eight, a changed digit is a fraction of one block and disappears into the noise, while a card
# that lost its padding, a tab that came up empty or a table that shifted under the fold still moves whole blocks.
GRID = 8

# And only the top band is compared.
#
# Below it, several tabs render lists whose length is the point - the execution log, the task queue, the waiting
# requests - so two runs of an unchanged layout differ in the number of rows, which is content and not layout.
# Comparing the whole image made those tabs "move" every run (30 December, run 52839623538: the Permissions tab at
# 16.2% while nothing about it had changed). The band holds the header, the tab strip and the first cards: a tab
# that came up blank, a card that lost its padding or a table that jumped above the fold all show up there.
BAND = 240


def difference(before_path, after_path):
    """The share of coarse blocks that differ, as a percentage, on the overlapping area."""
    before = Image.open(before_path).convert("L")
    after = Image.open(after_path).convert("L")
    if before.size != after.size:
        return 100.0, "size changed %s -> %s" % (before.size, after.size)

    band = min(BAND, before.size[1])
    before = before.crop((0, 0, before.size[0], band))
    after = after.crop((0, 0, after.size[0], band))
    size = (max(1, before.size[0] // GRID), max(1, before.size[1] // GRID))
    small_before = before.resize(size, Image.BOX)
    small_after = after.resize(size, Image.BOX)
    diff = ImageChops.difference(small_before, small_after)
    # After averaging a block, compression noise and a single changed glyph are a couple of levels; a moved or
    # missing block is tens.
    significant = sum(1 for value in diff.getdata() if value > 12)
    total = size[0] * size[1]
    return (significant * 100.0 / total if total else 0.0), ""


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--evidence", required=True)
    parser.add_argument("--out", default="docs/dashboard")
    parser.add_argument("--update", action="store_true")
    parser.add_argument("--threshold", type=float, default=THRESHOLD_PERCENT)
    args = parser.parse_args()

    shots = tab_shots(args.evidence)
    if not shots:
        print("no tab captures in " + args.evidence + "; nothing to save or compare")
        return 0

    os.makedirs(args.out, exist_ok=True)
    failures = []
    for name, path in shots.items():
        target = os.path.join(args.out, name + ".png")
        if args.update:
            shutil.copyfile(path, target)
            print("saved %s -> %s" % (os.path.basename(path), target))
            continue
        if not os.path.exists(target):
            print("new tab with no baseline yet: %s" % target)
            continue
        percent, note = difference(target, path)
        verdict = "same" if percent <= args.threshold else "CHANGED"
        print("%-28s %6.2f%% %s %s" % (name, percent, verdict, note))
        if percent > args.threshold:
            failures.append((name, percent, note))

    if args.update:
        return 0
    if failures:
        for name, percent, note in failures:
            print("FAIL the %s tab moved %.2f%% %s" % (name, percent, note))
        print("If the change is intended, run this with --update and commit the new pictures.")
        return 1
    print("every tab matches its committed picture")
    return 0


if __name__ == "__main__":
    sys.exit(main())
