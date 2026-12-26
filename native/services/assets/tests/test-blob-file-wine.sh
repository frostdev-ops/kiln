#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# kiln.assets' cooked-file reader (blob_file_win.cpp) under headless Wine: sharing modes, parallel reads, and files changed
# from the Linux side while held (test_blob_file.cpp). Built with clang-cl against the xwin SDK; no game, no CMake.
#   native/services/assets/tests/test-blob-file-wine.sh
# Output: $KILN_OUT/blob-file-wine when KILN_OUT is set, else a private temporary directory removed on exit. The Wine
# prefix: $KILN_WINEPREFIX when set, else <output>/pfx. With KILN_BUILD_ONLY=1 it stops after the build; the .exe runs on
# Windows as test_blob_file.exe <an empty directory> (without "outside": Windows refuses those changes itself).
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
if [[ -n ${KILN_OUT:-} ]]; then
  out=$KILN_OUT/blob-file-wine
  mkdir -p "$out"
else
  out=$(mktemp -d "${TMPDIR:-/tmp}/kiln-blob-file-wine.XXXXXX")
  trap 'rm -rf "$out"' EXIT
fi
out=$(cd "$out" && pwd)
xwin=${XWIN_ROOT:-$HOME/.cache/cargo-xwin/xwin}
[[ -d $xwin/crt/include ]] || { printf 'No xwin SDK under %s; run `cargo xwin env` once\n' "$xwin" >&2; exit 2; }
inc=(-imsvc "$xwin/crt/include" -imsvc "$xwin/sdk/include/ucrt" -imsvc "$xwin/sdk/include/um" -imsvc "$xwin/sdk/include/shared")
libdirs=(-libpath:"$xwin/crt/lib/x86_64" -libpath:"$xwin/sdk/lib/um/x86_64" -libpath:"$xwin/sdk/lib/ucrt/x86_64")
clang-cl --target=x86_64-pc-windows-msvc /std:c++20 /EHsc /W4 /WX /O1 /MT /DNOMINMAX /DWIN32_LEAN_AND_MEAN -Wno-msvc-not-found -fuse-ld=lld "${inc[@]}" \
  /Fo"$out/" "$here/test_blob_file.cpp" "$here/../blob_file_win.cpp" /Fe:"$out/test_blob_file.exe" /link "${libdirs[@]}" >/dev/null
[[ ${KILN_BUILD_ONLY:-} == 1 ]] && exit 0
export WINEPREFIX=${KILN_WINEPREFIX:-$out/pfx}
mkdir -p "$WINEPREFIX"
unset DISPLAY
export WAYLAND_DISPLAY=kiln-no-display WINEDLLOVERRIDES=winedbg.exe=d WINEDEBUG=-all
[[ -f $WINEPREFIX/system.reg ]] || timeout 120s wine wineboot -i >/dev/null 2>&1
rm -rf "$out/scratch"
mkdir -p "$out/scratch"
# the changes from outside, once the program holds the files
(
  for _ in $(seq 600); do [[ -f $out/scratch/opened.flag ]] && break; sleep 0.1; done
  sleep 0.5
  truncate -s 100 "$out/scratch/cut.bin"
  head -c 100000 /dev/urandom | dd of="$out/scratch/rewritten.bin" conv=notrunc status=none
  : >"$out/scratch/changed.flag"
) &
changer=$!
set +e
( cd "$out" && timeout 300s wine test_blob_file.exe scratch outside )
rc=$?
wait "$changer"
timeout 60s wineserver -w
set -e
exit $rc
