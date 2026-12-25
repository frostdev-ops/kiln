#!/usr/bin/env bash
# One native host suite: native-suite.sh PATH. Exit 77 means that the suite skipped itself; the report says so.
set -uo pipefail
export KILN_OUT=$PIPE_CACHE/native-suites/$(tr '/' '~' <<<"$PIPE_STEP")
mkdir -p "$KILN_OUT"
bash "$1" 2>&1 | tee "$TMPDIR/said"
rc=${PIPESTATUS[0]}
if ((rc == 77)); then
  python3 - "$TMPDIR/said" "$PIPE_REPORT" <<'PY'
import json, sys
said = [x for x in open(sys.argv[1], encoding="utf-8", errors="replace").read().splitlines() if x.strip()]
why = (said or ["it said nothing"])[-1][:300]
json.dump({"verdict": "PASS", "message": f"skipped itself: {why}", "tests": {"run": 0, "skipped": 1, "why": {why: 1}}}, open(sys.argv[2], "w", encoding="utf-8"))
PY
  exit 0
fi
exit "$rc"
