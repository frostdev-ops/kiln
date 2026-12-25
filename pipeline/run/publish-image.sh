#!/usr/bin/env bash
# The server image: the tags of this version, dev and latest name it.
. pipeline/run/publish-lib.sh
look() { registry look "$PIPE_IN/image/image.tar" "$V" dev latest; }
act() { registry push "$PIPE_IN/image/image.tar" "$V" dev latest; }
effect "$@"
