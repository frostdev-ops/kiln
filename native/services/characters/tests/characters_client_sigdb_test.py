#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Static proofs of kiln.characters' two client reads on explicit read-only client exes; nothing is run, no file changed:
characters.local (the character the player plays, sigdb/symbols/client.d/menu-start.json) and characters.client_players
(the players the client knows of, client-players.json).

    python3 -I native/services/characters/tests/characters_client_sigdb_test.py [client.exe ...]

Without arguments it takes KILN_CLIENT_EXE and those of the measured clients that exist where
character_editor_ui_sigdb_test.py looks for them. Always (no exe needed): the sources read only names their feature gates; both features are qualified (static) on
clients 27234833 and 27410447 with the same values; both have their capability rows. Per exe (the whole client sigdb is
resolved: a minute or two): both features resolve, the values are this exe's; each of the list's patterns matches exactly
once in its scope; the list's positions are scaled by 2^-32 (32.32 fixed point to metres); player_ui reads
BasicPlayerInfos and writes G38UiPlayData.
"""
import copy
import hashlib
import json
import os
import re
import struct
import sys
from pathlib import Path

sys.dont_write_bytecode = True
ROOT = Path(__file__).resolve().parents[4]
sys.path.insert(0, str(ROOT / 'tools/sigport'))
sys.path.insert(0, str(Path(__file__).resolve().parent))
from character_editor_ui_sigdb_test import BIN  # noqa: E402  (the measured clients' folder)
from peimg import Image  # noqa: E402
from sides import compose  # noqa: E402
from sigdb_check import Resolver, parse  # noqa: E402

KNOWN = {'598f0973a2bc5752f0e9ce1f70a5fccbe1387f9b9a0a19100b8aa80dabdf21d6': 27234833,
         '189a2b130a91ebcd87a5735c48e54ec6f6e29f8c91db6d49c3fece672add8478': 27410447}
FEATURES = {'characters.local': ('menu-start.json', 'native/services/characters/local_character.cpp', r'"((?:menu|save)/[A-Za-z0-9_.]+)"'),
            'characters.client_players': ('client-players.json', 'native/services/characters/client_players.cpp', r'"(players/[A-Za-z0-9_./]+)"')}
checks = 0


def check(ok, text):
    global checks
    checks += 1
    if not ok:
        raise AssertionError(text)
    print('PASS ' + text, flush=True)


parts = {name: doc for name, doc, _ in compose('client')}
caps = json.loads((ROOT / 'sigdb/capabilities/characters.json').read_text())['capabilities']
MEASURED = {}
for feature, (fname, src, names) in FEATURES.items():
    feat = parts[fname]['features'][feature]
    used = set(re.findall(names, (ROOT / src).read_text()))
    gated = set(feat['symbols']) | set(feat['constants'])
    check(used and used <= gated, f'{Path(src).name} reads only names {feature} gates ({len(used)})')
    q = feat['qualification']
    builds = {b['steam_build']: b for b in q['builds']}
    check(q['level'] == 'static' and q['side'] == 'client' and {27234833, 27410447} <= set(builds) and
          all(KNOWN.get(builds[b]['exe_sha256']) == b for b in (27234833, 27410447)) and
          builds[27234833]['constants'] == builds[27410447]['constants'],
          f'{feature} is qualified (static) on clients 27234833 and 27410447, with the same values')
    MEASURED[feature] = builds[27410447]['constants']
    row = caps.get(feature, {})
    check(row.get('kind') == 'sigdb-feature' and row.get('sides') == ['client'] and row.get('api'),
          f'{feature} has its capability row (sigdb/capabilities/characters.json)')


def hits_of(image, pattern, lo, hi):
    rx, _, _ = parse(pattern)
    out, i = [], lo
    while True:
        m = rx.search(image.img, i, hi)
        if not m:
            return out
        out.append(m.start())
        i = m.start() + 1


def run(exe):
    raw = Path(exe).read_bytes()
    sha = hashlib.sha256(raw).hexdigest()
    build = KNOWN.get(sha)
    if not build:
        print(f'characters client sigdb: {exe} ({sha[:8]}) is not a qualified client: both reads stay off there')
        return
    print(f'---- client {build} ({sha[:8]})')
    image = Image(exe)
    img = image.img
    doc = {'symbols': {}, 'constants': {}, 'features': {}}
    for _, d, _ in compose('client'):
        for k in ('symbols', 'constants', 'features'):
            doc[k].update(copy.deepcopy(d.get(k, {})))
    for f in doc['features'].values():
        f.pop('qualification', None)
    found, consts, feats = Resolver(image, copy.deepcopy(doc)).run()
    rva = {n: r['rva'] for n, r in found.items() if isinstance(r, dict) and r.get('ok') and isinstance(r.get('rva'), int)}
    val = {n: c['value'] for n, c in consts.items() if c.get('ok') and 'value' in c}
    for feature, measured in MEASURED.items():
        check(feats.get(feature), f'{build}: {feature} resolves')
        for n, v in measured.items():
            check(val.get(n) == v, f'{build}: the measured {n} = {v:#x} is this exe\'s')

    mine = parts['client-players.json']['symbols']
    start = rva['players/client.ListAppend']
    for name, sym in mine.items():
        for st in sym['find']:
            lo, hi = image.text_va, image.text_va + len(image.text)
            if 'scope' in st:
                lo, hi = start, start + st['scope']['size'] + 64
            n = len(hits_of(image, st['pattern'], lo, hi))
            check(n == 1, f'{build}: {name}\'s pattern matches exactly once{" in its scope" if "scope" in st else ""} ({n})')
    # the fixed-point factor player_ui keeps in xmm9 for every position of the list: movss xmm9, [rip + 2^-32]
    loads = hits_of(image, 'F3 44 0F 10 0D ?? ?? ?? ??', start - 0x3000, start)
    scales = [struct.unpack_from('<f', img, at + 9 + struct.unpack_from('<i', img, at + 5)[0])[0] for at in loads]
    check(2.0 ** -32 in scales, f'{build}: the list\'s positions are 32.32 fixed point scaled by 2^-32 ({len(loads)} loads)')
    catalog = json.loads((ROOT / 'sigdb/programs/client' / f'{sha}.json').read_text())
    lists = next(p for p in catalog['programs'] if p['name'] == 'player_ui')['lists']
    check('BasicPlayerInfos' in lists['sys_read'] and 'G38UiPlayData' in lists['sys_write'],
          f'{build}: player_ui reads BasicPlayerInfos and writes G38UiPlayData')
    # the roster's layout agrees with the permission byte kiln.players reads there
    check(val['players/roster.stride'] == 0xa0 and val['players/roster.bytes'] == 16 * 0xa0,
          f'{build}: 16 roster records of 0xa0 bytes')


exes = sys.argv[1:] or [p for p in [os.environ.get('KILN_CLIENT_EXE')] +
                        [str(BIN / f'client-{b}/enshrouded.exe') for b in KNOWN.values()] if p and Path(p).is_file()]
if not exes:
    print(f'characters client sigdb: {checks} passed; no client exe, the per-build checks skipped')
    sys.exit(0)
for exe in exes:
    if not Path(exe).is_file():
        print(f'characters client sigdb: {exe} is missing, skipped')
        continue
    run(exe)
print(f'characters client sigdb: {checks} passed, 0 failed')
