#!/usr/bin/env bash
# Every Windows program that we ship is signed: as it lies in the folder, inside a setup, inside the runtime zip.
# usage: check-authenticode.sh files            kilnctl.exe, kiln.exe, the library checker and the setups themselves
#        check-authenticode.sh setup FOLDER     the programs in FOLDER's setup (not WebView2's own)
#        check-authenticode.sh runtime          the programs in the runtime zip (not .NET's own)
set -euo pipefail
source pipeline/run/release-version.sh
rel=$PIPE_IN/release d=$TMPDIR/unpacked
mkdir "$d"
case $1 in
  files)
    files=("$rel/runtime/kilnctl.exe" "$rel/sdk/kiln.exe" "$rel"/windows/*-setup.exe "$rel"/nexus/windows/*-setup.exe)
    mapfile -t more < <(find "$rel/sdk/library-check" -maxdepth 1 -type f \( -iname '*.dll' -o -iname '*.exe' \) | sort)
    ((${#more[@]})) || { echo "no program in sdk/library-check"; exit 1; }
    files+=("${more[@]}") ;;
  setup)
    (cd "$d" && 7z x -y "$rel/$2/kiln-launcher_${version}_x64-setup.exe" >/dev/null 2>&1) || true
    mapfile -t files < <(find "$d" -iname '*.exe' -not -iname '*webview*' | sort)
    ((${#files[@]})) || { echo "no program found in the setup of $2: nothing was checked"; exit 1; } ;;
  runtime)
    (cd "$d" && unzip -q "$rel/runtime/kiln-runtime-$version.zip")
    mapfile -t files < <(find "$d" -type f \( -iname '*.dll' -o -iname '*.exe' \) -not -path '*/kiln/dotnet/*' | sort)
    ((${#files[@]})) || { echo "no program found in the runtime zip: nothing was checked"; exit 1; } ;;
  *) echo "check-authenticode.sh files | setup FOLDER | runtime"; exit 1 ;;
esac
KILN_SIGN_JOBS=$PIPE_CORES tools/release/authenticode.sh verify "${files[@]}"
echo "${#files[@]} files"
