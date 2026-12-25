# Sourced: version = the version of the release, from the name of the one runtime zip in its folder. The checks that source this can run
# while the rest of the folder is still being made, when there is no SHA256SUMS yet (release-version.sh reads that one).
version=$(cd "$PIPE_IN/release" && find runtime -maxdepth 1 -name 'kiln-runtime-*.zip' 2>/dev/null | sed 's|^runtime/kiln-runtime-\(.*\)\.zip$|\1|')
[[ -n $version && $version != *$'\n'* ]] || {
  echo "the release must hold exactly one runtime/kiln-runtime-<version>.zip; it holds: ${version:-none}"
  exit 1
}
