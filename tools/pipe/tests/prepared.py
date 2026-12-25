# SPDX-License-Identifier: MIT
"""A release that is prepared once and copied for every test. Used by test_publish_hold.py, test_publish_ground.py and test_publish_rules.py."""
import os
import tempfile
import unittest

from tests.world import OLD, V, World


class Prepared(unittest.TestCase):
    """One prepared release is made once; every test gets a copy of it."""

    @classmethod
    def setUpClass(cls):
        tmp = tempfile.TemporaryDirectory(prefix="pipe-test-", ignore_cleanup_errors=True)
        cls.addClassCleanup(tmp.cleanup)
        first = World(f"{tmp.name}/first")
        first.receipt = ""
        cls.fresh = first.keep(f"{tmp.name}/fresh")
        first.prepare()
        cls.ready = first.keep(f"{tmp.name}/ready")
        first.close()
        cls.tmp = tmp.name

    def world(self, kept):
        w = World(f"{self.tmp}/{self._testMethodName}", like=kept)
        self.addCleanup(w.close)
        return w

    def nothing_public(self, w):
        self.assertEqual({OLD}, set(w.manifests().values()))
        self.assertTrue(all(r["draft"] for r in w.releases(f"v{V}")))
        self.assertFalse(os.path.exists(f"{w.web}/downloads/{V}"))
        self.assertEqual({}, w.nexus.uploads)
