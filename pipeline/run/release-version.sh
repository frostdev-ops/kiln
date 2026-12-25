# Sourced: version = the version of the release folder, from the runtime zip that its SHA256SUMS lists.
version=$(sed -n 's|^[0-9a-f]\{64\}  runtime/kiln-runtime-\(.*\)\.zip$|\1|p' "$PIPE_IN/release/SHA256SUMS")
[[ -n $version && $version != *$'\n'* ]] || {
  echo "SHA256SUMS must list exactly one runtime/kiln-runtime-<version>.zip; it lists: ${version:-none}"
  exit 1
}
