# SPDX-License-Identifier: MIT
"""Read-only checks for kiln.render v8's GPU frame clock (0.2.0-dev.32.17, kiln#184; sigdb feature render.gpu_frames in
sigdb/symbols/client.d/gpu-frames.json; native/services/ui/gpu_frames.cpp; docs/kiln/render.md "GPU frame clock").
These tests never execute a game binary.

The clock reads three counters and the frames-in-flight count on the game's graphics device (the render-graph owner's
device, whose renderer is the application's target renderer). Their offsets are captured where the game's own code
uses them: BeginFrame raises the completed frame and stamps the slot it takes with the next frame, EndFrame stores the
next frame as the submitted one and counts it on, the device's teardown drains 2 x frames-in-flight slots. The S5
scope rule: every name the fragment adds is an input of render.gpu_frames only, but for the ones SHARERS names, and
losing any of them holds exactly that feature and its sharers (the character preview and every other feature keep their
state).

    KILN_GPU_FRAMES_CLIENT_EXES=<26430625 copy>:<27054636 copy>:<27063612 copy>:<27093864 copy> \\
        python3 -I -m unittest discover -s tools/sigport/tests -p test_gpu_frames.py
(any subset, any order; matched to its build by sha256. Without the variable the copies under
/mnt/Dongus/kiln-wave/sfi/out/binaries are read when they exist.)
"""
import copy
import hashlib
import json
import os
from pathlib import Path
import struct
import sys
import unittest

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
from peimg import Image
from sides import merged
from sigdb_check import HOLE, Resolver, parse

ROOT = Path(__file__).resolve().parents[3]
BIN = Path("/mnt/Dongus/kiln-wave/sfi/out/binaries")
FRAGMENT = ROOT / "sigdb/symbols/client.d/gpu-frames.json"
FEATURE = "render.gpu_frames"
# build -> sha256, the probes' hits (BeginFrame +0x316, EndFrame +0x123, the device teardown's drain loop end, the
# render-graph owner's getter) and the function starts the research names (research-184's per-build table)
BUILDS = {
    26430625: ("5d9ef2f140b8ed49e30dbee655841b89d08baec20f799a1817e171a18a850c77",
               {"@render/BeginFrame": 0xFC94D6, "@render/EndFrame": 0x10111E3, "@render/DeviceDrain": 0xFEA0AC,
                "@render/RenderGraphOwner.field": 0x907C20}, 0xFC91C0, 0x10110C0, 0xFE9710),
    27054636: ("9dc2f50dbc4e1734e75bdfc1f76cba141e5013529fa2b6b3f1af04398470253c",
               {"@render/BeginFrame": 0xFEBE86, "@render/EndFrame": 0x1036CA3, "@render/DeviceDrain": 0x100F36C,
                "@render/RenderGraphOwner.field": 0x90E200}, 0xFEBB70, 0x1036B80, 0x100E9D0),
    27063612: ("20f1d447dffba3f027295ce8923296305b3ca7cd3db7e582c6030b958c306e9d",
               {"@render/BeginFrame": 0xFEC966, "@render/EndFrame": 0x1037783, "@render/DeviceDrain": 0x100FE4C,
                "@render/RenderGraphOwner.field": 0x90E170}, 0xFEC650, 0x1037660, 0x100F4B0),
    27093864: ("12360f808cd3116e4169269e7f8ffd012cdb37ed38956c8dbfebf3bc0bb4bc33",
               {"@render/BeginFrame": 0xFED1F6, "@render/EndFrame": 0x1038013, "@render/DeviceDrain": 0x10106DC,
                "@render/RenderGraphOwner.field": 0x90E270}, 0xFECEE0, 0x1037EF0, 0x100FD40),
}
# 26430625 has the counters 8 bytes lower than the three later builds
CONSTANTS = {
    26430625: {"render/device.frame_next": 0x568, "render/device.frame_submitted": 0x570,
               "render/device.frame_completed": 0x578, "render/device.frames_in_flight": 0x440,
               "render/renderer.graph_owner": 0xE30},
    27054636: {"render/device.frame_next": 0x570, "render/device.frame_submitted": 0x578,
               "render/device.frame_completed": 0x580, "render/device.frames_in_flight": 0x440,
               "render/renderer.graph_owner": 0xE48},
}
CONSTANTS[27063612] = CONSTANTS[27093864] = CONSTANTS[27054636]
# what the clock reads of the character preview's names (ui.character_preview_backend keeps its own lists)
SHARED_SYMBOLS = ["preview/RecordFrame", "preview/RenderGraphOwner", "preview/VulkanBackendVtable"]
SHARED_CONSTANTS = ["preview/app.target_renderer", "preview/owner.device", "preview/device.backend"]
SHARED_VALUES = {"preview/app.target_renderer": 0x5A0, "preview/owner.device": 8, "preview/device.backend": 0x278}
OWN = ["@render/BeginFrame", "@render/EndFrame", "@render/DeviceDrain", "@render/RenderGraphOwner.field"]
# names of the fragment another feature reads on purpose: kiln.ui.native_image takes the same way to the device
# (native_images.cpp: renderer -> render-graph owner -> device) and needs the clock anyway
SHARERS = {"render/renderer.graph_owner": {"ui.native_images"}}
# built on the clock (1.0's model overlay names render.gpu_frames as an input): it lists the clock's names and falls with it
DEPENDENTS = {"ui.model_overlay"}


def held_by(names):
    """The features that fall when `names` are lost."""
    return {FEATURE}.union(DEPENDENTS, *(SHARERS.get(n, set()) for n in names))


def clients():
    listed = [p for p in os.environ.get("KILN_GPU_FRAMES_CLIENT_EXES", "").split(os.pathsep) if p]
    paths = listed or [str(p) for p in (BIN / f"client-{b}/enshrouded.exe" for b in BUILDS) if p.is_file()]
    out = []
    for path in paths:
        sha = hashlib.sha256(Path(path).read_bytes()).hexdigest()
        build = next((b for b, row in BUILDS.items() if row[0] == sha), None)
        if build is None:
            raise AssertionError(f"{path} is not a measured client build ({sha[:8]})")
        out.append((build, Image(path)))
    return out


def captured_by(doc, name):
    """(symbols, constants) the definition `name` captures in its patterns."""
    syms, consts = set(), set()
    for f in doc["symbols"][name]["find"]:
        for hole, kind in HOLE.findall(f["pattern"]):
            (syms if kind == "rel32" else consts).add(hole)
    return syms, consts


class GpuFramesDefinitions(unittest.TestCase):
    """What needs no exe: the fragment's shape, the feature's exact lists and the S5 scope."""

    @classmethod
    def setUpClass(cls):
        cls.doc = json.loads(FRAGMENT.read_text())
        cls.client = merged(ROOT / "sigdb/symbols/client.json")

    def test_the_feature_lists_exactly_what_the_clock_reads(self):
        self.assertEqual("client", self.doc["side"])
        self.assertNotIn("extends", self.doc)
        feature = self.doc["features"][FEATURE]
        self.assertEqual(sorted(SHARED_SYMBOLS + OWN), sorted(feature["symbols"]))
        self.assertEqual(sorted(SHARED_CONSTANTS + list(CONSTANTS[26430625])), sorted(feature["constants"]))
        self.assertEqual(sorted(OWN), sorted(self.doc["symbols"]))
        self.assertEqual(sorted(CONSTANTS[26430625]), sorted(self.doc["constants"]))
        self.assertEqual(["render.gpu_frames"], sorted(self.doc["features"]))

    def test_only_probes_nothing_hooked_or_called(self):
        # every name the fragment adds is a probe ("@"): Kiln reads the captured offsets, it links into and calls none of them
        for name in self.doc["symbols"]:
            self.assertTrue(name.startswith("@"), name)
            for f in self.doc["symbols"][name]["find"]:
                self.assertNotIn("offset", f, name)
        # no fixed values: every constant is captured from the game's code (next twice: BeginFrame's load, EndFrame's)
        for name, c in self.doc["constants"].items():
            self.assertNotIn("value", c, name)
        self.assertEqual(2, self.doc["constants"]["render/device.frame_next"]["min_votes"])

    def test_every_capture_is_read_by_the_feature(self):
        feature = self.doc["features"][FEATURE]
        for name in OWN:
            syms, consts = captured_by(self.doc, name)
            self.assertLessEqual(syms, set(feature["symbols"]), name)
            self.assertLessEqual(consts, set(feature["constants"]), name)
            self.assertTrue(consts, name)  # each probe captures what the clock reads; none is a bare check

    def test_no_other_feature_reads_a_name_of_the_fragment(self):
        own_names = set(OWN) | set(CONSTANTS[26430625])
        for name, f in self.client["features"].items():
            if name == FEATURE or name in DEPENDENTS:
                continue
            shared = {n for n, sharers in SHARERS.items() if name in sharers}
            self.assertEqual(shared, own_names & (set(f.get("symbols", [])) | set(f.get("constants", []))), name)

    def test_a_lost_definition_holds_exactly_the_feature(self):
        # the names a lost definition takes with it (its captures, the constants that then miss a vote) are read by
        # render.gpu_frames and its sharers, and by no other feature
        for name in OWN:
            syms, consts = captured_by(self.doc, name)
            lost = {name} | consts
            held = {f for f, d in self.client["features"].items() if lost & (set(d.get("symbols", [])) | set(d.get("constants", [])))}
            self.assertEqual(held_by(lost), held, name)

    def test_the_character_preview_is_unchanged(self):
        preview = self.client["features"]["ui.character_preview_backend"]
        for name in SHARED_SYMBOLS:
            self.assertIn(name, preview["symbols"])
        for name in SHARED_CONSTANTS:
            self.assertIn(name, preview["constants"])
        own_names = set(OWN) | set(CONSTANTS[26430625])
        self.assertFalse(own_names & (set(preview["symbols"]) | set(preview["constants"])))

    def test_the_server_composition_has_no_gpu_frames(self):
        doc = merged(ROOT / "sigdb/symbols/server.json")
        self.assertNotIn(FEATURE, doc.get("features", {}))
        for name in OWN:
            self.assertNotIn(name, doc.get("symbols", {}))


class GpuFramesSignatures(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.doc = json.loads(FRAGMENT.read_text())
        cls.clients = clients()
        cls.results = {}

    def resolved(self, build, image, doc=None):
        if doc is not None:
            return Resolver(image, doc).run()
        if build not in self.results:
            self.results[build] = Resolver(image, merged(ROOT / "sigdb/symbols/client.json")).run()
        return self.results[build]

    def each(self):
        if not self.clients:
            self.skipTest("no client copy: set KILN_GPU_FRAMES_CLIENT_EXES")
        yield from self.clients

    def hit(self, build, image, name):
        """The matches (up to 3) of the probe `name`'s strategy: in .text, a scoped probe inside its scope."""
        doc = json.loads(FRAGMENT.read_text())
        f = doc["symbols"][name]["find"][0]
        rx, _holes, _n = parse(f["pattern"])
        r = Resolver(image, merged(ROOT / "sigdb/symbols/client.json"))
        lo, hi = r.text_lo, r.text_hi
        if "scope" in f:
            lo = self.resolved(build, image)[0][f["scope"]["symbol"]]["rva"]
            hi = lo + f["scope"]["size"]
        return r.scan(rx, lo, hi, limit=3)

    def test_resolves_on_every_measured_client(self):
        for build, image in self.each():
            syms, consts, features = self.resolved(build, image)
            with self.subTest(build=build):
                self.assertTrue(features[FEATURE])
                self.assertTrue(features["ui.character_preview_backend"])
                for name in OWN:
                    self.assertTrue(syms[name]["ok"], name)
                for name, value in CONSTANTS[build].items():
                    self.assertEqual(value, consts[name]["value"], name)
                for name, value in SHARED_VALUES.items():
                    self.assertEqual(value, consts[name]["value"], name)

    def test_each_probe_matches_once_where_the_research_read_it(self):
        for build, image in self.each():
            _sha, hits, begin, end, destroy = BUILDS[build]
            with self.subTest(build=build):
                for name, rva in hits.items():
                    self.assertEqual([rva], self.hit(build, image, name), name)
                self.assertEqual(begin + 0x316, hits["@render/BeginFrame"])
                self.assertEqual(end + 0x123, hits["@render/EndFrame"])
                self.assertEqual(destroy + 0x99C, hits["@render/DeviceDrain"])
                syms = self.resolved(build, image)[0]
                self.assertEqual(hits["@render/RenderGraphOwner.field"], syms["preview/RenderGraphOwner"]["rva"])

    def test_the_counters_are_the_ones_the_code_moves(self):
        # BeginFrame: completed = max(completed, slot.frame); slot.frame = next. EndFrame: submitted = next; ++next.
        for build, image in self.each():
            _sha, hits, *_ = BUILDS[build]
            img = image.img
            k = CONSTANTS[build]
            with self.subTest(build=build):
                b = hits["@render/BeginFrame"]
                self.assertEqual(bytes.fromhex("49 8B 46 18 48 3B 86"), bytes(img[b:b + 7]))  # rax = slot.frame; cmp completed
                self.assertEqual(k["render/device.frame_completed"], struct.unpack_from("<I", img, b + 7)[0])
                self.assertEqual(bytes.fromhex("49 89 46 18"), bytes(img[b + 0x36:b + 0x3A]))  # slot.frame = rax (= next)
                e = hits["@render/EndFrame"]
                self.assertEqual(k["render/device.frame_next"], struct.unpack_from("<I", img, e + 3)[0])
                self.assertEqual(bytes.fromhex("48 89 87"), bytes(img[e + 0x11:e + 0x14]))  # mov [rdi + submitted], rax
                self.assertEqual(k["render/device.frame_submitted"], struct.unpack_from("<I", img, e + 0x14)[0])
                self.assertEqual(bytes.fromhex("48 FF 87"), bytes(img[e + 0x64:e + 0x67]))  # inc qword [rdi + next]
                self.assertEqual(k["render/device.frame_next"], struct.unpack_from("<I", img, e + 0x67)[0])
                # the three counters are consecutive aligned u64 fields
                self.assertEqual(k["render/device.frame_next"] + 8, k["render/device.frame_submitted"])
                self.assertEqual(k["render/device.frame_submitted"] + 8, k["render/device.frame_completed"])
                self.assertEqual(0, k["render/device.frame_next"] % 8)

    def test_the_first_frame_is_one(self):
        # The graphics device's set-up stores next = 1 (mov qword [r13 + next], 1; the constructor leaves submitted and
        # completed 0), once on each build: frame numbers start at 1, so completed 0 claims no frame finished and a stamp
        # taken from next is never reached before the GPU finished that frame (review r184, static read).
        first_frame_store = {26430625: 0xFDC280, 27054636: 0xFFF6F0, 27063612: 0x10001D0, 27093864: 0x1000A60}
        for build, image in self.each():
            k = CONSTANTS[build]
            r = Resolver(image, merged(ROOT / "sigdb/symbols/client.json"))
            rx, _holes, _n = parse("49 C7 85 " + " ".join(f"{x:02X}" for x in struct.pack("<I", k["render/device.frame_next"]))
                                   + " 01 00 00 00")
            with self.subTest(build=build):
                self.assertEqual([first_frame_store[build]], r.scan(rx, r.text_lo, r.text_hi, limit=3))

    def test_losing_a_definition_holds_only_the_feature(self):
        builds = [c for c in self.each()]
        build, image = next(((b, i) for b, i in builds if b == 26430625), builds[0])
        full = self.resolved(build, image)[2]
        for name in OWN:
            doc = copy.deepcopy(merged(ROOT / "sigdb/symbols/client.json"))
            del doc["symbols"][name]
            features = self.resolved(build, image, doc)[2]
            changed = {f for f in full if full[f] != features.get(f)}
            with self.subTest(lost=name):
                self.assertEqual(held_by(captured_by(self.doc, name)[1]), changed)


if __name__ == "__main__":
    unittest.main()
