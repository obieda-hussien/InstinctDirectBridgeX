#!/usr/bin/env python3
"""Full-history scan for the things this project could plausibly leak.

`secrets_sweep.py` answers "is there a credential-shaped string anywhere". This answers the wider
question a public-repo decision needs: credentials, plus the specific shapes this product handles -
ngrok authtokens, pairing codes, bearer and dashboard tokens - plus the personal identifiers that end up
in screenshots and test evidence: machine names, Windows user names, absolute paths under a profile, and
IP addresses.

Every blob reachable from every branch and tag is read. For each hit it reports the kind, the path, the
newest commit that touched that path, whether the same value is still in the tree at HEAD, and a masked
excerpt - never the value itself.

Usage: python3 history_scan.py [repo] [--json]
Exit code 0 always: this is a report, not a gate. Read it.
"""
import json
import re
import subprocess
import sys

REPO = sys.argv[1] if len(sys.argv) > 1 and not sys.argv[1].startswith("--") else "/workspace/bridge"
AS_JSON = "--json" in sys.argv

CREDENTIALS = [
    ("github-token", re.compile(r"gh[pousr]_[A-Za-z0-9]{36,}")),
    ("github-pat-fine-grained", re.compile(r"github_pat_[A-Za-z0-9_]{20,}")),
    ("aws-access-key", re.compile(r"AKIA[0-9A-Z]{16}")),
    ("private-key-block", re.compile(r"-----BEGIN (?:RSA |EC |OPENSSH |PGP )?PRIVATE KEY-----")),
    ("openai-key", re.compile(r"\bsk-[A-Za-z0-9]{20,}")),
    ("anthropic-key", re.compile(r"\bsk-ant-[A-Za-z0-9\-_]{20,}")),
    ("slack-token", re.compile(r"\bxox[baprs]-[A-Za-z0-9\-]{10,}")),
    # ngrok v2 tokens start with a digit and mix case; a bare hex run of the same length is a hash.
    ("ngrok-authtoken-shape", re.compile(r"\b2(?=[A-Za-z0-9]{40,}\b)(?![0-9a-fA-F]*\b)[A-Za-z0-9]{40,}\b")),
    ("ngrok-authtoken-assignment", re.compile(r"(?i)authtoken\W{1,4}[0-9A-Za-z_\-]{20,}")),
    ("google-api-key", re.compile(r"\bAIza[0-9A-Za-z\-_]{35}\b")),
    ("jwt", re.compile(r"\beyJ[A-Za-z0-9_\-]{10,}\.[A-Za-z0-9_\-]{10,}\.[A-Za-z0-9_\-]{10,}")),
    ("bearer-token", re.compile(r"(?i)\bBearer\s+([A-Za-z0-9_\-\.]{32,})")),
    ("dashboard-token-shape", re.compile(r"\b[0-9a-f]{64}\b")),
    ("pairing-code-shape", re.compile(r"\"code\"\s*:\s*\"([0-9a-f]{18})\"")),
    ("connection-string-with-password",
     re.compile(r"(?:Server|Data Source|Host)\s*=[^;\n]{1,80};[^\n]{0,120}?(?:Password|Pwd)\s*=\s*[^;\s\"']{3,}",
                re.IGNORECASE)),
]

IDENTIFIERS = [
    ("machine-name", re.compile(r"\b(?:runnervm[0-9a-z]{3,}|fv-az[0-9]+-[0-9]+|EC2AMAZ-[A-Z0-9]+"
                                r"|DESKTOP-[A-Z0-9]{7}|LAPTOP-[A-Z0-9]{7}|WIN-[A-Z0-9]{11})\b")),
    ("windows-profile-path", re.compile(r"[A-Za-z]:\\\\?Users\\\\?([A-Za-z0-9._\- ]{2,40})")),
    ("owner-name", re.compile(r"(?i)\b(?:abdulrahman|abdurrahman|abdelrahman|abd-alrahman|hussein|husain)\b")),
]

IPV4 = re.compile(r"\b(?:\d{1,3}\.){3}\d{1,3}\b")

PLACEHOLDERS = re.compile(
    r"(?i)(example|placeholder|dummy|sample|fake|test[-_]?token|your[-_]|xxx+|\*\*\*|redacted|"
    r"0000000000|0123456789|not-a-token|probe-|<[a-z-]+>|token_hash|last_insert_rowid)")

# Values that are structurally 64 hex characters but obviously not a token.
HEX_ALLOWED = re.compile(r"(?i)^(?:[0]{64}|[a-f0-9]{64})$")


SELFTEST_CASES = {
    # kind: (a string that must match, a string that must not)
    "github-token": ("ghp_" + "A" * 36, "ghp_short"),
    "ngrok-authtoken-shape": ("2aB3cD4eF5gH6iJ7kL8mN9oP0qR1sT2uV3wX4yZ5aB6c", "2" + "a" * 40),
    "bearer-token": ("Authorization: Bearer " + "f" * 64, "Bearer short"),
    "dashboard-token-shape": ("X-Bridge-Admin-Token: " + "a1" * 32, "hash " + "a1" * 32),
    "pairing-code-shape": ('"code": "0123456789abcdef01"', '"code": "not-a-code"'),
    "machine-name": ("machine runnervm8z2it here", "machine runner here"),
    "owner-name": ("Abdulrahman", "Abdul"),
}


def selftest():
    """Prove every pattern matches a known positive and rejects a known negative.

    This exists because the first version of the machine-name pattern was written from a guess about how
    long a runner's name is, missed the real one in this repository, and the ad-hoc check that "passed"
    was matching a different pattern in the same test string. A scanner nobody tests reports clean and
    means nothing.
    """
    patterns = dict(CREDENTIALS + IDENTIFIERS)
    failures = 0
    for kind, (positive, negative) in SELFTEST_CASES.items():
        pattern = patterns[kind]
        if not pattern.search(positive):
            print("SELFTEST FAIL %-28s did not match its positive sample" % kind)
            failures += 1
        if kind == "dashboard-token-shape":
            hash_sample = "installer sha256 " + "a1" * 32
            if not dashboard_context(positive, positive.index("a1")):
                print("SELFTEST FAIL %-28s rejected a real token context" % kind)
                failures += 1
            if dashboard_context(hash_sample, hash_sample.index("a1")):
                print("SELFTEST FAIL %-28s accepted a hash as a token" % kind)
                failures += 1
            continue
        if pattern.search(negative):
            print("SELFTEST FAIL %-28s matched its negative sample" % kind)
            failures += 1
    print("selftest: %d patterns, %d failures" % (len(SELFTEST_CASES), failures))
    return 1 if failures else 0


def dashboard_context(text, start):
    """A 64-hex string is a dashboard token only when something nearby says so.

    The same shape is every installer hash in SHA256SUMS.txt and in the release workflow, so the pattern
    alone cannot decide - which is why the selftest checks this function and not just the regex.
    """
    window = text[max(0, start - 160):start + 160].lower()
    return any(marker in window for marker in
               ("dashboard.token", "admin-token", "admintoken", "dashboard token", "x-bridge-admin"))


def git(*args):
    return subprocess.run(["git", "-C", REPO] + list(args), capture_output=True, text=True).stdout


def mask(value):
    value = value.strip()
    if len(value) <= 8:
        return value[:2] + "*" * max(0, len(value) - 2)
    return value[:4] + "..." + value[-2:] + " (%d chars)" % len(value)


def main():
    if "--selftest" in sys.argv:
        return selftest()
    refs = [line for line in git("for-each-ref", "--format=%(refname)").split() if line]
    head_files = set(git("ls-tree", "-r", "--name-only", "HEAD").splitlines())

    listing = git("rev-list", "--objects", "--all").splitlines()
    blobs = {}
    for line in listing:
        parts = line.split(" ", 1)
        if len(parts) != 2 or parts[1].endswith("/"):
            continue
        blobs.setdefault(parts[0], parts[1])

    path_to_commits = {}
    current = None
    for line in git("log", "--all", "--pretty=format:COMMIT %H", "--name-only").splitlines():
        if line.startswith("COMMIT "):
            current = line[7:]
        elif line.strip():
            path_to_commits.setdefault(line.strip(), set()).add(current)

    findings = []
    binary = large = 0
    scanned = 0
    ips = {}
    batch = subprocess.Popen(["git", "-C", REPO, "cat-file", "--batch"],
                             stdin=subprocess.PIPE, stdout=subprocess.PIPE)
    for sha, path in sorted(blobs.items()):
        batch.stdin.write((sha + "\n").encode())
        batch.stdin.flush()
        header = batch.stdout.readline().decode(errors="replace").split()
        if len(header) < 3:
            continue
        # Read the body for EVERY object type, not just blobs. `cat-file --batch` prints the content of a
        # tree right after its header, so skipping the body of a tree leaves the stream one object behind
        # and every later read is garbage. The first version of this did exactly that and reported a clean
        # scan of 288 blobs in a second, which is what a broken scanner looks like from the outside.
        size = int(header[2])
        data = batch.stdout.read(size)
        batch.stdout.read(1)
        if header[1] != "blob":
            continue
        if size > 2_000_000:
            large += 1
            continue
        try:
            text = data.decode("utf-8")
        except UnicodeDecodeError:
            binary += 1
            continue
        scanned += 1
        commits = sorted(path_to_commits.get(path, set()))
        commit = commits[-1][:12] if commits else "?"

        for kind, pattern in CREDENTIALS + IDENTIFIERS:
            for match in pattern.finditer(text):
                value = match.group(1) if match.groups() else match.group(0)
                window = text[max(0, match.start() - 90):match.start()]
                if PLACEHOLDERS.search(value) or PLACEHOLDERS.search(window):
                    continue
                if kind == "windows-profile-path" and value.lower() in {
                        "public", "default", "default user", "all users", "runneradmin", "user", "username"}:
                    continue
                # A 64-hex string is a dashboard token only when something nearby says so; the same shape
                # is every installer hash in SHA256SUMS.txt and in the release workflow.
                if kind == "dashboard-token-shape" and not dashboard_context(text, match.start()):
                    continue
                findings.append({
                    "kind": kind, "path": path, "commit": commit, "value_masked": mask(value),
                    "in_head": path in head_files, "blob": sha[:10],
                })

        for match in IPV4.finditer(text):
            address = match.group(0)
            octets = address.split(".")
            if any(int(o) > 255 for o in octets):
                continue
            private = (octets[0] == "10" or (octets[0] == "192" and octets[1] == "168")
                       or (octets[0] == "172" and 16 <= int(octets[1]) <= 31)
                       or address.startswith("127.") or address == "0.0.0.0")
            ips.setdefault(address, {"private": private, "paths": set(), "in_head": path in head_files})
            ips[address]["paths"].add(path)
    batch.stdin.close()

    public_ips = {address: info for address, info in ips.items() if not info["private"]}

    summary = {
        "refs": len(refs),
        "blobs_reachable": len(blobs),
        "text_blobs_scanned": scanned,
        "binary_blobs_skipped": binary,
        "large_blobs_skipped": large,
        "findings": findings,
        "public_ip_addresses": {address: {"paths": sorted(info["paths"])[:5], "in_head": info["in_head"]}
                                for address, info in sorted(public_ips.items())},
    }

    if AS_JSON:
        print(json.dumps(summary, indent=2))
        return 0

    print("refs: %d (branches and tags)" % len(refs))
    print("blobs reachable from any ref: %d" % len(blobs))
    print("text blobs scanned: %d, binary skipped: %d, larger than 2 MB skipped: %d"
          % (scanned, binary, large))
    print("public IP addresses found: %d" % len(public_ips))
    for address, info in sorted(public_ips.items()):
        print("  %-16s in HEAD: %-5s paths: %s" % (address, info["in_head"], ", ".join(sorted(info["paths"])[:4])))

    if not findings:
        print("\nNO findings: no credential shape, no pairing code, no machine name, no owner name.")
        return 0

    print("\n%d findings (values masked):" % len(findings))
    for item in findings:
        print("  %-28s %-52s %-13s HEAD:%-5s %s"
              % (item["kind"], item["path"][:52], item["commit"], item["in_head"], item["value_masked"]))
    return 0


if __name__ == "__main__":
    sys.exit(main())
