// SPDX-License-Identifier: MIT
#include "own_pose.h"

namespace kop {
uint32_t pose_for(uint32_t, uint32_t) { return 0; }

bool own_poses(uint32_t, OwnPoseRef*, uint32_t, uint32_t* count) {
    if (count) *count = 0;
    return true;
}
}  // namespace kop
