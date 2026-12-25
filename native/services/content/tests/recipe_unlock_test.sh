#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# A new recipe's "unlockedBy" (recipe_unlock.h, used by newcontent.cpp), on the host.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
: "${KILN_OUT:?set KILN_OUT to the build directory}"
out=$KILN_OUT/content-tests
mkdir -p "$out"
g++ -std=c++20 -O1 -g -Wall -Wextra -fsanitize=address,undefined -I"$here/.." -I"$here/../../../core/abi" -I"$here/../../../third_party" \
    "$here/recipe_unlock_test.cpp" -o "$out/recipe-unlock-test"
"$out/recipe-unlock-test"
