# SPDX-License-Identifier: MIT
# The release's checks side by side: release.sh sources this in its stage "checks" when KILN_PIPE_STAGES has the word checks
# (docs/kiln/launcher/releasing.md, "The checks side by side"). pipe_checks fills results=() with the same lines as run_checks of
# checks.sh, from `pipe run release-checks`: every line but a PASS comes back as a FAIL. The steps are in pipeline/checks/.

# Files in which this checkout may be newer than the released commit: the release tools and the pipeline itself.
pipe_checks_tools=(':(exclude)tools/release' ':(exclude)tools/pipe' ':(exclude)pipeline' ':(exclude)tools/test-nexus-disabled.sh'
  ':(exclude)docs/kiln/launcher/releasing.md')

# Prints why this build needs the checks of checks.sh; nothing if the steps fit it.
pipe_checks_refused() {
  if ((worktree)); then echo "a build of the working tree"
  elif [[ $channel == beta ]]; then echo "a test build ($name)"
  elif ((launcher_only)); then echo "a build of the launcher alone"
  elif ((skip_windows)); then echo "a build without the Windows files"
  elif ((!signing)); then echo "the Windows files are not signed"
  elif ((host_build)); then echo "a build with this machine's own glibc"
  elif [[ -n ${KILN_RELEASE_OVERLAY:-} ]]; then echo "a build with other build scripts (KILN_RELEASE_OVERLAY)"
  elif [[ $feed_url != "https://frostdev.io/kiln/downloads/$name/sdk/feed/" ]]; then echo "another address for the NuGet feed (KILN_FEED_URL)"
  elif [[ -n $(git -C "$repo" status --porcelain -- . "${pipe_checks_tools[@]}") ]]; then echo "this checkout has uncommitted files (git status)"
  elif ! git -C "$repo" diff --quiet "$full" HEAD -- . "${pipe_checks_tools[@]}"; then
    echo "this checkout's sources are not the ones of ${full:0:7}, and the steps read them"
  fi
}

# in this release's own work folder: a run holds a copy of the release's files (about 2 GB) until it ends
pipe_env() {
  export PIPE_STORE=$work/pipe/store PIPE_RUNS=$work/pipe/runs KILN_BUILD_HOME=$HOME
  export KILN_SECRET_FILES=$key.password:$key:${KILN_AUTHENTICODE_ENV:-$HOME/.config/kiln-release/authenticode.env}:$HOME/.config/kiln-release/nexus.env
}
pipe_run() (   # TARGET ARG...
  pipe_env
  cd "$repo" && exec tools/pipe/pipe run "$1" --here "${@:2}"
)
# once per machine; a release on a rented machine gets the images from the one that starts it. Without them two checks say so.
pipe_images() {
  "$here/linux-build/start-image.sh" >>"$log" 2>&1 || note "the images of the start test are not here and cannot be built (see $log)"
}

# With the word files too, release.sh calls this once its stages are planned: a run beside the build, whose checks begin when the stages
# they need are listed (lib/early-files.sh). It has half the machine until the last list, and the lowest priority. pipe_checks waits for it.
# It ends with this script, also when that is killed (setpriv).
pipe_checks_early() {
  early_failed && return 0
  [[ -z $(pipe_checks_refused) ]] || return 0   # pipe_checks says why
  early_since=$(date +%s.%N)
  (
    pipe_images
    pipe_env
    cd "$repo"
    exec setpriv --pdeathsig TERM nice -n 19 tools/pipe/pipe run release-checks --here --input "release=$early_dir/release" \
      --stages "$early_dir/lists" --early-cores $((($(nproc) + 1) / 2)) \
      --ram-gb $(($(sed -n 's/^MemTotal: *\([0-9]*\) kB/\1/p' /proc/meminfo) / 2097152))
  ) >"$early_dir/checks.txt" 2>&1 &
  early_pid=$!
  note "checks: they begin when their files are finished, beside the build (log: $early_dir/checks.txt)"
}
# The end of that run: its lines in $work/checks/release-checks.results. Fails when it gave no answer about the files of the finished folder.
pipe_checks_wait() {
  local rc=0 why
  if early_failed; then end_tree "$early_pid"; fi
  wait "$early_pid" || rc=$?
  early_pid=""
  early_failed && return 1   # early_give_up has said why
  cp "$early_dir/checks.txt" "$work/checks/release-checks.txt"
  why=$(pipe_lines release-checks "$rc" "$early_since" "$out" "$early_dir/lists/folder.json" 2>&1) && return
  note "the checks beside the build gave no answer: $(tail -1 <<<"$why") (see $early_dir/checks.txt). They run again, on the finished folder"
  return 1
}
# pipe_lines TARGET EXIT_CODE SINCE [FOLDER LIST]: a run's lines into $work/checks/TARGET.results, what it printed into the log
pipe_lines() {
  sed 's/^/  | /' "$work/checks/$1.txt" >>"$log" || true # it is there for people; the lines come from the run's own files
  (pipe_env; python3 -I "$lib/pipe_checks.py" "$repo/tools/pipe" "$1" "$2" "$3" "$work/checks" "$log" "${@:4}") >>"$log"
}

pipe_checks() {
  local why rc since target early=0
  why=$(pipe_checks_refused)
  if [[ -n $why ]]; then
    note "the checks run one after another, not in tools/pipe: $why"
    [[ -z ${early_pid:-} ]] || { end_tree "$early_pid"; early_pid=""; }
    # shellcheck source=../checks.sh
    source "$here/checks.sh"
    run_checks
    return
  fi
  rm -rf "$work/checks" && mkdir -p "$work/checks"
  if [[ -n ${early_pid:-} ]] && pipe_checks_wait; then early=1; else pipe_images; fi
  for target in release-checks ${rpm:+check-rpm}; do
    rc=0 since=$(date +%s.%N)
    if ((!early)) || [[ $target != release-checks ]]; then
      pipe_run "$target" --input "release=$out" >"$work/checks/$target.txt" 2>&1 || rc=$?
      pipe_lines "$target" "$rc" "$since" 2>>"$log" || { results+=("FAIL  $target gave no results: tools/pipe ended with $rc (see $log)"); continue; }
    fi
    mapfile -t -O "${#results[@]}" results <"$work/checks/$target.results"
  done
}
