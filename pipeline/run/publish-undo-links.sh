#!/usr/bin/env bash
# The status feed's release lines, the API reference and the MCP server's data are the ones from before.
. pipeline/run/publish-lib.sh
need host.name host.root
before=$STATE/before feed=$P_host_root/status/feed.json
fetch() { remote "if test -f $(q "$feed"); then cat $(q "$feed"); fi" >"$1"; }
merge() { # only this release's lines go back: an announcement made since then stays
  python3 -I - "$1" "$before/feed" "$V" <<'PY'
import json, sys
path, before, version = sys.argv[1:]
text, old = open(path, encoding="utf-8").read(), open(before, encoding="utf-8").read()
if not text:
    sys.exit()
d, old = json.loads(text), (json.loads(old) if old else {}).get("latest") or {}
latest = d.get("latest") or {}
for c in [c for c, e in latest.items() if (e or {}).get("version") == version]:
    if old.get(c):
        latest[c] = old[c]
    else:
        del latest[c]
open(path, "w", encoding="utf-8").write(json.dumps(d, ensure_ascii=False, indent=2) + "\n")
PY
}
links=(api mcp/current.zip); saved=(api mcp)
look() {
  local i at
  fetch "$TMPDIR/feed"
  ! grep -q "\"version\": *\"$V\"" "$TMPDIR/feed" || not_yet "the feed still shows $V"
  for i in 0 1; do
    [[ -s $before/${saved[i]} ]] || continue
    at=$(remote "readlink $(q "$P_host_root/${links[i]}"); true")
    [[ $at == "$(cat "$before/${saved[i]}")" ]] || not_yet "${links[i]} still names $at"
  done
  echo "the feed and the links are the ones from before"
}
act() {
  local i l
  fetch "$TMPDIR/feed"
  if [[ -s $TMPDIR/feed ]]; then
    merge "$TMPDIR/feed"
    python3 -I tools/status/feed.py validate "$TMPDIR/feed"
    remote "cat >$(q "$feed.old") && chmod 644 $(q "$feed.old") && mv -f $(q "$feed.old") $(q "$feed")" <"$TMPDIR/feed"
  fi
  for i in 0 1; do
    [[ -s $before/${saved[i]} ]] || continue
    l=$(q "$P_host_root/${links[i]}")
    remote "ln -sfn $(q "$(cat "$before/${saved[i]}")") $l.old && mv -T $l.old $l"
  done
}
effect "$@"
