#!/usr/bin/env bash
# One Playwright spec file with a dev server of its own, on a free port: a job must never talk to another one's server.
set -euo pipefail
KILN_DEV_PORT=$(python3 -c 'import socket; s = socket.socket(); s.bind(("127.0.0.1", 0)); print(s.getsockname()[1])')
export KILN_DEV_PORT KILN_PW_WORKERS=$PIPE_CORES
exec pipeline/run/launcher.sh x playwright test "${1#launcher/}"
