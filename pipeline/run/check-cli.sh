#!/usr/bin/env bash
# The shipped Linux programs start and say who they are; kilnctl says this release's version. `kiln --version` prints its crate's
# (check-library-check proves that kiln was built for this release).
set -euo pipefail
source pipeline/run/release-version.sh
a=$("$PIPE_IN/release/runtime/kilnctl" --version)
b=$("$PIPE_IN/release/sdk/kiln" --version)
echo "kilnctl: $a; kiln: $b"
[[ $a == "kilnctl $version" && $b == 'kiln '* ]] || { echo "expected 'kilnctl $version' and 'kiln …'"; exit 1; }
