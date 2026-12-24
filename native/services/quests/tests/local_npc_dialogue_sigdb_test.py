#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Read-only per-NPC dialogue snapshot on the client (kiln#435, feature quests.local_npc_dialogue):
sigdb resolves G38UiPlayData's dialog record map, its hash-map field offsets, NpcDialogRecord's size/options/max_hint,
and the client's local knowledge evaluator across every supported client build (26404966..27410447).
"""
import os
from pathlib import Path
import sys

sys.dont_write_bytecode = True
ROOT = Path(__file__).resolve().parents[4]
sys.path.insert(0, str(ROOT / 'tools/sigport'))
from defs import Tree  # noqa: E402
from peimg import Image  # noqa: E402
from sigdb_check import Resolver  # noqa: E402

FEATURE = 'quests.local_npc_dialogue'
# build: (exe sha256, DialogRecordMapFind, play.dialog_map)
CLIENTS = {
    26404966: ('ce6fdba63e27744943b695921383a29133285d359e07671f6ca33a47e2147618', 0xd28cd0, 0x463de0),
    26430625: ('5d9ef2f140b8ed49e30dbee655841b89d08baec20f799a1817e171a18a850c77', 0xd28db0, 0x463de0),
    27054636: ('9dc2f50dbc4e1734e75bdfc1f76cba141e5013529fa2b6b3f1af04398470253c', 0xd410f0, 0x4673b0),
    27063612: ('20f1d447dffba3f027295ce8923296305b3ca7cd3db7e582c6030b958c306e9d', 0xd40fa0, 0x4673b0),
    27093864: ('12360f808cd3116e4169269e7f8ffd012cdb37ed38956c8dbfebf3bc0bb4bc33', 0xd41630, 0x4673b0),
    27234833: ('598f0973a2bc5752f0e9ce1f70a5fccbe1387f9b9a0a19100b8aa80dabdf21d6', 0xd418b0, 0x4673b0),
    27410447: ('189a2b130a91ebcd87a5735c48e54ec6f6e29f8c91db6d49c3fece672add8478', 0xd41980, 0x4673b0),
}

EXPECTED_CONSTS = {
    'quests/dmap.bits': 0x08,
    'quests/dmap.cap': 0x10,
    'quests/dmap.keys': 0x28,
    'quests/dmap.values': 0x40,
    'quests/dmap.count': 0x54,
    'quests/drec.size': 0x14b80,
    'quests/drec.status': 0x00,
    'quests/drec.is_flame': 0x04,
    'quests/drec.options_list': 0xf8d0,
    'quests/drec.options_count': 0xf8d8,
    'quests/drec.max_hint': 0x14b78,
    'quests/eval.not_found': 0x1f,
    'npcspeech/rec.entry_size': 0x294,
    'npcdialog/entry.line': 0x00,
    'npcdialog/entry.hint': 0x290,
}


def find_exe(build, sha):
    cache = Path(os.environ.get('KILN_GAME_EXES_CACHE', Path.home() / '.local/state/kiln/exe-cache'))
    for p in (
        cache / f'{sha}.exe',
        Path.home() / 'kiln-runner/game-exes/sfi-binaries' / f'client-{build}' / 'enshrouded.exe',
    ):
        if p.is_file():
            return p
    return None


def verify(build, path, doc):
    _, find_rva, map_off = CLIENTS[build]
    image = Image(path)
    syms, consts, features = Resolver(image, doc).run()
    assert features.get(FEATURE), (build, [n for n in doc['features'][FEATURE]['symbols'] if not syms.get(n, {}).get('ok')],
                                   [c for c in doc['features'][FEATURE]['constants'] if not consts.get(c, {}).get('ok')])
    assert syms['quests/DialogRecordMapFind']['rva'] == find_rva, (build, syms['quests/DialogRecordMapFind'])
    assert consts['quests/play.dialog_map']['value'] == map_off, (build, consts['quests/play.dialog_map'])
    for name, expected in EXPECTED_CONSTS.items():
        got = consts[name]['value']
        assert got == expected, (build, name, hex(got), hex(expected))
    print(f'PASS client {build}: DialogRecordMapFind {find_rva:#x}, play.dialog_map +{map_off:#x}', flush=True)


def main():
    doc = Tree(ROOT / 'sigdb/symbols/client.json').doc
    assert FEATURE in doc['features'], f'{FEATURE} missing from client.json'
    assert FEATURE not in Tree(ROOT / 'sigdb/symbols/server.json').doc.get('features', {}), 'client-only feature'
    seen = 0
    for build, entry in CLIENTS.items():
        path = find_exe(build, entry[0])
        if path is None:
            if '--require-all' in sys.argv:
                raise SystemExit(f'FAIL client {build}: executable absent')
            print(f'SKIP client {build}, archived executable absent')
            continue
        verify(build, path, doc)
        seen += 1
    print(f'local_npc_dialogue_sigdb_test: {seen} client build(s) checked')


if __name__ == '__main__':
    main()
