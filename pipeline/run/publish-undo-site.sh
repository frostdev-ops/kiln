#!/usr/bin/env bash
# The site from before goes live again. The commits that were pushed stay in main.
. pipeline/run/publish-lib.sh
need host.name site.live site.activate
rev=$(cat "$STATE/before/site")
look() {
  [[ $(remote "$P_site_live") == "$rev" ]] || not_yet "the site from before is not live"
  echo "${rev:0:12} is live"
}
act() { REV=$rev bash -euo pipefail -c "$P_site_activate" || refuse "the site from before did not go live (see the log)"; }
effect "$@"
