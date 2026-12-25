#!/usr/bin/env bash
# One file of the tests of the build image and the seal: image-tests.sh test_image
set -euo pipefail
cd pipeline/image/tests
PYTHONDONTWRITEBYTECODE=1 exec python3 -m unittest -v "$1"
