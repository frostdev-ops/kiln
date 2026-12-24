#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
out=$(mktemp -d "${TMPDIR:-/tmp}/kiln-mod-inventory-test.XXXXXX")
trap 'rm -rf "$out"' EXIT
"${CXX:-c++}" -std=c++20 -O1 -Wall -Wextra -Werror -I"$here/../abi" -I"$here/../../third_party" \
    "$here/mod_inventory_test.cpp" -o "$out/mod_inventory_test"
"$out/mod_inventory_test" "$out/scratch"
