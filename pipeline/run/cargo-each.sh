#!/usr/bin/env bash
# One cargo command for several packages, each with its own features: cargo-each.sh check --locked -- '-p a --lib' '-p b'
# All of them run, and each that is red is named.
set -uo pipefail
words=()
while [[ $1 != -- ]]; do words+=("$1"); shift; done
shift
bad=()
for args in "$@"; do
  read -ra argv <<<"$args"
  echo "== cargo ${words[0]} $args"
  pipeline/run/cargo.sh cargo "${words[@]}" "${argv[@]}" || bad+=("cargo ${words[*]} $args")
done
((${#bad[@]})) || exit 0
python3 - "$PIPE_REPORT" "${bad[@]}" <<'PY'
import json, sys
json.dump({"message": f"red: {'; '.join(sys.argv[2:])}", "findings": [{"message": x} for x in sys.argv[2:]]}, open(sys.argv[1], "w", encoding="utf-8"))
PY
exit 1
