#!/usr/bin/env bash
# The status feed that the launcher's Play page shows: this release and its headline in each channel, everything else as it was.
. pipeline/run/publish-lib.sh
need host.name host.root site.pages
feed=$P_host_root/status/feed.json
slug=${V#*-}; notes=$P_site_pages/announcements/${slug//./-}
fetch() { remote "if test -f $(q "$feed"); then cat $(q "$feed"); fi" >"$1"; }
look() {
  fetch "$TMPDIR/feed"
  python3 -I - "$TMPDIR/feed" "$V" "$HEADLINE" "$notes" "${CHANNELS[@]}" <<'PY' || not_yet "the feed does not show this release"
import json, sys
path, version, headline, notes, *channels = sys.argv[1:]
text = open(path, encoding="utf-8").read()
latest = (json.loads(text) if text else {}).get("latest") or {}
ok = all((latest.get(c) or {}).get(k) == v for c in channels for k, v in (("version", version), ("headline", headline), ("notesUrl", notes)))
sys.exit(0 if ok else 1)
PY
  echo "the feed shows $V in ${CHANNELS[*]}"
}
act() {
  local ch at summary was new
  fetch "$TMPDIR/feed"; was=$(sha <"$TMPDIR/feed")
  cp "$TMPDIR/feed" "$TMPDIR/new"
  for ch in "${CHANNELS[@]}"; do
    at=$(rel get "$(manifest "$ch")" pub_date)
    summary=${SUMMARY:-$(rel get "$(manifest "$ch")" notes | head -1 | cut -c1-200)}
    python3 -I tools/status/feed.py set-release "$TMPDIR/new" --channel="$ch" --version="$V" --published-at="$at" --notes-url="$notes" --headline="$HEADLINE" \
      ${summary:+--summary="$summary"} || refuse "feed.py did not take the release (see the log)"
  done
  python3 -I tools/status/feed.py validate "$TMPDIR/new" || refuse "the new feed is not valid (see the log)"
  new=$(q "$feed.new-$ID")
  remote "mkdir -p $(q "${feed%/*}")"
  upload "$TMPDIR/new" "$P_host_name:$feed.new-$ID"
  # only onto the feed it was made from: somebody may have announced something in between
  remote "f=$(q "$feed"); test \"\$(cat \$f 2>/dev/null | sha256sum | cut -d' ' -f1)\" = $was && chmod 644 $new && mv -f $new \$f" ||
    refuse "somebody changed the feed at this very moment: start the same command again"
}
effect "$@"
