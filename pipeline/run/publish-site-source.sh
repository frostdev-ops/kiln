#!/usr/bin/env bash
# The public site's main gets its commit (check-site-public looked at it).
. pipeline/run/publish-lib.sh
need public.repo public.remote public.main
commit=$(site public)
look() {
  local main
  main=$(tip "$P_public_repo" "$P_public_remote" "$P_public_main")
  bring "$P_public_repo" "$P_public_remote" "$P_public_main" "$main"
  holds "$P_public_repo" "$commit" "$main" || not_yet "$P_public_main is ${main:0:12} and does not have ${commit:0:12}"
  echo "$P_public_main has ${commit:0:12}"
}
act() { push_forward "$P_public_repo" "$P_public_remote" "$P_public_main" "$commit"; }
effect "$@"
