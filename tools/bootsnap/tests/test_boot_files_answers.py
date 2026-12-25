# SPDX-License-Identifier: MIT
"""data/boot_files.json, which kiln-eml's reader of the game's own files is tested against, is what the snapshot tool
answers today.

    python3 -m unittest discover -s tools/bootsnap/tests -v
"""
import json
import sys
import tempfile
import unittest
from pathlib import Path

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE))

import boot_files_answers as fixture  # noqa: E402
from kfc.archive import Kfc  # noqa: E402  (boot_files_answers puts it on the path)
from test_kfc import zstd  # noqa: E402


@unittest.skipIf(zstd is None, "needs Python 3.14 compression.zstd to make the archive")
class FixtureTests(unittest.TestCase):
    def test_the_checked_in_answers_are_the_tools_answers_today(self):
        kept = json.loads(fixture.FIXTURE.read_text(encoding="ascii"))
        now = json.loads(fixture.fixture_text())
        again = "write it again: python3 tools/bootsnap/tests/boot_files_answers.py fixture"
        # the types and the answers value by value; the archive's bytes by what they hold, as another zstd packs the same
        # resources into other bytes
        self.assertEqual(kept["types"], now["types"], again)
        self.assertEqual([json.dumps(a) for a in kept["answers"]], [json.dumps(a) for a in now["answers"]], again)
        self.assertEqual(self.resources_of(kept), self.resources_of(now), again)

    @staticmethod
    def resources_of(made):
        with tempfile.TemporaryDirectory() as d:
            for name in ("kfc", "kfc_resources"):
                (Path(d) / f"game.{name}").write_bytes(bytes.fromhex(made[name]))
            game = Kfc(Path(d) / "game.kfc")
            try:
                return [(tuple(key), game.read(key)) for key in game.keys]
            finally:
                game.close()


if __name__ == "__main__":
    unittest.main()
