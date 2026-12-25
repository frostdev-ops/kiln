#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Writes a bone set and a clip with the cook's own writers (tools/modelcook), for the native readers' test bone_files_test.cpp, which knows
what is in them. Usage: cooked_bones.py <folder>"""
import pathlib
import sys

sys.path.insert(0, str(pathlib.Path(__file__).resolve().parents[4] / "tools" / "modelcook"))
from cook import boneclip, boneset  # noqa: E402

out = pathlib.Path(sys.argv[1])
out.mkdir(parents=True, exist_ok=True)
half = 0.5 ** 0.5
# three bones in a line on the head (joint 17), the last one swings by itself
line = boneset.OwnSet(full="mymod:line", number=0x12345678, guid="00112233-4455-6677-8899-aabbccddeeff", names=["line_1", "line_2", "line_3"],
                      parents=[17, 102, 103], bind=[], rest=[((0.0, 0.1, 0.0), (0.0, 0.0, 0.0, 1.0)), ((0.2, 0.0, 0.0), (0.0, 0.0, half, half)),
                                                            ((0.3, 0.0, 0.0), (0.0, 0.0, 0.0, 1.0))],
                      chains=(), swinging={104}, warnings=[])
(out / "line.kbones").write_bytes(line.file())
# 31 frames, one second: the head turns 90 degrees about z and stays where it is; the first own bone moves up a metre and doubles
turn, place, size = boneclip.TURN, boneclip.PLACE, boneclip.SIZE
import math  # noqa: E402

still, one = (0.0, 0.0, 0.0), (1.0, 1.0, 1.0)
frames = [f / 30 for f in range(31)]
head = [(still, (0.0, 0.0, math.sin(t * math.pi / 4), math.cos(t * math.pi / 4)), one) for t in frames]
first = [((0.0, t, 0.0), (0.0, 0.0, 0.0, 1.0), (1.0 + t, 1.0, 1.0)) for t in frames]
(out / "line.kbclip").write_bytes(boneclip._file([(17, turn, 1.0, head), (102, place | size, 0.5, first)], [39], 31, 1.0, True, line))
