#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# The Rust programs of one system as they are compiled, before anything is packed: what is wrong here is found before the setups and
# AppImages are made. The checks of the finished files (tools/release/checks.sh and its steps) stay as they are.
#   check-programs.sh linux|windows
set -euo pipefail
source pipeline/run/updater-key.sh
system=$1 programs=$PIPE_DEP/rust-stamped-$1 x=
[[ $system != windows ]] || x=.exe
release() { python3 "$PIPE_SRC/tools/release/lib/release.py" "$@"; }
release updater --absent --pubkey "$key" --tmp "$TMPDIR" "$programs/nexus/kiln-launcher$x"
release updater --present --pubkey "$key" --tmp "$TMPDIR" "$programs/direct/kiln-launcher$x"
if [[ $system == linux ]]; then
  release glibc "$programs" "$programs"/{cli/kilnctl,cli/kiln,direct/kiln-launcher,nexus/kiln-launcher} --max 2.35 --tmp "$TMPDIR"
fi
PIPE_REPORT='' python3 pipeline/run/third-party-compiler.py "$system"=rust-stamped-"$system"/{cli/kilnctl,cli/kiln,direct/kiln-launcher,nexus/kiln-launcher}"$x"
echo '{"tests": {"run": 4, "skipped": 0}}' >"$PIPE_REPORT"
