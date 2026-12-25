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
pipe_checks_early() {
  [[ -z $(pipe_checks_refused) ]] || return 0   # pipe_checks says why
  early_since=$(date +%s.%N)
  (
    pipe_images
    renice -n 19 "$BASHPID" >/dev/null
    pipe_run release-checks --input "release=$early_dir/release" --stages "$early_dir/lists" --early-cores $((($(nproc) + 1) / 2)) \
      --ram-gb $(($(sed -n 's/^MemTotal: *\([0-9]*\) kB/\1/p' /proc/meminfo) / 2097152))
  ) >"$early_dir/checks.txt" 2>&1 &
  early_pid=$!
  note "checks: they begin when their files are finished, beside the build (log: $early_dir/checks.txt)"
}
# The end of that run in early_rc. Fails when its answer is none about the files: the checks run on the finished folder then.
pipe_checks_wait() {
  early_rc=0
  if early_failed; then end_tree "$early_pid"; fi
  wait "$early_pid" || early_rc=$?
  early_pid=""
  early_failed && return 1
  ((early_rc <= 2)) || { note "the checks beside the build ended with $early_rc (see $early_dir/checks.txt): they run again, on the finished folder"; return 1; }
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
    if ((early)) && [[ $target == release-checks ]]; then
      rc=$early_rc since=$early_since
      cp "$early_dir/checks.txt" "$work/checks/$target.txt"
    else pipe_run "$target" --input "release=$out" >"$work/checks/$target.txt" 2>&1 || rc=$?; fi
    sed 's/^/  | /' "$work/checks/$target.txt" >>"$log" || true # it is there for people; the lines below come from the run's own files
    if (pipe_env; python3 -I "$lib/pipe_checks.py" "$repo/tools/pipe" "$target" "$rc" "$since" "$work/checks" "$log") >>"$log" 2>&1; then
      mapfile -t -O "${#results[@]}" results <"$work/checks/$target.results"
    else results+=("FAIL  $target gave no results: tools/pipe ended with $rc (see $log)"); fi
  done
}
