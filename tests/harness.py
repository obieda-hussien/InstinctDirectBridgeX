#!/usr/bin/env python3
"""The pass/fail bookkeeping every probe shares, so a job cannot print FAIL and exit 0.

A harness that reports success while checks failed is worse than no harness: the number gets quoted as
proof. Every probe builds one Reporter, records each check through it, and ends with sys.exit(report.exit_code()).

Standard library only.
"""
import json
import sys


class Reporter:
    def __init__(self, name, stream=None):
        self.name = name
        self.stream = stream or sys.stdout
        self.passed = 0
        self.failures = []

    def record(self, ok, key, data=None):
        """Record one check and print its line. Returns ok so callers can branch on it."""
        ok = bool(ok)
        line = ("PASS " if ok else "FAIL ") + str(key)
        if data is not None:
            line += " :: " + (data if isinstance(data, str) else json.dumps(data))[:220]
        print(line, file=self.stream, flush=True)
        if ok:
            self.passed += 1
        else:
            self.failures.append(str(key))
        return ok

    def skip(self, key, why):
        print("SKIP " + str(key) + " :: " + str(why), file=self.stream, flush=True)

    def exit_code(self):
        """0 only when nothing failed. A skip is not a failure and not a pass."""
        return 1 if self.failures else 0

    def summary(self):
        return "%s: %d passed, %d failed%s" % (
            self.name, self.passed, len(self.failures),
            (": " + ", ".join(self.failures[:10])) if self.failures else "")

    def finish(self):
        """Print the summary and exit with the code the checks earned."""
        print(self.summary(), file=self.stream, flush=True)
        return self.exit_code()
