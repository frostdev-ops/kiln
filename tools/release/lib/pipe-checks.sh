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

pipe_checks() {
  local why rc since target
  why=$(pipe_checks_refused)
  if [[ -n $why ]]; then
    note "the checks run one after another, not in tools/pipe: $why"
    # shellcheck source=../checks.sh
    source "$here/checks.sh"
    run_checks
    return
  fi
  rm -rf "$work/checks" && mkdir -p "$work/checks"
  # in this release's own work folder: a run holds a copy of the release's files (about 2 GB) until it ends
  local -x PIPE_STORE=$work/pipe/store PIPE_RUNS=$work/pipe/runs KILN_BUILD_HOME=$HOME
  local -x KILN_SECRET_FILES=$key.password:$key:${KILN_AUTHENTICODE_ENV:-$HOME/.config/kiln-release/authenticode.env}:$HOME/.config/kiln-release/nexus.env
  # once per machine; a release on a rented machine gets the images from the one that starts it. Without them two checks say so.
  "$here/linux-build/start-image.sh" >>"$log" 2>&1 || note "the images of the start test are not here and cannot be built (see $log)"
  for target in release-checks ${rpm:+check-rpm}; do
    rc=0 since=$(date +%s.%N)
    (cd "$repo" && tools/pipe/pipe run "$target" --here --input "release=$out") >"$work/checks/$target.txt" 2>&1 || rc=$?
    sed 's/^/  | /' "$work/checks/$target.txt" >>"$log" || true # it is there for people; the lines below come from the run's own files
    if python3 -I "$lib/pipe_checks.py" "$repo/tools/pipe" "$target" "$rc" "$since" "$work/checks" "$log" >>"$log" 2>&1; then
      mapfile -t -O "${#results[@]}" results <"$work/checks/$target.results"
    else results+=("FAIL  $target gave no results: tools/pipe ended with $rc (see $log)"); fi
  done
}
