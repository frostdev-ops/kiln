#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# registrygen.py --check, held to the last release. Since mod API 1.0.0 the ids and stable contracts of schema/registry/ids.lock.json
# may only grow, and the check wants the release before to compare with. It finds that by the git tags, and a step sees no git: here
# it comes out of the last release's source archive (pipeline/checks/last-release.toml, which never names a beta).
set -euo pipefail
last=("$PIPE_DEP"/fetch-last-source/kiln-*-src.tar.gz)
mkdir "$TMPDIR/last"
tar -xzf "${last[0]}" -C "$TMPDIR/last" --strip-components=1 --wildcards 'kiln-*/schema/registry/*.json'
exec pipeline/run/rule.py tools/registrygen/registrygen.py --check --baseline-dir "$TMPDIR/last"
