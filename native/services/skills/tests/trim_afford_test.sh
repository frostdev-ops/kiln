#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# kiln.skills: a tree over its points gives back a level at a time (test_trim_afford.cpp: trim_afford.h over a made-up tree),
# on the host.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
: "${KILN_OUT:?set KILN_OUT to the build directory}"
out=$KILN_OUT/skills-host-test
mkdir -p "$out"
echo "== trim-afford-test (host)"
g++ -std=c++20 -O1 -g -Wall -Wextra -fsanitize=address,undefined -fno-sanitize-recover=undefined \
  -I"$here/.." -I"$here/../../../core/abi" -I"$here/../../../third_party" "$here/test_trim_afford.cpp" -o "$out/trim-afford-test"
"$out/trim-afford-test"
