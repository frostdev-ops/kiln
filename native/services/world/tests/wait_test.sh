#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# kiln.world.travel's landing wait (wait_core.h) on the host, with ASan/UBSan: nothing without a request, the two ends of a
# wait, a traveller that goes away, a full table. No game, no Gate.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
out=${KILN_OUT:-$here/../../../build}/world-host-test
mkdir -p "$out"
cxx=${CXX:-$(command -v clang++ || command -v g++)}
"$cxx" -std=c++20 -O1 -g -Wall -Wextra -Werror -pthread -fsanitize=address,undefined -fno-sanitize-recover=undefined \
    -I"$here/../../../core/abi" -o "$out/wait_test" "$here/wait_test.cpp"
"$out/wait_test"
