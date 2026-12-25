#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# One part of the runtime that is not Kiln's own code, or holds much that is not, by the part's own build script, with the
# part's own Rust. None carries Kiln's commit, so a part is built again only when its own files change.
#   third-party.sh eml | eml-inspect-linux | shroudlink | enshwick | shroudforge | prepass
. pipeline/run/runtime-env.sh
part=${1:?which part?}
export KILN_RUST=windows
if [[ $part != eml-inspect-linux ]]; then
  windows_flags
  steady_links
fi
case $part in
  eml) # the EML plugin and its archive inspector for Windows (GPL-3)
    crates "$PIPE_DEP/fetch-eml-crates/crates.tar"
    "$src/gpl/kiln-eml/build.sh"
    keep cmake/bin/plugins/kiln-eml.dll eml-inspect/windows-x86_64/kiln-eml-inspect.exe
    ;;
  eml-inspect-linux) # the same inspector for Linux, with the Rust of the Linux programs and the image's glibc
    crates "$PIPE_DEP/fetch-eml-crates/crates.tar"
    export KILN_RUST=linux
    (cd "$src/gpl/kiln-eml" && cargo build --release --locked -p kiln-eml --bin kiln-eml-inspect)
    install -D -m 755 "$CARGO_TARGET_DIR/release/kiln-eml-inspect" "$KILN_OUT/eml-inspect/linux-x86_64/kiln-eml-inspect"
    keep eml-inspect/linux-x86_64/kiln-eml-inspect
    ;;
  shroudlink)
    crates "$PIPE_DEP/fetch-shroudlink-crates/crates.tar"
    "$src/native/plugins/shroudlink/build.sh"
    keep cmake/bin/plugins/kiln-shroudlink.dll
    ;;
  enshwick) # Enshwick's own loader; its rust-toolchain.toml says which Rust
    crates "$PIPE_DEP/fetch-enshwick-crates/crates.tar"
    CARGO_TARGET_DIR=$KILN_OUT/cargo-enshwick "$src/native/plugins/enshwick/tools/build-runtime.sh" \
      --source "$PIPE_DEP/fetch-enshwick/source.tar" --out "$KILN_OUT/enshwick-runtime"
    keep enshwick-runtime
    ;;
  shroudforge) # ShroudForge's runtime (GPL-3), from the fork that third_party/shroudforge names
    sf=$src/third_party/shroudforge
    crates "$PIPE_DEP/fetch-shroudforge-crates/crates.tar"
    python3 "$src/pipeline/run/unpack.py" npm "$PIPE_DEP/fetch-shroudforge-npm/npm.tar"
    export npm_config_offline=true
    # no git here: what the build writes about its source comes in the files that tools/release/lib/sf-source.sh leaves
    python3 - "$sf" <<'PY'
import json, os, sys
sub = json.loads(os.environ["PIPE_SUBMODULES"])["third_party/shroudforge"]
for name, text in (("COMMIT", "frostdev-ops/shroudforge " + sub["commit"]), ("EPOCH", str(sub["date"])),
                   ("SUBMODULES.json", json.dumps([{"path": p, "commit": c} for p, c in sorted(sub["inside"].items())], indent=2))):
    with open(f"{sys.argv[1]}/KILN-SOURCE-{name}", "w", encoding="utf-8") as f:
        f.write(text + "\n")
PY
    # zydis: CMake would clone the commit that the native runtime names. It is there already, where the clone would be
    zydis=$KILN_OUT/shroudforge-build/native/_deps/zydis-src
    want=$(sed -n 's/^ *GIT_TAG \([0-9a-f]\{40\}\)$/\1/p' "$sf/modules/game-runtime/native/CMakeLists.txt")
    have=$(git get-tar-commit-id <"$PIPE_DEP/fetch-zydis/source.tar")
    [[ -n $want && $want == "$have" ]] || { echo "third-party: ShroudForge wants zydis $want, the step fetch-zydis brings $have: change its commit in pipeline/steps.toml, then pipeline/run/fetch.py update fetch-zydis" >&2; exit 1; }
    python3 "$src/pipeline/run/unpack.py" source "$zydis" "$PIPE_DEP/fetch-zydis/source.tar"
    printf '#!/bin/sh\n[ "$1" = -S ] && set -- "$@" "-DFETCHCONTENT_SOURCE_DIR_ZYDIS=%s"\nexec %s "$@"\n' "$zydis" "$(command -v cmake)" >"$work/bin/cmake"
    chmod +x "$work/bin/cmake"
    "$sf/kiln/build.sh" "$KILN_OUT/shroudforge-build"
    keep shroudforge-build/shroudforge
    ;;
  prepass) # the helper that runs ShroudForge's asset pass before the game starts
    "$src/tools/prepass/native/build.sh" --windows
    keep prepass/win/bin/kiln-prepass.exe
    ;;
  *) echo "third-party: unknown part $part" >&2; exit 2 ;;
esac
