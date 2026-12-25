#!/usr/bin/env bash
# Brings one file from the internet: fetch.sh URL NAME. The step that calls it names the SHA-256, and pipe compares it.
# Exit 0: it is there. A server that does not answer is the machine's trouble (INFRA), never a red check.
set -euo pipefail
curl -fsSL --retry 4 --retry-connrefused --connect-timeout 20 -o "$PIPE_OUT/$2" "$1" && exit 0
echo "fetch: $1 did not come. Is this machine online, and is the address right?" >&2
printf '{"verdict": "INFRA", "message": "%s did not come"}' "$1" >"$PIPE_REPORT"
exit 1
