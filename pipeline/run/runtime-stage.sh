#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# The runtime as it goes into a bundle: a folder per component, from the outputs of the other steps, by
# tools/package/stage.sh --no-build, which checks that every part is there.
. pipeline/run/runtime-env.sh
for part in "$PIPE_DEP"/*/; do
  [[ $(basename "$part") == fetch-* ]] && continue
  cp -a "$part/." "$KILN_OUT/"
  chmod -R u+w "$KILN_OUT"   # the inputs are read only, and so would be the folders that the next part goes into
done
install -D -m 644 "$PIPE_DEP"/fetch-dotnet-win/*.zip "$src/.cache/dotnet-win-x64/runtime.zip"
"$src/tools/package/fetch-dotnet.sh"
"$src/tools/package/stage.sh" "$work/stage" --no-build
cp -a "$work/stage/." "$PIPE_OUT/"
