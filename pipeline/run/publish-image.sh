#!/usr/bin/env bash
# The server image: this version's tag, one per channel and latest name it (release.py, image_tags).
. pipeline/run/publish-lib.sh
look() { registry look "$PIPE_IN/image/image.tar" "$V" "${IMAGE_TAGS[@]}"; }
act() { registry push "$PIPE_IN/image/image.tar" "$V" "${IMAGE_TAGS[@]}"; }
effect "$@"
