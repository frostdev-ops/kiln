#!/usr/bin/env bash
# The shipped Linux programs start and say who they are.
set -euo pipefail
a=$("$PIPE_IN/release/runtime/kilnctl" --version)
b=$("$PIPE_IN/release/sdk/kiln" --version)
echo "kilnctl: $a; kiln: $b"
[[ $a == 'kilnctl '* && $b == 'kiln '* ]] || { echo "expected 'kilnctl …' and 'kiln …'"; exit 1; }
