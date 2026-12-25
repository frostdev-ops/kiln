# SPDX-License-Identifier: MIT
# Sourced by authenticode.sh. Other people's files that a release signs (Python's programs and DLLs, NSIS's plugins) stay the
# same bytes until their version changes: each is signed once, kept, and found again by its SHA-256.
#   once_take CMD FILE...   gives the files that were signed before their kept bytes; $files: the ones still to be signed
#   once_keep               keeps the ones of them that are signed now
# CMD sign-once: every FILE is such a file. CMD sign: only one in Python's or the plugins' folder, where Tauri signs them one
# by one; Kiln's own files are signed every time.
# $once_dir holds one file per signed file, named <SHA-256 before>.<SHA-256 after>: a damaged one is noticed and signed again.
# Empty, or KILN_SIGN_ONCE=0: nothing is looked up or kept. The folder can be deleted at any time.
once_dir="" once_new=() once_sums=()
once_sum() { sha256sum <"$1" | cut -d' ' -f1; }
once_take() {
  local cmd=$1 f sum kept
  shift
  files=()
  for f in "$@"; do
    case $cmd:$f in
      sign-once:*|*/python-win-x64/root/*|*/nsis/x64/Plugins/x86-unicode/*) ;;
      *) files+=("$f"); continue ;;
    esac
    [[ -n $once_dir && ${KILN_SIGN_ONCE:-} != 0 ]] || { files+=("$f"); continue; }
    sum=$(once_sum "$f") || return 1
    for kept in "$once_dir/$sum".*; do
      [[ -f $kept ]] || continue
      if [[ $(once_sum "$kept") != "${kept##*.}" ]]; then
        echo "authenticode: $kept is damaged: removed, $(basename -- "$f") is signed again" >&2
        rm -f -- "$kept"
        continue
      fi
      cat -- "$kept" >"$f" || return 1
      echo "authenticode: $(basename -- "$f") was signed before"
      continue 2
    done
    files+=("$f") once_new+=("$f") once_sums+=("$sum")
  done
}
once_keep() {
  local i f new after
  for i in "${!once_new[@]}"; do
    f=${once_new[i]}
    # where the key is, only a signature that verifies is kept (on a rented machine the PC has looked at it)
    if [[ -z ${KILN_SIGN_RELAY:-} ]] && ! osslsigncode verify -in "$f" >/dev/null 2>&1; then
      echo "authenticode: $(basename -- "$f") is signed but not kept for the next time: osslsigncode does not verify it" >&2
      continue
    fi
    after=$(once_sum "$f")
    [[ $after != "${once_sums[i]}" ]] || continue
    if ! { mkdir -p -- "$once_dir" && new=$(mktemp "$once_dir/.new.XXXXXX") && cp -- "$f" "$new" \
        && mv -f -- "$new" "$once_dir/${once_sums[i]}.$after"; }; then
      echo "authenticode: $(basename -- "$f") is signed but not kept for the next time: cannot write to $once_dir" >&2
    fi
  done
}
