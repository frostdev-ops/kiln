#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Offline checks of what a game client's hidden lines read (sigdb/symbols/client.d/chat.json, feature chat.hidden); no
game process.

1. Every sigdb name hidden.cpp must have is listed by chat.hidden (the roster's three constants are optional there: a
   sender's entity is not known without them), and every name the feature lists is declared or captured.
2. With client exes (KILN_CLIENT_EXES=a:b:c or KILN_CLIENT_EXE; read as files, never run; never the Steam folder): on
   27410447 (189a2b13) the feature resolves and the captures have the values Greeneye's Radiance uses since the game
   build of 2026-12-01 (hidden_chat.h: command 0x78, before that 0x74). On every build where it resolves, the chat
   command's text length sits behind 1024 bytes of text at +2 and a broken capture turns off only chat.hidden. On an
   older build where it does not resolve, hidden lines are off there, and what is missing is printed.
"""
import copy
import hashlib
import os
import re
import sys
from pathlib import Path

root = Path(__file__).resolve().parents[4]
sys.path.insert(0, str(root / 'tools/sigport'))
from peimg import Image  # noqa: E402
from sigdb_check import Resolver  # noqa: E402
from sides import merged  # noqa: E402

doc = merged(str(root / 'sigdb/symbols/client.json'))
for name in [n for n, d in doc.get('symbols', {}).items() if isinstance(d, dict) and 'sig' in d and 'find' not in d]:
    doc.setdefault('sigs', {})[name] = doc['symbols'].pop(name)['sig']
F = doc['features']
assert 'chat.hidden' in F, 'feature missing: chat.hidden'
listed = set(F['chat.hidden']['symbols']) | set(F['chat.hidden']['constants'])

declared = set(doc['symbols']) | set(doc['constants'])
captured = set()
for d in doc['symbols'].values():
    for f in d.get('find', []) if isinstance(d, dict) else []:
        captured |= set(re.findall(r'\{([^}:]+):rel32\}', f.get('pattern', '')))
for n in listed:
    assert n in declared or n in captured, f'chat.hidden lists {n}, which sigdb does not declare or capture'

code = (root / 'native/services/chat/hidden.cpp').read_text()
used = set(re.findall(r'"((?:chat|chatui|clientitems)/[A-Za-z0-9_.]+)"', code))
assert used, 'hidden.cpp names no sigdb symbol'
assert used <= listed, f'hidden.cpp reads names chat.hidden does not gate: {sorted(used - listed)}'
assert '"chat.hidden"' in code, 'hidden.cpp asks for its feature'

exes = [p for p in os.environ.get('KILN_CLIENT_EXES', '').split(':') if p] or \
    ([os.environ['KILN_CLIENT_EXE']] if os.environ.get('KILN_CLIENT_EXE') else [])
exes = [e for e in exes if '.local/share/Steam' not in e]
if not exes:
    print('chat_hidden_sigdb: names gated; no client exe given (KILN_CLIENT_EXES), resolve checks skipped')
    sys.exit(0)

MEASURED = {'189a2b13': {'chat/cmd.send_chat': 0x78, 'chat/cmd.tail': 0x404, 'chat/client.local_handle': 0x46a154}}


def signed(v):
    return v - (1 << 32) if v >= 1 << 31 else v


for exe in exes:
    path = Path(exe)
    assert path.is_file(), exe
    image = Image(path)
    sha = hashlib.sha256(path.read_bytes()).hexdigest()

    def resolve(d):
        return Resolver(image, copy.deepcopy(d)).run()

    syms, consts, feats = resolve(doc)
    if not feats['chat.hidden']:
        missing = ', '.join(f'{n}: {(syms.get(n) or consts.get(n) or {}).get("error")}' for n in sorted(listed)
                            if not (syms.get(n) or consts.get(n) or {}).get('ok'))
        assert sha[:8] not in MEASURED, f'chat.hidden does not resolve on {sha[:8]}: {missing}'
        print(f'chat_hidden_sigdb: {sha[:8]}: chat.hidden is off on this build ({missing})')
        continue
    for name, value in MEASURED.get(sha[:8], {}).items():
        assert consts[name]['ok'] and signed(consts[name]['value']) == value, f'{sha[:8]} {name}: {consts[name]}'
    # the command's text: 1024 bytes at +2, then its u16 length (what hidden.cpp's send_command writes)
    assert consts['chat/cmd.tail']['value'] - 2 == 2 + 1024, f'{sha[:8]} chat/cmd.tail: {consts["chat/cmd.tail"]}'
    assert 0 < consts['chat/cmd.send_chat']['value'] < 256
    assert consts['chat/client.allowed']['value'] > 0 and consts['chat/client.local_handle']['value'] > 0

    # a missing piece turns off hidden lines and nothing else of the chat
    d = copy.deepcopy(doc)
    f = d['symbols']['@chat/client.ChatAllowed']['find'][0]
    assert '80 BF' in f['pattern']
    f['pattern'] = f['pattern'].replace('80 BF', '80 BE', 1)
    broke = resolve(d)[2]
    assert not broke['chat.hidden'], f'{sha[:8]}: the broken capture left chat.hidden on'
    for other in ('chat.ui.log', 'chat.ui.click', 'chat.ui.rich'):
        assert broke.get(other) == feats.get(other), f'{sha[:8]}: breaking chat.hidden changed {other}'
    print(f'chat_hidden_sigdb: {sha[:8]}: chat.hidden resolves; a broken capture switches off only it')
print(f'chat_hidden_sigdb: all checks passed ({len(exes)} exe(s))')
