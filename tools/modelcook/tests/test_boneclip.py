# SPDX-License-Identifier: MIT
"""Clips for bones (cook/boneclip.py, blocks/*.json "boneClips") without game files, on the made-up player and set files of test_boneset.py
with animations added to them. What a clip does to every bone is compared with what the file does to it, the file's bytes are read back
here and, where the C++ reader Kiln's native side uses is in the tree and a compiler is there, by that reader too.

    python3 -m unittest discover -s tools/modelcook/tests -p test_boneclip.py
"""
import base64
import contextlib
import importlib.util
import io
import json
import shutil
import struct
import subprocess
import unittest
from pathlib import Path

import test_boneset as TB  # sets the import paths
from anicook.gltfdoc import Doc, qinv, qmul, qrot
from cook import boneclip as BC, boneset as BS, chains as CH, recipe, skin as SK
from kfc.util import fnv1a32, guid_bytes

MOD, LINE, STILL, CHAIN, quat, rig = TB.MOD, TB.LINE, TB.STILL, TB.CHAIN, TB.quat, TB.rig
READER = TB.TOOLS.parent / "native" / "services" / "visuals" / "bone_clip_core.h"
PRINT = r"""
#include "bone_clip_core.h"
#include <cstdio>
int main(int, char** argv) {
    FILE* in = std::fopen(argv[1], "rb");
    std::vector<uint8_t> data;
    for (int c; (c = std::fgetc(in)) != EOF;) data.push_back(uint8_t(c));
    std::fclose(in);
    kbc::Clip clip;
    const char* why = "";
    if (!kbc::Clip::parse(data.data(), data.size(), clip, &why)) return std::printf("%s\n", why), 1;
    std::printf("%u %u %u %.9g ", clip.fps, clip.frames, clip.flags, clip.seconds);
    for (uint8_t b : clip.set_skeleton) std::printf("%02x", b);
    std::printf("\nkeeps");
    for (uint16_t j : clip.keeps) std::printf(" %u", j);
    std::printf("\n");
    for (const kbc::Track& t : clip.tracks)
        for (uint32_t f = 0; f < clip.frames; ++f) {
            const kbc::Value v = clip.sample(t, {f, f, 0});
            std::printf("%u %u %.9g %u %.9g %.9g %.9g %.9g %.9g %.9g %.9g %.9g %.9g %.9g\n", t.joint, t.channels, t.weight, f, v.turn.x, v.turn.y, v.turn.z,
                        v.turn.w, v.place.x, v.place.y, v.place.z, v.size.x, v.size.y, v.size.z);
        }
}
"""


def animate(path, *named, **anims):
    """Adds animations to a file rig() wrote: name={node name: {path: [(time, value)]}}, or (name, the same) for any name."""
    doc = json.loads(Path(path).read_text())
    nodes = {n.get("name"): i for i, n in enumerate(doc["nodes"])}
    blob = bytearray()
    views, accessors, buffers = (doc.setdefault(k, []) for k in ("bufferViews", "accessors", "buffers"))

    def add(values, kind):
        data = b"".join(struct.pack(f"<{len(v)}f", *v) for v in values)
        views.append({"buffer": len(buffers), "byteOffset": len(blob), "byteLength": len(data)})
        blob.extend(data)
        ends = {"min": [min(v[0] for v in values)], "max": [max(v[0] for v in values)]} if kind == "SCALAR" else {}
        accessors.append({"bufferView": len(views) - 1, "componentType": 5126, "count": len(values), "type": kind, **ends})
        return len(accessors) - 1

    doc["animations"] = []
    for name, moved in [*named, *anims.items()]:
        samplers, channels = [], []
        for node, paths in moved.items():
            for p, keys in paths.items():
                samplers.append({"input": add([(t,) for t, _ in keys], "SCALAR"), "output": add([v for _, v in keys], "VEC4" if p == "rotation" else "VEC3")})
                channels.append({"sampler": len(samplers) - 1, "target": {"node": nodes[node], "path": p}})
        doc["animations"].append({"name": name, "samplers": samplers, "channels": channels})
    buffers.append({"byteLength": len(blob), "uri": "data:application/octet-stream;base64," + base64.b64encode(bytes(blob)).decode()})
    Path(path).write_text(json.dumps(doc))
    return Path(path)


def rest(path, name):
    """(translation, rotation) of a node of a file."""
    n = next(n for n in json.loads(Path(path).read_text())["nodes"] if n.get("name") == name)
    return tuple(n.get("translation", (0.0, 0.0, 0.0))), tuple(n.get("rotation", (0.0, 0.0, 0.0, 1.0)))


def turns(path, name, by):
    """Rotation keys of one second that turn a node from its rest by `by`."""
    q = rest(path, name)[1]
    return {"rotation": [(0.0, q), (1.0, qmul(q, by))]}


def moves(path, name, by):
    t = rest(path, name)[0]
    return {"translation": [(0.0, t), (1.0, tuple(a + b for a, b in zip(t, by)))]}


def reorient(path, name, r):
    """Gives a bone other axes, as an editor's import does: its rest is turned by r, what hangs on it stays where it was."""
    doc = json.loads(Path(path).read_text())
    n = next(n for n in doc["nodes"] if n.get("name") == name)
    n["rotation"] = list(qmul(tuple(n.get("rotation", (0, 0, 0, 1))), r))
    for c in n.get("children", []):
        child = doc["nodes"][c]
        child["translation"] = list(qrot(qinv(r), tuple(child.get("translation", (0, 0, 0)))))
        child["rotation"] = list(qmul(qinv(r), tuple(child.get("rotation", (0, 0, 0, 1)))))
    Path(path).write_text(json.dumps(doc))


def read(data):
    """A .kbclip as a dict."""
    magic, version, fps, frames, tracks, keeps, flags, seconds, skeleton = struct.unpack_from("<4s6Hf16s", data)
    assert (magic, version) == (b"KBC1", 1)
    out = {"fps": fps, "frames": frames, "flags": flags, "seconds": seconds, "skeleton": skeleton, "keeps": list(struct.unpack_from(f"<{keeps}H", data, 36 + 12 * tracks)), "tracks": {}}
    end = 36 + 12 * tracks + 2 * keeps
    end += -end % 4
    for i in range(tracks):
        joint, channels, zero, weight, at = struct.unpack_from("<HBBfI", data, 36 + 12 * i)
        assert zero == 0 and at == end, "the tracks' frames follow one another"
        track = {"channels": channels, "weight": weight}
        for bit, key, fmt in ((1, "turn", "<4h"), (2, "place", "<3f"), (4, "size", "<3f")):
            if channels & bit:
                track[key] = [struct.unpack_from(fmt, data, at + struct.calcsize(fmt) * f) for f in range(frames)]
                at += struct.calcsize(fmt) * frames
        if "turn" in track:
            track["turn"] = [tuple(x / 32767 for x in q) for q in track["turn"]]
        out["tracks"][joint] = track
        end = at
    assert end == len(data)
    return out


class Clips(TB.Player):
    def files(self, own=LINE + STILL, swing=(CHAIN,), **kw):
        """(a set read from its file, the path of a clip's file with the same bones)."""
        d = self.folder()
        s = BS.read(rig(d / "set.gltf", own=own, weigh=()), self.player, MOD, "tufts", list(swing))
        return s, rig(d / "clip.gltf", own=own, weigh=(), **kw)

    def clip(self, path, s=None, **kw):
        kw.setdefault("where", "blocks/x.json: boneClips.wave")
        data, said = BC.read(path, self.player, MOD, "wave", {"tufts": s} if s else {}, **kw)
        return read(data), said, data

    def same(self, a, b, places=4):
        sign = 1 if len(a) != 4 or sum(x * y for x, y in zip(a, b)) >= 0 else -1
        for x, y in zip(a, b):
            self.assertAlmostEqual(x, sign * y, places=places, msg=f"{a} {b}")

    def test_the_values_are_the_games_and_only_what_moves_has_a_track(self):
        s, path = self.files()
        still = rest(path, "j8")[1]
        animate(path, wave={"j17_Head": {**turns(path, "j17_Head", quat((1, 0, 0), 40)), "scale": [(0.0, (1, 1, 1)), (1.0, (1.5, 1.5, 1.5))]},
                            "j1_Pelvis": moves(path, "j1_Pelvis", (0.05, 0.1, 0.0)), "j8": {"rotation": [(0.0, still), (1.0, still)]}})
        c, said, data = self.clip(path)
        self.assertEqual((c["fps"], c["frames"], c["flags"], c["skeleton"], c["keeps"]), (30, 31, 1 | 2, bytes(16), []))
        self.assertAlmostEqual(c["seconds"], 1.0)
        self.assertEqual({j: t["channels"] for j, t in c["tracks"].items()}, {1: 2, 17: 1 | 4})
        self.assertEqual(said, {"name": f"{MOD}:wave", "tracks": 2, "keeps": 0, "frames": 31, "seconds": 1.0, "warnings": []})
        # glTF's x is the game's mirrored; a turn about x is the same in both, after the bone's own rest
        x, y, z = TB.PLACES[1]
        self.same(c["tracks"][1]["place"][-1], (x - 0.05, y + 0.1, z))
        self.same(c["tracks"][17]["turn"][0], TB.TURNS[17])
        self.same(c["tracks"][17]["turn"][-1], qmul(TB.TURNS[17], quat((1, 0, 0), 40)))
        self.same(c["tracks"][17]["turn"][15], qmul(TB.TURNS[17], quat((1, 0, 0), 20)))
        self.same(c["tracks"][17]["size"][-1], (1.5, 1.5, 1.5))
        self.assertEqual(data, self.clip(path)[2], "the same file cooks to the same bytes")
        self.assertEqual(self.clip(path, loop=False)[0]["flags"], 2)
        # a bone the block names keeps its track though the clip only holds it where it is
        c = self.clip(path, bones=["j8", "j17"])[0]
        self.assertEqual({j: t["channels"] for j, t in c["tracks"].items()}, {8: 1, 17: 1 | 4})

    def test_a_clip_does_to_every_bone_what_its_file_does_whatever_axes_the_editor_gave_the_bones(self):
        s, path = self.files(swing=())
        reorient(path, "j17_Head", quat((0, 0, 1), 90))
        reorient(path, "a0", quat((1, 1, 0), 65))
        reorient(path, "j1_Pelvis", quat((0, 1, 0), -40))
        animate(path, wave={"j17_Head": {**turns(path, "j17_Head", quat((1, 0.3, 0), 40)), **moves(path, "j17_Head", (0.02, 0.0, -0.03))},
                            "a0": turns(path, "a0", quat((0, 1, 1), -50)), "a1": turns(path, "a1", quat((1, 0, 0), 30)),
                            "j1_Pelvis": turns(path, "j1_Pelvis", quat((0, 0, 1), 15)), "b0": moves(path, "b0", (0.0, 0.07, 0.01))})
        c, said, _ = self.clip(path, s, of="tufts")
        self.assertEqual(sorted(c["tracks"]), [1, 17, 102, 103, 105])
        self.assertEqual((c["flags"], c["skeleton"]), (1 | 2 | 4, guid_bytes(s.guid)))
        doc = Doc(path)
        channels = dict(doc.animations()["wave"])
        at = {n.get("name"): i for i, n in enumerate(doc.nodes)}
        joint_names = [TB.B.name(j) for j in range(102)] + s.names

        def file_world(node, t):
            m = BC._local(doc.nodes[node], channels.get(node, {}) if t is not None else {}, t)
            return m if doc.parent[node] is None else CH.mul(file_world(doc.parent[node], t), m)

        def game_world(j, f):
            parent = self.player.parents[j] if j < 102 else s.parents[j - 102]
            if f is None:
                return self.player.bind[j] if j < 102 else s.bind[j - 102]
            if j < 102:
                bind = self.player.bind[j] if parent is None else CH.mul(CH.inv_rigid(self.player.bind[parent]), self.player.bind[j])
                place, turn = [bind[r][3] for r in range(3)], BC.mat_to_quat([row[:3] for row in bind[:3]])
            else:
                place, turn = s.rest[j - 102]
            track = c["tracks"].get(j, {})
            local = SK._trs(track["place"][f] if "place" in track else place, track["turn"][f] if "turn" in track else turn, (1, 1, 1))
            return local if parent is None else CH.mul(game_world(parent, f), local)

        for j in (1, 3, 17, 35, 102, 103, 104, 105):
            node = at[joint_names[j]]
            for f in (0, 11, 30):
                theirs = SK._mirror(CH.mul(file_world(node, f / 30), CH.inv_rigid(file_world(node, None))))
                mine = CH.mul(game_world(j, f), CH.inv_rigid(game_world(j, None)))
                for r in range(3):
                    for k in range(4):
                        self.assertAlmostEqual(mine[r][k], theirs[r][k], places=3, msg=f"joint {j} frame {f}")

    def test_bones_of_a_set_swinging_ones_and_the_bones_the_block_names(self):
        s, path = self.files()
        head = quat((1, 0, 0), 25)
        animate(path, wave={n: turns(path, n, head) for n in ("j17_Head", "j35", "j1_Pelvis", "a1", "b0")})
        c = self.clip(path, s, of=f"{MOD}:tufts")[0]
        self.assertEqual(sorted(c["tracks"]), [1, 17, 35, 105], "a1 swings by itself: the clip leaves it alone")
        self.assertEqual(c["flags"], 1 | 2 | 4)
        c = self.clip(path, s, of="tufts", bones={"Head": 0.5, "j17": 1, "b0": 0.25, "j1": 0})[0]
        self.assertEqual({j: t["weight"] for j, t in c["tracks"].items()}, {17: 1.0, 35: 0.5, 105: 0.25}, "a bone's own weight wins over its group's")
        c = self.clip(path, s, of="tufts", bones=["tufts/b0"])[0]
        self.assertEqual((sorted(c["tracks"]), c["flags"]), ([105], 1 | 4))
        c, said, _ = self.clip(path, bones=["Head"], keeps=["ArmL", "j17"])
        self.assertEqual((sorted(c["tracks"]), c["keeps"], c["flags"]), ([17, 35], [17, 40, 41, 42, 43, 67, 68], 1 | 2))
        # nothing but directions to keep is a clip too
        c = self.clip(path, bones=[], keeps=["Arms"])[0]
        self.assertEqual((c["tracks"], len(c["keeps"]), c["flags"]), ({}, 12, 1 | 2))

    def test_the_bone_at_the_bottom_and_what_is_no_bone_are_left_out_with_a_word(self):
        s, path = self.files()
        animate(path, wave={"j0": moves(path, "j0", (0.0, 0.0, 1.0)), "eye_view": moves(path, "eye_view", (0.0, 0.1, 0.0)),
                            "j17_Head": turns(path, "j17_Head", quat((1, 0, 0), 10))})
        c, said, _ = self.clip(path)
        self.assertEqual(sorted(c["tracks"]), [17])
        self.assertEqual(len(said["warnings"]), 2)
        self.assertRegex(said["warnings"][0], "'j0' carries the character's place.*\"bones\"")
        self.assertRegex(said["warnings"][1], "'eye_view', which is no bone")
        self.assertEqual(sorted(self.clip(path, bones=["j0", "j17"])[0]["tracks"]), [0, 17])

    def test_refusals_name_the_bone_and_the_line_of_the_block(self):
        s, path = self.files(own=LINE + STILL + [("c0", "j1_Pelvis", (0.0, 0.0, 0.1))])
        d = self.folder()
        s = BS.read(rig(d / "set.gltf", own=LINE + STILL, weigh=()), self.player, MOD, "tufts", [CHAIN])
        bend = quat((1, 0, 0), 25)

        def refused(said, moved, **kw):
            animate(path, wave={n: turns(path, n, bend) for n in moved})
            with self.assertRaisesRegex(BC.BoneClipError, said):
                self.clip(path, **kw)

        at = "blocks/x.json: boneClips.wave"
        refused(rf"{at}.set: clip.gltf moves the bone 'b0', which isn't the player's.*\"set\"", ["b0"])
        refused(rf"{at}: clip.gltf moves the bone 'c0', which {MOD}:tufts doesn't have", ["c0"], s=s, of="tufts")
        refused(rf"{at}.set: this mod has no bone set 'puffs' \(it has tufts\)", ["j17_Head"], s=s, of="puffs")
        refused(rf"{at}.set: .*'b0' of 'other:tufts', another mod's set", ["b0"], of="other:tufts")
        refused(rf"{at}.bones.b0: 'b0' is no bone or group of the player's, and 'other:tufts' is another mod's", ["j17_Head"], of="other:tufts", bones=["b0"])
        refused(rf"{at}.bones.Fins: 'Fins' is no bone or group of the player's", ["j17_Head"], bones=["Fins"])
        refused(rf"{at}.bones.a0: 'a0' swings by itself", ["j17_Head"], s=s, of="tufts", bones=["a0"])
        refused(rf"{at}.bones.j17: a weight is a number from 0 to 1", ["j17_Head"], bones={"j17": 2})
        refused(rf"{at}.keepsDirection\[0\]: 'b0'", ["j17_Head"], s=s, of="tufts", keeps=["b0"])
        refused(rf"{at}.loop: true or false", ["j17_Head"], loop="no")
        refused(rf"{at}.bones: .*moves none of the bones", ["j17_Head"], bones=["Legs"])
        refused(rf"{at}.animation: 'wave' of clip.gltf moves nothing", [])
        refused(rf"{at}.animation: clip.gltf has no animation 'idle' \(it has wave\)", ["j17_Head"], animation="idle")
        # another mod's set: its own bones can't be moved, the player's can
        animate(path, wave={"j17_Head": turns(path, "j17_Head", bend)})
        self.assertEqual(self.clip(path, of="other:tufts")[0]["skeleton"], bytes(16))
        # with "bones" only what it names moves, so a bone the set has not got is no concern
        animate(path, wave={n: turns(path, n, bend) for n in ("j17_Head", "c0")})
        self.assertEqual(sorted(self.clip(path, s, of="tufts", bones=["j17"])[0]["tracks"]), [17])
        animate(path, wave={"j17_Head": turns(path, "j17_Head", bend)}, idle={"j1_Pelvis": turns(path, "j1_Pelvis", bend)})
        with self.assertRaisesRegex(BC.BoneClipError, r"clip.gltf has 2 animations: say which \(wave, idle\)"):
            self.clip(path)
        self.assertEqual(sorted(self.clip(path, animation="idle")[0]["tracks"]), [1])
        with self.assertRaisesRegex(BC.BoneClipError, "has no animation: export it"):
            self.clip(rig(self.folder() / "clip.gltf", weigh=()))
        hung = rig(self.folder() / "clip.gltf", weigh=(), hang={"j41": "j17_Head"})
        animate(hung, wave={"j41": turns(hung, "j41", bend)})
        with self.assertRaisesRegex(BC.BoneClipError, "'j41' of clip.gltf hangs on 'j17_Head', not on j20"):
            self.clip(hung)

    @unittest.skipUnless(READER.is_file() and (shutil.which("g++") or shutil.which("clang++")), "no native reader in this tree, or no compiler")
    def test_the_native_reader_reads_the_same(self):
        s, path = self.files()
        animate(path, wave={"j17_Head": {**turns(path, "j17_Head", quat((1, 0, 0), 40)), "scale": [(0.0, (1, 1, 1)), (1.0, (2, 2, 2))]},
                            "j1_Pelvis": moves(path, "j1_Pelvis", (0.05, 0.1, 0.0)), "b0": turns(path, "b0", quat((0, 1, 0), 70))})
        mine, _, data = self.clip(path, s, of="tufts", keeps=["Arms"], bones={"j17": 0.75, "j1": 1, "b0": 0.5})
        d = self.folder()
        d.mkdir(parents=True, exist_ok=True)
        (d / "print.cpp").write_text(PRINT)
        (d / "wave.kbclip").write_bytes(data)
        compiler = shutil.which("g++") or shutil.which("clang++")
        subprocess.run([compiler, "-std=c++20", "-I", str(READER.parent), str(d / "print.cpp"), "-o", str(d / "print")], check=True)
        out = subprocess.run([str(d / "print"), str(d / "wave.kbclip")], capture_output=True, text=True)
        self.assertEqual(out.returncode, 0, out.stdout)
        head, keeps, *rows = out.stdout.splitlines()
        fps, frames, flags, seconds, skeleton = head.split()
        self.assertEqual((int(fps), int(frames), int(flags), float(seconds), bytes.fromhex(skeleton)), (30, 31, 7, 1.0, guid_bytes(s.guid)))
        self.assertEqual([int(j) for j in keeps.split()[1:]], mine["keeps"])
        self.assertEqual(len(rows), 3 * 31)
        for row in rows:
            joint, channels, weight, f, *v = row.split()
            track, f, v = mine["tracks"][int(joint)], int(f), [float(x) for x in v]
            self.assertEqual((int(channels), float(weight)), (track["channels"], track["weight"]))
            if "turn" in track:
                self.same(v[:4], track["turn"][f])
            if "place" in track:
                self.same(v[4:7], track["place"][f], places=6)
            if "size" in track:
                self.same(v[7:], track["size"][f], places=6)


class ClipCooks(TB.Player):
    mod, cook = TB.Cooks.mod, TB.Cooks.cook

    def waving(self, clips, sets=True):
        blocks = {"a.json": {"boneClips": clips, **({"boneSets": {"tufts": {"model": "models/set.gltf", "swing": [CHAIN]}}} if sets else {})}}
        root = self.mod(blocks, {"models/set.gltf": {"own": LINE + STILL, "weigh": ()}, "models/wave.gltf": {"own": LINE + STILL if sets else (), "weigh": ()}})
        path = root / "models" / "wave.gltf"
        moved = {"j17_Head": turns(path, "j17_Head", quat((1, 0, 0), 25))}
        if sets:
            moved["b0"] = turns(path, "b0", quat((0, 1, 0), 40))
        animate(path, wave=moved)
        return root

    def test_a_clip_of_a_block_is_cooked_beside_its_set(self):
        root = self.waving({"wave": {"gltf": "models/wave.gltf", "set": "tufts"}, "gone": {"gltf": "models/nothing.gltf"}})
        report = self.cook(root)
        self.assertTrue(report["ok"], report)
        self.assertEqual([s["op"] for s in report["steps"]], ["boneSet", "boneClip"])
        step = report["steps"][1]
        self.assertEqual((step["name"], step["number"], step["tracks"], step["frames"]), (f"{MOD}:wave", fnv1a32(f"{MOD}:wave".encode()), 2, 31))
        c = read((root / "assets" / "cooked" / "wave.kbclip").read_bytes())
        self.assertEqual(sorted(c["tracks"]), [17, 105])
        entries = json.loads((root / "assets" / "assets.json").read_text())["entries"]
        self.assertEqual([e["file"] for e in entries], ["cooked/tufts.skeleton"], "a clip is no game resource")
        spec = importlib.util.spec_from_file_location("modelcook_cli", TB.HERE.parent / "modelcook.py")
        cli = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(cli)
        said = io.StringIO()
        with contextlib.redirect_stdout(said):
            cli._say_steps(report)
        self.assertIn(f"boneClip: {MOD}:wave ok", said.getvalue())
        path, doc = recipe.looks_recipe(root)
        self.assertFalse(recipe.needs_cook(path, doc))
        wave = root / "models" / "wave.gltf"
        animate(wave, wave={"j17_Head": turns(wave, "j17_Head", quat((1, 0, 0), 50))})
        self.assertTrue(recipe.needs_cook(path, doc), "the clip's file is one of the cook's sources")

    def test_a_mod_with_clips_only_and_a_server(self):
        client, server = (self.waving({"nod": {"gltf": "models/wave.gltf"}}, sets=False) for _ in range(2))
        self.assertTrue(self.cook(client)["ok"])
        k = TB.fakegame.build(self.folder() / "server", "server", self.types, extra=[(TB.PLAYER, TB.HIERARCHY, TB.player_value())])
        try:
            self.assertTrue(self.cook(server, k)["ok"])
        finally:
            k.close()
        self.assertEqual((client / "assets/cooked/nod.kbclip").read_bytes(), (server / "assets/cooked/nod.kbclip").read_bytes())

    def test_refusals_of_a_recipe(self):
        def refused(said, clips=None, steps=None):
            root = self.waving(clips or {}, sets=False)
            if steps is None:
                with self.assertRaisesRegex(recipe.RecipeError, said):
                    self.cook(root)
                return
            (root / "assets" / "cook.json").write_text(json.dumps({"format": 1, "tool": "modelcook", "out": "cooked", "steps": steps}))
            with self.assertRaisesRegex(recipe.RecipeError, said):
                recipe.run(root / "assets" / "cook.json", self.k, self.types)

        step = {"op": "boneClip", "name": "nod", "gltf": "models/wave.gltf"}
        refused(r"step 0 \(boneClip\): name and gltf", steps=[{"op": "boneClip", "name": "nod"}])
        refused(r"two steps name the clip 'nod'", steps=[step, step])
        refused(r"blocks/a.json: boneClips.nod.set: this mod has no bone set 'puffs'", {"nod": {"gltf": "models/wave.gltf", "set": "puffs"}})


if __name__ == "__main__":
    unittest.main()
