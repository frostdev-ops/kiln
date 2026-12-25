#!/usr/bin/env bash
# The channel manifests, last of all: from here on the release is public. The hold is read once more right before the first one.
# `pipe undo` takes the same lock, so the two never work at once.
. pipeline/run/publish-lib.sh
need host.name host.root host.web kiln.github
look() {
  local ch i
  for ch in "${CHANNELS[@]}"; do
    for i in 1 2 3 4 5; do   # the web server may still show the old one for a moment
      web "updates/$ch/latest.json" >"$TMPDIR/$ch.json" || true
      cmp -s "$TMPDIR/$ch.json" "$(manifest "$ch")" && break
      [[ $i != 5 ]] || not_yet "updates/$ch/latest.json is not this release's"
      sleep 0.2
    done
  done
  gh_ pointers "$P_kiln_github" "$BUILD" "$PIPE_IN/release/updates/github/latest.json" "${CHANNELS[@]}" --look
}
act() {
  local ch f why
  exec 9>"$SHARED/manifests.lock"
  flock -w 60 9 || no_answer "pipe undo works on the manifests right now"
  for ch in "${CHANNELS[@]}"; do
    remote "mkdir -p $(q "$P_host_root/updates/$ch")"
    upload "$(manifest "$ch")" "$P_host_name:$P_host_root/updates/$ch/.latest.json.new"
  done
  for ch in "${CHANNELS[@]}"; do
    f=$(q "$P_host_root/updates/$ch")
    why=$(rel stopped) || no_answer "$why"
    rel note public   # before, not after: when the connection breaks in the middle, nobody is told that it is not public
    remote "mv -f $f/.latest.json.new $f/latest.json"
  done
  gh_ pointers "$P_kiln_github" "$BUILD" "$PIPE_IN/release/updates/github/latest.json" "${CHANNELS[@]}"
}
effect "$@"
