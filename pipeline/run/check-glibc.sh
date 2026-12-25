#!/usr/bin/env bash
# Every Linux ELF of the given files (in the AppImage, deb, rpm and zips too) runs on glibc 2.35: the Steam Deck and Ubuntu 22.04.
# The release is built in an Ubuntu 22.04 container; a build on a newer host fails here.
set -euo pipefail
python3 -I tools/release/lib/release.py glibc "$PIPE_IN/release" --max 2.35 --tmp "$TMPDIR"
