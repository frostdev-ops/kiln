#!/usr/bin/env bash
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
out=${KILN_OUT:-$here/../../build}/time-guards
mkdir -p "$out"
cxx=${CXX:-$(command -v clang++ || command -v g++)}
"$cxx" -std=c++20 -O2 -fsanitize=undefined -fno-sanitize-recover=undefined -Wall -Wextra -Wno-unused-function -pthread -I"$here/../../core/abi" -o "$out/time_test" "$here/time_test.cpp"
"$out/time_test"
"$cxx" -std=c++20 -O2 -fsanitize=undefined -fno-sanitize-recover=undefined -Wall -Wextra -I"$here/../../core/abi" -I"$here" -o "$out/wind_test" "$here/wind_test.cpp"
"$out/wind_test"
"$cxx" -std=c++20 -O1 -g -fsanitize=undefined -fno-sanitize-recover=undefined -Wall -Wextra -pthread -ffunction-sections -fdata-sections \
    -Wl,--gc-sections -I"$here/../rules/tests/stubs" -I"$here/../../core/abi" -I"$here/../../core/src" -I"$here/../../core/src/services" \
    -I"$here/../../third_party" -I"$here" -o "$out/wind_service_test" "$here/wind_service_test.cpp" \
    "$here/../../core/src/services/game_functions_core.cpp"
"$out/wind_service_test"
