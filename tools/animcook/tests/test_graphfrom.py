# SPDX-License-Identifier: MIT
"""A graph step's "from" and "add" (anicook/graphfrom.py) without game files: a small creature-like graph, the player-like and villager-like
graphs of the other tests, and a whole cook against a made-up game folder. What an added state does is compared with its neighbour by working
out the conditions (game_graphfrom_check.behaves).

    python3 -m unittest discover -s tools/animcook/tests -p test_graphfrom.py
"""
import hashlib
import json
import os
import struct
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path
from types import SimpleNamespace
from unittest import mock

HERE = Path(__file__).resolve().parent
ROOT = HERE.parent
sys.path[:0] = [str(ROOT), str(HERE), str(ROOT.parent / "kfc"), str(ROOT.parent / "kfc" / "tests"), str(ROOT.parent / "modelcook"),
                str(ROOT.parent / "modelcook" / "tests"), str(ROOT / "samples")]

import fakegame as FG  # noqa: E402
import game_graphfrom_check as CHECK  # noqa: E402
import test_playergraph as TP  # noqa: E402
import test_villagergraph as TV  # noqa: E402
from anicook import graphfrom as FR, graphgen as G, playergraph as PG, recipe, villagergraph as VG  # noqa: E402
from kfc import animgraph as A  # noqa: E402
from kfc.archive import Kfc  # noqa: E402
from kfc.blob import Decoder  # noqa: E402
from kfc.blobwrite import Encoder  # noqa: E402

TYPES = TP.TYPES
GRAPH = PG.GRAPH_TYPE
SI, ZERO = A.STATE_INPUT, A.ZERO
MOD = CHECK.MOD


def sid(name):
    return A.fnv_guid(G.derive("game", "state", name))


def cg(name):
    return G.derive("game", "clip", name)


HIT = A.fnv_guid(G.derive("game", "overlay", "hit"))


class Beast:
    """A creature-like graph. Main: Idle; Walk, a blend by speed entered on a list; Bite, which leaves when its id no longer is asked for;
    Roar, asked for by an IdEqualsConstant beside a bool; Recover, which Bite goes on to by itself. Flinch: an overlay entered only from its
    rest state. Head: Look, taken for Bite's id, and Still, for a list that holds it."""

    def __init__(self, bite="Bite"):
        n = self.n = A.Nodes("beast")
        clip = lambda name, loop=False: n.clip(f"clip.{name}", cg(name), 1.0, loop=loop)  # noqa: E731
        idle = n.state("s.idle", "Idle", n.pose("p.idle", clip("idle", True)), "main")
        blend = n.blend("blend.walk", 0x28BB2FF6, [(0.0, cg("walk"), 1.0, False), (1.0, cg("run"), 1.0, False)])
        walk = n.state("s.walk", "Walk", n.pose("p.walk", blend), "main")
        bites = n.state("s.bite", bite, n.pose("p.bite", clip("bite")), "main", retrigger=0.15)
        roar = n.state("s.roar", "Roar", n.pose("p.roar", clip("roar")), "main")
        recover = n.state("s.rec", "Recover", n.pose("p.rec", clip("recover")), "main")
        read = n._add("IDParameter", "input", parameterHash={"value": SI})
        roared = n._add("IdEqualsConstant", "c.roar", a={"value": read}, comparatorValue={"value": sid("Roar")}, ignoreForAnimationSequences=False)
        calm = n._add("BoolParameter", "bool.calm", parameterHash={"value": 0x1234})
        gts = [(idle, 0.2, n.id_equals("c.idle", SI, sid("Idle"))),
               (walk, 0.2, n.id_equals_any("c.walk", SI, [sid("Walk"), sid("Run")])),
               (bites, 0.1, n.id_equals("c.bite", SI, sid("Bite"))),
               (roar, 0.3, n._add("BoolAnd", "c.roar.calm", lhs={"value": roared}, rhs={"value": calm}))]
        left = n._add("BoolNegate", "c.not.bite", input={"value": n.id_equals("c.bite.again", SI, sid("Bite"))})
        outs = [n.transition("t.bite.idle", bites, idle, 0.2, left), n.transition("t.bite.rec", bites, recover, 0.1, 0, auto=True),
                n.transition("t.rec.idle", recover, idle, 0.2, 0, auto=True), n.transition("t.roar.idle", roar, idle, 0.2, 0, auto=True)]
        main = n.machine("main", "Main", [idle, idle, walk, bites, roar, recover], idle, global_transitions=gts, transitions=outs)
        p_main = n.pose("p.main", main)

        rest = n.state("s.rest", "Rest", n.pose("p.rest", n.empty_additive("empty.rest")), "flinch")
        hit = n.state("s.hit", "Hit", n.pose("p.hit", n.clip("clip.hit", cg("hit"), 0.5, loop=False, additive=cg("idle"))), "flinch")
        into = n.transition("t.rest.hit", rest, hit, 0.05, n.overlay_active("c.hit", HIT))
        back = n.transition("t.hit.rest", hit, rest, 0.2, n._add("BoolNegate", "c.not.hit", input={"value": n.overlay_active("c.hit.on", HIT)}))
        flinch = n.machine("flinch", "Flinch", [rest, rest, hit], rest, transitions=[into, back])
        p_flinch = n.pose("p.flinch", flinch)

        none = n.state("s.none", "None", n.pose("p.none", n.empty_additive("empty.none")), "head")
        look = n.state("s.look", "Look", n.pose("p.look", clip("look")), "head")
        still = n.state("s.still", "Still", n.pose("p.still", clip("still")), "head")
        head = n.machine("head", "Head", [none, none, look, still], none, global_transitions=[
            (look, 0.2, n.id_equals("c.look", SI, sid("Bite"))),
            (still, 0.2, n.id_equals_any("c.still", SI, [sid("Bite"), sid("Walk")]))])
        p_head = n.pose("p.head", head)
        root = n.pose("root", n.layer("l.head", n.layer("l.flinch", p_main, p_flinch), p_head, additive=False))
        used = [sid(x) for x in ("Idle", "Walk", "Run", "Bite", "Roar")]
        self.value = A.graph_value(n, G.derive("game", "skeleton", "beast"), root, floats=(0x28BB2FF6,), used=used)
        TV.blank_unused(self.value)
        G.check_fields(TYPES, self.value)

    def raw(self):
        return Encoder(TYPES).encode(TYPES.get(GRAPH), self.value)


def decode(raw):
    return Decoder(TYPES, max_array=1 << 26).decode(TYPES.get(GRAPH), raw)


def facts(guid):
    return TP.facts()


def add(raw, likes, mod=MOD):
    """-> (the new graph, add_states' report) for {state name: like}, each with a clip of the mod's own."""
    value = decode(raw)
    adds = FR.states(mod, {name: {"like": like, "clip": "c"} for name, like in likes.items()})
    for st in adds:
        st.clip = G.derive(mod, "clip", st.name)
    return value, FR.add_states(value, TYPES, mod, adds, facts, TP.JOINTS)


def where(raw, like):
    """(machine node id, state node id) a "like" names."""
    rules = FR.Rules(PG.Graph(decode(raw)))
    (state, machine), why = rules.resolve(rules.g, like)
    assert why is None, why
    return machine["id"]["value"], state["id"]["value"]


class Graphs(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.beast = Beast().raw()
        cls.synth = TP.Synth().raw()

    def differences(self, raw, like, name="new"):
        value, info = add(raw, {name: like})
        found = CHECK.behaves(decode(raw), value, dict(info["states"][name], name=name), *where(raw, like))
        return [d for d in found if d != CHECK.NESTED]

    def nodes(self, value):
        return {n["value"]["id"]["value"]: n["value"] for n in value["nodeDefinitions"]}

    def machine(self, value, name):
        return next(v for v in self.nodes(value).values() if v["type"] == "StateMachine" and v["debugName"] == name)

    def state(self, value, name):
        return next(v for v in self.nodes(value).values() if v["type"] == "StateMachineState" and v["debugName"] == name)

    def test_names_a_like_may_use(self):
        usable, unusable = FR.states_of(decode(self.beast))
        self.assertEqual(usable, ["Main/Idle", "Main/Walk", "Main/Bite", "Main/Roar", "Flinch/Hit", "Head/Look", "Head/Still"])
        why = dict(unusable)
        self.assertIn("goes on to it by itself (after Bite)", why["Main/Recover"])
        self.assertIn("first state of its machine", why["Head/None"])

    def test_each_behaves_as_its_neighbour(self):
        for raw in (self.beast, self.synth):
            for like in FR.states_of(decode(raw))[0]:
                with self.subTest(like=like):
                    self.assertEqual(self.differences(raw, like), [])

    def test_a_way_out_on_not_the_neighbour_is_the_new_states(self):
        value, info = add(self.beast, {"throw": "Main/Bite"})
        new, game = self.state(value, f"{MOD}.throw"), decode(self.beast)
        by, main = self.nodes(value), self.machine(value, "Main")
        outs = [by[t["value"]] for t in main["transitions"] if by[t["value"]]["fromState"] == new["id"]]
        left = by[next(t for t in outs if t["conditionNode"]["value"])["conditionNode"]["value"]]
        self.assertEqual(left["type"], "BoolNegate")
        self.assertEqual(by[left["input"]["value"]]["value"]["value"], int(info["states"]["throw"]["id"], 16))
        theirs = self.nodes(game)
        kept = [by[i] for i in theirs if theirs[i]["type"] not in ("StateMachine", "IdParameterEqualsConstantList")]
        self.assertEqual(kept, [v for v in theirs.values() if v["type"] not in ("StateMachine", "IdParameterEqualsConstantList")])

    def test_a_blend_neighbour_gives_one_clip(self):
        value, info = add(self.beast, {"limp": "Main/Walk"})
        by = self.nodes(value)
        pose = by[self.state(value, f"{MOD}.limp")["poseResult"]["value"]]
        clip = by[pose["input"]["value"]]
        self.assertEqual((clip["type"], clip["animation"]), ("SampleAnimationClip", G.derive(MOD, "clip", "limp")))
        self.assertIn("is a BlendSpace_1D, not one clip", info["warnings"][0])

    def test_a_compare_over_the_input_node_is_a_state_compare(self):
        value, info = add(self.beast, {"howl": "Main/Roar"})
        by = self.nodes(value)
        new, main = self.state(value, f"{MOD}.howl"), self.machine(value, "Main")
        entry = next(e for e in main["globalTransitions"][:main["numGlobalTransitions"]] if e["toState"] == new["id"])
        cond = by[entry["conditionNode"]["value"]]
        self.assertEqual(cond["type"], "BoolAnd")  # the bool stays
        self.assertEqual(by[cond["lhs"]["value"]]["value"]["value"], int(info["states"]["howl"]["id"], 16))
        self.assertEqual(by[cond["rhs"]["value"]]["type"], "BoolParameter")

    def test_an_overlay_entered_from_its_rest_state(self):
        value, info = add(self.beast, {"stagger": "Flinch/Hit"})
        self.assertEqual(info["states"]["stagger"]["kind"], "overlay")
        by = self.nodes(value)
        new, flinch = self.state(value, f"{MOD}.stagger"), self.machine(value, "Flinch")
        entry = next(e for e in flinch["globalTransitions"][:flinch["numGlobalTransitions"]] if e["toState"] == new["id"])
        self.assertEqual(by[entry["conditionNode"]["value"]]["overlay"]["value"], int(info["states"]["stagger"]["id"], 16))

    def test_a_state_of_another_machine_on_the_same_id_is_said(self):
        value, info = add(self.beast, {"throw": "Main/Bite"})
        self.assertTrue(any("also takes Head/Look" in w for w in info["warnings"]), info["warnings"])
        head = self.machine(value, "Head")
        by = self.nodes(value)
        listed = by[head["globalTransitions"][1]["conditionNode"]["value"]]
        self.assertIn({"value": int(info["states"]["throw"]["id"], 16)}, listed["values"])  # a list that holds the neighbour takes it

    def test_past_the_machines_room_they_nest(self):
        likes = {f"s{i:02d}": "SM_Main/Parry_FullBody" for i in range(40)}
        value, info = add(self.synth, likes)
        self.assertTrue(info["nested"])
        for name in ("s00", "s39"):
            found = CHECK.behaves(decode(self.synth), value, dict(info["states"][name], name=name), *where(self.synth, "SM_Main/Parry_FullBody"))
            self.assertEqual([d for d in found if d != CHECK.NESTED], [])
        self.assertTrue(any("without the neighbour's own ways out" in w for w in info["warnings"]))  # Parry has a way out of its own

    def test_the_same_bytes_in_any_order(self):
        likes = {"throw": "Main/Bite", "howl": "Main/Roar", "stagger": "Flinch/Hit"}
        raws = [Encoder(TYPES).encode(TYPES.get(GRAPH), add(self.beast, dict(order))[0])
                for order in (likes.items(), reversed(list(likes.items())))]
        self.assertEqual(raws[0], raws[1])

    def test_what_is_refused(self):
        for like, said in (("Main/Chomp", "no state of the graph has that name (a game update may have renamed or removed it). It has: Main/Idle"),
                           ("Main/Recover", "goes on to it by itself"), ("Nowhere/Bite", "no state of the graph has that name")):
            with self.subTest(like=like), self.assertRaises(FR.FromError) as raised:
                add(self.beast, {"throw": like, "fine": "Main/Bite"})
            self.assertIn(said, str(raised.exception))
            self.assertIn(f"mod {MOD}, state throw", str(raised.exception))
        with self.assertRaises(FR.FromError) as raised:
            add(self.synth, {"heavy": "Attack_Heavy"})
        self.assertIn("several states have that name: write one of", str(raised.exception))

    def test_what_is_written_wrong(self):
        ok = {"like": "Main/Bite", "clip": "c"}
        for name, d, said in (("a/b", ok, "no '/'"), ("x", dict(ok, blend=1), "unknown keys blend"), ("x", dict(ok, loop=1), "loop: true or false"),
                              ("x", dict(ok, blendIn=-1), "blendIn: 0 seconds or more"), ("x", dict(ok, speed=0), "speed: a number above 0"),
                              ("x", {"clip": "c"}, "like: a state of the graph")):
            with self.subTest(said=said), self.assertRaises(FR.FromError) as raised:
                FR.states(MOD, {name: d})
            self.assertIn(said, str(raised.exception))

    def test_sync_has_no_fade_of_its_own(self):
        st = FR.states(MOD, {"x": {"like": "Main/Walk", "clip": "c", "sync": True}})[0]
        self.assertEqual((st.sync, st.blend_in), (True, 0.0))


def stored(raw):
    """A zstd frame that holds `raw` as it is (raw blocks): a Python before 3.14 reads zstd but cannot write it."""
    out = bytearray(b"\x28\xb5\x2f\xfd\xa0" + struct.pack("<I", len(raw)))
    for at in range(0, max(len(raw), 1), 1 << 17):
        block = raw[at:at + (1 << 17)]
        out += struct.pack("<I", (at + (1 << 17) >= len(raw)) | len(block) << 3)[:3] + block
    return bytes(out)


def game_of(folder, resources, stem="enshrouded", types=None):
    """A made-up game folder holding `resources` [(guid, type name, bytes)]. -> its Kfc."""
    import test_kfc
    t = types or FG.types()
    game = Path(folder)
    game.mkdir(parents=True, exist_ok=True)
    with mock.patch.object(test_kfc, "zstd", test_kfc.zstd or SimpleNamespace(compress=stored)):
        test_kfc.build_kfc(game, [(guid, t.get(name)["hash"], 0, raw) for guid, name, raw in resources], [b"unused"], chunk_size=4096)
    for f in sorted(game.glob("test*")):
        f.replace(game / (stem + f.name[len("test"):]))
    kfc = game / f"{stem}.kfc"
    k = Kfc(game)
    data = bytearray(kfc.read_bytes())
    at = struct.unpack_from("<I", data, 0x80)[0] + 0x80
    for i, (h, _) in enumerate(sorted(k.bundles.items())):
        struct.pack_into("<I", data, at + 12 * i, t.get(h)["layout"])
    k.close()
    kfc.write_bytes(bytes(data))
    return Kfc(game)


class Villagers(unittest.TestCase):
    def test_a_copy_keeps_kilns_moves(self):
        villager, player = TV.Villager().raw(), TV.Player().raw()
        with tempfile.TemporaryDirectory() as d:
            t = FG.types()
            k = game_of(Path(d) / "a", [(VG.VILLAGER_GRAPH, GRAPH, villager), (PG.PLAYER_GRAPH, GRAPH, player)])
            value, warnings = FR.read_source(k, t, VG.VILLAGER_GRAPH)
            k.close()
            self.assertEqual(warnings, [])
            self.assertTrue(any(n["value"].get("debugName") == VG.NAME for n in value["nodeDefinitions"]))
            k = game_of(Path(d) / "b", [(VG.VILLAGER_GRAPH, GRAPH, villager)])
            value, warnings = FR.read_source(k, t, VG.VILLAGER_GRAPH)
            k.close()
            self.assertIn("Kiln's own moves are not in this copy", warnings[0])
            self.assertEqual(value, decode(villager))


def number_joints(glb, joints):
    """Gives each node named after a joint the extra "keen_joint", as the models exported from the game have it."""
    data = glb.read_bytes()
    n = struct.unpack_from("<I", data, 12)[0]
    doc, rest = json.loads(data[20:20 + n]), data[20 + n:]
    for node in doc["nodes"]:
        if node.get("name") in joints:
            node["extras"] = {"keen_joint": joints.index(node["name"])}
    chunk = json.dumps(doc).encode()
    chunk += b" " * (-len(chunk) % 4)
    glb.write_bytes(struct.pack("<III", 0x46546C67, 2, 20 + len(chunk) + len(rest)) + struct.pack("<II", len(chunk), 0x4E4F534A) + chunk + rest)


RIG, BEAST = "b0000000-0000-4000-8000-000000000001", "b0000000-0000-4000-8000-000000000002"
CLIPS = ("idle", "walk", "run", "bite", "roar", "recover", "hit", "look", "still")


class Cook(unittest.TestCase):
    """A mod's recipe against a made-up game that holds the creature's graph, skeleton and clips."""

    @classmethod
    def setUpClass(cls):
        import make_golem
        cls.tmp = tempfile.TemporaryDirectory()
        cls.addClassCleanup(cls.tmp.cleanup)
        cls.root = Path(cls.tmp.name)
        cls.t = FG.types()
        cls.mod = cls.root / "mod" / "assets"
        (cls.mod / "src").mkdir(parents=True)
        (cls.mod.parent / "kiln.mod.json").write_text(json.dumps({"id": "beast-mod", "version": "1.0.0", "side": "both", "clients": "mod"}))
        make_golem.write(cls.mod / "src" / "golem.glb")
        # the game's skeleton and clips: what a cook makes of the same model
        made = cls.mod / "cook.json"
        made.write_text(json.dumps({"format": 1, "tool": "animcook", "steps": [
            {"op": "skeleton", "name": "golem", "gltf": "src/golem.glb"},
            {"op": "clips", "skeleton": "golem", "gltf": "src/golem.glb", "clips": {"idle": {"animation": "Idle", "loop": True}}}]}))
        recipe.Run(made, cls.t).run()
        # a model of a game skeleton says which joint each node is (the game keeps no joint names)
        joints = [j["name"] for j in json.loads((cls.mod / "cooked" / "golem.skeleton.json").read_text())["joints"]]
        number_joints(cls.mod / "src" / "golem.glb", joints)
        cls.rig = (cls.mod / "cooked" / "golem.skeleton.bin").read_bytes()
        cls.clip = (cls.mod / "cooked" / "clip_idle.bin").read_bytes()
        for f in (cls.mod / "cooked").iterdir():
            f.unlink()

    def game(self, name, bite="Bite", stem="enshrouded"):
        resources = [(RIG, recipe.HIER, self.rig), (BEAST, GRAPH, Beast(bite).raw())]
        resources += [(cg(c), recipe.JOINT_ANIM, self.clip) for c in CLIPS]
        return game_of(self.root / name, resources, stem, self.t)

    def write(self, add=None):
        r = self.mod / "cook.json"
        r.write_text(json.dumps({"format": 1, "tool": "animcook", "inputs": {"rig": {"guid": RIG, "type": recipe.HIER},
                                                                            "beast": {"guid": BEAST, "type": GRAPH}},
                                 "steps": [{"op": "clips", "skeleton": "@rig", "gltf": "src/golem.glb",
                                            "clips": {"throw": {"animation": "Idle", "loop": False}}},
                                           {"op": "graph", "name": "brute", "skeleton": "@rig", "from": "@beast",
                                            "add": add or {"rock-throw": {"like": "Main/Bite", "clip": "throw", "blendIn": 0.15}}}]}))
        return r

    def cook(self, k):
        try:
            return recipe.Run(self.write(), self.t, k).run(update_manifest=True)
        finally:
            k.close()

    def test_cook_update_and_server(self):
        report = self.cook(self.game("client"))
        self.assertTrue(report["ok"], report)
        step = report["steps"][-1]
        self.assertEqual((step["op"], step["states"], step["nested"]), ("graph", 1, False))
        cooked = self.mod / "cooked"
        graph = (cooked / "graph_brute.bin").read_bytes()
        side = json.loads((cooked / "brute.graph.json").read_text())
        self.assertEqual((side["from"], side["guid"]), (BEAST, G.derive("beast-mod", "graph", "brute")))
        self.assertEqual(side["states"]["rock-throw"]["guid"], G.derive("beast-mod", "state", "rock-throw"))
        entries = json.loads((self.mod / "assets.json").read_text())["entries"]
        self.assertIn(side["guid"], [e["guid"] for e in entries if e["file"] == "cooked/graph_brute.bin"])
        self.cook(self.game("client-again"))
        self.assertEqual((cooked / "graph_brute.bin").read_bytes(), graph)

        with self.assertRaises(recipe.RecipeError) as raised:  # the game renamed the state
            self.cook(self.game("updated", bite="Chomp"))
        self.assertIn("like 'Main/Bite'", str(raised.exception))
        self.assertIn("Main/Chomp", str(raised.exception))
        self.assertEqual((cooked / "graph_brute.bin").read_bytes(), graph)  # the last good files stay

        # a dedicated server: the same recipe, from its own files, through the command line
        self.game("server", stem="enshrouded_server").close()
        out = self.root / "out"
        exe = self.root / "server" / "enshrouded_server.exe"
        exe.write_bytes(FG.EXE_TEXT)
        (out / "types").mkdir(parents=True, exist_ok=True)
        (out / "types" / f"{hashlib.sha256(FG.EXE_TEXT).hexdigest()[:16]}.json").write_text(json.dumps(self.t.dump))
        (cooked / "graph_brute.bin").unlink()
        env = dict(os.environ, KILN_OUT=str(out), TMPDIR=str(self.root))
        tool = [sys.executable, str(ROOT / "animcook.py"), "--game", str(self.root / "server")]
        p = subprocess.run(tool + ["recipe", str(self.write()), "--update-manifest"], capture_output=True, text=True, env=env, timeout=300)
        self.assertEqual(p.returncode, 0, p.stdout + p.stderr)
        self.assertEqual((cooked / "graph_brute.bin").read_bytes(), graph)
        p = subprocess.run(tool + ["graph-states", BEAST], capture_output=True, text=True, env=env, timeout=300)
        self.assertEqual(p.returncode, 0, p.stdout + p.stderr)
        self.assertIn("  Main/Bite\n", p.stdout)
        self.assertIn("Main/Recover: nothing asks for it", p.stdout)

    def test_the_keys(self):
        for change, said in (({"states": {}}, "takes no states"), ({"raw": "g.json"}, "takes no raw"), ({"from": "beast"}, "from: an input"),
                             ({"add": {}}, "add is"), ({"add": {"x": {"like": "Main/Bite"}}}, "an object with \"like\" and \"clip\""),
                             ({"add": {"x": {"like": "Main/Bite", "clip": "c", "then": "y"}}}, "unknown keys ['then']"),
                             ({"from": None}, "from: an input")):
            doc = json.loads(self.write().read_text())
            doc["steps"][1].update(change)
            r = self.mod / "bad.json"
            r.write_text(json.dumps(doc))
            with self.subTest(said=said), self.assertRaises(recipe.RecipeError) as raised:
                recipe.load(r)
            self.assertIn(said, str(raised.exception))
        for gone in ("from", "add"):
            doc = json.loads(self.write().read_text())
            del doc["steps"][1][gone]
            r = self.mod / "bad.json"
            r.write_text(json.dumps(doc))
            with self.subTest(gone=gone), self.assertRaises(recipe.RecipeError) as raised:
                recipe.load(r)
            self.assertIn("go together", str(raised.exception))


if __name__ == "__main__":
    unittest.main()
