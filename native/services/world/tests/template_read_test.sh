#!/usr/bin/env bash
# kiln.world's read of a template value over the game's memory layout, under ASan and UBSan.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
out=${KILN_OUT:?set KILN_OUT}/world-template-read
mkdir -p "$out"
g++ -std=c++20 -O1 -g -pthread -Wall -Wextra -Werror -fsanitize=address,undefined -D__fastcall= \
    -I"$here/../../../core/abi" -I"$here/../../../core/src" -I"$here/../../../core/src/services" -I"$here/../../../third_party" \
    "$here/template_read_test.cpp" "$here/../../../core/src/services/game_functions_core.cpp" -o "$out/template_read_test"
"$out/template_read_test"
