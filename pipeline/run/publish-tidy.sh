#!/usr/bin/env bash
# Old releases move from the web server's disk to the archive.
. pipeline/run/publish-lib.sh
need host.name host.tidy host.tidy_left
look() {
  local left
  left=$(remote "$P_host_tidy_left")
  [[ -z $left ]] || not_yet "still on the disk: $(paste -sd' ' <<<"$left" | cut -c1-200)"
  echo "nothing is left to move"
}
act() { remote "$P_host_tidy"; }
effect "$@"
