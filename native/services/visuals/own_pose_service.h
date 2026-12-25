// SPDX-License-Identifier: MIT
// kiln.internal.own_bones as part of kiln.visuals (own_pose.cpp): what the plugin main calls. own_pose.h has what the
// rest of the service asks about a character's poses.
#pragma once
#include "kiln_api.h"
#include "services/kiln_caps.h"
#include "services/kiln_world.h"

namespace kop {
void init(const KilnApi* api, KilnOwner owner);                            // kiln_plugin_main
KilnResult pose_register(const KilnApi* api, KilnOwner owner);             // kiln.internal.own_bones
void ready(const KilnCapsApi* caps, const KilnWorldApi* world);            // on_ready: visuals.own_bones
void retire(KilnOwner owner);                                              // a mod is stopping
void unload();                                                             // on_unload
}  // namespace kop
