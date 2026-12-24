# SPDX-License-Identifier: MIT
"""The player's cook (KILN_COOK_LEAVE_OUT) goes on without a body block whose model fails, and an author's cook fails as before. Made-up game
(tests/fakegame.py).

    python3 -m unittest discover -s tools/modelcook/tests -p test_left_out.py -v
"""
import json
import os
import struct
import sys
import unittest
from pathlib import Path
from unittest import mock

HERE = Path(__file__).resolve().parent
sys.path[:0] = [str(HERE), str(HERE.parent), str(HERE.parent.parent / "animcook"), str(HERE.parent.parent / "animcook" / "samples")]

import make_golem  # noqa: E402
from anicook import blocks as AB  # noqa: E402
from cook import recipe as R  # noqa: E402
from test_mesh_once import Base, look  # noqa: E402


def creature(path):
    """The sample golem with a material of its own: a body block's model takes its materials from the file."""
    make_golem.write(path)
    data = path.read_bytes()
    size = struct.unpack_from("<I", data, 12)[0]
    doc, rest = json.loads(data[20:20 + size]), data[20 + size:]
    doc["materials"] = [{"name": "stone"}]
    for mesh in doc["meshes"]:
        for primitive in mesh["primitives"]:
            primitive["material"] = 0
    text = json.dumps(doc).encode()
    text += b" " * (-len(text) % 4)
    path.write_bytes(struct.pack("<4sIIII", b"glTF", 2, 20 + len(text) + len(rest), len(text), 0x4E4F534A) + text + rest)


class LeftOut(Base):
    def cook_for_a_player(self, bad=None, leave_out=True, jobs=1):
        """Two body blocks, "good" and "bad" -> (the report, the mod's folder). `bad`: the bytes of bad's model, or the golem."""
        r, mod = self.mod([look("a")])
        (mod / "models").mkdir()
        creature(mod / "models" / "good.glb")
        creature(mod / "models" / "bad.glb")
        if bad is not None:
            (mod / "models" / "bad.glb").write_bytes(bad)
        (mod / "blocks" / "bodies.json").write_text(json.dumps(
            {"format": 1, "bodies": {n: {"model": f"models/{n}.glb"} for n in ("good", "bad")}}))
        with mock.patch.dict(os.environ, {AB.LEAVE_OUT: "1" if leave_out else ""}):
            report = AB.leaving_out(mod, lambda: R.run(r, self.k, self.t, update_manifest=True, jobs=jobs))
        return report, mod

    def check(self, report, mod):
        self.assertTrue(report["ok"], json.dumps(report, indent=1)[:3000])
        said = json.loads((mod / "assets" / "cooked" / "left-out.json").read_text())
        self.assertEqual(list(said), ["body bad"])
        manifest = (mod / "assets" / "assets.json").read_text()
        self.assertIn("models_good", manifest)
        self.assertNotIn("models_bad", manifest)

    def test_a_model_that_cannot_be_read(self):
        with self.assertRaises(Exception):
            self.cook_for_a_player(bad=b"not a model", leave_out=False)
        self.check(*self.cook_for_a_player(bad=b"not a model"))

    def test_a_model_that_fails_while_it_is_made(self):
        real = R.S.model

        def model(k, t, source, *a, **kw):
            if "bad.glb" in source[0]:
                raise ValueError("too many joints")
            return real(k, t, source, *a, **kw)

        with mock.patch.object(R.S, "model", side_effect=model):
            self.check(*self.cook_for_a_player())

    def test_all_models_that_fail_are_found_in_one_pass(self):
        real, made = R.S.model, []

        def model(k, t, source, *a, **kw):
            made.append(Path(source[0]).stem)
            if made[-1] in ("bad", "worse"):
                raise ValueError(f"too many joints in {Path(source[0]).stem}")
            return real(k, t, source, *a, **kw)

        r, mod = self.mod([look("a")])
        (mod / "models").mkdir()
        names = ["bad", "worse", "good"]
        for n in names:
            creature(mod / "models" / f"{n}.glb")
        (mod / "blocks" / "bodies.json").write_text(json.dumps({"format": 1, "bodies": {n: {"model": f"models/{n}.glb"} for n in names}}))
        with mock.patch.object(R.S, "model", side_effect=model), mock.patch.dict(os.environ, {AB.LEAVE_OUT: "1"}):
            report = AB.leaving_out(mod, lambda: R.run(r, self.k, self.t, update_manifest=True, jobs=1))
        self.assertTrue(report["ok"])
        self.assertEqual((made.count("bad"), made.count("worse"), made.count("good")), (1, 1, 2))
        said = json.loads((mod / "assets" / "cooked" / "left-out.json").read_text())
        self.assertEqual(said, {"body bad": "too many joints in bad", "body worse": "too many joints in worse"})


if __name__ == "__main__":
    unittest.main()
