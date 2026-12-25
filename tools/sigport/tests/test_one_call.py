# SPDX-License-Identifier: MIT
"""tools/sigport/one_call.py: the functions that had one call when the names were given.

The first class needs no exe. The others read client 27410447 and server 27410843 (never executed):

    KILN_LISTED_CLIENT_EXE=<read-only enshrouded.exe 27410447> KILN_LISTED_SERVER_EXE=<enshrouded_server.exe 27410843> \\
        python3 -I tools/sigport/tests/test_one_call.py
"""
import hashlib
import json
import os
from pathlib import Path
import struct
import sys
import unittest

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
import one_call
from peimg import Image
from sides import merged
from sigdb_check import Resolver

ROOT = Path(__file__).resolve().parents[3]
SHA = {"client": "189a2b130a91ebcd87a5735c48e54ec6f6e29f8c91db6d49c3fece672add8478",  # client 27410447
       "server": "8fbc801bcbe6645cf0a37f8f98a7d9352e475506bb7118640f55e9037814a427"}  # server 27410843


class Fake:
    """An image of one .text at 0x1000 and a data part behind it."""

    base = 0x140000000
    text_va = 0x1000

    def __init__(self, text, data=b""):
        self.text = text
        self.img = bytes(self.text_va) + text + data


def rel(opcode, at, target):
    return opcode + struct.pack("<i", target - (at + len(opcode) + 4))


class Counting(unittest.TestCase):
    TARGET = 0x1800

    def places(self, text, data=b""):
        return one_call.reaching(Fake(text, data), {self.TARGET})[self.TARGET]

    def test_one_call_is_one_place(self):
        self.assertEqual([0x1000], self.places(rel(b"\xe8", 0x1000, self.TARGET)))

    def test_a_second_call_a_jump_a_lea_and_a_stored_address_count(self):
        text = rel(b"\xe8", 0x1000, self.TARGET)
        for opcode in (b"\xe8", b"\xe9", b"\x0f\x84", b"\x48\x8d\x0d"):
            text += rel(opcode, 0x1000 + len(text), self.TARGET)
        found = self.places(text, struct.pack("<Q", Fake.base + self.TARGET))
        self.assertEqual(6, len(found))

    def test_check_is_red_for_two_places_and_silent_for_a_name_that_did_not_resolve(self):
        text = rel(b"\xe8", 0x1000, self.TARGET)
        listed = {"client": {"a/B": "a.b", "a/Gone": "a.gone"}}
        symbols = {"a/B": {"ok": True, "rva": self.TARGET}, "a/Gone": {"ok": False}}
        ok = one_call.check(Fake(text), "client", symbols, listed)
        self.assertEqual([True], [good for good, _line in ok])
        red = one_call.check(Fake(text + rel(b"\xe8", 0x1000 + len(text), self.TARGET)), "client", symbols, listed)
        self.assertEqual([False], [good for good, _line in red])
        self.assertTrue(red[0][1].startswith("FAIL  one-call a.b: 2 places"), red[0][1])

    def test_every_listed_name_is_a_listed_function(self):
        entries = json.loads((ROOT / "schema/registry/gameFunctions.json").read_text())["entries"]
        by_id = {entry["id"]: entry for entry in entries}
        for side, names in one_call.load().items():
            for symbol, fid in names.items():
                with self.subTest(side=side, name=fid):
                    self.assertEqual(symbol, by_id[fid]["symbol"])
                    self.assertIn(by_id[fid]["side"], (side, "both"))


class Exe:
    side = ""

    def test_every_listed_function_is_reached_from_one_place(self):
        exe = os.environ.get(f"KILN_LISTED_{self.side.upper()}_EXE")
        if not exe:
            self.skipTest(f"set KILN_LISTED_{self.side.upper()}_EXE to a read-only copy of the exe")
        if hashlib.sha256(Path(exe).read_bytes()).hexdigest() != SHA[self.side]:
            self.skipTest(f"{exe} is not the build these names were given on")
        image = Image(exe)
        symbols = Resolver(image, merged(ROOT / f"sigdb/symbols/{self.side}.json")).run()[0]
        listed = one_call.load()
        lines = one_call.check(image, self.side, symbols, listed)
        self.assertEqual(len(listed[self.side]), len(lines), "every listed function resolves")
        self.assertEqual([], [line for ok, line in lines if not ok])


class ClientOneCall(Exe, unittest.TestCase):
    side = "client"


class ServerOneCall(Exe, unittest.TestCase):
    side = "server"


if __name__ == "__main__":
    unittest.main()
