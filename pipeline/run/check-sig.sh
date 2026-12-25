#!/usr/bin/env bash
# The updater's signatures of the direct AppImage and setup: made with the key whose public half the launcher holds, for this version.
set -euo pipefail
source pipeline/run/runtime-version.sh
source pipeline/run/updater-key.sh
rel=$PIPE_IN/release
python3 tools/release/lib/release.py verify --pubkey "$key" --version "$version" \
  "$rel/linux/kiln-launcher_${version}_amd64.AppImage" "$rel/windows/kiln-launcher_${version}_x64-setup.exe"
