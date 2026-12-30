#!/usr/bin/env python3
"""Look for credential-shaped strings in the files this commit actually ships.

`secrets_sweep.py` walks every commit reachable from every ref, which is the right question but a slow one - and
on a repository whose object store is unhappy it is a question that never finishes. This is the cheap half: the
working tree, the files a person would paste a token into by accident.

It prints the path and the KIND, never the value. Exit 1 when something is found, so CI can refuse the build.

Usage: python3 scripts/secrets_tree.py [repo-root]
"""
import os
import re
import sys

ROOT = sys.argv[1] if len(sys.argv) > 1 else "."

PATTERNS = [
    ("github-token", re.compile(r"gh[pousr]_[A-Za-z0-9]{36,}")),
    ("github-pat-fine-grained", re.compile(r"github_pat_[A-Za-z0-9_]{20,}")),
    ("aws-access-key", re.compile(r"AKIA[0-9A-Z]{16}")),
    ("private-key-block", re.compile(r"-----BEGIN (?:RSA |EC |OPENSSH |PGP )?PRIVATE KEY-----")),
    ("openai-key", re.compile(r"\bsk-[A-Za-z0-9]{20,}")),
    ("anthropic-key", re.compile(r"\bsk-ant-[A-Za-z0-9\-_]{20,}")),
    ("slack-token", re.compile(r"\bxox[baprs]-[A-Za-z0-9\-]{10,}")),
    ("google-api-key", re.compile(r"\bAIza[0-9A-Za-z\-_]{35}\b")),
    ("jwt", re.compile(r"\beyJ[A-Za-z0-9_\-]{10,}\.[A-Za-z0-9_\-]{10,}\.[A-Za-z0-9_\-]{10,}")),
    ("connection-string-with-password",
     re.compile(r"(?:Server|Data Source|Host)\s*=[^;\n]{1,80};[^\n]{0,120}?(?:Password|Pwd)\s*=\s*[^;\s\"']{3,}",
                re.IGNORECASE)),
]

PLACEHOLDERS = re.compile(
    r"(?i)(example|placeholder|dummy|sample|fake|test[-_]?token|your[-_]|xxx+|\*\*\*|redacted|"
    r"0000000000|0123456789|probe-|restart-probe|not-a-token|<[a-z-]+>)")

SKIP_DIRS = {".git", "bin", "obj", "node_modules", ".vs", "artifacts", "TestResults", "_temp", "publish"}
SKIP_EXTENSIONS = {".png", ".jpg", ".jpeg", ".gif", ".ico", ".zip", ".exe", ".dll", ".pdb", ".nupkg",
                   ".jar", ".db", ".trx", ".woff", ".woff2", ".ttf", ".mp4", ".pdf"}
MAX_BYTES = 2 * 1024 * 1024


# A line may say `secrets: allow <kind>` when the string on it is a fixture rather than a credential - a test
# that proves the log sanitizer redacts a token has to contain something that looks like one. The allowance lives
# on the line, so it shows up in the diff and a reviewer sees exactly what was excused and why.
ALLOW = re.compile(r"secrets:\s*allow\s+([a-z0-9\-]+)", re.IGNORECASE)


def kind_of(text):
    for kind, pattern in PATTERNS:
        for match in pattern.finditer(text):
            if PLACEHOLDERS.search(match.group(0)):
                continue
            line_start = text.rfind("\n", 0, match.start()) + 1
            line_end = text.find("\n", match.start())
            line = text[line_start: line_end if line_end != -1 else len(text)]
            allowance = ALLOW.search(line)
            if allowance and allowance.group(1).lower() == kind:
                continue
            return kind
    return None


def main():
    findings = []
    scanned = 0
    for directory, dirs, files in os.walk(ROOT):
        dirs[:] = [d for d in dirs if d not in SKIP_DIRS]
        for name in files:
            path = os.path.join(directory, name)
            if os.path.splitext(name)[1].lower() in SKIP_EXTENSIONS:
                continue
            try:
                if os.path.getsize(path) > MAX_BYTES:
                    continue
                with open(path, "r", encoding="utf-8") as handle:
                    text = handle.read()
            except (OSError, UnicodeDecodeError):
                continue
            scanned += 1
            kind = kind_of(text)
            if kind is not None:
                findings.append((os.path.relpath(path, ROOT), kind))

    for path, kind in sorted(findings):
        print("FOUND " + kind + " in " + path)
    print("scanned " + str(scanned) + " files, " + str(len(findings)) + " finding(s)")
    return 1 if findings else 0


if __name__ == "__main__":
    sys.exit(main())
