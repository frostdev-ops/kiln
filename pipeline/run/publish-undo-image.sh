#!/usr/bin/env bash
# The channels' tags and latest name the server image from before. The version's own tag stays.
. pipeline/run/publish-lib.sh
look() { registry back "$STATE/before/image" --look; }
act() { registry back "$STATE/before/image"; }
effect "$@"
