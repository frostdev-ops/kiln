#!/usr/bin/env bash
# The staged site goes live, and the private site's main follows it.
. pipeline/run/publish-lib.sh
need host.name site.repo site.remote site.main site.live site.activate
rev=$(site private)
look() {
  local live main
  live=$(remote "$P_site_live")
  [[ $live == "$rev" ]] || not_yet "${live:0:12} is live, not ${rev:0:12}"
  main=$(tip "$P_site_repo" "$P_site_remote" "$P_site_main")
  bring "$P_site_repo" "$P_site_remote" "$P_site_main" "$main"
  holds "$P_site_repo" "$rev" "$main" || not_yet "the private site's main does not have ${rev:0:12}"
  echo "${rev:0:12} is live"
}
act() {
  if [[ $(remote "$P_site_live") != "$rev" ]]; then
    REV=$rev bash -euo pipefail -c "$P_site_activate" || refuse "the site did not go live (see the log)"
  fi
  push_forward "$P_site_repo" "$P_site_remote" "$P_site_main" "$rev"
}
effect "$@"
