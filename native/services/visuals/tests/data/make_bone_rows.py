#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""bone_rows.txt: the rows Kiln.Visuals hands native for one character, byte for byte as kiln_own_bones.h and kiln_bone_layer.h
lay them out (little-endian, x64). The C# side writes exactly these (BoneSeamTests.cs); a native test reads them.

The character (entity 10) holds m:walk at a quarter since 1000 ms, and m:both (weight 0.5, speed 2, fade 1 s in) since 1000 ms,
stopped at 1250 ms with 0.5 s to fade. Code turns j17 by (0, 0.6, 0, 0.8) at half weight, and puts bone 103 of the set m:frill
exactly at (1, 2, 3) and twice its size. The legs (joints 2, 3, 4, 6, 7, 8) are 0.75 long and 1.3 thick."""
import pathlib
import struct


def number(full):
    h = 0x811C9DC5
    for b in full.encode():
        h = ((h ^ b) * 0x01000193) & 0xFFFFFFFF
    return h


NAN = b"\x00\x00\xc0\xff"  # .NET's float.NaN: a reader asks isnan, not for these bits


def clip(name, order, weight, speed, place, fade_in, fade_out, start, end):
    return (struct.pack("<Iiff", number(name), order, weight, speed) + (NAN if place is None else struct.pack("<f", place))
            + struct.pack("<ffIqq", fade_in, fade_out, 0, start, end))


def turn(set_, joint, flags, order, weight, quat, offset, scale):
    return struct.pack("<IHHif4f3f3f", set_, joint, flags, order, weight, *quat, *offset, *scale)


walk = clip("m:walk", 0, 1, 1, 0.25, 0.2, 0.2, 1000, 0)
ROWS = {
    "player.playing": walk + clip("m:both", 1, 0.5, 2, None, 1, 0.5, 1000, 1250),
    "own.playing": clip("m:both", 0, 0.5, 2, None, 1, 0.5, 1000, 1250),
    "player.turns": turn(0, 17, 1, 0, 0.5, (0, 0.6, 0, 0.8), (0, 0, 0), (1, 1, 1)),
    "own.turns": turn(number("m:frill"), 103, 2 | 4 | 8, 0, 1, (0, 0, 0, 1), (1, 2, 3), (2, 2, 2)),
    "player.proportions": b"".join(struct.pack("<HHff", j, 0, 0.75, 1.3) for j in (2, 3, 4, 6, 7, 8)),
}

if __name__ == "__main__":
    text = "".join(f"{name} {data.hex()}\n" for name, data in ROWS.items())
    pathlib.Path(__file__).with_name("bone_rows.txt").write_text(text, newline="\n")
