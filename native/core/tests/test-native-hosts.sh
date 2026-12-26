#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# Host test of native_hosts.h (ASan/UBSan).
#   native/core/tests/test-native-hosts.sh
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
out=${KILN_OUT:-$here/../../build}/core-tests
mkdir -p "$out"
cxx=${CXX:-$(command -v clang++ || command -v g++)}
"$cxx" -std=c++20 -O1 -g -Wall -Wextra -Werror -fsanitize=address,undefined -fno-sanitize-recover=undefined \
    -I"$here/../abi" -I"$here/../src" -I"$here/../../third_party" \
    -o "$out/native_hosts_test" "$here/native_hosts_test.cpp"
"$out/native_hosts_test"
