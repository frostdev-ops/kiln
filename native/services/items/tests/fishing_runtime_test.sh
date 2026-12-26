#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# kiln.fishing's real service file (fishing.cpp) on the host under ASan/UBSan, over a fake game; no Windows, no Wine.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
out=${KILN_OUT:-$here/../../../build}/items-host-test
mkdir -p "$out"
cxx=${CXX:-$(command -v g++ || command -v clang++)}

cat > "$out/fishing_host.h" <<'HOST'
#pragma once
#define EXCEPTION_EXECUTE_HANDLER 1
#define __fastcall
#define __try try
#define __except(...) catch (...)
inline unsigned long GetExceptionCode() { return 0; }
HOST

echo "== fishing-runtime-test (ASan/UBSan)"
"$cxx" -std=c++20 -O1 -g -pthread -Wall -Wextra -Wno-unused-parameter -Wno-unused-function -Wno-missing-field-initializers \
    -fsanitize=address,undefined -fno-sanitize-recover=undefined -include "$out/fishing_host.h" \
    -I"$here/../../content/tests/host" -I"$here/.." -I"$here/../../../core/abi" \
    -o "$out/fishing_runtime_test" "$here/fishing_runtime_test.cpp"
"$out/fishing_runtime_test"
