#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")"
tmp=$(mktemp)
trap 'rm -f "$tmp"' EXIT
"${CXX:-c++}" -std=c++20 -Wall -Wextra -Werror action_holds_test.cpp -o "$tmp"
"$tmp"
echo "action holds checks passed"
# Exercise the production callbacks against the in-memory game functions table.
"${CXX:-c++}" -std=c++20 -O1 -g -pthread -Wall -Wextra -fsanitize=address,undefined \
    -fno-sanitize-recover=undefined -D__fastcall= '-D__except(x)=catch(...)' \
    -I../../content/tests/host -I../../../core/abi input_callbacks_test.cpp -o "$tmp"
"$tmp"
# The same look-ups against the game's own type tables, one per build this repository has.
inc=$(mktemp -d)
trap 'rm -f "$tmp"; rm -rf "$inc"' EXIT
python3 -I types_inc.py ../../../.. "$inc/game_types.inc" keen::ecs::Actor keen::ranged_weapon::WeaponParameters \
    keen::ranged_weapon::State keen::EquipmentSlotType
"${CXX:-c++}" -std=c++20 -O1 -g -pthread -Wall -Wextra -fsanitize=address,undefined \
    -fno-sanitize-recover=undefined -D__fastcall= '-D__except(x)=catch(...)' \
    -I../../content/tests/host -I../../../core/abi -I"$inc" action_holds_layout_test.cpp -o "$tmp"
"$tmp"
