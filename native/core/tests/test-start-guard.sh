#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# Host test of the crash guard's rules (core/src/start_guard_model.h), with ASan/UBSan. No Wine or game.
#   native/core/tests/test-start-guard.sh
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
out=${KILN_OUT:-$here/../../build}/core-tests
mkdir -p "$out"
cxx=${CXX:-$(command -v clang++ || command -v g++)}
"$cxx" -std=c++20 -O1 -g -Wall -Wextra -Werror -fsanitize=address,undefined -fno-sanitize-recover=undefined \
    -I"$here/../src" -I"$here/../../third_party" \
    -o "$out/start_guard_test" "$here/start_guard_test.cpp"
"$out/start_guard_test"
