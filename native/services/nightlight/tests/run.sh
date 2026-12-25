#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# kiln.nightlight's host tests: its arithmetic (test_night.cpp) and the whole service over a fake Kiln API (test_service.cpp),
# then its signatures and offsets on the archived client builds (nightlight_sigdb_test.py). No game, no Wine.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
abi=$here/../../../core/abi
out=${KILN_OUT:-$here/../../../build}/nightlight-host-test
mkdir -p "$out"
flags=(-std=c++20 -O1 -g -Wall -Wextra -pthread -I"$abi" -I"$here/..")
service=(-I"$here/stubs" '-D__try=try' '-D__except(...)=catch (...)' '-D__declspec(x)=')

g++ "${flags[@]}" -fsanitize=address,undefined -fno-sanitize-recover=undefined "$here/test_night.cpp" -o "$out/test_night_asan"
"$out/test_night_asan"
g++ "${flags[@]}" "${service[@]}" -fsanitize=address,undefined -fno-sanitize-recover=undefined "$here/test_service.cpp" \
    "$here/../nightlight.cpp" -o "$out/test_service_asan"
for scenario in $("$out/test_service_asan"); do "$out/test_service_asan" "$scenario"; done
g++ "${flags[@]}" "${service[@]}" -fsanitize=thread "$here/test_service.cpp" "$here/../nightlight.cpp" -o "$out/test_service_tsan"
"$out/test_service_tsan" threads

python3 -I "$here/nightlight_sigdb_test.py"
