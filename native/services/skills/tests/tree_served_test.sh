#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# kiln.skills over the real kiln.assets store (tree_served_test.cpp): the functions of skills.cpp that decide which tree Kiln's
# nodes go into, taken out of the file as they are, on the host. SKILLS_SOURCE: another skills.cpp.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
: "${KILN_OUT:?set KILN_OUT to the build directory}"
out=$KILN_OUT/skills-host-test/tree-served
mkdir -p "$out"
python3 -I - "${SKILLS_SOURCE:-$here/../skills.cpp}" "$out" <<'PY'
import sys
from pathlib import Path
source, out = Path(sys.argv[1]).read_text(), Path(sys.argv[2])
def between(first, last):
    for marker in (first, last):
        if marker not in source:
            sys.exit(f'tree_served_test.sh: {marker!r} is not in skills.cpp; update the slice markers')
    return first + source.split(first, 1)[1].split(last, 1)[0]
(out / 'tree_served_names.inc').write_text(between('const KilnAssetsInternalApi* assets_internal() {', '// Builds and serves (caller holds g_mu).'))
(out / 'tree_served_load.inc').write_text(between('bool read_vanilla_locked();', 'void after_load(void* T) {'))
(out / 'tree_served_early.inc').write_text(between('bool read_vanilla_locked() {', 'KilnResult KILN_CALL t_resource('))
PY
assets=$here/../../assets
flags=(-std=c++20 -O1 -g -Wall -Wextra -Wno-unused-function -Wno-missing-field-initializers -DKILN_ASSETS_CATALOG_TEST
       -fsanitize=address,undefined -fno-sanitize-recover=undefined -I"$out" -I"$assets/tests/platform" -I"$assets/tests" -I"$assets" -I"$here/.."
       -I"$here/../../../core/abi" -I"$here/../../../third_party")
echo "== tree-served-test (host)"
jobs=()
for source in "$here/tree_served_test.cpp" "$assets"/{store,carry,catalog,util,registry}.cpp "$here/../../vfx/cook/contenthash.cpp"; do
  g++ "${flags[@]}" -c "$source" -o "$out/$(basename "$source" .cpp).o" & jobs+=($!)
done
for job in "${jobs[@]}"; do wait "$job"; done
g++ "${flags[@]}" "$out"/{tree_served_test,store,carry,catalog,util,registry,contenthash}.o -o "$out/tree-served-test" -pthread
ASAN_OPTIONS=detect_leaks=0 "$out/tree-served-test" >"$out/run.log" 2>&1 || { grep -v '^PASS' "$out/run.log"; exit 1; }
tail -n 1 "$out/run.log"
