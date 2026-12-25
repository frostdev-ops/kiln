#!/usr/bin/env bash
# The changelog and the page's text on Nexus, when every file is up. If somebody edited the text meanwhile, it is made anew first.
. pipeline/run/publish-lib.sh
look() { nexus page --look; }
act() { nexus page; }
effect "$@"
