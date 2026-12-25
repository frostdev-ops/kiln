#!/usr/bin/env bash
# One file on the Nexus page gets exactly one new version: publish-nexus-file.sh KIND
. pipeline/run/publish-lib.sh
kind=$1; shift; self=("$0" "$kind")
if [[ " ${NEXUS_FILES[*]} " != *" $kind "* ]]; then
  echo "the release's file does not name $kind in nexus.files: its last version stays"
  exit 0
fi
look() { nexus file "$kind" --look; }
act() { nexus file "$kind"; }
effect "$@"
