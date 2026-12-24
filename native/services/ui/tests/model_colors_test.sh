#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# Host tests for model colours (model_colors_core.h), then the sigdb check on the static client copies.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
: "${KILN_OUT:=$here/../../../build}"
out=$KILN_OUT/model-colors-test
mkdir -p "$out"

for san in address,undefined thread; do
    g++ -std=c++20 -O1 -g -Wall -Wextra -Werror -pthread -fsanitize="$san" -I"$here/.." -I"$here/../../../core/abi" \
        "$here/model_colors_test.cpp" -o "$out/model_colors_test_${san%%,*}"
    "$out/model_colors_test_${san%%,*}"
done

# the service itself against a stand-in game (model_colors_stage_test.cpp), one scenario per process
g++ -std=c++20 -O1 -g -Wall -Wextra -pthread -fsanitize=address,undefined -fno-sanitize-recover=undefined '-D__declspec(x)=' \
    -I"$here/stubs" -I"$here/.." -I"$here/../../../core/abi" "$here/model_colors_stage_test.cpp" -o "$out/model_colors_stage_test"
# a failing scenario doesn't hide the others
failed=()
for scenario in once still unposed dynamic swap swap_still swap_unposed swap_late together prop nobody unpacked blind no_tap refused absent \
    drawing_refused none_in corpse gone_body unreadable crowd; do
    "$out/model_colors_stage_test" "$scenario" 2>"$out/$scenario.log" || { failed+=("$scenario"); tail -n 4 "$out/$scenario.log"; }
done
if ((${#failed[@]})); then echo "model colour stage: FAILED: ${failed[*]}"; exit 1; fi

PYTHONDONTWRITEBYTECODE=1 python3 -I "$here/model_colors_sigdb_test.py"
