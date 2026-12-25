#!/usr/bin/env bash
# The deb of one launcher kind: its control fields, this release's version, and the launcher in it.
# usage: check-deb.sh linux | nexus/linux
set -euo pipefail
source pipeline/run/release-version.sh
deb=$PIPE_IN/release/$1/kiln-launcher_${version}_amd64.deb
[[ -f $deb ]] || { echo "no ${deb#"$PIPE_IN/release/"}; there is: $(cd "$PIPE_IN/release/$1" && echo *)"; exit 1; }
python3 -I tools/release/lib/release.py deb "$deb" --version "$version" --need usr/bin/kiln-launcher
