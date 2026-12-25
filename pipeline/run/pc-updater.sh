#!/usr/bin/env bash
# What an installed launcher checks before it takes an update: the signatures of the direct AppImage and setup, for this version, with the
# public key that is built into the launcher (relay/updater.pub; in a test build the key made for the test).
set -euo pipefail
source pipeline/run/runtime-version.sh
python3 -I tools/release/lib/release.py verify --pubkey "$PIPE_IN/relay/updater.pub" --version "$version" \
  "$PIPE_IN/release/linux/kiln-launcher_${version}_amd64.AppImage" "$PIPE_IN/release/windows/kiln-launcher_${version}_x64-setup.exe"
