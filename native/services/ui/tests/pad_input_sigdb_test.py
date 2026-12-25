#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Offline checks of the game's DirectInput read (issue 401; sigdb feature ui.pad_input.dinput in
sigdb/symbols/client.d/client-dinput-pad.json, dinput_pad.cpp); no game process.

1. dinput_pad.cpp takes the place and the two offsets from the feature, and holds no game address or offset itself.
2. With a client exe (KILN_CLIENT_EXES=a:b:c or KILN_CLIENT_EXE; read as a file, never run; never the Steam folder on
   Linux): the feature resolves, the place is right after a call through the device's GetDeviceState slot (+0x48) for a
   DIJOYSTATE2 (0x110 bytes), and a pattern that no longer matches turns off only this feature.
"""
import copy
import os
import re
import sys
from pathlib import Path

root = Path(__file__).resolve().parents[4]
sys.path.insert(0, str(root / 'tools/sigport'))
from peimg import Image  # noqa: E402
from sigdb_check import Resolver  # noqa: E402
from sides import merged  # noqa: E402

FEATURE, SITE = 'ui.pad_input.dinput', 'dinput/PadStateRead'
DEVICE, STATE = 'dinput/reader.device', 'dinput/read.state'

doc = merged(str(root / 'sigdb/symbols/client.json'))
feature = doc['features'][FEATURE]
assert feature['symbols'] == [SITE] and set(feature['constants']) == {DEVICE, STATE}

code = (root / 'native/services/ui/dinput_pad.cpp').read_text(encoding='utf-8')
assert 'g_state_at = static_cast<int8_t>(state);' in code, 'a d8 hole is unsigned: the state lies below rbp'
for name in (FEATURE, SITE, DEVICE, STATE):
    assert f'"{name}"' in code, f'dinput_pad.cpp does not ask for {name}'
hook = code[code.index('void KILN_CALL on_read('):]
hook = hook[:hook.index('\n}\n')]
assert not re.search(r'0x[0-9a-fA-F]+', hook), 'the hook holds an offset of its own'

exes = [p for p in os.environ.get('KILN_CLIENT_EXES', '').split(':') if p] or \
    ([os.environ['KILN_CLIENT_EXE']] if os.environ.get('KILN_CLIENT_EXE') else [])
exes = [e for e in exes if '.local/share/Steam' not in e]
if not exes:
    print('pad_input_sigdb: names gated; no client exe given (KILN_CLIENT_EXES), resolve checks skipped')
    sys.exit(0)

for exe in exes:
    path = Path(exe)
    assert path.is_file(), exe
    image = Image(path)
    syms, consts, feats = Resolver(image, copy.deepcopy(doc)).run()
    assert feats[FEATURE], f'{FEATURE} does not resolve on {exe}'
    site = syms[SITE]['rva']
    device, state = consts[DEVICE]['value'], consts[STATE]['value'] - 0x100  # a d8 hole is unsigned
    before = bytes(image.img[site - 12:site])
    # lea r8, [rbp + state]; mov edx, 0x110; call [rax + 0x48]
    assert before == bytes([0x4C, 0x8D, 0x45, state & 0xFF]) + b'\xBA\x10\x01\x00\x00\xFF\x50\x48', f'{exe}: {before.hex(" ")}'
    assert device == 8 and -0x80 <= state < 0, f'{exe}: device +{device:#x}, state {state:#x}'
    broken = copy.deepcopy(doc)
    find = broken['symbols'][SITE]['find'][0]
    find['pattern'] = find['pattern'].replace('BA 10 01', 'BA 11 01', 1)
    off = Resolver(image, broken).run()[2]
    assert not off[FEATURE] and all(off[f] == feats[f] for f in feats if f != FEATURE), \
        'a pattern that no longer matches turns off only this feature'
    print(f'pad_input_sigdb: {path.parent.name}: the place {site:#x}, device +{device:#x}, state rbp{state:+#x}')
print('pad_input_sigdb: ok')
