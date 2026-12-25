#!/usr/bin/env bash
# One native host suite, a shell or Python script: native-suite.sh PATH. It gets g++ 16 with a cache of objects, and an empty $KILN_OUT.
# Exit 77 means that the suite skipped itself; the report says so. Lines that begin with SKIP name a part it left out; the report has them too.
set -uo pipefail
. pipeline/run/host-compilers.sh

# The paths of the sources and of $KILN_OUT are in the debug information and in __FILE__, so they are part of an object's name in the
# cache. The step's own folders are new each time: the suite works through links that are called the same in every run, on every machine.
# A second suite of that name at the same time (another run) takes the next room. In no room at all it only compiles more.
base=/tmp/kiln-suites-$UID room=
if mkdir -p -m 700 "$base" && [[ -O $base && ! -L $base ]]; then
  for n in 1 2 3 4 5 6 7 8; do
    room=$base/$(tr / . <<<"$1").$n
    if mkdir -p "$room" && exec 9>"$room/lock" && flock -n 9; then break; fi
    room=
  done
fi
if [[ -z $room ]]; then room=$TMPDIR/room; mkdir "$room"; fi
trap 'rm -f "$room/src" "$room/out" "$room/tmp"' EXIT
mkdir "$TMPDIR/out"
ln -sfn "$PIPE_SRC" "$room/src" && ln -sfn "$TMPDIR/out" "$room/out" && ln -sfn "$TMPDIR" "$room/tmp" && cd "$room/src" || exit 1
export KILN_OUT=$room/out CC_LINKED=$room/src
if [[ $room == "$base"/* ]] && mkdir -p "$base/places"; then export CC_PLACES=$base/places:${PIPE_ALL_CORES:-$(nproc)}; fi

# The sources are read only here, and a person's are not: a suite may change what it copies out of them with cp.
cat >"$TMPDIR/bin/cp" <<EOF
#!/bin/sh
$(command -v cp) "\$@" || exit
for to; do :; done
case \$(realpath -- "\$to") in
  "$(realpath "$PIPE_SRC")"/*) ;;
  *) chmod -R u+w -- "\$to" ;;
esac
EOF
chmod +x "$TMPDIR/bin/cp"

# As these suites have always run on the build machines: no search for leaks at the end, and addresses that ThreadSanitizer can live with
export ASAN_OPTIONS=detect_leaks=0
calm=(setarch "$(uname -m)" -R)
"${calm[@]}" true 2>/dev/null || calm=()
case $1 in *.py) by=python3 ;; *) by=bash ;; esac
TMPDIR=$room/tmp "${calm[@]}" "$by" "$room/src/$1" 2>&1 | tee "$TMPDIR/said"
rc=${PIPESTATUS[0]}
python3 - "$TMPDIR/said" "$rc" "$(compiler_facts)" >"$PIPE_REPORT" <<'PY'
import json, sys
said = [x.strip() for x in open(sys.argv[1], encoding="utf-8", errors="replace") if x.strip()]
report = {"facts": {"compiler": json.loads(sys.argv[3])}}
left = [x.removeprefix("SKIP").lstrip(" :")[:300] for x in said if x.startswith(("SKIP ", "SKIP: "))]
if left:
    report["facts"]["left_out"] = left[:20]
    if sys.argv[2] == "0":
        report["message"] = f"left out: {left[0]}" + (f" and {len(left) - 1} more" if left[1:] else "")
if sys.argv[2] == "77":
    why = (said or ["it said nothing"])[-1][:300]
    report |= {"verdict": "PASS", "message": f"skipped itself: {why}", "tests": {"run": 0, "skipped": 1, "why": {why: 1}}}
elif sys.argv[2] != "0":
    report["message"] = f"exit {sys.argv[2]}: {(said or ['it said nothing'])[-1][:300]}"
json.dump(report, sys.stdout)
PY
((rc == 77)) && exit 0
exit "$rc"
