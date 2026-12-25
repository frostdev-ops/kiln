#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# kiln.fishing's portable core (fishing_core.h) on the host under ASan/UBSan and ThreadSanitizer.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
out=${KILN_OUT:-$here/../../../build}/items-host-test
mkdir -p "$out"
cxx=${CXX:-$(command -v g++ || command -v clang++)}

echo "== fishing-core-test (ASan/UBSan)"
"$cxx" -std=c++20 -O1 -g -pthread -Wall -Wextra -Werror -fsanitize=address,undefined -fno-sanitize-recover=undefined \
    -I"$here/../../../core/abi" -o "$out/fishing_core_test_asan" "$here/fishing_core_test.cpp"
"$out/fishing_core_test_asan"

echo "== fishing-core-test (TSan)"
"$cxx" -std=c++20 -O1 -g -pthread -Wall -Wextra -Werror -fsanitize=thread \
    -I"$here/../../../core/abi" -o "$out/fishing_core_test_tsan" "$here/fishing_core_test.cpp"
TSAN_OPTIONS=halt_on_error=1:exitcode=66 setarch "$(uname -m)" -R "$out/fishing_core_test_tsan"
