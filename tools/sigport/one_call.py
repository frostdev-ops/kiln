#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Functions the game reaches from one place only (tools/sigport/one_call.json).

A mod that wants to act on one call of the game wraps a named call (gameFunctions "calls"). The functions listed here got
no name: each was reached by one call and nothing else, so a hook or a wrapper on the whole function does the same. A
game update can add a second caller, and then a mod on the whole function also runs for that one. This check counts, on
the exe at hand, the places that reach each of them:

  sigdb_check.py  one line per listed function the definitions declare; "FAIL  one-call ..." (exit 1) when it is not one
  port.py         the same lines in report.txt for the new exe, and each FAIL on stderr (also with --quiet)

When a line is red: give the old call its own name (gameFunctions "calls" and its sigdb row, docs/kiln/services/hooks.md
"Wrap one call of a function") and take the function off the list.

A place that reaches a function: a rel32 call or jump to its start, an rip-relative lea of it, or its address as a 64-bit
value anywhere in the image. The bytes are searched, not disassembled, so a chance match can turn a line red; it cannot
keep one green.
"""
import json
import re
import struct
from pathlib import Path

LIST = Path(__file__).resolve().parent / "one_call.json"
# call / jmp rel32, jcc rel32, lea reg, [rip + disp32]: (opening bytes, how many bytes before the displacement)
FORMS = ((re.compile(rb"[\xe8\xe9]", re.S), 1), (re.compile(rb"\x0f[\x80-\x8f]", re.S), 2),
         (re.compile(rb"[\x48\x4c]\x8d[\x05\x0d\x15\x1d\x25\x2d\x35\x3d]", re.S), 3))


def load(path=LIST):
    """{side: {sigdb symbol: registry id}}"""
    doc = json.loads(Path(path).read_text())
    return {side: doc[side] for side in ("server", "client")}


def reaching(image, targets):
    """{rva: the places that reach it} for each rva of targets, on a peimg.Image."""
    found = {rva: set() for rva in targets}
    text = image.text
    for pattern, lead in FORMS:
        at = 0
        while True:
            match = pattern.search(text, at)
            if not match:
                break
            at = match.start() + 1  # overlapping candidates are all looked at
            end = match.start() + lead + 4
            if end > len(text):
                continue
            target = image.text_va + end + struct.unpack_from("<i", text, end - 4)[0]
            if target in found:
                found[target].add(image.text_va + match.start())
    for rva in found:
        value = struct.pack("<Q", image.base + rva)
        at = image.img.find(value)
        while at != -1:
            found[rva].add(at)
            at = image.img.find(value, at + 1)
    return {rva: sorted(places) for rva, places in found.items()}


def check(image, side, symbols, listed=None):
    """[(ok, line)] for the listed functions of the side that `symbols` (name -> {"ok", "rva"}) has resolved. A name the
    definitions do not declare or do not resolve gets no line: the resolution check says that itself."""
    wanted = (listed or load()).get(side, {})
    at = {name: symbols[name]["rva"] for name in wanted
          if symbols.get(name, {}).get("ok") and "rva" in symbols[name]}
    places = reaching(image, set(at.values()))
    lines = []
    for name, rva in sorted(at.items()):
        here = places[rva]
        if len(here) == 1:
            lines.append((True, f"  ok  one-call {wanted[name]}: reached from {here[0]:#x} only"))
        else:
            where = ", ".join(f"{p:#x}" for p in here[:6]) or "nowhere"
            lines.append((False, f"FAIL  one-call {wanted[name]}: {len(here)} places reach {name} ({rva:#x}): {where}. "
                                 "It had one, so it has no call name; see tools/sigport/one_call.py."))
    return lines
