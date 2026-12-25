#!/usr/bin/env bash
# bun in a writable copy of the sources, with the packages of launcher/bun.lock:
#   launcher.sh ARGS…          bun ARGS, started in launcher/
#   launcher.sh --node FILE    node FILE, started at the top
#   launcher.sh --install-only the packages into launcher/ of the current folder, for a script that made the copy itself
set -euo pipefail
export BUN_INSTALL_CACHE_DIR=$PIPE_CACHE/bun
install() { (cd "$1/launcher" && bun install --frozen-lockfile --ignore-scripts) || { echo '{"verdict": "INFRA", "message": "the npm packages could not be fetched"}' >"$PIPE_REPORT"; exit 1; }; }
if [[ $1 == --install-only ]]; then install .; exit 0; fi
cp -r . "$TMPDIR/tree"
chmod -R u+w "$TMPDIR/tree"
install "$TMPDIR/tree"
if [[ $1 == --node ]]; then cd "$TMPDIR/tree"; exec node "$2"; fi
cd "$TMPDIR/tree/launcher"
exec bun "$@"
