#!/usr/bin/env bash
# Struck-through text (kiln.ui's text_strike slot, text_strike.h): text_strike_test.cpp on a headless ImGui context,
# ASan/UBSan.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
: "${KILN_OUT:=$here/../../../build}"
out=$KILN_OUT/ui-host-test
mkdir -p "$out"
imgui=$here/../../../third_party/imgui
objs=()
for f in imgui imgui_draw imgui_tables imgui_widgets; do
    [[ $out/$f.o -nt $imgui/$f.cpp ]] || g++ -std=c++20 -O1 -g -w -fsanitize=address,undefined -I"$imgui" -c "$imgui/$f.cpp" -o "$out/$f.o"
    objs+=("$out/$f.o")
done
g++ -std=c++20 -O1 -g -Wall -Wextra -Wno-unused-function -fsanitize=address,undefined -I"$here/../../../core/abi" -I"$imgui" \
    "$here/text_strike_test.cpp" "${objs[@]}" -o "$out/text_strike_test"
"$out/text_strike_test"
