#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# kiln.chat's hidden lines, the pure part (hidden_lines.h: the wire form, splitting, reassembly, pacing, limits;
# tests/hidden_lines_test.cpp), on the host: no Wine, no game. Output: $KILN_OUT/chat-host-tests.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
out=${KILN_OUT:-$here/../../../build}/chat-host-tests
mkdir -p "$out"
g++ -std=c++20 -O1 -g -Wall -Wextra -Werror -fsanitize=address,undefined -fno-sanitize-recover=undefined \
    "$here/hidden_lines_test.cpp" -o "$out/hidden_lines_test"
"$out/hidden_lines_test"
