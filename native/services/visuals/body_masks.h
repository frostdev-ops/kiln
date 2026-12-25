// SPDX-License-Identifier: MIT
// kiln.visuals body-slot head-shape masks (Jaw01..Jaw16 on EyeBrow and all body slots 0..body_last): capability row visuals.body_masks.
#pragma once

#include "kiln_api.h"
#include "services/kiln_caps.h"
#include "services/kiln_types.h"

namespace kbm {

void body_masks_init(const KilnApi* api, KilnOwner owner);
void body_masks_ready(const KilnCapsApi* caps, const KilnTypesApi* types);
void body_masks_sync(bool want);
void body_masks_unload();

}  // namespace kbm
