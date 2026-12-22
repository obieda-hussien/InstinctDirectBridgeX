#!/usr/bin/env python3
"""The harness must fail when a check fails.

This is the test the installer gate got: the thing that decides "green" is itself checked, because a
harness that prints FAIL and exits 0 turns a broken build into evidence.
"""
import os
import subprocess
import sys
import unittest

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from harness import Reporter  # noqa: E402


class ReporterTests(unittest.TestCase):
    def test_a_passing_check_keeps_the_exit_code_zero(self):
        report = Reporter("test", stream=open(os.devnull, "w"))
        report.record(True, "bridge.ping")
        self.assertEqual(0, report.exit_code())

    def test_one_failed_check_makes_the_exit_code_one(self):
        report = Reporter("test", stream=open(os.devnull, "w"))
        report.record(True, "bridge.ping")
        report.record(False, "filesystem.write_text", {"ok": False})
        self.assertEqual(1, report.exit_code())
        self.assertEqual(["filesystem.write_text"], report.failures)

    def test_a_skip_is_neither_a_pass_nor_a_failure(self):
        report = Reporter("test", stream=open(os.devnull, "w"))
        report.skip("tunnel.real", "no NGROK_AUTHTOKEN")
        self.assertEqual(0, report.exit_code())
        self.assertEqual(0, report.passed)

    def test_the_process_exits_non_zero_when_a_check_fails(self):
        """The end-to-end proof: run a probe that fails and read its exit code."""
        script = (
            "import sys; sys.path.insert(0, %r)\n"
            "from harness import Reporter\n"
            "r = Reporter('probe')\n"
            "r.record(True, 'first')\n"
            "r.record(False, 'second')\n"
            "sys.exit(r.exit_code())\n" % os.path.dirname(os.path.abspath(__file__))
        )
        result = subprocess.run([sys.executable, "-c", script], capture_output=True, text=True)
        self.assertEqual(1, result.returncode, result.stdout + result.stderr)
        self.assertIn("FAIL second", result.stdout)

    def test_the_process_exits_zero_when_every_check_passes(self):
        script = (
            "import sys; sys.path.insert(0, %r)\n"
            "from harness import Reporter\n"
            "r = Reporter('probe')\n"
            "r.record(True, 'first')\n"
            "sys.exit(r.exit_code())\n" % os.path.dirname(os.path.abspath(__file__))
        )
        result = subprocess.run([sys.executable, "-c", script], capture_output=True, text=True)
        self.assertEqual(0, result.returncode, result.stdout + result.stderr)


if __name__ == "__main__":
    unittest.main()
