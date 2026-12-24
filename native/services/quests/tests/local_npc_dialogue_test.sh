#!/usr/bin/env bash
# Read-only client per-NPC dialogue snapshot (local_npc_dialogue_core.h, 1.0, kiln#435) on the host,
# with ASan/UBSan and TSan (no game, no Wine).
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
: "${KILN_OUT:=/tmp/kiln-quests-tests}"
out=$KILN_OUT/quests-local-npc-dialogue
mkdir -p "$out"
${CXX:-g++} -std=c++20 -O1 -g -pthread -Wall -Wextra -Werror -fsanitize=address,undefined \
    -I"$here/.." -I"$here/../../../core/abi" "$here/local_npc_dialogue_test.cpp" "$here/../questbuild.cpp" \
    -o "$out/local_npc_dialogue_test"
ASAN_OPTIONS=detect_leaks=1 "$out/local_npc_dialogue_test"
${CXX:-g++} -std=c++20 -O1 -g -pthread -Wall -Wextra -Werror -fsanitize=thread \
    -I"$here/.." -I"$here/../../../core/abi" "$here/local_npc_dialogue_test.cpp" "$here/../questbuild.cpp" \
    -o "$out/local_npc_dialogue_test_tsan"
"$out/local_npc_dialogue_test_tsan"
