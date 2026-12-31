#!/usr/bin/env python3
"""Two candidate palettes, each four colours, and the derivation that turns four into a whole surface.

The owner's rule: two to four colours in total, two themes from the same small set, and at most one state colour. So each
candidate here is a base, an ink, an accent, and one state colour - and every other value a window or a page draws is
derived from those four by a rule written once, not chosen per key. That is the point of the tokens: a palette is four
numbers, and if a value looks wrong it is the rule that is wrong, in one place.

Usage:  python3 scripts/palette_candidates.py --out /tmp/palettes
"""

import argparse
import json
import os


def rgb(value):
    value = value.lstrip("#")
    return tuple(int(value[i:i + 2], 16) for i in (0, 2, 4))


def hexed(colour):
    return "#%02x%02x%02x" % tuple(max(0, min(255, round(c))) for c in colour)


def mix(a, b, t):
    """t=0 is a, t=1 is b."""
    first, second = rgb(a), rgb(b)
    return hexed(tuple(first[i] + (second[i] - first[i]) * t for i in range(3)))


def alpha(colour, a):
    r, g, b = rgb(colour)
    return "rgba(%d,%d,%d,%.2f)" % (r, g, b, a)


CANDIDATES = {
    # A cool near-black, a blue accent, and danger as the one state colour: a stop is the thing the owner must not miss,
    # and "fine" is said with weight and a tick rather than a second colour.
    "carbon": {
        "name": "Carbon",
        "base": "#0b0e13",
        "ink": "#e8ebf0",
        "accent": "#4ea1ff",
        "state": "#ff6b6b",
        "state_means": "danger",
        "note": "cool near-black, one blue, red only where something is wrong",
    },
    # A warm charcoal, an amber accent, and success as the state colour: the calm reading, where the thing worth
    # noticing is that it worked. Danger is then weight and a warning glyph rather than a colour.
    "paper": {
        "name": "Paper",
        "base": "#171614",
        "ink": "#f2ede6",
        "accent": "#e0a458",
        "state": "#4ade80",
        "state_means": "success",
        "note": "warm charcoal, one amber, green only where something landed",
    },
}


def dashboard_tokens(colours, theme):
    """The 23 keys the window draws with, derived from the four."""
    base, ink, accent, state = colours["base"], colours["ink"], colours["accent"], colours["state"]
    if theme == "light":
        # The light theme is the same four colours with the roles of base and ink exchanged: the surface is the ink lifted
        # to a paper white, and the text is the base. Nothing new is invented. The steps are larger than in the dark theme
        # because a light surface separates by shade rather than by glow, and a 6% step that reads on black disappears on
        # paper - which is exactly what the first render showed.
        surface = mix("#ffffff", ink, 0.30)
        text = mix(base, "#000000", 0.30)
        base, ink = surface, text
        return {
            "AppBackground": base,
            "PanelBackground": mix(base, ink, 0.05),
            "PanelAlt": mix(base, ink, 0.05),
            "PanelBorder": mix(base, ink, 0.22),
            "GridLine": mix(base, ink, 0.14),
            "HeaderBackground": mix(base, ink, 0.08),
            "HoverBackground": mix(base, ink, 0.10),
            "PressedBackground": mix(base, ink, 0.14),
            "FieldBackground": mix("#ffffff", ink, 0.02),
            "DisabledBackground": mix(base, ink, 0.04),
            "DisabledBorder": mix(base, ink, 0.12),
            "DisabledText": mix(base, ink, 0.40),
            "TextPrimary": ink,
            "TextMuted": mix(base, ink, 0.62),
            "AccentCyan": accent,
            "AccentViolet": accent,
            "FocusRing": accent,
            "BadRed": state if colours["state_means"] == "danger" else mix(ink, base, 0.2),
            "BadPanel": mix(base, state, 0.18) if colours["state_means"] == "danger" else mix(base, ink, 0.06),
            "BadText": state if colours["state_means"] == "danger" else ink,
            "OkGreen": state if colours["state_means"] == "success" else ink,
            "WarnAmber": accent,
            "ShadowInk": "#1a1a1a",
        }
    return {
        "AppBackground": base,
        "PanelBackground": mix(base, ink, 0.06),
        "PanelAlt": mix(base, ink, 0.06),
        "PanelBorder": mix(base, ink, 0.14),
        "GridLine": mix(base, ink, 0.09),
        "HeaderBackground": mix(base, ink, 0.08),
        "HoverBackground": mix(base, ink, 0.12),
        "PressedBackground": mix(base, ink, 0.03),
        "FieldBackground": mix(base, ink, 0.04),
        "DisabledBackground": mix(base, ink, 0.03),
        "DisabledBorder": mix(base, ink, 0.07),
        "DisabledText": mix(base, ink, 0.42),
        "TextPrimary": ink,
        "TextMuted": mix(base, ink, 0.62),
        "AccentCyan": accent,
        "AccentViolet": accent,
        "FocusRing": accent,
        "BadRed": state if colours["state_means"] == "danger" else mix(ink, base, 0.15),
        "BadPanel": mix(base, state, 0.14) if colours["state_means"] == "danger" else mix(base, ink, 0.08),
        "BadText": state if colours["state_means"] == "danger" else ink,
        "OkGreen": state if colours["state_means"] == "success" else ink,
        "WarnAmber": accent,
        "ShadowInk": "#000000" if theme == "dark" else "#1a1a1a",
    }


def phone_tokens(colours, theme):
    """The page's variables, from the same four. The names are the page's own, so the swap is a block, not a rewrite."""
    base, ink, accent, state = colours["base"], colours["ink"], colours["accent"], colours["state"]
    if theme == "light":
        base, ink = mix("#ffffff", ink, 0.30), mix(base, "#000000", 0.30)
    bad = state if colours["state_means"] == "danger" else mix(ink, base, 0.2)
    ok = state if colours["state_means"] == "success" else ink
    return {
        "--bg": base,
        "--card": mix(base, ink, 0.05 if theme == "light" else 0.06),
        "--card2": mix(base, ink, 0.09 if theme == "dark" else 0.07),
        "--line": mix(base, ink, 0.22 if theme == "light" else 0.14),
        "--text": ink,
        "--text-soft": ink,
        "--text-quiet": mix(base, ink, 0.78),
        "--dim": mix(base, ink, 0.58),
        "--dim2": mix(base, ink, 0.68),
        "--code": mix(base, ink, 0.7),
        "--ink": base,
        "--accent": accent,
        "--link": accent,
        "--ok": ok,
        "--warn": accent,
        "--bad": bad,
        "--approve-ink": ink if colours["state_means"] == "danger" else mix(base, ok, 0.75),
        "--deny-ink": mix(base, bad, 0.7) if colours["state_means"] == "danger" else ink,
        "--field": mix("#ffffff", ink, 0.02) if theme == "light" else mix(base, ink, 0.04),
        "--log": mix(base, "#000000", 0.25) if theme == "dark" else mix(base, ink, 0.03),
        "--skel1": mix(base, ink, 0.08),
        "--skel2": mix(base, ink, 0.12),
        "--bar": alpha(base, 0.88),
        "--bar2": alpha(base, 0.92),
        "--ok-tint": alpha(ok, 0.15),
        "--ok-bg": alpha(ok, 0.16),
        "--ok-line": alpha(ok, 0.45),
        "--warn-tint": alpha(accent, 0.15),
        "--warn-glow": alpha(accent, 0.18),
        "--bad-tint": alpha(bad, 0.15),
        "--bad-bg": alpha(bad, 0.12),
        "--bad-line": alpha(bad, 0.4),
        "--radius": "16px",
        "--radius-sm": "10px",
        "--radius-lg": "18px",
        "--pill": "999px",
        "--space5": "24px",
    }


PREVIEW = """<!doctype html>
<html lang="en"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1">
<title>{name} - {theme}</title>
<style>
:root{{{variables}}}
*{{box-sizing:border-box}}
body{{margin:0;background:var(--bg);color:var(--text);font:15px/1.5 -apple-system,Segoe UI,Roboto,sans-serif;padding:20px}}
h1{{font-size:19px;margin:0 0 2px}}
.quiet{{color:var(--dim);font-size:13px}}
.card{{background:var(--card);border:1px solid var(--line);border-radius:var(--radius);padding:16px;margin-top:14px}}
.card2{{background:var(--card2);border:1px solid var(--line);border-radius:var(--radius-sm);padding:12px;margin-top:10px}}
.row{{display:flex;gap:10px;align-items:center;justify-content:space-between}}
.pill{{border-radius:var(--pill);padding:3px 10px;font-size:12px;border:1px solid var(--line);color:var(--dim2)}}
.ok{{background:var(--ok-bg);border-color:var(--ok-line);color:var(--ok)}}
.warn{{background:var(--warn-tint);border-color:var(--warn-glow);color:var(--warn)}}
.bad{{background:var(--bad-bg);border-color:var(--bad-line);color:var(--bad)}}
button{{font:inherit;border-radius:var(--radius-sm);padding:10px 16px;border:1px solid var(--line);background:var(--field);color:var(--text)}}
button.accent{{background:var(--accent);color:var(--ink);border-color:var(--accent);font-weight:600}}
.swatches{{display:flex;gap:8px;margin-top:10px}}
.sw{{flex:1}}
.chip{{height:44px;border-radius:10px;border:1px solid var(--line)}}
.lbl{{font-size:11px;color:var(--dim);margin-top:4px;text-align:center}}
.msg{{margin-top:10px;padding:10px 12px;border-radius:var(--radius-sm);background:var(--card2)}}
.me{{background:var(--field);border:1px solid var(--line)}}
.log{{font-family:ui-monospace,Menlo,monospace;font-size:12px;background:var(--log);border:1px solid var(--line);border-radius:var(--radius-sm);padding:10px;color:var(--code)}}
</style></head><body>
<h1>Instinct Bridge</h1><div class="quiet">{name} · {theme} · four colours: base {base}, ink {ink}, accent {accent}, state {state}</div>
<div class="swatches">
  <div class="sw"><div class="chip" style="background:{base}"></div><div class="lbl">base {base}</div></div>
  <div class="sw"><div class="chip" style="background:{ink}"></div><div class="lbl">ink {ink}</div></div>
  <div class="sw"><div class="chip" style="background:{accent}"></div><div class="lbl">accent {accent}</div></div>
  <div class="sw"><div class="chip" style="background:{state}"></div><div class="lbl">state {state}</div></div>
</div>
<div class="card">
  <div class="row"><strong>Waiting for you</strong><span class="pill warn">1 asked</span></div>
  <div class="card2">
    <div class="row"><span>filesystem.write_text</span><span class="pill">ask</span></div>
    <div class="quiet" style="margin-top:6px">notes.txt · 128 bytes</div>
    <div class="row" style="margin-top:12px"><button class="accent">Approve</button><button>Deny</button></div>
  </div>
</div>
<div class="card">
  <div class="row"><strong>Conversation</strong><span class="pill ok">connected</span></div>
  <div class="msg">The bridge is answering. Nothing is waiting.</div>
  <div class="msg me">Can you check the build?</div>
  <div class="msg">It is green: 63 tests, one release.</div>
  <div class="row" style="margin-top:12px"><input placeholder="Write a message" style="flex:1;background:var(--field);border:1px solid var(--line);border-radius:var(--radius-sm);padding:10px;color:var(--text)"><button class="accent">Send</button></div>
</div>
<div class="card">
  <div class="row"><strong>Journal</strong><span class="pill bad">1 broken line</span></div>
  <div class="log">2026-12-31T09:03Z tool chat.post posted main<br>2026-12-31T09:04Z tool shell.run asked-the-owner</div>
</div>
</body></html>
"""


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--out", default="/tmp/palettes")
    args = parser.parse_args()
    os.makedirs(args.out, exist_ok=True)
    summary = {}
    for key, colours in CANDIDATES.items():
        summary[key] = {"name": colours["name"], "colours": {k: colours[k] for k in ("base", "ink", "accent", "state")},
                        "state_means": colours["state_means"], "note": colours["note"], "themes": {}}
        for theme in ("dark", "light"):
            tokens = phone_tokens(colours, theme)
            variables = "".join("%s:%s;" % (name, value) for name, value in tokens.items())
            html = PREVIEW.format(name=colours["name"], theme=theme, variables=variables,
                                  base=colours["base"], ink=colours["ink"], accent=colours["accent"], state=colours["state"])
            path = os.path.join(args.out, "%s-%s.html" % (key, theme))
            open(path, "w", encoding="utf-8").write(html)
            summary[key]["themes"][theme] = {"dashboard": dashboard_tokens(colours, theme), "phone": tokens, "preview": path}
    open(os.path.join(args.out, "palettes.json"), "w", encoding="utf-8").write(json.dumps(summary, indent=2))
    print(json.dumps({k: {"name": v["name"], "colours": v["colours"], "state": v["state_means"]} for k, v in summary.items()}, indent=2))


if __name__ == "__main__":
    main()
