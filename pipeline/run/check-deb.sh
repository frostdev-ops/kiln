#!/usr/bin/env bash
# The deb of one launcher kind: its control fields, this release's version, and the launcher in it.
# usage: check-deb.sh linux | nexus/linux
set -euo pipefail
source pipeline/run/runtime-version.sh
debs=$(cd "$PIPE_IN/release/$1" && echo kiln-launcher_*_amd64.deb)
name=${debs#kiln-launcher_} name=${name%_amd64.deb}
# the launchers of a test build alone carry its number: 1.0.0-beta.2 has the runtime 1.0.0
[[ $name == "$version" || $name =~ ^${version//./\\.}-beta\.[1-9][0-9]*$ ]] \
  || { echo "no $1/kiln-launcher_${version}_amd64.deb; there is: $(cd "$PIPE_IN/release/$1" && echo *)"; exit 1; }
python3 -I tools/release/lib/release.py deb "$PIPE_IN/release/$1/kiln-launcher_${name}_amd64.deb" --version "$version" --need usr/bin/kiln-launcher
