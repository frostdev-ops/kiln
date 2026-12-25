#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# The managed part of the runtime: host, services, Kiln.Game with its variant per game build, the Hello sample and Kiln.Admin.
# As in tools/package/stage.sh: one solution, then the variants.
. pipeline/run/runtime-env.sh
python3 "$src/pipeline/run/unpack.py" nuget "$work/nuget" "$PIPE_DEP/fetch-nuget/nuget.tar"
python3 -I "$src/tools/package/one_solution.py" runtime \
  --to "$KILN_OUT/host" "$src/managed/Kiln.Host/Kiln.Host.csproj" "$src"/managed/services/*/*.csproj "$src/managed/Kiln.Game/Kiln.Game.csproj" \
  --to "$KILN_OUT/mods/hello" "$src/mods/samples/Hello/Hello.csproj" \
  --to "$KILN_OUT/mods/kiln-admin" "$src/mods/Kiln.Admin/Kiln.Admin.csproj"
"$src/tools/typegen/build-game.sh" "$KILN_OUT/host"
keep host mods
