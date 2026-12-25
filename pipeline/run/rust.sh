#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# Kiln's own Rust libraries for one system: kiln-manage (once as kilnctl and kiln want it, once as the launcher does), the
# command lines, the launcher's library, its self-update. Nothing here knows a version, a commit or the kind of a launcher: the
# files that do are not among the sources of this step, so a compile that wants one of them is red.
#   rust.sh linux|windows
. pipeline/run/rust-env.sh
crates "$PIPE_DEP/fetch-rust-crates/crates.tar"
python3 pipeline/run/rust-stubs.py write
export KILN_COOK_HELPERS=$PIPE_DEP/cook-helper/cook-helpers
take "rust-deps-$system"
compile "${programs[@]}" --lib
compile "${direct[@]}"
compile "${nexus[@]}"
"${cargo_clean[@]}" --release --offline -p kiln-launcher   # made of empty files: rust-stamped makes the real ones
rm -f "$made"/*.{d,rlib,exe,pdb} "$made/kiln-launcher"
give
compiled
