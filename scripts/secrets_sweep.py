#!/usr/bin/env python3
"""Sweep every commit reachable from every ref for credential-shaped strings.

Prints commit, path and the KIND of secret, never the value. Skips blobs over 2 MB and anything that
does not decode as UTF-8, because a token cannot live in a PNG.

Usage: python3 secrets_sweep.py /workspace/bridge
"""
import re
import subprocess
import sys

REPO = sys.argv[1] if len(sys.argv) > 1 else "/workspace/bridge"

PATTERNS = [
    ("github-token", re.compile(r"gh[pousr]_[A-Za-z0-9]{36,}")),
    ("github-pat-fine-grained", re.compile(r"github_pat_[A-Za-z0-9_]{20,}")),
    ("aws-access-key", re.compile(r"AKIA[0-9A-Z]{16}")),
    ("private-key-block", re.compile(r"-----BEGIN (?:RSA |EC |OPENSSH |PGP )?PRIVATE KEY-----")),
    ("openai-key", re.compile(r"\bsk-[A-Za-z0-9]{20,}")),
    ("anthropic-key", re.compile(r"\bsk-ant-[A-Za-z0-9\-_]{20,}")),
    ("slack-token", re.compile(r"\bxox[baprs]-[A-Za-z0-9\-]{10,}")),
    ("ngrok-authtoken", re.compile(r"\b[0-9a-z]{16,}_[A-Za-z0-9]{20,}\b")),
    ("google-api-key", re.compile(r"\bAIza[0-9A-Za-z\-_]{35}\b")),
    ("jwt", re.compile(r"\beyJ[A-Za-z0-9_\-]{10,}\.[A-Za-z0-9_\-]{10,}\.[A-Za-z0-9_\-]{10,}")),
    ("connection-string-with-password",
     re.compile(r"(?:Server|Data Source|Host)\s*=[^;\n]{1,80};[^\n]{0,120}?(?:Password|Pwd)\s*=\s*[^;\s\"']{3,}",
                re.IGNORECASE)),
    ("assigned-secret",
     re.compile(r"(?i)\b(?:api[_-]?key|apikey|secret|password|passwd|pwd|token|authtoken)\b\s*[:=]\s*[\"'][A-Za-z0-9_\-\.]{16,}[\"']")),
]

# Things that are obviously not live credentials.
PLACEHOLDERS = re.compile(
    r"(?i)(example|placeholder|dummy|sample|fake|test[-_]?token|your[-_]|xxx+|\*\*\*|redacted|"
    r"0000000000|0123456789|probe-|restart-probe|not-a-token|<[a-z-]+>)")


def git(*args):
    return subprocess.run(["git", "-C", REPO] + list(args), capture_output=True, text=True).stdout


def main():
    refs = git("for-each-ref", "--format=%(refname)").split()
    print("refs scanned: %d" % len(refs))
    for ref in refs:
        print("  " + ref)

    # Every blob reachable from any ref, with one example path per blob.
    listing = git("rev-list", "--objects", "--all").splitlines()
    blobs = {}
    for line in listing:
        parts = line.split(" ", 1)
        if len(parts) != 2:
            continue
        sha, path = parts
        if path.endswith("/"):
            continue
        blobs.setdefault(sha, path)
    print("blobs reachable from any ref: %d" % len(blobs))

    # Which commits touched which path, so a hit can name a commit.
    path_to_commits = {}
    for line in git("log", "--all", "--pretty=format:COMMIT %H", "--name-only").splitlines():
        if line.startswith("COMMIT "):
            current = line[7:]
        elif line.strip():
            path_to_commits.setdefault(line.strip(), set()).add(current)

    findings = []
    skipped_binary = 0
    skipped_large = 0
    batch = subprocess.Popen(["git", "-C", REPO, "cat-file", "--batch"],
                             stdin=subprocess.PIPE, stdout=subprocess.PIPE)
    for sha, path in blobs.items():
        batch.stdin.write((sha + "\n").encode())
        batch.stdin.flush()
        header = batch.stdout.readline().decode(errors="replace").split()
        if len(header) < 3:
            continue
        # The body has to be consumed for every object type. `cat-file --batch` prints a tree's content
        # after its header too, so skipping the body of a tree leaves the stream one object behind and
        # every later blob is read as garbage - which looks exactly like a clean scan.
        size = int(header[2])
        data = batch.stdout.read(size)
        batch.stdout.read(1)
        if header[1] != "blob":
            continue  # trailing newline
        if size > 2_000_000:
            skipped_large += 1
            continue
        try:
            text = data.decode("utf-8")
        except UnicodeDecodeError:
            skipped_binary += 1
            continue
        for kind, pattern in PATTERNS:
            for match in pattern.finditer(text):
                value = match.group(0)
                if PLACEHOLDERS.search(value) or PLACEHOLDERS.search(text[max(0, match.start() - 80):match.start()]):
                    continue
                commits = sorted(path_to_commits.get(path, set()))
                findings.append((kind, path, commits[-1][:12] if commits else "?", value[:0]))
    batch.stdin.close()

    print("binary blobs skipped: %d, large blobs skipped: %d" % (skipped_binary, skipped_large))
    if not findings:
        print("\nNO credential-shaped strings found in any reachable blob.")
        return 0
    print("\n%d possible findings (value never printed):" % len(findings))
    for kind, path, commit, _ in findings:
        print("  %-32s %-60s %s" % (kind, path, commit))
    return 1


if __name__ == "__main__":
    sys.exit(main())
