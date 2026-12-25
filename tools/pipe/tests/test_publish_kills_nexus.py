# SPDX-License-Identifier: MIT
"""Killed at 20 moments each and started again: the Nexus files and the page, tidying up and the debug symbols. Then there is exactly one new version of each file, one changelog."""
import unittest

from tests import kills


class Nexus(kills.Kills):
    def test_each_step_killed_at_20_moments(self):
        self.kill("nexus")
        self.assertEqual({"launcher-linux": 1, "runtime": 1}, {k: n for k, n in self.versions().items() if n})


if __name__ == "__main__":
    unittest.main()
