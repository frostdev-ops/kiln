# Sourced by what compiles tests for this machine. It puts g++, c++, gcc, cc, clang++ and clang first on the PATH, each of them behind
# tools/pipe/cc.py: what one suite compiled the next one, and the next run, takes out of $PIPE_CACHE/cc-tests, and no more compilers are at work
# at once than the step has cores. The entry that uses it has cache = ["cc-tests"], needs = ["g++-16"] and tools/pipe/cc.py in src.
#   KILN_PLAIN_COMPILERS=1    without cc.py: is the verdict the same?
_newest() { # NAME: that compiler, 15 or newer. The effects' cooker has files that it takes in with #embed, and an older g++ does not know that
  local n v
  for n in "$1" "$1-16" "$1-15"; do
    v=$(command -v "$n") && v=$("$n" -dumpversion 2>/dev/null) && ((${v%%.*} >= 15)) && command -v "$n" && return
  done
  echo "no $1 of version 15 or newer is on the PATH: install g++-16" >&2
  return 1
}
_gxx=$(_newest g++) && _gcc=$(_newest gcc) || exit 1
mkdir -p "$TMPDIR/bin"
_front() { # NAME COMPILER
  local by=
  [[ -n ${KILN_PLAIN_COMPILERS:-} ]] || by="python3 -IS $(printf %q "$PIPE_SRC/tools/pipe/cc.py") "
  printf '#!/bin/sh\nexec %s%q "$@"\n' "$by" "$2" >"$TMPDIR/bin/$1"
  chmod +x "$TMPDIR/bin/$1"
}
_front g++ "$_gxx"; _front c++ "$_gxx"; _front gcc "$_gcc"; _front cc "$_gcc"
for _n in clang++ clang; do
  if _c=$(command -v "$_n"); then _front "$_n" "$_c"; fi
done
export PATH=$TMPDIR/bin:$PATH CXX=g++ CC=gcc CC_CACHE=$PIPE_CACHE/cc-tests CC_LOG=$TMPDIR/cc.log

compiler_facts() { # what cc.py did, as JSON; and now and then the oldest objects go
  if [[ -z $(find "$CC_CACHE/.trimmed" -mmin -720 2>/dev/null) ]] && mkdir -p "$CC_CACHE" && touch "$CC_CACHE/.trimmed"; then
    python3 -IS "$PIPE_SRC/tools/pipe/cc.py" --trim "${CC_KEEP_GB:-16}" >/dev/null
  fi
  python3 -IS "$PIPE_SRC/tools/pipe/cc.py" --sum "$CC_LOG"
}
