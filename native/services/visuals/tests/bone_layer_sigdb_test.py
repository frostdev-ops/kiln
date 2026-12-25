#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""The bone layer and body proportions (visuals.bone_layer, visuals.body_proportions) on every measured binary.

python3 -I native/services/visuals/tests/bone_layer_sigdb_test.py [--bin-dir <dir>]

Verifies sigdb/symbols/{client,server}.d/bone-layer.json:
  - both features are on for the 6 measured clients, at the exact RVAs read in the game's code
  - anim/GraphPoseReady is found once on every client and server build, is the call that follows the evaluator's
    last step on the pose stack, and is the same code on both
  - anim/GraphInstance is the second of the game's two copies of the handle lookup
  - the captured offsets hold what the reverse engineering read
  - a flipped byte at a matched site turns the feature off
Requires Capstone; static in-memory PE inspection only (nothing launched or written).
"""
import copy
import hashlib
import os
import sys
import unittest
from pathlib import Path

sys.dont_write_bytecode = True
ROOT = Path(__file__).resolve().parents[4]
sys.path.insert(0, str(ROOT / "tools" / "sigport"))
from capstone import CS_ARCH_X86, CS_MODE_64, Cs  # noqa: E402
from peimg import Image  # noqa: E402
from sides import merged  # noqa: E402
from sigdb_check import Resolver, parse  # noqa: E402

LAYER = "visuals.bone_layer"
SIZES = "visuals.body_proportions"
TAP = "anim/GraphPoseReady"
DEFAULT_BINS = [
    Path(os.environ["KILN_GAME_EXES"]) if "KILN_GAME_EXES" in os.environ else None,
    Path.home() / "kiln-runner/game-exes/sfi-binaries",
]
CLIENTS = {
    "5d9ef2f140b8ed49e30dbee655841b89d08baec20f799a1817e171a18a850c77": 26430625,
    "9dc2f50dbc4e1734e75bdfc1f76cba141e5013529fa2b6b3f1af04398470253c": 27054636,
    "20f1d447dffba3f027295ce8923296305b3ca7cd3db7e582c6030b958c306e9d": 27063612,
    "12360f808cd3116e4169269e7f8ffd012cdb37ed38956c8dbfebf3bc0bb4bc33": 27093864,
    "598f0973a2bc5752f0e9ce1f70a5fccbe1387f9b9a0a19100b8aa80dabdf21d6": 27234833,
    "189a2b130a91ebcd87a5735c48e54ec6f6e29f8c91db6d49c3fece672add8478": 27410447,
}
SERVERS = (26430253, 27054986, 27094742, 27235125, 27410843)
NAMES = (TAP, "anim/PoseStackTop", "anim/GraphInstance", "anim/PoseMatrices", "anim/PoseSubmit")
WANT = {
    26430625: (0x92F101, 0x937810, 0x93AD50, 0x171B20, 0x113260),
    27054636: (0x935731, 0x93DE40, 0x9413F0, 0x173E70, 0x1149E0),
    27063612: (0x9356A1, 0x93DDB0, 0x941360, 0x173E70, 0x1149E0),
    27093864: (0x9357A1, 0x93DEB0, 0x941460, 0x173D80, 0x1148D0),
    27234833: (0x935B91, 0x93E2A0, 0x941850, 0x173DD0, 0x114920),
    27410447: (0x935C61, 0x93E370, 0x941920, 0x173DD0, 0x114920),
}
SERVER_TAP = {26430253: 0x7677E1, 27054986: 0x76E081, 27094742: 0x76E431, 27235125: 0x76E2C1, 27410843: 0x76E321}
BLOCK = 0x41  # the tap's block: from the first test that guards it to the call
# Offsets that are the same on every measured client. render_scene.poses moved after 26430625.
CONSTANTS = {
    "anim/instance.two_pass": 0x508, "anim/instance.force": 0xF52, "anim/stack.depth": 0x30, "anim/stack.joints": 0x38,
    "anim/stack.frame": 0x28, "anim/stack.buffer": 0x18, "anim/hierarchy.count": 0x30, "anim/hierarchy.parents": 0x18,
    "anim/scene.entry_stride": 0x98, "anim/scene.entry_pose": 8, "anim/pose.start": 8, "anim/pose.count": 0xC,
    "anim/scene.locals": 0x8C0, "anim/scene.matrices": 0x8D8,
}


def bin_dir():
    if "--bin-dir" in sys.argv:
        at = sys.argv.index("--bin-dir")
        chosen = Path(sys.argv[at + 1])
        del sys.argv[at:at + 2]
        return chosen
    for d in DEFAULT_BINS:
        if d and d.is_dir():
            return d
    return DEFAULT_BINS[-1]


BINS = bin_dir()


def subdoc(doc):
    features = [f for f in (LAYER, SIZES) if f in doc["features"]]
    symbols, pending, constants = {}, [TAP], {}
    for f in features:
        pending += doc["features"][f]["symbols"]
        constants.update({n: doc["constants"].get(n, {}) for n in doc["features"][f]["constants"]})
    while pending:
        name = pending.pop()
        if name in symbols or name not in doc["symbols"]:
            continue
        symbols[name] = doc["symbols"][name]
        pending += [f["scope"]["symbol"] for f in doc["symbols"][name]["find"] if "scope" in f]
    return {"symbols": symbols, "constants": constants, "features": {f: doc["features"][f] for f in features}}


def flip_byte(image, rva):
    raw = bytearray(image.img)
    raw[rva] ^= 0xFF
    out = copy.copy(image)
    out.img = bytes(raw)
    tva, vsz = out.sections[".text"]
    out.text = out.img[tva:tva + vsz]
    return out


def code(image, rva, before, after):
    """The instructions around a site as text without their targets and displacements."""
    cs = Cs(CS_ARCH_X86, CS_MODE_64)
    cs.detail = True
    out = []
    for i in cs.disasm(image.img[rva - before:rva + after], rva - before):
        raw = bytes(i.bytes)
        if i.disp_size:
            raw = raw[:i.disp_offset] + bytes(i.disp_size) + raw[i.disp_offset + i.disp_size:]
        if i.mnemonic in ("call", "jmp") and i.imm_size:
            raw = raw[:i.imm_offset] + bytes(i.imm_size) + raw[i.imm_offset + i.imm_size:]
        out.append((i.address - rva, i.mnemonic, raw.hex()))
    return out


def client_case(steam, path):
    class BoneLayerClient(unittest.TestCase):
        @classmethod
        def setUpClass(cls):
            cls.image = Image(path)
            cls.doc = subdoc(merged(ROOT / "sigdb/symbols/client.json"))
            cls.symbols, cls.constants, cls.features = Resolver(cls.image, cls.doc).run()

        def rva(self, name):
            r = self.symbols.get(name, {})
            self.assertTrue(r.get("ok"), f"client-{steam}: {name} unresolved: {r.get('error')}")
            return r["rva"]

        def site(self, name):
            """Where a probe (which has no address of its own) matched."""
            resolver = Resolver(self.image, self.doc)
            rx, _, _ = parse(self.doc["symbols"][name]["find"][0]["pattern"])
            hits = resolver.scan(rx, resolver.text_lo, resolver.text_hi)
            self.assertEqual(len(hits), 1, f"client-{steam}: {name} hit count")
            return hits[0]

        def test_features_and_addresses(self):
            for feature in (LAYER, SIZES):
                self.assertTrue(self.features.get(feature), f"client-{steam}: {feature} off")
            for name, want in zip(NAMES, WANT[steam]):
                self.assertEqual(self.rva(name), want, f"client-{steam}: {name}")

        def test_captured_offsets(self):
            want = dict(CONSTANTS, **{"anim/render_scene.poses": 0x98 if steam == 26430625 else 0xA0})
            for name, value in want.items():
                c = self.constants.get(name, {})
                self.assertTrue(c.get("ok"), f"client-{steam}: {name} unresolved: {c}")
                self.assertEqual(c["value"], value, f"client-{steam}: {name}")

        def test_the_tap_is_a_call_and_the_lookup_a_function(self):
            self.assertEqual(self.image.img[self.rva(TAP)], 0xE8, f"client-{steam}: the tap is not a call")
            lookup = self.rva("anim/GraphInstance")
            self.assertEqual(self.image.img[lookup - 4:lookup], b"\xCC" * 4, f"client-{steam}: not a function start")

        def test_mutations_turn_features_off(self):
            for name, feature, offset in (
                (TAP, LAYER, 0),
                ("anim/PoseStackTop", LAYER, 1),
                ("anim/GraphInstance", LAYER, 2),
                ("anim/PoseMatrices", LAYER, 2),
                ("anim/PoseMatrices", SIZES, 2),
                # anim/PoseSubmit itself is also named by the thunk that jumps to it, so the thunk and a probe.
                ("@anim/PoseSubmitThunk", SIZES, 1),
                ("@anim/PoseUpdate.matrices", SIZES, 1),
            ):
                at = self.site(name) if name.startswith("@") else self.rva(name)
                _, _, features = Resolver(flip_byte(self.image, at + offset), self.doc).run()
                self.assertFalse(features.get(feature), f"client-{steam}: flipping {name} left {feature} on")

    BoneLayerClient.__name__ = f"BoneLayerSigdb_client_{steam}"
    return BoneLayerClient


def server_case(build, path, client_path):
    class BoneLayerServer(unittest.TestCase):
        def test_the_tap_is_on_the_server_too(self):
            image = Image(path)
            symbols, _, features = Resolver(image, subdoc(merged(ROOT / "sigdb/symbols/server.json"))).run()
            self.assertTrue(symbols[TAP].get("ok"), f"server-{build}: {symbols[TAP].get('error')}")
            self.assertEqual(symbols[TAP]["rva"], SERVER_TAP[build], f"server-{build}")
            self.assertNotIn(LAYER, features, "the layer itself is the client's")
            if client_path is not None:
                client = Image(client_path)
                # from the two tests that lead into the block to the call: the same registers, offsets and constants
                server = code(image, symbols[TAP]["rva"], BLOCK, 5)
                self.assertEqual(server, code(client, WANT[27410447][0], BLOCK, 5), f"server-{build}: not the client's code")
                self.assertEqual([m for _, m, _ in server[:2]], ["test", "je"], f"server-{build}: the block moved")

    BoneLayerServer.__name__ = f"BoneLayerSigdb_server_{build}"
    return BoneLayerServer


def load_tests(loader, tests, pattern):
    suite = unittest.TestSuite()
    found, newest = 0, None
    for want_sha, steam in CLIENTS.items():
        path = BINS / f"client-{steam}/enshrouded.exe"
        if not path.is_file():
            continue
        sha = hashlib.sha256(path.read_bytes()).hexdigest()
        assert sha == want_sha, f"{path}: sha mismatch {sha} != {want_sha}"
        suite.addTests(loader.loadTestsFromTestCase(client_case(steam, path)))
        found += 1
        if steam == 27410447:
            newest = path
    for build in SERVERS:
        path = BINS / f"server-{build}/enshrouded_server.exe"
        if path.is_file():
            suite.addTests(loader.loadTestsFromTestCase(server_case(build, path, newest)))
            found += 1
    if found == 0:
        raise unittest.SkipTest("no measured game binaries present")
    return suite


if __name__ == "__main__":
    unittest.main(verbosity=2)
