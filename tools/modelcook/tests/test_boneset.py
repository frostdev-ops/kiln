# SPDX-License-Identifier: MIT
"""Bones of a mod's own on the player's skeleton (cook/boneset.py, blocks/*.json "boneSets") without game files: a made-up 102-bone player
skeleton in the made-up game of tests/fakegame.py, set files with made-up bones below it, cooked through cook.json and decoded with tools/kfc.
The .kbones file, the numbers and GUIDs a set goes by, the joints a model on a set is skinned to, a set that only swings (the player's own
pose) and one with a pose of its own, and every refusal.

    python3 -m unittest discover -s tools/modelcook/tests -p test_boneset.py
"""
import hashlib
import json
import math
import struct
import sys
import tempfile
import unittest
from pathlib import Path

HERE = Path(__file__).resolve().parent
TOOLS = HERE.parent.parent
sys.path[:0] = [str(HERE), str(HERE.parent), str(TOOLS / "kfc"), str(TOOLS / "kfc" / "tests"), str(TOOLS / "animcook")]

import fakegame  # noqa: E402
from anicook.graphgen import derive  # noqa: E402
from cook import bodybones as B, boneset as BS, chains as CH, gltf as G, recipe, skin as SK, steps  # noqa: E402
from kfc import animgraph  # noqa: E402
from kfc.blob import Decoder  # noqa: E402
from kfc.util import fnv1a32, guid_bytes  # noqa: E402
from test_cloth_model import write_gltf  # noqa: E402

PLAYER = steps.PLAYER_SKELETON
MOD = "own-mod"
HIERARCHY = "keen::ModelHierarchyResource"


def quat(axis, deg):
    s = math.sin(math.radians(deg) / 2)
    n = math.sqrt(sum(a * a for a in axis))
    return (axis[0] / n * s, axis[1] / n * s, axis[2] / n * s, math.cos(math.radians(deg) / 2))


# a made-up player: a binary tree of 102 joints a few centimetres apart, two of them turned. Game space (x mirrored from glTF).
PARENTS = [0xFFFF] + [(j - 1) // 2 for j in range(1, 102)]
PLACES = [(0.0, 0.0, 0.0)] + [(0.02 * (j % 5 - 2), 0.3 if j < 8 else 0.03, 0.01 * (j % 3)) for j in range(1, 102)]
TURNS = [(0.0, 0.0, 0.0, 1.0)] * 102
TURNS[1], TURNS[17] = quat((0, 0, 1), 20), quat((0, 1, 0), 35)


def player_value():
    return animgraph.skeleton_value(PLAYER, [B.name(j) for j in range(102)], PARENTS, PLACES, TURNS)[0]


def mirrored(t, q):
    """A game-space local transform in glTF's axes."""
    return {"translation": [-t[0], t[1], t[2]], "rotation": [q[0], -q[1], -q[2], q[3]]}


def rig(path, own=(), weigh=("j17_Head",), moved=None, hang=None, rename=None, drop=(), extra=()):
    """A set or model file as an editor saves one: an armature node over the 102 bones, `own` bones [(name, parent name, glTF translation)],
    a camera on the head, and a body mesh with a quad rigid on each bone in `weigh`. moved: {bone: glTF translation added}; hang: {bone:
    another parent}; rename: {bone: new name}; drop: bones left out; extra: nodes [(parent name, node)]."""
    moved, hang, rename = moved or {}, hang or {}, rename or {}
    def under(j):  # the parent an editor leaves a bone on when the one between is deleted
        p = PARENTS[j]
        while B.name(p) in drop:
            p = PARENTS[p]
        return B.name(p)
    bones = [(B.name(j), None if j == 0 else under(j), mirrored(PLACES[j], TURNS[j])) for j in range(102) if B.name(j) not in drop]
    bones += [(n, p, t if isinstance(t, dict) else {"translation": list(t)}) for n, p, t in own]
    nodes = [{"name": "Armature", "children": []}]
    at = {}
    for name, _, trs in bones:
        at[name] = len(nodes)
        node = {"name": rename.get(name, name), "children": [], **{k: list(v) for k, v in trs.items()}}
        if name in moved:
            node["translation"] = [a + b for a, b in zip(node.get("translation", [0, 0, 0]), moved[name])]
        nodes.append(node)
    for name, parent, _ in bones:
        parent = hang.get(name, parent)
        nodes[0 if parent is None else at[parent]]["children"].append(at[name])
    for parent, node in [("j17_Head", {"name": "eye_view", "camera": 0}), *extra]:
        nodes[at[parent]]["children"].append(len(nodes))
        nodes.append(dict(node))
    world = G.world_matrices(nodes)
    skin = [at[n] for n, _, _ in bones]
    pos, idx, joints, weights = [], [], [], []
    for name in weigh:
        w = world[at[name]]
        base = len(pos)
        for dx, dy in ((-0.02, -0.02), (0.02, -0.02), (-0.02, 0.02), (0.02, 0.02)):
            pos.append((w[0][3] + dx, w[1][3] + dy, w[2][3]))
            joints.append((skin.index(at[name]), 0, 0, 0))
            weights.append((1.0, 0, 0, 0))
        idx += [base, base + 1, base + 2, base + 2, base + 1, base + 3]
    if not weigh:  # a set's file needs no mesh: the bones alone
        Path(path).parent.mkdir(parents=True, exist_ok=True)
        return Path(path).write_text(json.dumps({"asset": {"version": "2.0"}, "scene": 0, "scenes": [{"nodes": [0]}],
                                                 "nodes": nodes})) and Path(path)
    nodes[0]["children"].append(len(nodes))
    nodes.append({"name": "body", "mesh": 0, "skin": 0})

    def ibm(w):
        try:
            return CH.inv_rigid(w)
        except ZeroDivisionError:
            return w
    Path(path).parent.mkdir(parents=True, exist_ok=True)
    write_gltf(path, [[{"positions": pos, "indices": idx, "joints": joints, "weights": weights}]], nodes, skins=[{"joints": skin, "ibm": [ibm(world[n]) for n in skin]}])
    return Path(path)


# a line of three bones hanging from the head, and one bone on the pelvis that does not swing
LINE = [("a0", "j17_Head", (0.0, 0.1, -0.05)), ("a1", "a0", (0.0, -0.12, -0.04)), ("a2", "a1", {"translation": [0.0, -0.12, -0.02], "rotation": list(quat((1, 0, 0), 15))})]
STILL = [("b0", "j1_Pelvis", (0.05, 0.0, -0.1))]
CHAIN = {"rootJoint": "a0", "tipJoint": "a2", "particleMassKg": 0.1, "damping": 0.1, "stiffness": 100.0, "bendStiffness": 10.0, "particleRadius": 0.02,
         "colliders": [{"type": "sphere", "x": 0.0, "y": 1.0, "z": 0.0, "radius": 0.1, "joint": "j17_Head"}]}


class Player(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.tmp = tempfile.TemporaryDirectory()
        cls.dir = Path(cls.tmp.name)
        cls.types = fakegame.types()
        cls.k = fakegame.build(cls.dir / "game", "client", cls.types, extra=[(PLAYER, HIERARCHY, player_value())])
        cls.player = steps.player_target(cls.k, cls.types)
        cls.n = 0

    @classmethod
    def tearDownClass(cls):
        cls.k.close()
        cls.tmp.cleanup()

    def folder(self):
        type(self).n += 1
        return self.dir / f"m{self.n}"

    def read(self, swing=(), name="tufts", **kw):
        kw.setdefault("own", LINE)
        return BS.read(rig(self.folder() / "set.gltf", **kw), self.player, MOD, name, swing, where=f"blocks/x.json: boneSets.{name}")

    def refused(self, said, **kw):
        with self.assertRaisesRegex(BS.BoneSetError, said):
            self.read(**kw)


class Sets(Player):
    def test_the_players_skeleton_has_its_parents_and_the_file_read_back_is_the_games(self):
        self.assertEqual(self.player.parents[:4], [None, 0, 0, 1])
        s = self.read()
        self.assertEqual((s.names, s.parents, s.warnings), (["a0", "a1", "a2"], [17, 102, 103], []))
        # the rest of a bone on the head is against the game's head: that the file's armature has a head bone of its own changes nothing
        head = self.player.bind[17]
        a0 = CH.mul(head, [[*r, p] for r, p in zip(CH.quat_matrix(s.rest[0][1]), s.rest[0][0])] + [[0, 0, 0, 1]])
        for r in range(3):
            self.assertAlmostEqual(a0[r][3], s.bind[0][r][3], places=5)

    def test_numbers_and_guids(self):
        s = self.read()
        self.assertEqual((s.full, s.number, s.guid), (f"{MOD}:tufts", fnv1a32(f"{MOD}:tufts".encode()), derive(MOD, "bone-set", "tufts")))
        renamed = BS.read(rig(self.folder() / "set.gltf", own=LINE), self.player, MOD, "puffs", [], was="tufts")
        self.assertEqual((renamed.guid, renamed.full), (s.guid, f"{MOD}:puffs"))

    def test_the_kbones_file(self):
        s = self.read(own=LINE + STILL, swing=[CHAIN])
        data = s.file()
        magic, version, game, own, flags, guid, cloth, number = struct.unpack_from("<4sHHHH16s16sI", data)
        self.assertEqual((magic, version, game, own, flags, guid, cloth, number), (b"KBN1", 1, 102, 4, 0, guid_bytes(s.guid), bytes(16), s.number))
        rows = [struct.unpack_from("<HH4f3f3fI", data, 48 + 48 * i) for i in range(own)]
        self.assertEqual([(r[0], r[1]) for r in rows], [(17, 1), (102, 1), (103, 1), (1, 0)])
        for i, r in enumerate(rows):
            self.assertEqual(data[r[12]:data.index(b"\0", r[12])].decode(), s.names[i])
            self.assertEqual(r[9:12], (1.0, 1.0, 1.0))
            for a, b in zip(r[2:6], s.rest[i][1]):
                self.assertAlmostEqual(a, b, places=6)
            for a, b in zip(r[6:9], s.rest[i][0]):
                self.assertAlmostEqual(a, b, places=6)
        self.assertEqual(rows[0][12], 48 + 48 * 4)
        self.assertEqual(data, self.read(own=LINE + STILL, swing=[CHAIN]).file(), "the same file cooks to the same bytes")
        only = self.read(swing=[CHAIN])
        self.assertTrue(only.swings_only)
        self.assertEqual(struct.unpack_from("<H", only.file(), 10)[0], 1)

    def test_a_set_that_only_swings_is_the_players_skeleton_and_any_other_has_its_own(self):
        only = self.read(swing=[CHAIN]).target(self.player)
        self.assertEqual((only.guid, only.joint_count, len(only), only.game_joints), (PLAYER, 102, 105, 102))
        self.assertEqual(only.bone_set["swingsOnly"], True)
        s = self.read(own=LINE + STILL, swing=[CHAIN])
        own = s.target(self.player)
        self.assertEqual((own.guid, own.joint_count, own.game_guid), (s.guid, 106, PLAYER))
        self.assertEqual(own.bone_set, {"name": s.full, "number": s.number, "hash": hashlib.sha256(s.file()).hexdigest(), "swingsOnly": False, "notSwinging": ["b0"]})
        self.assertEqual(own.names[102:], ["a0", "a1", "a2", "b0"])

    def test_moved_bones_of_the_players_are_warned_about_and_a_mesh_or_camera_is_no_bone(self):
        s = self.read(moved={"j15_Chest": (0.0, 0.01, 0.0)}, extra=[("j15_Chest", {"name": "lamp", "mesh": 0})])
        self.assertEqual(s.names, ["a0", "a1", "a2"])
        self.assertEqual(len(s.warnings), 1)
        self.assertIn("more than 2 mm", s.warnings[0])

    def test_refusals_name_the_bone(self):
        self.refused(r"j15_Chest.* missing", drop=("j101", "j100", "j15_Chest"), own=[("a0", "j17_Head", (0, 0.1, 0))])
        self.refused(r"'j41' hangs on 'j17_Head'", hang={"j41": "j17_Head"})
        self.refused(r"'j17_Head' hangs on your bone 'b9'", own=[("b9", "j8", (0, 0, 0))], hang={"j17_Head": "b9"})
        self.refused("no bone of your own", own=[])
        self.refused(r"'tip\.001'.*rename", own=[("tip.001", "j17_Head", (0, 0.1, 0))])
        self.refused(r"'j5x'", own=[("j5x", "j17_Head", (0, 0.1, 0))])
        self.refused(r"two bones are named 'a0'", own=[*LINE, ("c0", "j1_Pelvis", (0, 0, 0))], rename={"c0": "a0"})
        self.refused(r"two bones stand for j17_Head", own=[("c0", "j1_Pelvis", (0, 0, 0))], rename={"c0": "j17"})
        self.refused(r"'a0' is not at scale 1", own=[("a0", "j17_Head", {"translation": [0, 0.1, 0], "scale": [2, 2, 2]})])
        many = [(f"c{i}", "j1_Pelvis", (0, 0.001 * i, 0)) for i in range(154)]
        self.refused("154 bones of your own", own=many, weigh=())
        self.assertEqual(len(self.read(own=many[:153], weigh=()).names), 153)

    def test_a_skin_joint_that_hangs_on_nothing_of_the_players_is_refused(self):
        path = rig(self.folder() / "set.gltf", own=LINE)
        doc = json.loads(path.read_text())
        doc["nodes"].append({"name": "loose"})
        doc["scenes"][0]["nodes"].append(len(doc["nodes"]) - 1)
        doc["skins"][0]["joints"].append(len(doc["nodes"]) - 1)
        path.write_text(json.dumps(doc))
        with self.assertRaisesRegex(BS.BoneSetError, "'loose' hangs on no bone of the player's"):
            BS.read(path, self.player, MOD, "tufts")

    def test_refusals_of_the_swinging_lines(self):
        at = "blocks/x.json: boneSets.tufts.swing"
        self.refused(rf"{at}\[0\].rootJoint: 'j8' is a bone of the player's", swing=[dict(CHAIN, rootJoint="j8", tipJoint="j17_Head", colliders=[])])
        self.refused(rf"{at}\[0\].tipJoint: 'a9' is no bone of your own", swing=[dict(CHAIN, tipJoint="a9")])
        self.refused(rf"{at}\[0\].colliders\[0\].joint: 'nothing' is no bone of the set", swing=[dict(CHAIN, colliders=[dict(CHAIN["colliders"][0], joint="nothing")])])
        self.refused("a bone of your own, and every bone of this set swings", swing=[dict(CHAIN, colliders=[dict(CHAIN["colliders"][0], joint="a1")])])
        self.refused(rf"{at}: a list", swing={"rootJoint": "a0"})
        # with a bone that stays still the set has a pose of its own, and a ball may follow it
        self.assertTrue(self.read(own=LINE + STILL, swing=[dict(CHAIN, colliders=[dict(CHAIN["colliders"][0], joint="b0")])]))


def look(model, slot="head", **kw):
    return {"name": "Piece", "slot": slot, "look": {"model": model, "materials": {"*": fakegame.MATERIAL}, **kw}}


class Cooks(Player):
    """Whole mods, cooked as a player's machine cooks them."""

    def mod(self, blocks, files, physics=None):
        root = self.folder()
        (root / "blocks").mkdir(parents=True)
        (root / "assets").mkdir()  # the looks' recipe lies there, and its paths go through it
        (root / "kiln.mod.json").write_text(json.dumps({"id": MOD, "version": "1.0.0", "side": "both", "clients": "mod"}))
        for name, doc in blocks.items():
            (root / "blocks" / name).write_text(json.dumps(doc))
        for name, kw in files.items():
            rig(root / name, **kw)
        if physics:
            (root / "assets" / "physics.json").write_text(json.dumps({"format": 1, "models": physics}))
        return root

    def cook(self, root, k=None):
        path, doc = recipe.looks_recipe(root)
        return recipe.run(path, k or self.k, self.types, update_manifest=True, given=doc)

    def cooked(self, root, stem):
        out = root / "assets" / "cooked"
        d = Decoder(self.types).decode("keen::RenderModel", (out / f"{stem}.bin").read_bytes())
        return d, json.loads((out / f"{stem}.model.json").read_text())

    def test_a_set_that_only_swings_cooks_its_models_on_the_players_skeleton(self):
        root = self.mod({"a.json": {"boneSets": {"tufts": {"model": "models/set.gltf", "swing": [CHAIN]}},
                                    "cosmetics": {"plume": look("models/plume.gltf", bones="tufts")}}},
                        {"models/set.gltf": {"own": LINE, "weigh": ()}, "models/plume.gltf": {"own": LINE, "weigh": ("j17_Head", "a0", "a1", "a2")}})
        report = self.cook(root)
        self.assertTrue(report["ok"], report)
        self.assertEqual([s["op"] for s in report["steps"]], ["model", "boneSet"])
        self.assertEqual((report["steps"][1]["name"], report["steps"][1]["bones"], report["steps"][1]["swinging"]), (f"{MOD}:tufts", 3, 3))
        data = (root / "assets" / "cooked" / "tufts.kbones").read_bytes()
        d, side = self.cooked(root, "models_plume")
        self.assertEqual((d["hierarchy"], d["hierarchyJointCount"]), (PLAYER, 102))
        self.assertEqual(d["skinningMap"], [17, 0, 0, 0])
        self.assertEqual(CH.u8_list(d["chain"]["anchorHierarchyJoints"]), [17])
        self.assertEqual(CH.u8_list(d["chain"]["joints"]), [1, 2, 3])
        self.assertEqual(side["boneSet"], {"name": f"{MOD}:tufts", "number": fnv1a32(f"{MOD}:tufts".encode()), "hash": hashlib.sha256(data).hexdigest(), "swingsOnly": True})
        self.assertNotIn("physics", side, "a set's lines are asked for by nothing")
        self.assertEqual(side["skeleton"], PLAYER)
        before = {f.name: f.read_bytes() for f in (root / "assets" / "cooked").iterdir() if f.suffix in (".bin", ".blob", ".kbones")}
        self.cook(root)
        self.assertEqual(before, {f.name: f.read_bytes() for f in (root / "assets" / "cooked").iterdir() if f.suffix in (".bin", ".blob", ".kbones")})
        path, doc = recipe.looks_recipe(root)
        self.assertFalse(recipe.needs_cook(path, doc))
        rig(root / "models" / "set.gltf", own=LINE, weigh=(), moved={"a2": (0, 0.01, 0)})
        self.assertTrue(recipe.needs_cook(path, doc), "the set's file is one of the cook's sources")

    def test_a_set_with_a_still_bone_has_a_skeleton_of_its_own(self):
        root = self.mod({"a.json": {"boneSets": {"tufts": {"model": "models/set.gltf", "swing": [CHAIN]}},
                                    "cosmetics": {"full": look("models/full.gltf", bones=f"{MOD}:tufts"), "knot": look("models/knot.gltf", bones="tufts")}}},
                        {"models/set.gltf": {"own": LINE + STILL, "weigh": ()}, "models/full.gltf": {"own": LINE + STILL, "weigh": ("a0", "a2", "b0")},
                         "models/knot.gltf": {"own": LINE + STILL, "weigh": ("b0",)}})
        self.assertTrue(self.cook(root)["ok"])
        guid = derive(MOD, "bone-set", "tufts")
        d, side = self.cooked(root, "models_full")
        self.assertEqual((d["hierarchy"], d["hierarchyJointCount"]), (guid, 106))
        self.assertEqual(d["skinningMap"], [17, 105, 0, 0, 0])
        self.assertEqual((side["boneSet"]["swingsOnly"], side["boneSet"]["notSwinging"]), (False, ["b0"]))
        d, side = self.cooked(root, "models_knot")
        self.assertEqual((d["skinningMap"], d["chain"]), ([105], None), "a model takes the lines it has weight on")
        self.assertEqual(side["skeleton"], guid)

    def test_a_set_with_a_pose_of_its_own_gets_a_copy_of_the_players_skeleton(self):
        root = self.mod({"a.json": {"boneSets": {"tufts": {"model": "models/set.gltf", "swing": [CHAIN]}}, "cosmetics": {}}},
                        {"models/set.gltf": {"own": LINE + STILL, "weigh": ()}})
        report = self.cook(root)
        self.assertTrue(report["ok"], report)
        guid = derive(MOD, "bone-set", "tufts")
        self.assertEqual(report["steps"][0]["skeleton"], guid)
        entries = json.loads((root / "assets" / "assets.json").read_text())["entries"]
        self.assertEqual(entries, [{"kind": "resource", "guid": guid, "type": HIERARCHY, "part": 0, "file": "cooked/tufts.skeleton", "mode": "new"}])
        ht = self.types.get(HIERARCHY)
        d = Decoder(self.types).decode(ht, (root / "assets" / "cooked" / "tufts.skeleton").read_bytes())
        game = self.player.hierarchy
        self.assertEqual((d["hierarchyId"], d["jointCount"], len(d["defaultPoseJoints"]), d["defaultPose"]["alignedJointCount"], len(d["defaultPose"]["data"])),
                         (guid, 106, 108, 108, 324))
        for field in ("jointNames", "jointParentIndices", "skinToJointMatrices", "defaultPoseJoints"):
            self.assertEqual(d[field][:102], game[field][:102], field)
        for block in range(3):
            self.assertEqual(d["defaultPose"]["data"][108 * block:108 * block + 102], game["defaultPose"]["data"][104 * block:104 * block + 102], block)
        self.assertEqual(d["unbendableJoints"], game["unbendableJoints"])
        self.assertEqual(d["jointParentIndices"][102:], [17, 102, 103, 1])
        self.assertEqual(d["jointNames"][102:], [animgraph.joint_name_hash(n) for n in ("a0", "a1", "a2", "b0")])
        # the rest the game starts the pose from, and what takes a vertex back to its bone, are the file's
        s = self.read(own=LINE + STILL, swing=[CHAIN])
        for i, (pos, rot) in enumerate(s.rest):
            j = d["defaultPoseJoints"][102 + i]
            for a, b in zip([*j["position"].values(), *j["orientation"].values()], [*pos, *rot]):
                self.assertAlmostEqual(a, b, places=6)
            back = CH.mul(CH.matrix_of(d["skinToJointMatrices"][102 + i]), s.bind[i])
            for r in range(3):
                for c in range(4):
                    self.assertAlmostEqual(back[r][c], 1.0 if r == c else 0.0, places=5)
            self.assertEqual(struct.unpack("<4f", bytes(d["defaultPose"]["data"][102 + i]["data"])), tuple(CH.f32(x) for x in rot))
        # a set that comes to swing only has no skeleton any more
        (root / "blocks" / "a.json").write_text(json.dumps({"boneSets": {"tufts": {"model": "models/set.gltf", "swing": [CHAIN, dict(CHAIN, rootJoint="b0", tipJoint="b1", colliders=[])]}}}))
        rig(root / "models" / "set.gltf", own=LINE + STILL + [("b1", "b0", (0.0, -0.1, 0.0))], weigh=())
        report = self.cook(root)
        self.assertNotIn("skeleton", report["steps"][0])
        self.assertEqual([o["file"] for o in report["outputs"]], ["cooked/tufts.kbones"])

    def test_a_server_cooks_the_same_set_file(self):
        blocks = {"a.json": {"boneSets": {"tufts": {"model": "models/set.gltf", "swing": [CHAIN]}}, "cosmetics": {"plume": look("models/set.gltf", bones="tufts")}}}
        files = {"models/set.gltf": {"own": LINE, "weigh": ("a0",)}}
        client, server = self.mod(blocks, files), self.mod(blocks, files)
        held = {"a.json": {"boneSets": {"tufts": {"model": "models/set.gltf", "swing": [CHAIN]}}}}
        held_files = {"models/set.gltf": {"own": LINE + STILL, "weigh": ()}}
        mine, theirs = self.mod(held, held_files), self.mod(held, held_files)
        self.assertTrue(self.cook(client)["ok"])
        k = fakegame.build(self.folder() / "server", "server", self.types, extra=[(PLAYER, HIERARCHY, player_value())])
        try:
            report = self.cook(server, k)
            self.assertTrue(self.cook(theirs, k)["ok"])
        finally:
            k.close()
        self.assertTrue(report["ok"], report)
        for f in ("assets/cooked/tufts.kbones",):
            self.assertEqual((client / f).read_bytes(), (server / f).read_bytes())
        self.assertEqual((client / "assets/assets.json").read_bytes(), (server / "assets/assets.json").read_bytes())
        self.assertTrue(self.cook(mine)["ok"])
        for f in ("assets/cooked/tufts.kbones", "assets/cooked/tufts.skeleton", "assets/assets.json"):
            self.assertEqual((mine / f).read_bytes(), (theirs / f).read_bytes(), f)

    def test_refusals_of_a_mod(self):
        def refused(said, looks, physics=None, sets=None, files=None):
            root = self.mod({"a.json": {"boneSets": sets or {"tufts": {"model": "models/set.gltf", "swing": [CHAIN]}}, "cosmetics": looks}},
                            files or {"models/set.gltf": {"own": LINE, "weigh": ("a0",)}, "models/p.gltf": {"own": LINE, "weigh": ("a0",)}}, physics)
            with self.assertRaisesRegex((recipe.RecipeError, SK.SkinError), said):
                self.cook(root)

        refused(r"bones 'puffs': this mod has no bone set of that name \(it has tufts\)", {"x": look("models/p.gltf", bones="puffs")})
        refused(r"bones 'other:tufts'.*its own mod", {"x": look("models/p.gltf", bones="other:tufts")})
        refused(r"models/p.gltf.*one file is cooked on one skeleton", {"x": look("models/p.gltf", bones="tufts"), "y": look("models/p.gltf", slot="feet")})
        refused(r"the model is on the bone set own-mod:tufts.*\"swing\"", {"x": look("models/p.gltf", bones="tufts")},
                physics={"models/p.gltf": {"chains": [dict(CHAIN, colliders=[])]}})
        refused(r"blocks/a.json: boneSets.tufts: set.gltf: it has no bone of your own", {"x": look("models/p.gltf", bones="tufts")},
                files={"models/set.gltf": {"weigh": ("j17_Head",)}, "models/p.gltf": {"weigh": ("j17_Head",)}})
        # a mesh weighted to a bone the set has not got
        refused("'z9' has weights and is neither a bone of the player's nor one of the set's \\(a0, a1, a2\\): add the bone", {"x": look("models/p.gltf", bones="tufts")},
                files={"models/set.gltf": {"own": LINE, "weigh": ()}, "models/p.gltf": {"own": [*LINE, ("z9", "j1_Pelvis", (0, 0, 0))], "weigh": ("z9",)}})

    def test_a_look_without_bones_cannot_use_them_and_a_model_of_the_player_cooks_as_it_did(self):
        root = self.mod({"a.json": {"cosmetics": {"plain": look("models/p.gltf")}}}, {"models/p.gltf": {"weigh": ("j17_Head",)}})
        self.assertTrue(self.cook(root)["ok"])
        d, side = self.cooked(root, "models_p")
        self.assertEqual((d["hierarchy"], d["hierarchyJointCount"], d["skinningMap"]), (PLAYER, 102, [17]))
        self.assertNotIn("boneSet", side)


if __name__ == "__main__":
    unittest.main()
