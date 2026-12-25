#!/usr/bin/env bash
# kiln-manage's lint tests beside the npm packages they compare with (ajv, from the launcher's lock file).
set -euo pipefail
cp -r . "$TMPDIR/tree" && chmod -R u+w "$TMPDIR/tree" && cd "$TMPDIR/tree"
pipeline/run/launcher.sh --install-only
exec pipeline/run/cargo.sh cargo test --locked --no-fail-fast -p kiln-manage --features full --test lint
