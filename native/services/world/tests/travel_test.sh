#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# kiln.world.travel's logic (travel_core.h) on the host, with ASan/UBSan: each grant and its refusal, a glide that is not a
# fall, a host's grants that never reach a guest, and owners. No game, no Gate.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
out=${KILN_OUT:-$here/../../../build}/world-host-test
mkdir -p "$out"
cxx=${CXX:-$(command -v clang++ || command -v g++)}
"$cxx" -std=c++20 -O1 -g -Wall -Wextra -Werror -pthread -fsanitize=address,undefined -fno-sanitize-recover=undefined \
    -I"$here/../../../core/abi" -o "$out/travel_test" "$here/travel_test.cpp" "$here/../rider_pairs.cpp"
"$out/travel_test"
