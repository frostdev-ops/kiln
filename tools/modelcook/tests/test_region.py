# SPDX-License-Identifier: MIT
"""Regions of the game's body a mod hides (cook/region.py), on a made-up head: a ball with two bumps at its sides, skinned to the head's bones. The join that
Kiln makes of a region file is done here as the file says it: the patch at its folded places plus its deltas, the moved vertices plus theirs. No game files,
apart from RealHeads, which needs KILN_GAME (a copy of the game folder).

    python3 -m unittest discover -s tools/modelcook/tests -p test_region.py -v
"""
import hashlib
import json
import math
import os
import shutil
import struct
import sys
import tempfile
import unittest
from pathlib import Path
from unittest import mock

HERE = Path(__file__).resolve().parent
sys.path[:0] = [str(HERE), str(HERE.parent), str(HERE.parent / "samples"), str(HERE.parent.parent / "kfc"), str(HERE.parent.parent / "kfc" / "tests"),
                str(HERE.parent.parent / "animcook")]

import fakegame as F  # noqa: E402
import test_worn as TW  # noqa: E402
from anicook import blocks as AB  # noqa: E402
import test_kfc  # noqa: E402
from cook import geometry as G, recipe as R, region as RG, rendermodel as RM, steps, worn as W  # noqa: E402
from kfc import mesh as M  # noqa: E402
from kfc.util import guid_text  # noqa: E402

GAME = os.environ.get("KILN_GAME")
HEAD_A, HEAD_B = "aaaaaaaa-1111-4000-8000-000000000001", "aaaaaaaa-1111-4000-8000-000000000002"
HIERARCHY = "bbbbbbbb-2222-4000-8000-000000000001"
CENTER, RADIUS, CAP, BUMP = (0.0, 1.7, 0.0), 0.1, 0.4, 0.03  # a ball; a bump of BUMP metres within CAP radians of each side
HEAD_JOINT, BUMP_JOINT = 17, 20  # both in the "Head" group of bodybones
MATERIAL = {"material": "71165a08-1a37-495c-9cb9-39cd1145ebf0", "renderEffectId": "Pbr", "materialFlags": []}
SIDES = {"center": [0.115, 1.7, 0.0], "radii": [0.03, 0.048, 0.048], "mirror": True}


def ball(lift=0.0, bumps=True, lat=30, lon=40, step=1):
    """The made-up head as a glTF primitive (y up, +z forward, triangles counter-clockwise seen from outside). Its UV seam runs through the +x bump, so
    that bump's vertices are there twice. step: every step-th ring and slice only, the same vertices (a coarser LOD)."""
    positions, normals, uvs, influences = [], [], [], []
    for a in range(lat + 1):
        for b in range(lon + 1):
            u, v = a * math.pi / lat, (b % lon) * 2 * math.pi / lon
            d = (math.sin(u) * math.cos(v), math.cos(u), math.sin(u) * math.sin(v))
            from_side = math.acos(max(-1.0, min(1.0, abs(d[0]))))
            r = RADIUS + (BUMP * (1 - (from_side / CAP) ** 2) if bumps and from_side < CAP else 0.0)
            positions.append(tuple(round(CENTER[i] + d[i] * r + (lift if i == 1 else 0.0), 6) for i in range(3)))
            normals.append(tuple(round(x, 6) for x in d))
            uvs.append((b / lon, a / lat))
            influences.append([(BUMP_JOINT, 200), (HEAD_JOINT, 55)] if from_side < CAP else
                              [(HEAD_JOINT, 155), (BUMP_JOINT, 100)] if from_side < CAP + 0.1 else [(HEAD_JOINT, 255)])
    at = lambda a, b: a * (lon + 1) + b

    def triangles(n):
        out = []
        for a in range(0, lat, n):
            for b in range(0, lon, n):
                p, q, r, s = at(a, b), at(a + n, b), at(a + n, b + n), at(a, b + n)
                if a + n < lat:
                    out += [p, r, q]
                if a > 0:
                    out += [p, s, r]
        return out

    # the tangents of the full ball whatever the step: a coarser LOD then has the very same vertices, and shares the group as the game's do
    tangents = G.compute_tangents(positions, normals, uvs, triangles(1))
    return {"positions": positions, "normals": normals, "uvs": uvs, "tangents": tangents, "indices": triangles(step), "influences": influences}


def render_model(guid, primitives, lods=None):
    """A skinned RenderModel of glTF primitives (one vertex group per material), as the game has them."""
    def prepared(p, slot):
        return dict(RM.prepare(p), material_slot=slot)

    lods = [primitives] + (lods or [])
    materials = [MATERIAL, dict(MATERIAL)][:len(primitives)]
    desc, blob = RM.build([[prepared(p, i) for i, p in enumerate(lod)] for lod in lods], materials, TW.BASE, "head", None,
                          skin={"hierarchy": HIERARCHY, "hierarchyJointCount": 102, "globalScale": 1.0})
    return M.RenderModel(guid=guid, desc=desc, data=blob)


def head(guid=HEAD_A, **kw):
    """The made-up head with a second, coarser LOD of the same vertices."""
    return render_model(guid, [ball(**kw)], [[ball(step=2, **kw)]])


def hierarchy():
    """The joints the inner point is taken from: the bumps' joint straight above the head joint, on the ball's middle line."""
    def matrix(y):
        axis = lambda x, yy, z: {"x": x, "y": yy, "z": z}
        return {"rot": {"x": axis(1.0, 0.0, 0.0), "y": axis(0.0, 1.0, 0.0), "z": axis(0.0, 0.0, 1.0)}, "pos": axis(0.0, -y, 0.0)}

    parents = [0xFFFF] + [0] * 101
    parents[HEAD_JOINT], parents[BUMP_JOINT] = 16, HEAD_JOINT
    return {"skinToJointMatrices": [matrix({16: 1.55, HEAD_JOINT: 1.62, BUMP_JOINT: 1.7}.get(j, 0.0)) for j in range(102)], "jointParentIndices": parents}


def parsed(folder=HERE, **spec):
    return RG.parse(dict({"name": "sides", "of": "Head"}, **spec), folder)


def positions_of(m, group=0):
    g = RG.groups_of(m)[group]
    return M.decode_group(m, dict(g.mesh, vertexCount=g.count))["positions"]


def joined(m, data):
    """A region file put on its model at the shape's full weight: (the file as decoded, the game vertex positions after the move, the patch's folded places,
    the patch's places)."""
    f = RG.decode(data)
    pos = list(positions_of(m, [g.offset for g in RG.groups_of(m)].index(f["group"])))
    for v, d in f["moved"]:
        pos[v] = tuple(pos[v][i] + d[i] for i in range(3))
    sc, off = RG._scale(m), RG._offset(m)
    n = f["patch_vertices"]
    folded = [M.unpack_pos21(*struct.unpack_from("<II", f["stream"], 8 * i), sc, off) for i in range(n)]
    out = [tuple(folded[i][c] + d[c] for c in range(3)) for i, d in enumerate(struct.iter_unpack("<3e", f["deltas"]))]
    return f, pos, folded, out


def outward(tri):
    """How far a game triangle faces away from the ball's middle: the game's triangles turn so that (b - a) x (c - a) points inward."""
    a, b, c = tri
    u, v = [b[i] - a[i] for i in range(3)], [c[i] - a[i] for i in range(3)]
    n = (u[1] * v[2] - u[2] * v[1], u[2] * v[0] - u[0] * v[2], u[0] * v[1] - u[1] * v[0])
    return -sum(n[i] * ((a[i] + b[i] + c[i]) / 3 - CENTER[i]) for i in range(3))


def radius(p):
    return math.dist(p, CENTER)


class Shape(unittest.TestCase):
    """The shape's identity, which the C# side computes too."""

    def test_the_vector_both_sides_hold(self):
        r = parsed(volumes=[{"center": [0.1, 1.733, -0.024], "radii": [0.034, 0.076, 0.056], "mirror": True}])
        self.assertEqual(r.shape_text(), "kiln-region-1|Head|1000,17330,-240,340,760,560,1;||")
        self.assertEqual(r.shape_id().hex(), "24aca0ccf5105602e5d154bff63ffaf5")

    def test_tenths_of_a_millimetre_round_half_away_from_zero(self):
        self.assertEqual([RG.tenth_mm(v) for v in (0.00005, -0.00005, 0.00004, -0.00004, 0.1, -0.1)], [1, -1, 0, 0, 1000, -1000])

    def test_the_slot_is_written_as_the_game_has_it_and_the_rest_is_in_the_text(self):
        with tempfile.TemporaryDirectory() as tmp:
            TW.write_gltf(Path(tmp) / "m.gltf", {})
            r = parsed(Path(tmp), of="head", model="m.gltf", bone="j20", volumes=[SIDES, dict(SIDES, mirror=False)])
            sha = hashlib.sha256((Path(tmp) / "m.gltf").read_bytes()).hexdigest()
        self.assertEqual(r.shape_text(), f"kiln-region-1|Head|1150,17000,0,300,480,480,1;1150,17000,0,300,480,480,0;|{sha}|j20")

    def test_what_is_unclear_is_said_in_one_line_with_the_region(self):
        with tempfile.TemporaryDirectory() as tmp:
            for spec, said in (({"of": "Elbow", "volumes": [SIDES]}, "\"of\" is 'Elbow'"), ({}, "nothing says which part"),
                               ({"volumes": [{"center": [0, 0, 0], "radii": [0.1, 0, 0.1]}]}, "volumes[0]"), ({"volumes": SIDES}, "\"volumes\" is a list"),
                               ({"bone": "Tentacles"}, "\"bone\" is 'Tentacles'"), ({"model": "../x.glb"}, "a .glb or .gltf file in the mod's folder"),
                               ({"model": "x.png"}, "a .glb or .gltf file")):
                with self.assertRaises(RG.RegionError) as e:
                    parsed(Path(tmp), **spec)
                self.assertIn(said, str(e.exception))
                self.assertTrue(str(e.exception).startswith("region 'sides': "), e.exception)
                self.assertNotIn("\n", str(e.exception))


# Flat strips on the +x side of the ball, as hair is made: (x of the root, x of the tip, y, z, drawn from both sides). SLAB holds x from 0.115 to 0.165.
SLAB = {"center": [0.14, 1.7, 0.0], "radii": [0.025, 0.1, 0.1]}
WITHIN = (0.12, 0.16, 1.70, 0.0, False)  # all of it inside
ROOTED = (0.13, 0.31, 1.69, 0.0, False)  # its root inside, most of it not
TIP = (0.05, 0.125, 1.71, 0.0, False)  # only its end inside
AWAY = (0.20, 0.26, 1.70, 0.03, False)
TWICE = (0.12, 0.16, 1.70, -0.03, True)


def cards(spec, quads=6):
    """(a glTF primitive of strips, the vertex numbers of each) - two vertices wide, quads long; drawn from both sides with vertices of each side's own."""
    positions, uvs, indices, numbers = [], [], [], []
    for x0, x1, y, z, twice in spec:
        start = len(positions)
        for side in range(2 if twice else 1):
            first = len(positions)
            for q in range(quads + 1):
                x = round(x0 + (x1 - x0) * q / quads, 6)
                positions += [(x, y, round(z - 0.003, 6)), (x, y, round(z + 0.003, 6))]
                uvs += [(q / quads, 0.0), (q / quads, 1.0)]
            for q in range(quads):
                a = first + 2 * q
                indices += [a, a + 1, a + 2, a + 2, a + 1, a + 3] if side == 0 else [a, a + 2, a + 1, a + 2, a + 3, a + 1]
        numbers.append(set(range(start, len(positions))))
    normals = [(0.0, 1.0, 0.0)] * len(positions)
    return {"positions": positions, "normals": normals, "uvs": uvs, "tangents": G.compute_tangents(positions, normals, uvs, indices), "indices": indices,
            "influences": [[(HEAD_JOINT, 255)]] * len(positions)}, numbers


def numbers_of(patch):
    return {struct.unpack_from("<I", x)[0] for x in patch.moved}


class LooseStrips(unittest.TestCase):
    def strips(self, *spec):
        prim, numbers = cards(spec)
        return render_model(HEAD_A, [prim]), numbers

    def test_a_strip_goes_whole_when_half_of_it_or_its_root_is_inside_and_there_is_no_patch(self):
        m, (within, rooted, tip, away, twice) = self.strips(WITHIN, ROOTED, TIP, AWAY, TWICE)
        region = parsed(volumes=[SLAB])
        p = RG.patch(m, region, hierarchy())
        self.assertEqual((p.vertices, p.stream, p.deltas, p.triangles, p.folded), (0, b"", b"", [0], 0))
        self.assertEqual(numbers_of(p), within | rooted | twice)  # not the one with only its end inside, nor the one away
        self.assertEqual(p.strips, 3)
        data = RG.encode(HEAD_A, region.shape_id(), m, p)
        f, after, _, _ = joined(m, data)
        self.assertEqual((f["patch_vertices"], f["lods"]), (0, [[]]))
        where = [after[v] for v, _ in f["moved"]]
        self.assertLess(radius(where[0]), 0.5 * RADIUS)  # inside the head, where no triangle of theirs is seen
        self.assertLess(max(math.dist(where[0], w) for w in where), 3e-4)
        self.assertEqual(RG.encode(HEAD_A, region.shape_id(), m, RG.patch(self.strips(WITHIN, ROOTED, TIP, AWAY, TWICE)[0], region, hierarchy())), data)
        self.assertEqual((len(data), hashlib.sha256(data).hexdigest()), GOLDEN_STRIPS)

    def test_strips_with_only_their_ends_inside_stay(self):
        m, _ = self.strips(TIP, AWAY)
        self.assertEqual(RG.patch(m, parsed(volumes=[SLAB]), hierarchy()), "only ends of loose strips reach into the region: they stay as they are")

    def test_on_strips_over_a_cap_the_strips_go_and_the_cap_stays_without_a_word(self):
        # a cap with more vertices inside than the strips have, under far more triangles of strips
        cap = ball(bumps=False, lat=10, lon=14)
        hair, numbers = cards([WITHIN, ROOTED] + [(0.2, 0.26, round(1.6 + 0.008 * n, 3), 0.0, False) for n in range(30)])
        m = render_model(HEAD_A, [cap, hair])
        far_side = {"center": [-0.12, 1.7, 0.0], "radii": [0.13, 0.2, 0.2]}
        patched(self, [m])
        files, report = RG.cook(None, None, parsed(volumes=[SLAB, far_side]))
        f = RG.decode(files[next(iter(files))])
        self.assertEqual(f["group"], RG.groups_of(m)[1].offset)
        self.assertEqual((f["patch_vertices"], {v for v, _ in f["moved"]}), (0, numbers[0] | numbers[1]))
        self.assertEqual(report["warnings"], [])

    def test_strips_on_a_skin_stay_and_are_said(self):
        lashes, _ = cards([WITHIN, ROOTED, TWICE])
        patched(self, [render_model(HEAD_A, [ball(), lashes])])
        files, report = RG.cook(None, None, parsed(volumes=[SIDES, SLAB]))
        self.assertGreater(RG.decode(files[next(iter(files))])["patch_vertices"], 0)
        self.assertEqual(len(report["warnings"]), 1, report["warnings"])
        self.assertIn("in another part of its own", report["warnings"][0])

    def test_skin_and_strips_of_one_part_each_go_their_way(self):
        skin = ball()
        hair, (rooted,) = cards([ROOTED])
        first = len(skin["positions"])
        both = {k: list(skin[k]) + list(hair[k]) for k in ("positions", "normals", "uvs", "tangents", "influences")}
        both["indices"] = skin["indices"] + [first + i for i in hair["indices"]]
        region = parsed(volumes=[SIDES])
        alone = RG.patch(render_model(HEAD_A, [skin]), region, hierarchy())
        p = RG.patch(render_model(HEAD_A, [both]), region, hierarchy())
        self.assertEqual((p.vertices, p.triangles, p.strips), (alone.vertices, alone.triangles, 1))
        self.assertEqual(numbers_of(p), numbers_of(alone) | {first + i for i in rooted})


class Schema(unittest.TestCase):
    def test_the_schema_names_the_slots_the_cook_takes(self):
        s = json.loads((HERE.parents[2] / "schema" / "cook.schema.json").read_text())
        rule = next(x for x in s["$defs"]["modelStep"]["allOf"] if x["if"]["properties"]["op"]["const"] == "region")
        self.assertEqual(rule["then"]["properties"]["of"]["enum"], list(RG.SLOTS))


class Patching(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.m = head()
        cls.region = parsed(volumes=[SIDES])
        cls.p = RG.patch(cls.m, cls.region, hierarchy())
        cls.data = RG.encode(HEAD_A, cls.region.shape_id(), cls.m, cls.p)
        cls.f, cls.after, cls.folded, cls.out = joined(cls.m, cls.data)
        cls.before = positions_of(cls.m)

    def test_the_file_says_what_it_is_for(self):
        h = self.m.desc["renderData"]["hash"]
        self.assertEqual(self.data[:8], struct.pack("<4sHH", b"KRGN", 1, 2))
        self.assertEqual(self.f["model"], HEAD_A)
        self.assertEqual(self.f["shape"], self.region.shape_id())
        self.assertEqual(self.f["base_hash"], struct.pack("<4I", h["size"], h["hash0"], h["hash1"], h["hash2"]))
        self.assertEqual(self.f["group"], self.m.desc["meshes"][0]["vertexDataByteOffset"])
        n = self.f["patch_vertices"]
        indices = sum(len(x) for x in self.f["lods"])
        self.assertEqual(len(self.data), 68 + 24 * n + 8 * n + 6 * n + 12 * len(self.f["moved"]) + 4 * 2 + 2 * indices)
        self.assertTrue(all(i < n for lod in self.f["lods"] for i in lod))
        self.assertGreater(len(self.f["lods"][0]), len(self.f["lods"][1]))  # the coarser LOD draws fewer of the same patch

    def test_the_vertices_of_both_bumps_are_moved_and_no_other(self):
        moved, used = {v for v, _ in self.f["moved"]}, set(M.indices_of(self.m, self.m.desc["meshes"][0]))
        inside = {i for i in used if ((abs(self.before[i][0]) - 0.115) / 0.03) ** 2 + ((self.before[i][1] - 1.7) / 0.048) ** 2 + (self.before[i][2] / 0.048) ** 2 < 1}
        self.assertEqual(moved, inside)
        self.assertTrue({i for i in used if radius(self.before[i]) > RADIUS + 0.004} <= moved)
        self.assertTrue(any(self.before[i][0] > 0 for i in moved) and any(self.before[i][0] < 0 for i in moved))
        self.assertEqual(self.p.picked, len(moved))

    def test_at_weight_0_the_patch_is_nothing(self):
        for tris in self.f["lods"]:
            for i in range(0, len(tris), 3):
                self.assertEqual(len({self.folded[v] for v in tris[i:i + 3]}), 1)

    def test_at_weight_1_the_old_vertices_are_inside_and_the_patch_is_the_ball(self):
        for v, _ in self.f["moved"]:
            self.assertLess(radius(self.after[v]), 0.5 * RADIUS)
        for tris in self.f["lods"]:
            for i in range(0, len(tris), 3):
                tri = [self.out[v] for v in tris[i:i + 3]]
                self.assertGreater(outward(tri), 0.0)
        for p in self.out:
            self.assertAlmostEqual(radius(p), RADIUS, delta=0.006)
        self.assertEqual(self.p.folded, 0)

    def test_the_patch_meets_the_skin_that_stays_and_has_no_crack_at_the_seam(self):
        tris = self.f["lods"][0]
        moved = {v for v, _ in self.f["moved"]}
        indices = M.indices_of(self.m, self.m.desc["meshes"][0])
        replaced = [t for t in zip(indices[0::3], indices[1::3], indices[2::3]) if moved & set(t)]
        self.assertEqual(len(tris), 3 * len(replaced))  # every triangle with a picked corner has its copy
        source = {local: self.before[v] for n, t in enumerate(replaced) for local, v in zip(tris[3 * n:3 * n + 3], t)}
        kept = {v for t in zip(indices[0::3], indices[1::3], indices[2::3]) if moved & set(t) for v in t if v not in moved}
        for local, p in source.items():
            if any(math.dist(p, self.before[v]) < 1e-5 for v in kept):
                self.assertLess(math.dist(self.out[local], p), 2e-4)  # the rim stays where the skin is
        by_place = {}
        for local, p in source.items():
            by_place.setdefault(tuple(round(x, 5) for x in p), []).append(self.out[local])
        twice = [v for v in by_place.values() if len(v) > 1]
        self.assertTrue(twice)
        for copies in twice:
            self.assertLess(max(math.dist(copies[0], c) for c in copies), 2e-4)

    def test_the_same_bytes_every_time(self):
        again = RG.patch(head(), parsed(volumes=[SIDES]), hierarchy())
        self.assertEqual(RG.encode(HEAD_A, self.region.shape_id(), self.m, again), self.data)
        # a fixed file: the same on every Python and every machine the tests run on
        self.assertEqual((len(self.data), hashlib.sha256(self.data).hexdigest()), GOLDEN)

    def test_a_one_sided_volume_takes_the_side_the_file_shows(self):
        p = RG.patch(self.m, parsed(volumes=[dict(SIDES, mirror=False)]), hierarchy())
        xs = [self.before[struct.unpack_from("<I", x)[0]][0] for x in p.moved]
        self.assertTrue(xs and all(x < 0 for x in xs))  # +x of the glTF file is -x of the game's

    def test_a_bone_takes_what_is_at_least_half_weighted_to_it(self):
        p = RG.patch(self.m, parsed(bone="j20"), hierarchy())
        moved = {struct.unpack_from("<I", x)[0] for x in p.moved}
        sides = {i for i in set(M.indices_of(self.m, self.m.desc["meshes"][0]))
                 if math.acos(min(1.0, abs(self.before[i][0]) / radius(self.before[i]))) < CAP}
        self.assertEqual(moved, sides)

    def test_a_part_that_is_inside_as_a_whole_is_folded_away_and_gets_no_patch(self):
        p = RG.patch(self.m, parsed(bone="Head"), hierarchy())
        self.assertEqual(p.vertices, 0)
        self.assertEqual(len(p.moved), len(set(M.indices_of(self.m, self.m.desc["meshes"][0]))))
        f = RG.decode(RG.encode(HEAD_A, self.region.shape_id(), self.m, p))
        self.assertEqual((f["patch_vertices"], f["lods"]), (0, [[], []]))

    def test_a_closed_mesh_takes_what_is_inside_it(self):
        lo, hi = (0.0853, 1.6517, -0.0513), (0.2, 1.7483, 0.0487)  # no face through a row of vertices
        with tempfile.TemporaryDirectory() as tmp:
            box(Path(tmp) / "box.gltf", lo, hi)
            r = parsed(Path(tmp), model="box.gltf")
            self.assertEqual(r.mesh.open_edges, 0)
            p = RG.patch(self.m, r, hierarchy())
        moved = {struct.unpack_from("<I", x)[0] for x in p.moved}
        inside = {i for i in set(M.indices_of(self.m, self.m.desc["meshes"][0]))  # +x of the glTF file is -x of the game's
                  if lo[0] < -self.before[i][0] < hi[0] and all(lo[c] < self.before[i][c] < hi[c] for c in (1, 2))}
        self.assertTrue(inside)
        self.assertEqual(moved, inside)

    def test_what_is_left_as_it_is_says_why(self):
        self.assertEqual(RG.patch(head(lift=1.0), self.region, hierarchy()), "nothing of it is inside the region")
        cloth = head()
        for mesh in cloth.desc["meshes"]:
            mesh["clothMeshIndex"] = 1
        self.assertEqual(RG.patch(cloth, self.region, hierarchy()), "its vertices inside the region move with cloth")
        other = head()
        for mesh in other.desc["meshes"]:
            mesh["positionQuantization"] = "none"
        self.assertEqual(RG.patch(other, self.region, hierarchy()), "its vertices are in a format no patch can be made for")


def box(path, lo, hi, faces=6):
    """A closed box as a glTF (faces below 6: an open one)."""
    corners = [(x, y, z) for x in (lo[0], hi[0]) for y in (lo[1], hi[1]) for z in (lo[2], hi[2])]
    quads = [(0, 1, 3, 2), (4, 6, 7, 5), (0, 4, 5, 1), (2, 3, 7, 6), (0, 2, 6, 4), (1, 5, 7, 3)][:faces]
    idx = [q[i] for q in quads for i in (0, 1, 2, 0, 2, 3)]
    pos = b"".join(struct.pack("<3f", *p) for p in corners)
    blob = pos + struct.pack(f"<{len(idx)}H", *idx)
    import base64
    doc = {"asset": {"version": "2.0"}, "scene": 0, "scenes": [{"nodes": [0]}], "nodes": [{"mesh": 0}],
           "meshes": [{"primitives": [{"attributes": {"POSITION": 0}, "indices": 1}]}],
           "accessors": [{"bufferView": 0, "componentType": 5126, "count": len(corners), "type": "VEC3", "min": list(lo), "max": list(hi)},
                         {"bufferView": 1, "componentType": 5123, "count": len(idx), "type": "SCALAR"}],
           "bufferViews": [{"buffer": 0, "byteOffset": 0, "byteLength": len(pos)}, {"buffer": 0, "byteOffset": len(pos), "byteLength": 2 * len(idx)}],
           "buffers": [{"byteLength": len(blob), "uri": "data:application/octet-stream;base64," + base64.b64encode(blob).decode()}]}
    Path(path).write_text(json.dumps(doc))


def game(models, slot="Head"):
    """The patches a made-up game of these RenderModels needs: the slot's items, the model reader and the skeleton."""
    by_guid = {m.guid: m for m in models}
    listed = {slot: [(g, [f"VC_Head_{n}"]) for n, g in enumerate(by_guid)]}
    return (mock.patch.object(RG, "slot_models", lambda k, t, shared=None: listed), mock.patch.object(RG.M, "load_render_model", lambda k, t, g: by_guid[g]),
            mock.patch.object(RG.M, "load_hierarchy", lambda k, t, g: hierarchy()))


def patched(test, models):
    for p in game(models):
        p.start()
        test.addCleanup(p.stop)


class EveryModelOfTheSlot(unittest.TestCase):
    def test_a_file_for_each_model_it_hits_and_the_rest_is_said(self):
        patched(self, [head(), head(HEAD_B, lift=1.0)])
        said = []
        region = parsed(volumes=[SIDES])
        files, report = RG.cook(None, None, region, say=said.append)
        name = f"{HEAD_A}.{guid_text(region.shape_id())}.region"
        self.assertEqual(list(files), [name])
        self.assertEqual(report["left"], [{"model": HEAD_B, "items": ["VC_Head_1"], "why": "nothing of it is inside the region"}])
        self.assertEqual([x["model"] for x in report["models"]], [HEAD_A])
        self.assertEqual((report["ok"], report["warnings"], len(said)), (True, [], 2))
        self.assertEqual(RG.cook(None, None, region)[0], files)

    def test_a_region_that_hits_nothing_says_so_in_one_line(self):
        patched(self, [head(), head(HEAD_B)])
        with self.assertRaises(RG.RegionError) as e:
            RG.cook(None, None, parsed(volumes=[{"center": [5.0, 0.0, 0.0], "radii": [0.1, 0.1, 0.1]}]))
        self.assertIn("region 'sides': it hides nothing on any of the 2 Head models of this game: nothing of it is inside the region", str(e.exception))
        self.assertNotIn("\n", str(e.exception))
        with self.assertRaises(RG.RegionError) as e:
            RG.cook(None, None, parsed(of="Beard", volumes=[SIDES]))
        self.assertIn("this game has no Beard model", str(e.exception))

    def test_a_patch_that_turns_over_is_warned_about_once(self):
        patched(self, [head(), head(HEAD_B)])
        made = RG.patch

        def turned(*a):
            p = made(*a)
            p.folded = 3
            return p

        with mock.patch.object(RG, "patch", turned):
            _, report = RG.cook(None, None, parsed(volumes=[SIDES]))
        self.assertEqual(len(report["warnings"]), 1, report["warnings"])
        self.assertIn("region 'sides': on 2 of 2 Head models the patch turns over on itself (6 triangles)", report["warnings"][0])

    def test_an_open_mesh_and_another_material_are_warned_about(self):
        lower = ball()
        half = lambda up: dict(lower, indices=[i for t in zip(lower["indices"][0::3], lower["indices"][1::3], lower["indices"][2::3])
                                               if (sum(lower["positions"][v][1] for v in t) / 3 >= 1.7) == up for i in t])
        patched(self, [render_model(HEAD_A, [half(True), half(False)])])
        with tempfile.TemporaryDirectory() as tmp:
            box(Path(tmp) / "box.gltf", (0.0853, 1.6517, -0.0513), (0.2, 1.7483, 0.0487), faces=5)
            _, report = RG.cook(None, None, parsed(Path(tmp), model="box.gltf", volumes=[SIDES]))
        self.assertTrue(any("is not a closed mesh" in w for w in report["warnings"]), report["warnings"])


@unittest.skipIf(test_kfc.zstd is None, "the made-up game's frames need Python 3.14's compression.zstd")
class Recipes(unittest.TestCase):
    """A mod with "bodyRegions" blocks and no step of its own: what a player's computer runs at install."""

    @classmethod
    def setUpClass(cls):
        cls.tmp = tempfile.TemporaryDirectory()
        cls.root = Path(cls.tmp.name)
        cls.t = F.types()
        cls.k = F.build(cls.root / "client", "client", cls.t)
        cls.server = F.build(cls.root / "server", "server", cls.t)

    @classmethod
    def tearDownClass(cls):
        cls.k.close()
        cls.server.close()
        cls.tmp.cleanup()

    def setUp(self):
        patched(self, [head(), head(HEAD_B)])
        self.mod = self.root / "mod"
        shutil.rmtree(self.mod, ignore_errors=True)
        (self.mod / "assets").mkdir(parents=True)
        (self.mod / "blocks").mkdir()
        (self.mod / "kiln.mod.json").write_text(json.dumps({"id": "region-mod", "version": "1.0.0", "side": "both", "clients": "mod"}))
        self.recipe = self.mod / "assets" / "cook.json"
        self.recipe.write_text(json.dumps({"format": 1, "tool": "modelcook", "out": "cooked", "steps": []}))

    def blocks(self, **regions):
        (self.mod / "blocks" / "regions.json").write_text(json.dumps({"format": 1, "bodyRegions": regions}))

    def cook(self, k=None):
        report = R.run(self.recipe, k or self.k, self.t, update_manifest=True)
        self.assertTrue(report["ok"], json.dumps(report, indent=1)[:3000])
        return report

    def files(self):
        return sorted(f.name for f in (self.mod / "assets" / "cooked").glob("*.region"))

    def names(self, **spec):
        shape = guid_text(parsed(**spec).shape_id())
        return [f"{g}.{shape}.region" for g in (HEAD_A, HEAD_B)]

    def test_a_block_needs_no_step_and_its_files_stay_in_cooked(self):
        self.blocks(sides={"of": "Head", "volumes": [SIDES]})
        report = self.cook()
        self.assertEqual(self.files(), self.names(volumes=[SIDES]))
        self.assertEqual([(s["op"], s["name"], len(s["models"])) for s in report["steps"]], [("region", "sides", 2)])
        self.assertEqual(sorted(o["file"] for o in report["outputs"] if o["file"].endswith(".region")), [f"cooked/{n}" for n in self.names(volumes=[SIDES])])
        # nothing of the game's data leaves the computer: assets/cooked is what `kiln package` leaves out, and no entry of the manifest names these
        manifest = self.mod / "assets" / "assets.json"
        self.assertNotIn(".region", manifest.read_text() if manifest.exists() else "")
        self.assertEqual([p for p in self.mod.rglob("*.region") if p.parent != self.mod / "assets" / "cooked"], [])
        self.assertFalse(R.needs_cook(self.recipe))

    def test_a_region_that_changed_or_went_takes_its_old_files_with_it(self):
        self.blocks(sides={"of": "Head", "volumes": [SIDES]})
        self.cook()
        wider = dict(SIDES, radii=[0.03, 0.05, 0.05])
        self.blocks(sides={"of": "Head", "volumes": [wider]})
        self.assertTrue(R.needs_cook(self.recipe))
        self.cook()
        self.assertEqual(self.files(), self.names(volumes=[wider]))
        kept = self.mod / "assets" / "cooked" / "mine.region"
        kept.write_bytes(b"not a cook's")
        self.blocks()
        self.cook()
        self.assertEqual(self.files(), ["mine.region"])

    def test_a_dedicated_server_makes_none(self):
        self.blocks(sides={"of": "Head", "volumes": [SIDES]})
        report = self.cook(self.server)
        self.assertEqual((self.files(), report["steps"][0]["skipped"]), ([], R.SKIPPED))

    def test_a_players_cook_goes_on_without_a_region_that_fails(self):
        self.blocks(sides={"of": "Head", "volumes": [SIDES]}, nothing={"of": "Head", "volumes": [{"center": [5, 0, 0], "radii": [0.1, 0.1, 0.1]}]},
                    wrong={"of": "Elbow", "volumes": [SIDES]})
        with self.assertRaisesRegex(steps.StepError, "region 'nothing': it hides nothing"):
            self.cook()
        with mock.patch.dict(os.environ, {AB.LEAVE_OUT: "1"}):
            report = AB.leaving_out(self.mod, lambda: R.run(self.recipe, self.k, self.t, update_manifest=True))
        self.assertTrue(report["ok"])
        self.assertEqual(self.files(), self.names(volumes=[SIDES]))
        said = json.loads((self.mod / "assets" / "cooked" / "left-out.json").read_text())
        self.assertEqual(sorted(said), ["bodyRegions nothing", "bodyRegions wrong"])

    def test_a_step_of_the_recipe_wins_over_the_block_of_its_name(self):
        self.blocks(sides={"of": "Head", "volumes": [SIDES]})
        wider = dict(SIDES, radii=[0.03, 0.05, 0.05])
        self.recipe.write_text(json.dumps({"format": 1, "tool": "modelcook", "out": "cooked", "steps": [{"op": "region", "name": "sides", "of": "Head", "volumes": [wider]}]}))
        self.cook()
        self.assertEqual(self.files(), self.names(volumes=[wider]))
        self.recipe.write_text(json.dumps({"format": 1, "tool": "modelcook", "out": "cooked", "steps": [{"op": "region", "name": "sides", "volumes": [wider]}]}))
        with self.assertRaisesRegex(R.RecipeError, "step 0 \\(region\\): \"of\""):
            R.load(self.recipe)


class PlacedParts(unittest.TestCase):
    def test_a_part_in_a_mods_place_is_cooked_as_a_part_in_a_slot_is(self):
        with tempfile.TemporaryDirectory() as tmp:
            mod = Path(tmp)
            (mod / "blocks").mkdir()
            TW.write_gltf(mod / "part.gltf", {})
            slot = {"name": "In a slot", "part": "Head", "look": {"model": "part.gltf", "attach": "Head"}}
            place = {"name": "In a place", "place": "extra", "look": {"model": "part.gltf", "attach": "Head", "hidesRegions": ["sides"]}}
            (mod / "blocks" / "p.json").write_text(json.dumps({"format": 1, "bodyParts": {"in-slot": slot}}))
            in_slot = W.steps_from_blocks(mod)
            (mod / "blocks" / "p.json").write_text(json.dumps({"format": 1, "bodyParts": {"in-place": place}}))
            in_place = W.steps_from_blocks(mod)
        self.assertEqual(len(in_place), 1)
        self.assertEqual(in_place, in_slot)


@unittest.skipUnless(GAME, "set KILN_GAME to a copy of the game folder")
class RealHeads(unittest.TestCase):
    def test_every_head_of_the_game(self):
        from kfc.archive import Kfc
        from kfc.refl import TypeDb
        k, t = Kfc(Path(GAME)), TypeDb.from_exe(Path(GAME) / "enshrouded.exe")
        self.addCleanup(k.close)
        region = parsed(volumes=[{"center": [0.1, 1.733, -0.024], "radii": [0.034, 0.076, 0.056], "mirror": True}])
        files, report = RG.cook(k, t, region)
        self.assertGreaterEqual(len(files), 26)
        self.assertEqual((report["left"], report["warnings"], [x["folded"] for x in report["models"] if x["folded"]]), ([], [], []))
        for x in report["models"]:
            self.assertGreater(x["vertices"], 100, x)


GOLDEN_STRIPS = (744, "3b262494ebce84ba45591e69d6b7fb8811772f544c83b48aaa9a8c85ea3ee6ee")
GOLDEN = (7110, "d27fd662ab255e503370f92b87baf36e7219263fbb7bc5c0f720314849c0da79")

if __name__ == "__main__":
    unittest.main()
