#!/usr/bin/env bash
# The messages of every commit this release pushes, its notes and its data file: no attribution line, no banned word, no name of a mod
# that is not published. The three lists are private; a finding names the entry, never the word.
. pipeline/run/publish-lib.sh
need words.attribution words.banned words.unpublished kiln.repo public.repo
python3 -I - "$TMPDIR/lists.json" "${#P_words_attribution[@]}" "${#P_words_banned[@]}" ${P_words_attribution[@]+"${P_words_attribution[@]}"} \
  ${P_words_banned[@]+"${P_words_banned[@]}"} ${P_words_unpublished[@]+"${P_words_unpublished[@]}"} <<'PY'
import json, sys
a, b = int(sys.argv[2]), int(sys.argv[3])
w = sys.argv[4:]
json.dump({"attribution": w[:a], "banned": w[a:a + b], "unpublished": w[a + b:]}, open(sys.argv[1], "w"))
PY
printf '%s\n' "$HEADLINE" "$SUMMARY" "$BANNER" >"$TMPDIR/$V.toml"
python3 -I tools/release/lib/publish_git.py words "$TMPDIR/lists.json" "kiln=$P_kiln_repo:$MAIN0..$(closing commit)" "public-site=$P_public_repo:$PUB0..$(site public)" -- \
  "$PIPE_IN/receipt/notes.md" "$TMPDIR/$V.toml"
