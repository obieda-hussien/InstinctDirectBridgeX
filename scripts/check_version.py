#!/usr/bin/env python3
"""Assert that the version numbers in Directory.Build.props are present and agree.

Run as a CI gate. Twice a version bump was written to the worktree and did not reach the commit - once
because git's stat cache treated the file as unchanged, once because the committed blob was 648 bytes of
NULs - and both would have produced an installer stamped with the previous version while every test
passed. This is the assertion that catches either.

Usage:
    python3 scripts/check_version.py [path/to/Directory.Build.props]
Exit 0 when the file parses, both versions are present, and the installer version starts with the
assembly version. Exit 1 with a message naming what is wrong otherwise.
"""
import sys
import xml.etree.ElementTree as ElementTree


def check(path):
    """Return (ok, message). Takes a path so a test can point it at a deliberately broken copy."""
    try:
        tree = ElementTree.parse(path)
    except Exception as error:  # noqa: BLE001 - any parse failure is the answer
        return False, "%s is not readable XML: %r" % (path, error)

    values = {element.tag: (element.text or "").strip() for element in tree.getroot().iter()}
    version = values.get("Version", "")
    installer = values.get("BridgeInstallerVersion", "")

    if not version:
        return False, "Version is missing or empty in %s" % path
    if not installer:
        return False, "BridgeInstallerVersion is missing or empty in %s" % path
    if not installer.startswith(version):
        return False, "BridgeInstallerVersion %r does not start with Version %r" % (installer, version)

    return True, "Version=%s BridgeInstallerVersion=%s" % (version, installer)


def main():
    path = sys.argv[1] if len(sys.argv) > 1 else "Directory.Build.props"
    ok, message = check(path)
    print(("OK   " if ok else "FAIL ") + message)
    return 0 if ok else 1


if __name__ == "__main__":
    sys.exit(main())
