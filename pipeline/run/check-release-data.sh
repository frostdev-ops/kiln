#!/usr/bin/env bash
# check-release-data.sh data|places: the release's data file and its notes; the places that must name the version and the API number.
set -euo pipefail
. pipeline/run/release-version.sh
python3 -I tools/pipe/release.py check "$1" "$version"
if [[ $1 == data ]]; then   # the notes in the folder may be older than the ones that are published, never another version's
  head -1 "$PIPE_IN/release/RELEASE-NOTES.md" | grep -qxF "# Kiln $version" || { echo "RELEASE-NOTES.md in the folder is not $version's"; exit 1; }
fi
