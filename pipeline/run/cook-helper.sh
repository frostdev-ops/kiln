#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# The cook tools' sound helper for Linux and for Windows (tools/soundcook/native). kiln-manage carries it inside
# (KILN_COOK_HELPERS), so it comes before every Rust program that cooks.
. pipeline/run/runtime-env.sh
bash "$src/tools/soundcook/native/build.sh"
steady_links
bash "$src/tools/soundcook/native/build.sh" --windows
mkdir "$PIPE_OUT/cook-helpers"
cp "$KILN_OUT/soundcook/bin/kiln-soundcook" "$KILN_OUT/soundcook/win/bin/kiln-soundcook.exe" "$PIPE_OUT/cook-helpers/"
