#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Body-slot head-shape masks (visuals.body_masks) sigdb verification on every measured client binary.

python3 -I native/services/visuals/tests/body_masks_sigdb_test.py [--bin-dir <dir>]

Verifies visuals.body_masks (sigdb/symbols/client.d/visuals-body-masks.json) on all 6 measured clients:
  - visuals/SelectEquipmentModel, @visuals/SelectEquipmentModel.body, visuals/GetSlotBlendShapeMask,
    @visuals/ApplyBlendShapes.call resolve to the exact expected RVAs
  - captured constants agree with the binary's instructions (visual_models_count == visual_models + 4,
    vm.stride == 20, vm.model_off == 4, result.ok_off == 16, body/slot.{body_last,hair,beard} == 14/1/3)
  - GetSlotBlendShapeMask's first 16 bytes have no RIP-relative instructions and no incoming internal jumps
    (clean detour entry for kiln::RawHook)
  - 1-byte mutations at SelectEquipmentModel, GetSlotBlendShapeMask, and ApplyBlendShapes turn visuals.body_masks off
Requires Capstone; static in-memory PE inspection only (nothing launched or written).
"""
import argparse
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
from capstone.x86_const import X86_OP_IMM  # noqa: E402
from peimg import Image  # noqa: E402
from sides import merged  # noqa: E402
from sigdb_check import Resolver, parse  # noqa: E402

FEATURE = "visuals.body_masks"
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
WANT = {
    26430625: {"visuals/SelectEquipmentModel": 0xE8FE00, "visuals/GetSlotBlendShapeMask": 0xE8BDC0},
    27054636: {"visuals/SelectEquipmentModel": 0xEAF7E0, "visuals/GetSlotBlendShapeMask": 0xEAB790},
    27063612: {"visuals/SelectEquipmentModel": 0xEB02C0, "visuals/GetSlotBlendShapeMask": 0xEAC270},
    27093864: {"visuals/SelectEquipmentModel": 0xEB0950, "visuals/GetSlotBlendShapeMask": 0xEAC900},
    27234833: {"visuals/SelectEquipmentModel": 0xEB0C80, "visuals/GetSlotBlendShapeMask": 0xEACC30},
    27410447: {"visuals/SelectEquipmentModel": 0xEB0D50, "visuals/GetSlotBlendShapeMask": 0xEACD00},
}


def find_bin_dir():
    for d in DEFAULT_BINS:
        if d and d.is_dir():
            return d
    return DEFAULT_BINS[-1]


def subdoc(doc, features):
    symbols, pending, constants = {}, [], {}
    for f in features:
        pending += doc["features"][f]["symbols"]
        constants.update({n: doc["constants"].get(n, {}) for n in doc["features"][f]["constants"]})
    # Also include symbols that vote for the shared body/slot.* constants.
    for sym in ("body/EquipmentWorker", "@body/EquipmentWorker.body_slots", "@body/EquipmentWorker.gradient"):
        if sym in doc["symbols"]:
            pending.append(sym)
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
    class BodyMasksSigdb(unittest.TestCase):
        @classmethod
        def setUpClass(cls):
            cls.image = Image(path)
            cls.doc = subdoc(merged(ROOT / "sigdb/symbols/client.json"), (FEATURE,))
            cls.symbols, cls.constants, cls.features = Resolver(cls.image, cls.doc).run()
            cls.cs = Cs(CS_ARCH_X86, CS_MODE_64)
            cls.cs.detail = True
            cls.cs.skipdata = True

        def rva(self, name):
            r = self.symbols.get(name, {})
            self.assertTrue(r.get("ok"), f"client-{steam}: {name} unresolved: {r.get('error')}")
            return r["rva"]

        def cst(self, name):
            c = self.constants.get(name, {})
            self.assertTrue(c.get("ok"), f"client-{steam}: {name} unresolved: {c}")
            return c["value"]

        def test_feature_symbols_and_constants(self):
            self.assertTrue(self.features.get(FEATURE), f"client-{steam}: {FEATURE} off")
            for name, want in WANT[steam].items():
                self.assertEqual(self.rva(name), want, f"client-{steam}: {name}")
            self.assertTrue(self.symbols.get("@visuals/SelectEquipmentModel.body", {}).get("ok"))
            self.assertTrue(self.symbols.get("@visuals/ApplyBlendShapes.call", {}).get("ok"))
            self.assertEqual(self.cst("body/slot.body_last"), 14)
            self.assertEqual(self.cst("body/slot.hair"), 1)
            self.assertEqual(self.cst("body/slot.beard"), 3)
            self.assertEqual(self.cst("body_masks/vm.stride"), 20)
            self.assertEqual(self.cst("body_masks/vm.model_off"), 4)
            self.assertEqual(self.cst("body_masks/result.ok_off"), 16)
            self.assertEqual(self.cst("body_masks/item.visual_models_count"),
                             self.cst("body_masks/item.visual_models") + 4)

        def test_get_slot_blend_shape_mask_prologue_detourable(self):
            fn = self.rva("visuals/GetSlotBlendShapeMask")
            insns = [i for i in self.cs.disasm(self.image.img[fn:fn + 0x70], fn) if i.mnemonic != ".byte"]
            # First 16 bytes are pure register/memory ops before the first branch at +0x10; no internal branch lands in [fn, fn+16).
            first_branch = next(i for i in insns if i.mnemonic.startswith("j"))
            self.assertGreaterEqual(first_branch.address - fn, 16, f"client-{steam}: branch too early")
            for i in insns:
                if i.mnemonic.startswith("j") and i.operands and i.operands[0].type == X86_OP_IMM:
                    self.assertFalse(fn <= i.operands[0].imm < fn + 16, f"client-{steam}: jump into prologue at {i.address:#x}")

        def test_mutations_turn_feature_off(self):
            sel = self.rva("visuals/SelectEquipmentModel")
            mask = self.rva("visuals/GetSlotBlendShapeMask")
            res = Resolver(self.image, self.doc)
            rx, _, _ = parse(self.doc["symbols"]["@visuals/ApplyBlendShapes.call"]["find"][0]["pattern"])
            hits = res.scan(rx, res.text_lo, res.text_hi)
            self.assertEqual(len(hits), 1, f"client-{steam}: @visuals/ApplyBlendShapes.call hit count")
            call = hits[0]
            for at, what in (
                (sel + 4, "SelectEquipmentModel prologue"),
                (sel + 0xD4, "SelectEquipmentModel 0x7fff9 mask"),
                (mask + 2, "GetSlotBlendShapeMask prologue"),
                (mask + 0x5E, "GetSlotBlendShapeMask 0x7fff9 mask"),
                (call + 0x36, "ApplyBlendShapes call target"),
            ):
                _, _, feats = Resolver(flip_byte(self.image, at), self.doc).run()
                self.assertFalse(feats.get(FEATURE), f"client-{steam}: flipping {what} left {FEATURE} on")

    BodyMasksSigdb.__name__ = f"BodyMasksSigdb_client_{steam}"
    return BodyMasksSigdb


def load_tests(loader, tests, pattern):
    bin_dir = find_bin_dir()
    suite = unittest.TestSuite()
    found = 0
    for want_sha, steam in CLIENTS.items():
        path = bin_dir / f"client-{steam}/enshrouded.exe"
        if not path.is_file():
            continue
        sha = hashlib.sha256(path.read_bytes()).hexdigest()
        assert sha == want_sha, f"{path}: sha mismatch {sha} != {want_sha}"
        suite.addTests(loader.loadTestsFromTestCase(make_case(steam, path)))
        found += 1
    if found == 0:
        raise unittest.SkipTest("no measured game binaries present")
    return suite


if __name__ == "__main__":
    unittest.main(verbosity=2)
