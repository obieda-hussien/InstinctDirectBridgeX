#!/usr/bin/env python3
"""Keeps docs/SHA256SUMS.txt in step with the installers that were actually published.

The README tells a person to check the hash of what they downloaded. That instruction is only worth anything
if the file it points at has a line for the version they downloaded - and for a long time it did not: the file
still listed 0.7.1-pre while the release was 1.15.7, so anyone following the README compared their file
against nothing and concluded it had been tampered with.

So the sums file is written by the release itself, in the same run that builds the installer, and this script
is the one that writes it. Two ways in:

    python installer/update-sums.py --version 1.15.8 --file installer/InstinctDirectBridgeX-1.15.8-setup.exe
    python installer/update-sums.py --from-github            # rebuild every line from the published assets

The first is what CI runs: it hashes the file it just built. The second exists for the backfill, and it reads
GitHub's own digest for each published asset, which is the hash of the bytes a downloader receives.
"""

import argparse
import hashlib
import json
import os
import re
import subprocess
import sys
import urllib.request

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
SUMS = os.path.join(ROOT, "docs", "SHA256SUMS.txt")
REPO = "obieda-hussien/InstinctDirectBridgeX"


def version_key(name):
    """Sort by version, newest first, with a pre-release below the release it precedes."""
    match = re.search(r"-(\d+)\.(\d+)\.(\d+)(-pre)?", name)
    if not match:
        return (0, 0, 0, 0)
    major, minor, patch = (int(match.group(i)) for i in (1, 2, 3))
    return (major, minor, patch, 0 if match.group(4) else 1)


def read_sums(path):
    lines = {}
    if not os.path.exists(path):
        return lines
    with open(path, encoding="utf-8") as handle:
        for line in handle:
            line = line.strip()
            if not line or line.startswith("#"):
                continue
            parts = line.split()
            if len(parts) >= 2:
                lines[parts[-1]] = parts[0]
    return lines


def write_sums(path, sums):
    names = sorted(sums, key=version_key, reverse=True)
    with open(path, "w", encoding="utf-8", newline="\n") as handle:
        for name in names:
            handle.write(sums[name] + "  " + name + "\n")
    return names


def sha256_of(path):
    digest = hashlib.sha256()
    with open(path, "rb") as handle:
        for block in iter(lambda: handle.read(1024 * 1024), b""):
            digest.update(block)
    return digest.hexdigest()


def from_github(token):
    request = urllib.request.Request(
        "https://api.github.com/repos/" + REPO + "/releases?per_page=100",
        headers={"Authorization": "Bearer " + token, "Accept": "application/vnd.github+json"})
    with urllib.request.urlopen(request, timeout=60) as response:
        releases = json.load(response)
    sums = {}
    for release in releases:
        for asset in release.get("assets") or []:
            digest = asset.get("digest") or ""
            if digest.startswith("sha256:") and asset["name"].endswith(".exe"):
                sums[asset["name"]] = digest.split(":", 1)[1]
    return sums


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--version", help="the version this run built")
    parser.add_argument("--file", help="the installer file to hash")
    parser.add_argument("--from-github", action="store_true", help="rebuild every line from the published assets")
    parser.add_argument("--token-file", help="file holding a GitHub token, for --from-github")
    parser.add_argument("--sums", default=SUMS, help="the sums file to write, for a test that should not touch the real one")
    args = parser.parse_args()

    sums = read_sums(args.sums)
    if args.from_github:
        token = ""
        if args.token_file:
            with open(args.token_file, encoding="utf-8") as handle:
                token = handle.read().strip()
        token = token or os.environ.get("GITHUB_TOKEN", "")
        if not token:
            print("no token: pass --token-file or set GITHUB_TOKEN", file=sys.stderr)
            return 2
        published = from_github(token)
        if not published:
            print("no published installer assets were found", file=sys.stderr)
            return 1
        sums.update(published)
    else:
        if not args.version or not args.file:
            parser.error("--version and --file are both needed")
        if not os.path.exists(args.file):
            print("no such file: " + args.file, file=sys.stderr)
            return 1
        name = os.path.basename(args.file)
        digest = sha256_of(args.file)
        existing = sums.get(name)
        if existing and existing != digest:
            # The line is the checksum of a file somebody may already have downloaded. A later build carrying the
            # same version number - the next commit's run, before the version is bumped - produces a different
            # file, and rewriting the line for it would make the README's check fail on the file that was actually
            # published. That happened to 1.17.0: the published hash was replaced by a later build's.
            print("keeping the line already in the file for " + name
                  + ": this build has a different hash, so it is not the file that was published under this "
                  "version. A published checksum is not rewritten.", file=sys.stderr)
        else:
            sums[name] = digest

    names = write_sums(args.sums, sums)
    print("docs/SHA256SUMS.txt now lists " + str(len(names)) + " installers, newest first")
    print("  newest: " + names[0] + " " + sums[names[0]])
    return 0


if __name__ == "__main__":
    sys.exit(main())
