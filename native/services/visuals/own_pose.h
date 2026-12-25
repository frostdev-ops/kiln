// SPDX-License-Identifier: MIT
// Poses for the bone sets of mods: the player's 102 finished joints and the mod's own after them (own_pose.cpp).
#pragma once
#include <memory>

#include "kiln_api.h"

namespace kop {
// The pose a model on this bone set is bound to. 0: there is none yet (don't draw it). A set whose bones all swing by
// themselves uses the character's normal pose. Asking counts as "wanted" for two steps. Simulation step only.
uint32_t pose_for(uint32_t entity, uint32_t set);

struct OwnPoseRef {
    uint32_t set;
    uint32_t pose;
    uint32_t own_joints;      // joints after the player's 102
    const uint16_t* parents;  // one per own joint, numbers in the set's skeleton
    std::shared_ptr<const void> set_file;  // `parents` is valid while this is held
};
// The poses the entity has now. count: how many there are, also when capacity is smaller.
bool own_poses(uint32_t entity, OwnPoseRef* out, uint32_t capacity, uint32_t* count);
}  // namespace kop
