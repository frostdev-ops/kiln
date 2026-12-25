# SPDX-License-Identifier: MIT
"""Everything a mod can put on the player's body, in one mod and through one whole cook, without game files: a part in a place of the mod's own, weighted
to the player's bones and to bones of its own, a line of those that swings, one that a clip moves, a rigid part on one of them, and a region that hides
triangles of the game's head. Every file is written here by a script; the head is the made-up one of test_region.py, in the made-up game of fakegame.py.
What the cook writes is read back by its own readers and, where the C++ readers of Kiln's native side and a compiler are there, by those. And what a
modeller gets wrong, each with the words that help to put it right.

    python3 -m unittest discover -s tools/modelcook/tests -p test_player_body.py
"""
import base64
import json
import shutil
import struct
import subprocess
import unittest
from pathlib import Path
from unittest import mock

import test_boneclip as TC  # sets the import paths
import test_boneset as TB
import test_region as TR
import test_worn as TW
from anicook.graphgen import derive
from cook import boneset as BS, recipe, region as RG, skin as SK, steps
from kfc import mesh as M
from kfc.blob import Decoder
from kfc.util import fnv1a32, guid_bytes, guid_text

MOD, LINE, STILL, CHAIN, quat, rig = TB.MOD, TB.LINE, TB.STILL, TB.CHAIN, TB.quat, TB.rig
NATIVE = TB.TOOLS.parent / "native"
VISUALS = NATIVE / "services" / "visuals"
COMPILER = shutil.which("g++") or shutil.which("clang++")
PRINT = r"""
#include "body_regions_core.h"
#include "own_pose_core.h"
#include <cstdio>
#include <string>
static std::vector<uint8_t> file(const char* path) {
    std::vector<uint8_t> data;
    std::FILE* in = std::fopen(path, "rb");
    for (int c; in && (c = std::fgetc(in)) != EOF;) data.push_back(uint8_t(c));
    if (in) std::fclose(in);
    return data;
}
int main(int argc, char** argv) {
    const char* why = "";
    const std::vector<uint8_t> bones = file(argv[1]);
    kop::Set s;
    if (!kop::Set::parse(bones.data(), bones.size(), s, &why)) return std::printf("bones: %s\n", why), 1;
    std::printf("%u %d %u ", s.number, int(s.swings_only), s.own());
    for (uint8_t b : s.skeleton) std::printf("%02x", b);
    std::printf("\n");
    for (uint32_t i = 0; i < s.own(); ++i)
        std::printf("%u %u %.9g %.9g %.9g %.9g %.9g %.9g %.9g\n", s.parents[i], s.swings[i], s.rest[i].turn[0], s.rest[i].turn[1], s.rest[i].turn[2], s.rest[i].turn[3],
                    s.rest[i].place[0], s.rest[i].place[1], s.rest[i].place[2]);
    for (int f = 2; f < argc; ++f) {
        const std::vector<uint8_t> bytes = file(argv[f]);
        kbr::Region r;
        if (!kbr::parse(bytes.data(), bytes.size(), &r, &why)) return std::printf("region: %s\n", why), 1;
        std::printf("region %u %u %zu", r.group, r.vertices, r.moved.size());
        for (const auto& lod : r.lods) std::printf(" %zu", lod.size());
        std::printf("\n");
    }
}
"""


def part(model="models/part.gltf", **look):
    return {"name": "Piece", "place": "extra", "look": {"model": model, "materials": {"*": TB.fakegame.MATERIAL}, **look}}


class Body(TB.Player):
    """The made-up game with two of the made-up heads in it, both on the player's head slot."""
    mod, cook, cooked = TB.Cooks.mod, TB.Cooks.cook, TB.Cooks.cooked

    @classmethod
    def setUpClass(cls):
        super().setUpClass()
        cls.k.close()
        heads = [TR.head(), TR.head(TR.HEAD_B)]
        cls.k = TB.fakegame.build(cls.dir / "game-with-heads", "client", cls.types, extra=[(TB.PLAYER, TB.HIERARCHY, TB.player_value())],
                                  models=[(m.guid, m.desc, m.data) for m in heads])

    def setUp(self):
        real = M.load_hierarchy
        for p in (mock.patch.object(RG, "slot_models", lambda k, t, shared=None: {"Head": [(TR.HEAD_A, ["Head_A"]), (TR.HEAD_B, ["Head_B"])]}),
                  mock.patch.object(M, "load_hierarchy", lambda k, t, g: TR.hierarchy() if str(g) == TR.HIERARCHY else real(k, t, g))):
            p.start()
            self.addCleanup(p.stop)

    def whole(self):
        """A mod with one of everything."""
        blocks = {"a.json": {"format": 1, "bodyPlaces": {"extra": {"name": "Extra"}}, "bodyRegions": {"sides": {"of": "Head", "volumes": [TR.SIDES]}},
                             "boneSets": {"tufts": {"model": "models/set.gltf", "swing": [CHAIN]}}},
                  "b.json": {"format": 1, "bodyParts": {"soft": part(bones="tufts", hidesRegions=["sides"]),
                                                        "hard": part("models/bead.gltf", bones="tufts", attach="a2")},
                             "boneClips": {"wag": {"gltf": "models/wag.gltf", "set": "tufts"}}}}
        own = LINE + STILL
        root = self.mod(blocks, {"models/set.gltf": {"own": own, "weigh": ()}, "models/part.gltf": {"own": own, "weigh": ("j17_Head", "a0", "a1", "a2", "b0")},
                                 "models/wag.gltf": {"own": own, "weigh": ()}})
        TW.write_gltf(root / "models" / "bead.gltf", {})
        wag = root / "models" / "wag.gltf"
        TC.animate(wag, wag={"j17_Head": TC.turns(wag, "j17_Head", quat((1, 0, 0), 25)), "b0": TC.turns(wag, "b0", quat((0, 1, 0), 40))})
        return root

    def files(self, root):
        """{path in the mod: bytes} of what a cook wrote; the reports say when and where they were made, and are left out."""
        return {f.relative_to(root).as_posix(): f.read_bytes() for f in sorted((root / "assets").rglob("*")) if f.is_file() and not f.name.startswith("cook-report")}


class Whole(Body):
    def test_one_mod_with_everything_cooks_and_says_what_it_made(self):
        root = self.whole()
        report = self.cook(root)
        self.assertTrue(report["ok"], report)
        self.assertEqual(sorted(s["op"] for s in report["steps"]), ["boneClip", "boneSet", "model", "model", "region"])
        self.assertEqual([w for s in report["steps"] for w in s.get("warnings", []) if "bone" in w or "joint" in w], [])
        shape = guid_text(TR.parsed(volumes=[TR.SIDES]).shape_id())
        cooked = {n.removeprefix("assets/cooked/") for n in self.files(root) if n.startswith("assets/cooked/")}
        self.assertEqual({n for n in cooked if not n.endswith((".bin", ".blob", ".model.json"))},
                         {"tufts.kbones", "tufts.skeleton", "wag.kbclip", f"{TR.HEAD_A}.{shape}.region", f"{TR.HEAD_B}.{shape}.region"})
        guid = derive(MOD, "bone-set", "tufts")
        d, side = self.cooked(root, "models_part")
        self.assertEqual((d["hierarchy"], d["hierarchyJointCount"], d["skinningMap"][:5]), (guid, 106, [17, 105, 0, 0, 0]))
        self.assertEqual(side["boneSet"]["number"], fnv1a32(f"{MOD}:tufts".encode()))
        self.assertEqual(self.cooked(root, "models_bead")[1]["attach"], "a2")
        # what the manifest serves: the models and the set's skeleton. The region files and the clip are Kiln's own to read
        served = {e["file"] for e in json.loads((root / "assets" / "assets.json").read_text())["entries"]}
        self.assertEqual({f for f in served if not f.endswith((".bin", ".blob"))}, {"cooked/tufts.skeleton"})

    def test_two_folders_two_cooks_the_same_bytes(self):
        a, b = self.whole(), self.whole()
        self.cook(a)
        first = self.files(a)
        self.cook(b)
        self.assertEqual(first, self.files(b), "another folder")
        self.cook(a)
        self.assertEqual(first, self.files(a), "again")
        path, doc = recipe.looks_recipe(a)
        self.assertFalse(recipe.needs_cook(path, doc))

    def test_the_models_and_the_game_stay_as_they_are_without_any_of_it(self):
        """A part in one of the game's slots, with and without the new blocks beside it: the same model, byte for byte."""
        plain = {"a.json": {"bodyParts": {"p": {"name": "P", "part": "Head", "look": {"model": "models/p.gltf", "materials": {"*": TB.fakegame.MATERIAL}}}}}}
        beside = {**plain, "b.json": {"bodyRegions": {"sides": {"of": "Head", "volumes": [TR.SIDES]}}, "boneSets": {"tufts": {"model": "models/set.gltf"}}}}
        files = {"models/p.gltf": {"weigh": ("j17_Head",)}, "models/set.gltf": {"own": LINE, "weigh": ()}}
        one, two = self.mod(plain, files), self.mod(beside, files)
        self.cook(one)
        self.cook(two)
        for n in ("models_p.bin", "models_p.blob", "models_p.model.json"):
            self.assertEqual((one / "assets/cooked" / n).read_bytes(), (two / "assets/cooked" / n).read_bytes(), n)
        self.assertEqual([n for n in self.files(one) if n.endswith((".region", ".kbones", ".skeleton", ".kbclip"))], [])

    @unittest.skipUnless((VISUALS / "own_pose_core.h").is_file() and COMPILER, "no native readers in this tree, or no compiler")
    def test_the_native_readers_take_the_files(self):
        root = self.whole()
        self.cook(root)
        out = root / "assets" / "cooked"
        (root / "print.cpp").write_text(PRINT)
        subprocess.run([COMPILER, "-std=c++20", "-pthread", "-I", str(VISUALS), "-I", str(NATIVE / "core" / "abi"), str(root / "print.cpp"), "-o", str(root / "print")], check=True)
        regions = sorted(out.glob("*.region"))
        ran = subprocess.run([str(root / "print"), str(out / "tufts.kbones"), *map(str, regions)], capture_output=True, text=True)
        self.assertEqual(ran.returncode, 0, ran.stdout)
        lines = ran.stdout.splitlines()
        s = BS.read(root / "models/set.gltf", self.player, MOD, "tufts", [CHAIN])
        self.assertEqual(lines[0], f"{s.number} 0 4 {guid_bytes(s.guid).hex()}")
        for i, line in enumerate(lines[1:5]):
            parent, swings, *v = line.split()
            self.assertEqual((int(parent), int(swings)), (s.parents[i], int(BS.GAME_JOINTS + i in s.swinging)))
            pos, rot = s.rest[i]
            for a, b in zip([*rot, *pos], map(float, v), strict=True):
                self.assertAlmostEqual(a, b, places=5)
        self.assertEqual(len(regions), 2)
        for f, line in zip(regions, lines[5:], strict=True):
            r = RG.decode(f.read_bytes())
            self.assertEqual(line, " ".join(map(str, ["region", r["group"], r["patch_vertices"], len(r["moved"]), *map(len, r["lods"])])))


class Mistakes(Body):
    """What a modeller gets wrong. Every message names the file and the bone, and says what to do."""

    def says(self, text, blocks=None, **files):
        own = LINE + STILL
        root = self.mod({"a.json": {"bodyPlaces": {"extra": {"name": "Extra"}}, "boneSets": {"tufts": {"model": "models/set.gltf", "swing": [CHAIN]}},
                                    **(blocks or {"bodyParts": {"soft": part(bones="tufts")}})}},
                        {"models/set.gltf": {"own": own, "weigh": (), **files.get("set", {})}, "models/part.gltf": {"own": own, "weigh": ("a0",), **files.get("part", {})}})
        for change in files.get("then", ()):
            change(root)
        with self.assertRaises((recipe.RecipeError, steps.StepError, SK.SkinError)) as e:
            self.cook(root)
        self.assertRegex(str(e.exception), text)
        self.assertNotIn("\n", str(e.exception))

    def test_a_wrong_bone_name(self):
        self.says(r"part.gltf.*'tuft' has weights and is neither.*\(a0, a1, a2, b0\): add the bone to the set's file, or take its weight off", part={
            "own": [*LINE, *STILL, ("tuft", "j17_Head", (0, 0.1, 0))], "weigh": ("tuft",)})
        self.says(r"boneSets.tufts.swing\[0\].tipJoint: 'a9' is no bone of your own in set.gltf \(a0, a1, a2, b0\)",
                  {"boneSets": {"tufts": {"model": "models/set.gltf", "swing": [dict(CHAIN, tipJoint="a9")]}}})
        self.says(r"attach: 'a9' is neither a bone of the set \(a0, a1, a2, b0\) nor a slot", {"bodyParts": {"hard": part("models/bead.gltf", bones="tufts", attach="a9")}},
                  then=[lambda root: TW.write_gltf(root / "models" / "bead.gltf", {})])

    def test_a_bone_between_two_of_the_games(self):
        self.says(r"set.gltf: the player's bone 'j17_Head' hangs on your bone 'b9': a bone of the player's never hangs on one of yours", set={
            "own": [*LINE, *STILL, ("b9", "j8", (0, 0, 0))], "hang": {"j17_Head": "b9"}})

    def test_weights_on_nothing(self):
        def bare(root):
            f = root / "models" / "part.gltf"
            doc = json.loads(f.read_text())
            for p in doc["meshes"][0]["primitives"]:
                view = doc["bufferViews"][doc["accessors"][p["attributes"]["WEIGHTS_0"]]["bufferView"]]
                head, _, data = doc["buffers"][0]["uri"].partition(",")
                blob = bytearray(base64.b64decode(data))
                blob[view["byteOffset"]:view["byteOffset"] + 16] = bytes(16)  # the first vertex
                doc["buffers"][0]["uri"] = head + "," + base64.b64encode(bytes(blob)).decode()
            f.write_text(json.dumps(doc))
        self.says(r"part.gltf, primitive 0: vertex 0 has no weight.*Weight every vertex", then=[bare])

    def test_a_size_that_is_not_1(self):
        self.says(r"set.gltf: bone 'b0' is not at scale 1: .*Ctrl\+A, All Transforms", set={
            "own": [*LINE, ("b0", "j1_Pelvis", {"translation": [0.05, 0, -0.1], "scale": [2, 2, 2]})]})

    def test_a_second_root(self):
        def beside(root):  # an armature with a bone that hangs on nothing, and no skin that would name it
            f = root / "models" / "set.gltf"
            doc = json.loads(f.read_text())
            doc["nodes"][0]["children"].append(len(doc["nodes"]))
            doc["nodes"].append({"name": "c0", "children": [len(doc["nodes"]) + 1]})
            doc["nodes"].append({"name": "c1"})
            f.write_text(json.dumps(doc))
        root = self.whole()
        beside(root)
        said = next(s for s in self.cook(root)["steps"] if s["op"] == "boneSet")["warnings"]
        self.assertEqual(len(said), 1, said)
        self.assertRegex(said[0], r"set.gltf: 'c0', 'c1' hang on no bone of the player's, so they are no bones of the set: parent them to one")
        # a bone of that kind with weight on it is refused where the weight is
        self.says(r"'c0' has weights and is neither", then=[beside], part={"own": [*LINE, *STILL, ("c0", "j0", (0, 0, 0))], "weigh": ("c0",)})

    def test_a_clip_of_another_skeleton(self):
        def other(root):
            f = root / "models" / "wag.gltf"
            f.write_text(json.dumps({"asset": {"version": "2.0"}, "scene": 0, "scenes": [{"nodes": [0]}], "nodes": [{"name": "Hips", "children": [1]}, {"name": "Head"}]}))
            TC.animate(f, wag={"Hips": TC.turns(f, "Hips", quat((1, 0, 0), 25)), "Head": TC.turns(f, "Head", quat((1, 0, 0), 25))})
        self.says(r"boneClips.wag: 'wag' of wag.gltf moves none of the bones the clip may move: it moves 'Hips', 'Head', which are no bone of the player's\. "
                  r"Animate the skeleton `kiln skeleton player` writes", {"boneClips": {"wag": {"gltf": "models/wag.gltf"}}}, then=[other])
        self.says(r"boneClips.wag.animation: wag.gltf has no animation 'wave' \(it has wag\)", {"boneClips": {"wag": {"gltf": "models/wag.gltf", "animation": "wave"}}}, then=[other])

    def test_the_games_body_left_in_a_file_is_said(self):
        root = self.whole()
        for name in ("set", "wag"):
            f = root / "models" / f"{name}.gltf"
            doc = json.loads(f.read_text())
            doc["nodes"][0]["children"].append(len(doc["nodes"]))
            doc["nodes"].append({"name": "reference_body", "mesh": 0})
            f.write_text(json.dumps(doc))
        said = [w for s in self.cook(root)["steps"] for w in s.get("warnings", []) if "reference_body" in w]
        self.assertEqual(len(said), 2, said)
        self.assertTrue(all("the game's own body" in w and "delete it" in w for w in said))

    def test_a_later_definition_of_a_name_is_the_one_that_counts(self):
        """As in the block loader: the game would look for the later file's bones."""
        root = self.whole()
        rig(root / "models" / "other.gltf", own=LINE, weigh=())
        TC.animate(root / "models" / "other.gltf", nod={"j17_Head": TC.turns(root / "models" / "other.gltf", "j17_Head", quat((0, 0, 1), 10))})
        (root / "blocks" / "c.json").write_text(json.dumps({"boneSets": {"tufts": {"model": "models/other.gltf"}}, "boneClips": {"wag": {"gltf": "models/other.gltf"}}}))
        self.assertEqual([(st["model"], "swing" in st) for st in BS.steps_from_blocks(root)], [("models/other.gltf", False)])
        self.assertEqual([(st["gltf"], "set" in st) for st in TC.BC.steps_from_blocks(root)], [("models/other.gltf", False)])


if __name__ == "__main__":
    unittest.main()
