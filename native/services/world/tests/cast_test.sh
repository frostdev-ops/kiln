#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# kiln.world.travel's casts (cast_core.h) on the host, with ASan/UBSan: one cast per player, every way a cast ends, a
# watcher's last word at the landing, the game's own casts. No game, no Gate.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
out=${KILN_OUT:-$here/../../../build}/world-host-test
mkdir -p "$out"
cxx=${CXX:-$(command -v clang++ || command -v g++)}
"$cxx" -std=c++20 -O1 -g -Wall -Wextra -Werror -pthread -fsanitize=address,undefined -fno-sanitize-recover=undefined \
    -I"$here/../../../core/abi" -o "$out/cast_test" "$here/cast_test.cpp"
"$out/cast_test"
