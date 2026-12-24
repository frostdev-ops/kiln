// SPDX-License-Identifier: MIT
// Gives the boot resource patches (gamedata_bootpatch.cpp) the walker's check of a reference (gamedata_walk.cpp
// boot_reference). A file of its own: the patcher and the walker are each built into host tests without the other.
#include "gamedata.h"

namespace kc::gd {
namespace {
const BootRefHooks kHooks{&identity_field, &boot_reference};
[[maybe_unused]] const bool g_hooked = (boot_ref_hooks = &kHooks, true);
}  // namespace
}  // namespace kc::gd
