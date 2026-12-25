#!/usr/bin/env bash
# No game data, home path, key, password or token in the given files of the release, nor in any archive among them.
# KILN_BUILD_HOME: the home folder of the machine that built the release, whose path must not be in it (else: this user's).
# KILN_SECRET_FILES: files with the release's secrets, separated by colons, whose values must not be in it. Nothing prints them.
set -euo pipefail
home=${KILN_BUILD_HOME:-$(getent passwd "$(id -u)" | cut -d: -f6)}
if [[ $home != /*/* ]]; then
  echo "the build machine's home folder is '$home': no path to look for. Set KILN_BUILD_HOME"
  echo '{"verdict": "UNSURE", "message": "no home folder to look for: set KILN_BUILD_HOME"}' >"$PIPE_REPORT"
  exit 1
fi
secrets=()
IFS=: read -ra files <<<"${KILN_SECRET_FILES:-}"
for f in "${files[@]}"; do [[ -z $f ]] || secrets+=(--secret-file "$f"); done
HOME=$home python3 -I tools/release/lib/release.py scan "$PIPE_IN/release" --tmp "$TMPDIR" "${secrets[@]}"
