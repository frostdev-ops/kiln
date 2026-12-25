#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# A data rule's changed reference takes its id with it, and typedef'd references are accepted (gd_rule_refs_test.cpp: the real
# gamedata_walk.cpp, gamedata_packs.cpp and store.cpp over made-up types and resources), on the host, with ASan/UBSan.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
: "${KILN_OUT:?set KILN_OUT to the build directory}"
out=$KILN_OUT/content-tests
mkdir -p "$out"
echo "== gd-rule-refs-test (host)"
g++ -std=c++20 -O1 -g -Wall -Wextra -Wno-unused-function -Wno-unused-parameter -Wno-missing-field-initializers -D__fastcall= \
    -DKILN_CONTENT_GAMEDATA -ffunction-sections -fdata-sections -fsanitize=address,undefined -fno-sanitize-recover=undefined \
    -I"$here/host" -I"$here/.." -I"$here/../../../core/abi" -I"$here/../../../third_party" "$here/gd_rule_refs_test.cpp" \
    "$here/../store.cpp" -Wl,--gc-sections -pthread -o "$out/gd-rule-refs-test"
ASAN_OPTIONS=detect_leaks=0 "$out/gd-rule-refs-test"
