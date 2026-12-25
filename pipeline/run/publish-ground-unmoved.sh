#!/usr/bin/env bash
# The first step after "go": nothing the release stands on moved since it was prepared. This release's own commits do not count as moved.
. pipeline/run/publish-lib.sh
ground "$TMPDIR/now.json"
now() { rel get "$TMPDIR/now.json" "$1"; }
ours=()
main=$(now main) public=$(now public) site_main=$(now site)
[[ $main == "$MAIN0" ]] || bring "$P_kiln_repo" "$P_kiln_remote" "$P_kiln_main" "$main"
[[ $public == "$PUB0" ]] || bring "$P_public_repo" "$P_public_remote" "$P_public_main" "$public"
[[ $site_main == "$SITE0" ]] || bring "$P_site_repo" "$P_site_remote" "$P_site_main" "$site_main"
if holds "$P_kiln_repo" "$(closing commit)" "$main"; then ours+=(main); fi
if [[ $(site public) != "$PUB0" ]] && holds "$P_public_repo" "$(site public)" "$public"; then ours+=(public); fi
if [[ $(site private) != "$SITE0" ]] && holds "$P_site_repo" "$(site private)" "$site_main"; then ours+=(site); fi
if [[ $(now live) == "$(site private)" ]]; then ours+=(live); fi
rel moved "$TMPDIR/now.json" ${ours[@]+"${ours[@]}"}
