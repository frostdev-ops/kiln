#!/usr/bin/env bash
# The shipped Windows programs start under Wine and say who they are; kilnctl says this release's version.
set -euo pipefail
source pipeline/run/release-version.sh
source pipeline/run/private-display.sh
export WINEPREFIX=$TMPDIR/pfx WINEDEBUG=-all WINEDLLOVERRIDES="mscoree,mshtml=;winemenubuilder.exe=d"
mkdir "$WINEPREFIX"
v1=$(wine "$PIPE_IN/release/runtime/kilnctl.exe" --version | tr -d '\r')
v2=$(wine "$PIPE_IN/release/sdk/kiln.exe" --version | tr -d '\r')
wineserver -w
echo "kilnctl.exe: $v1; kiln.exe: $v2"
[[ $v1 == "kilnctl $version" && $v2 == 'kiln '* ]] || { echo "expected 'kilnctl $version' and 'kiln …'"; exit 1; }
