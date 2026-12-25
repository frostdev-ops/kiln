#!/usr/bin/env bash
# The draft becomes the release: exactly one, and its tag names the commit the files were built from.
. pipeline/run/publish-lib.sh
need kiln.github
kind=stable; [[ $V != *-* ]] || kind=pre
look() { gh_ publish "$P_kiln_github" "v$V" "$BUILD" "$kind" --look; }
act() { gh_ publish "$P_kiln_github" "v$V" "$BUILD" "$kind"; }
effect "$@"
