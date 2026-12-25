# SPDX-License-Identifier: MIT
"""Files that an owner puts into the server's folder: a scenario's own files/, and those that --also brings; and a step's own waiting."""
import json
import unittest

import world
from world import HITS, plain

LOOKS = '''
import os

def what_lies(lab):
    """What lies in the server's folder: a file's text, and whether it is this server's own."""
    f = lab.bench.folder / "mods/other/mod.json"
    data = lab.bench.folder / "enshrouded_server.kfc_resources"
    return {"text": f.read_text(), "own": os.stat(f).st_nlink == 1, "data_is_own": os.stat(data).st_nlink == 1}
'''
STEP = 'do = "mark"\nname = "here"', 'do = "what_lies"\nas = "found"'


class Files(world.Running):
    def setUp(self):
        super().setUp()
        folder = self.tmp / "made/game"
        world.put(folder / "enshrouded_server.kfc_resources", "a lot of data\n")
        self.big = folder

    def bigger_game(self):
        """--game of a game that has the file with the resources."""
        from lab import parts
        parts.Parts(self.store).add("game", "1001", self.big, dict(exe_sha256="0" * 64))
        return "--game", "1001"

    def test_a_scenarios_own_files(self):
        text = plain().replace(*STEP).replace('expect = \'count("world.running") == 1\'', 'expect = "found.text == \'mine\' and found.own and found.data_is_own"')
        folder = self.scenario(text, LOOKS)
        world.put(folder / "files/mods/other/mod.json", "mine")
        r, said = self.run_lab(*self.bigger_game())
        self.assertEqual(r["verdict"], "PASS", said)
        self.assertIn("files", " ".join(r["parts"]))
        self.assertEqual((folder / "files/mods/other/mod.json").read_text(), "mine")

    def test_files_from_outside(self):
        text = plain(also=["ours"]).replace(*STEP).replace('expect = \'count("world.running") == 1\'', 'expect = "found.text == \'theirs\' and found.own"')
        self.scenario(text, LOOKS)
        code, said = self.pipe("run", *self.bigger_game())
        self.assertEqual(code, 4)
        self.assertIn("--also ours=FOLDER", said)
        code, said = self.pipe("run", "--also", f"ours={self.tmp}/nothing", *self.bigger_game())
        self.assertEqual(code, 4)
        self.assertIn("the folder is there", said)
        world.put(self.tmp / "theirs/mods/other/mod.json", "theirs")
        code, said = self.pipe("run", "--also", f"ours={self.tmp}/theirs", *self.bigger_game())
        self.assertEqual(code, 0, said)
        self.assertNotIn(str(self.tmp / "theirs"), json.dumps(self.result()["parts"]))

    def test_a_finished_mod_of_kiln_is_no_stranger(self):
        """A mod in kiln/mods that came with --also is loaded, and nobody calls it a mix-up."""
        self.scenario(plain(also=["ours"]))
        world.put(self.tmp / "theirs/kiln/mods/finished/kiln.mod.json", json.dumps(dict(id="finished", version="1.0.0")))
        r, said = self.run_lab("--also", f"ours={self.tmp}/theirs")
        self.assertEqual(r["verdict"], "PASS", said)
        self.assertEqual(r["health"]["starts"][0]["mods"], ["finished"])

    def test_a_wait_in_a_step_ends(self):
        script = '''
def patience(lab):
    lab.until("the moon in the window", lambda: False, 0.3)
'''
        r, said = self.lab(plain().replace('do = "mark"\nname = "here"', 'do = "patience"'), script=script)
        self.assertEqual(r["verdict"], "UNSURE", said)
        self.assertIn("the moon in the window: not within 0.3 s", r["message"])

    def test_a_command_that_its_mod_ends(self):
        text = HITS.replace('do  = "swing"\nat  = "dummy"\ntimes = 3\nuntil = { event = "swing.done", count = 3, within_s = 5 }',
                            'do = "command"\nline = "lab hello"\nmod = "quiet"\nwithin_s = 0.5\nas = "got"').replace('mods = ["lab-agent"]', 'mods = ["lab-agent", "quiet"]')
        r, said = self.lab(text, mods={"quiet": "LOOK {\"n\": 1}\nDONE\n"})  # it said that before the command: this one has no answer
        self.assertEqual(r["verdict"], "UNSURE", said)
        self.assertIn("the probe quiet did not end within 0.5 s", r["message"])


if __name__ == "__main__":
    unittest.main()
