#!/usr/bin/env bash
# What players get now, kept for `pipe undo`: the manifests on both hosts, the status feed, the links, the live site, the image tags.
. pipeline/run/publish-lib.sh
need host.name host.root kiln.github site.live
look() {
  [[ -d $STATE/before ]] || not_yet "not written down yet"
  echo "written down: $(cat "$STATE/before/names")"
}
act() {
  local d=$STATE/before.new ch f
  rm -rf -- "$d"; mkdir -p "$d"
  for ch in "${CHANNELS[@]}"; do
    channel "$ch" >"$d/web-$ch.json"
    [[ -s $d/web-$ch.json ]] || rm "$d/web-$ch.json"
  done
  gh_ save "$P_kiln_github" "$d" "${CHANNELS[@]}"
  ! grep -lq "\"version\": \"$V\"" "$d"/*.json || refuse "a channel names $V already, and what it named before is not written down: publish this version by hand to its end"
  f=$(q "$P_host_root/status/feed.json")
  remote "if test -f $f; then cat $f; fi" >"$d/feed"
  remote "readlink $(q "$P_host_root/api"); true" >"$d/api"
  remote "readlink $(q "$P_host_root/mcp/current.zip"); true" >"$d/mcp"
  remote "$P_site_live" >"$d/site"
  registry save "$d/image" "${IMAGE_TAGS[@]}"
  sed -n 's/^ *"version": "\(.*\)",*$/\1/p' "$d"/*.json | sort -u | paste -sd' ' >"$d/names"
  mv -T "$d" "$STATE/before"
}
prepare "$@"
