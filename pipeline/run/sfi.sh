#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# kiln-sfi.dll, Kiln's interpreter for ShroudForge mods. It exports the build stamp of the core it ships with; build.sh gets
# that from native/cmake/kiln_build_stamp.sh, as the native build does, from the same commit and date.
. pipeline/run/runtime-env.sh
windows_flags
steady_links
crates "$PIPE_DEP/fetch-sfi-crates/crates.tar"
export KILN_RUST=windows CARGO_TARGET_DIR=$work/out/cargo-sfi
"$src/crates/sfi/kiln-sfi/build.sh"
keep cmake/bin/plugins/kiln-sfi.dll
