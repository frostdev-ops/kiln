# SPDX-License-Identifier: MIT
# Sourced by remote-build.sh when KILN_PIPE_STAGES has the word files (docs/kiln/launcher/releasing.md, "Files that come early"): while the
# release is built on the rented machine, what a stage has finished comes here (lib/early_files.py) and is checked here (the target
# pc-checks of tools/pipe, pipeline/checks/pc.toml), so that both are done soon after the build. When it does not work out, whatever the
# reason, remote-build.sh fetches and checks the finished folder as it does without the word.
# Uses remote-build.sh's variables. The checks run in scopes named kiln-build-*, which stand still while the owner plays; the files go on
# coming then, slowly, and so does the signing.
early_dir=$r/early early_pull="" early_checks="" early_since="" early_mark=$$-$(date +%s)
early_ssh=()
for x in "${ssh[@]}"; do [[ $x != ControlPath=* ]] || x+=-early; early_ssh+=("$x"); done   # a connection of its own: the signing does not wait behind it

early_env() {
  export PIPE_STORE=$r/pipe/store PIPE_RUNS=$r/pipe/runs PIPE_SCOPE_NAME=kiln-build-remote-step-$early_mark-
}

# early_begin: once the build has started
early_begin() {
  rm -rf -- "$early_dir" && mkdir -p "$early_dir"/{lists,relay} "$got"
  python3 -I - "$early_dir/pull.json" "$early_dir" "$r" "$got" "$work" "$vm_work" "$full" "$host" "$tools/.run/last-game" \
    "${KILN_REMOTE_GAME_KBPS:-2500}" "${early_ssh[@]}" <<'PY'
import json, sys
at, early, r, got, work, vm_work, full, host, game, kbps, *ssh = sys.argv[1:]
json.dump({"ssh": ssh, "host": host, "early": f"{vm_work}/early", "commit": full, "to": got, "arriving": f"{got}.arriving", "lock": f"{r}/early.lock",
           "stages": ["export", "cli", "runtime", "launcher-linux", "launcher-linux-final", "launcher-windows", "sdk", "samples", "folder"],
           "also": {"symbols": f"{work}/symbols", "api-index-xml": f"{work}/api-index-xml"}, "lists": f"{early}/lists",
           "relay": {"signed.jsonl": f"{r}/signed.jsonl", "updater.pub": f"{r}/embedded.pub"}, "relay_to": f"{early}/relay",
           "ended": f"{early}/ended", "game": game, "game_kbps": int(kbps)}, open(at, "w"), indent=1)
PY
  nice -n 10 python3 -I "$lib/early_files.py" pull "$early_dir/pull.json" >"$r/early.log" 2>&1 &
  early_pull=$!
  early_since=$(date +%s.%N)
  early_run >"$early_dir/checks.txt" 2>&1 &
  early_checks=$!
}

# the engine on this PC: a few cores, at the lowest priority
early_run() {
  local only=() s scope=(systemd-run --user --scope --quiet --collect "--unit=kiln-build-remote-checks-$early_mark" -p CPUWeight=10 -p IOWeight=10 --)
  systemd-run --user --scope --quiet --collect true 2>/dev/null || scope=()
  early_env
  early_secrets
  if [[ -n $test ]]; then   # with keys made for a test nothing verifies against the real certificate
    for s in check-sums pc-signed pc-updater pc-scan pc-scan-api pc-scan-samples pc-scan-rest; do only+=(--only "$s"); done
  fi
  cd "$repo"
  exec "${scope[@]}" nice -n 19 ionice -c 3 tools/pipe/pipe run pc-checks --here --input "release=$got" --input "relay=$early_dir/relay" \
    --stages "$early_dir/lists" --cores "${KILN_REMOTE_CHECK_CORES:-4}" --ram-gb 6 "${only[@]}"
}
# KILN_SECRET_FILES: the files with this PC's secrets that are there. KILN_SECRET_SET: a made-up name for what is in them, new when it changed.
early_secrets() {
  local f digest kept="" name=""
  KILN_SECRET_FILES=""
  for f in "${secret_files[@]}"; do [[ ! -s $f ]] || KILN_SECRET_FILES+=${KILN_SECRET_FILES:+:}$f; done
  digest=$(tr ':' '\n' <<<"$KILN_SECRET_FILES" | while read -r f; do sha256sum <"$f"; done | sha256sum | cut -d' ' -f1)
  [[ ! -f $r/secret-set ]] || read -r kept name <"$r/secret-set"
  if [[ $kept != "$digest" || -z $name ]]; then
    name=$(od -An -N8 -tx1 /dev/urandom | tr -d ' \n')
    (umask 077; printf '%s %s\n' "$digest" "$name" >"$r/secret-set")
  fi
  export KILN_SECRET_FILES KILN_SECRET_SET=$name
}

# early_end: the build has ended. Waits for the last files; fails when the folder did not get whole this way.
early_end() {
  local rc=0
  : >"$early_dir/ended"
  wait "$early_pull" || rc=$?
  early_pull=""
  tail -1 "$r/early.log"
  ((rc == 0)) || { early_stop; return 1; }
}

# early_lines: the PASS and FAIL lines of the checks beside the build. Fails when they are no answer about the files.
early_lines() {
  local rc=0
  wait "$early_checks" || rc=$?
  early_checks=""
  sed 's/^/  | /' "$early_dir/checks.txt" >>"$r/local-checks.log"
  if ((rc > 2)) || ! (early_env; python3 -I "$lib/pipe_checks.py" "$repo/tools/pipe" pc-checks "$rc" "$early_since" "$early_dir" "$r/local-checks.log") \
      >>"$r/local-checks.log" 2>&1; then
    echo "(the checks beside the build gave no answer, $rc: they run again now; $early_dir/checks.txt)"
    return 1
  fi
  cat "$early_dir/pc-checks.results"
}

early_stop() {
  local i
  [[ -z $early_pull ]] || kill "$early_pull" 2>/dev/null || true
  if [[ -n $early_checks ]] && kill "$early_checks" 2>/dev/null; then
    for ((i = 0; i < 100; i++)); do kill -0 "$early_checks" 2>/dev/null || break; sleep 0.1; done
    # what stands still for a game hears nothing but this
    systemctl --user kill --signal=KILL "kiln-build-remote-checks-$early_mark.scope" "kiln-build-remote-step-$early_mark-*" 2>/dev/null || true
  fi
  early_pull="" early_checks=""
  "${early_ssh[@]}" -O exit "$host" 2>/dev/null || true
}
