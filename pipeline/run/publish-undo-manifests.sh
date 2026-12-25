#!/usr/bin/env bash
# The manifests from before come back: first the web server's, then GitHub's. From then on no launcher is offered this release.
. pipeline/run/publish-lib.sh
need host.name host.root host.web kiln.github
before=$STATE/before
[[ -d $before ]] || refuse "what was out before this release is not written down ($V was not prepared by pipe)"
look() {
  local ch
  for ch in "${CHANNELS[@]}"; do
    [[ -e $before/web-$ch.json ]] || continue
    web "updates/$ch/latest.json" >"$TMPDIR/$ch.json" || true
    cmp -s "$TMPDIR/$ch.json" "$before/web-$ch.json" || not_yet "updates/$ch/latest.json is not the one from before"
  done
  for ch in "${CHANNELS[@]}"; do
    [[ ! -e $before/github-$ch.json ]] || gh_ pointers "$P_kiln_github" "$BUILD" "$before/github-$ch.json" "$ch" --look
  done
}
act() {
  local ch f files=()
  exec 9>"$SHARED/manifests.lock"
  flock -w 60 9 || no_answer "pipe go still works on the manifests"
  for ch in "${CHANNELS[@]}"; do
    if [[ ! -e $before/web-$ch.json ]]; then echo "channel $ch had no manifest before: it keeps this one"; continue; fi
    f=$(q "$P_host_root/updates/$ch")
    remote "cat >$f/.latest.json.old && chmod 644 $f/.latest.json.old && mv -f $f/.latest.json.old $f/latest.json" <"$before/web-$ch.json"
    echo "$(date +%T) updates/$ch/latest.json is the one from before"
  done
  for ch in "${CHANNELS[@]}"; do
    [[ ! -e $before/github-$ch.json ]] || gh_ pointers "$P_kiln_github" "$BUILD" "$before/github-$ch.json" "$ch"
  done
}
effect "$@"
