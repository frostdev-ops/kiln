#!/usr/bin/env bash
# One cargo command for several packages, each with its own features: cargo-each.sh check --locked -- '-p a --lib' '-p b'
# All of them run, and each that is red is named. What follows a -- in one of them is for its tests: '-p a -- --skip that_test'.
# Tests run in a writable copy of the sources (they copy files and change the copies), with every crate of the lock file on the
# disk (some ask cargo about them, offline).
set -uo pipefail
words=()
while [[ $1 != -- ]]; do words+=("$1"); shift; done
shift
infra() { echo "{\"verdict\": \"INFRA\", \"message\": \"$1\"}" >"$PIPE_REPORT"; exit 1; }
if [[ ${words[0]} == test ]]; then
  { cp -r . "$TMPDIR/tree" && chmod -R u+w "$TMPDIR/tree" && cd "$TMPDIR/tree"; } || infra "the sources could not be copied"
  for args in "$@"; do
    [[ $args =~ --manifest-path\ ([^ ]+) ]] && of=("${BASH_REMATCH[@]}") || of=()
    pipeline/run/cargo.sh cargo fetch --locked ${of:+--manifest-path "${of[1]}"} 2>&1 | tee "$TMPDIR/fetch"
    ((PIPESTATUS[0])) && ! grep -q "lock file" "$TMPDIR/fetch" && infra "the crates could not be fetched"
  done
fi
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
