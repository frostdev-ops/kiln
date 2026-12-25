#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Bones of mods' own: the game calls kiln.visuals makes, on every measured client binary.

python3 -I native/services/visuals/tests/own_pose_sigdb_test.py

Verifies visuals.own_bones (client.d/own-pose.json) on all 6 measured clients:
  - the four call-site probes match once each and capture ownpose/GraphInstance, Create, GraphJoints, GraphReady, Submit
    and Release at the addresses measured
  - each target has the shape Kiln calls it with: the three pose calls are the render scene's thunks to one member
    (mov rcx,[rcx+d32]; jmp), GraphJoints writes a span through rcx, GraphReady returns a byte, GraphInstance is a function
  - the pose program stores what Create returns at +4 of the animation graph component, the pose handle Kiln reads
  - the pose table's submit takes 48 bytes a joint (turn, place, size), the layout Kiln builds
  - a flipped byte in any of the four call sites turns visuals.own_bones off
Requires Capstone; static in-memory PE inspection only (nothing launched or written).
"""
import copy
import hashlib
import sys
import unittest
from pathlib import Path

sys.dont_write_bytecode = True
ROOT = Path(__file__).resolve().parents[4]
sys.path.insert(0, str(ROOT / "tools" / "sigport"))
from capstone import CS_ARCH_X86, CS_MODE_64, Cs  # noqa: E402
from peimg import Image  # noqa: E402
from sides import merged  # noqa: E402
from sigdb_check import Resolver  # noqa: E402

BIN = Path("/mnt/Dongus/kiln-wave/sfi/out/binaries")
CLIENTS = {
    "5d9ef2f140b8ed49e30dbee655841b89d08baec20f799a1817e171a18a850c77": (26430625, BIN / "client-26430625/enshrouded.exe"),
    "9dc2f50dbc4e1734e75bdfc1f76cba141e5013529fa2b6b3f1af04398470253c": (27054636, BIN / "client-27054636/enshrouded.exe"),
    "20f1d447dffba3f027295ce8923296305b3ca7cd3db7e582c6030b958c306e9d": (27063612, BIN / "client-27063612/enshrouded.exe"),
    "12360f808cd3116e4169269e7f8ffd012cdb37ed38956c8dbfebf3bc0bb4bc33": (27093864, BIN / "client-27093864/enshrouded.exe"),
    "598f0973a2bc5752f0e9ce1f70a5fccbe1387f9b9a0a19100b8aa80dabdf21d6": (27234833, BIN / "client-27234833/enshrouded.exe"),
    "189a2b130a91ebcd87a5735c48e54ec6f6e29f8c91db6d49c3fece672add8478": (27410447, BIN / "client-27410447/enshrouded.exe"),
}
NAMES = ("GraphInstance", "Create", "GraphJoints", "GraphReady", "Submit", "Release")
WANT = {
    27410447: (0x941920, 0xF4D90, 0x938ED0, 0x93D920, 0xF8480, 0xF7D80),
    27234833: (0x941850, 0xF4D90, 0x938E00, 0x93D850, 0xF8480, 0xF7D80),
    27093864: (0x941460, 0xF4D40, 0x938A10, 0x93D460, 0xF8430, 0xF7D30),
    27063612: (0x941360, 0xF4E50, 0x938910, 0x93D360, 0xF8540, 0xF7E40),
    27054636: (0x9413F0, 0xF4E50, 0x9389A0, 0x93D3F0, 0xF8540, 0xF7E40),
    26430625: (0x93AD50, 0xF38F0, 0x932370, 0x936DC0, 0xF6F00, 0xF6800),
}
FEATURE = "visuals.own_bones"
PROBES = ("@ownpose/GraphInstance.call", "@ownpose/Create.call", "@ownpose/Submit.call", "@ownpose/Release.call")


def subdoc(doc, features):
    symbols, pending, constants = {}, [], {}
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


def make_case(steam, path):
    class OwnPoseSigdb(unittest.TestCase):
        @classmethod
        def setUpClass(cls):
            cls.image = Image(path)
            cls.doc = subdoc(merged(ROOT / "sigdb/symbols/client.json"), (FEATURE,))
            cls.symbols, cls.constants, cls.features = Resolver(cls.image, cls.doc).run()

        def rva(self, name):
            r = self.symbols.get(name, {})
            self.assertTrue(r.get("ok"), f"client-{steam}: {name} unresolved: {r.get('error')}")
            return r["rva"]

        def at(self, name, size):
            start = self.rva(f"ownpose/{name}")
            return self.image.img[start:start + size]

        def test_feature_and_addresses(self):
            self.assertTrue(self.features.get(FEATURE), f"client-{steam}: {FEATURE} off")
            for probe in PROBES:
                self.assertTrue(self.symbols.get(probe, {}).get("ok"), f"client-{steam}: {probe}")
            for name, want in zip(NAMES, WANT[steam]):
                self.assertEqual(self.rva(f"ownpose/{name}"), want, f"client-{steam}: {name}")

        def test_targets_have_the_shape_kiln_calls(self):
            members = set()
            for name in ("Create", "Submit", "Release"):
                code = self.at(name, 8)
                self.assertEqual((code[:3], code[7]), (bytes.fromhex("488b89"), 0xE9), f"client-{steam}: {name} is a thunk")
                members.add(code[3:7])
            self.assertEqual(len(members), 1, f"client-{steam}: the three calls are one pose table's")
            joints = self.at("GraphJoints", 16)
            self.assertEqual(joints[:3], bytes.fromhex("488b82"), f"client-{steam}: mov rax,[rdx+d32]")
            self.assertEqual(joints[7:10], bytes.fromhex("488901"), f"client-{steam}: mov [rcx],rax (the span's pointer)")
            ready = self.at("GraphReady", 8)
            self.assertEqual(ready[:3], bytes.fromhex("0fb681"), f"client-{steam}: movzx eax, byte [rcx+d32]")
            self.assertEqual(ready[7], 0xC3, f"client-{steam}: ret")
            self.assertEqual(self.at("GraphInstance", 10), bytes.fromhex("48895c2410564883ec20"), f"client-{steam}: prologue")

        def test_submit_takes_48_bytes_a_joint(self):
            # the thunk hands on to the pose table's own submit, which scales the count by 48 (lea r8,[rdx+rdx*2]; shl r8,4)
            thunk = self.rva("ownpose/Submit")
            target = thunk + 12 + int.from_bytes(self.image.img[thunk + 8:thunk + 12], "little", signed=True)
            body = self.image.img[target:target + 0x130]
            self.assertIn(bytes.fromhex("4c8d0452"), body, f"client-{steam}: count x 3")
            self.assertIn(bytes.fromhex("49c1e004"), body, f"client-{steam}: x 16")

        def test_the_pose_handle_is_at_4(self):
            # mov dword ptr [rax+4], ebx: the program keeps what Create returned there
            cs = Cs(CS_ARCH_X86, CS_MODE_64)
            create = self.rva("ownpose/Create")
            sites = [h for h in self.image.find("0F 11 45 ?? E8", limit=4096)
                     if h + 9 + int.from_bytes(self.image.img[h + 5:h + 9], "little", signed=True) == create]
            stores = []
            for site in sites:
                after = site + 9
                stores += [i for i in cs.disasm(self.image.img[after:after + 64], after)
                           if i.mnemonic == "mov" and i.op_str == "dword ptr [rax + 4], ebx"]
            self.assertEqual(len(stores), 1, f"client-{steam}: the pose program stores the new pose at +4")

        def test_a_changed_call_site_turns_the_feature_off(self):
            for probe in PROBES:
                pattern = self.doc["symbols"][probe]["find"][0]["pattern"]
                # the last fixed byte before the first capture is part of every match
                head = pattern.split("{")[0].split()
                fixed = max(i for i, t in enumerate(head) if t != "??")
                wildcard = pattern
                for hole in ("{ownpose/GraphInstance:rel32}", "{ownpose/Create:rel32}", "{ownpose/GraphJoints:rel32}",
                             "{ownpose/GraphReady:rel32}", "{ownpose/Submit:rel32}", "{ownpose/Release:rel32}"):
                    wildcard = wildcard.replace(hole, "?? ?? ?? ??")
                hits = self.image.find(wildcard, limit=4)
                self.assertEqual(len(hits), 1, f"client-{steam}: {probe} matches once")
                _, _, feats = Resolver(flip_byte(self.image, hits[0] + fixed), self.doc).run()
                self.assertFalse(feats.get(FEATURE), f"client-{steam}: a changed {probe} left {FEATURE} on")

    OwnPoseSigdb.__name__ = f"OwnPoseSigdb_client_{steam}"
    return OwnPoseSigdb


def load_tests(loader, tests, pattern):
    suite = unittest.TestSuite()
    found = 0
    for want_sha, (steam, path) in CLIENTS.items():
        if not path.is_file():
            continue
        sha = hashlib.sha256(path.read_bytes()).hexdigest()
        if sha != want_sha:
            raise AssertionError(f"{path}: sha256 {sha}, expected {want_sha}")
        found += 1
        suite.addTests(loader.loadTestsFromTestCase(make_case(steam, path)))
    if found != len(CLIENTS):
        raise AssertionError(f"only {found} of {len(CLIENTS)} client binaries under {BIN}")
    return suite


if __name__ == "__main__":
    unittest.main()
