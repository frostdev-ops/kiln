// SPDX-License-Identifier: MIT
// gate: binder visuals (body-slot head-shape mask logic, the game-free part host-tested in tests/body_masks_test.cpp)
// Enables Jaw01..Jaw16 blend-shape morphs and visualModels variants on BodyPartSlot.EyeBrow and all other humanoid body
// slots (0..body_last, excluding Beard which already has them in vanilla) without ever changing how vanilla items resolve.
#pragma once

#include <cstddef>
#include <cstdint>
#include <cstring>

namespace kbm {

// kiln-game-value: not a game value: defensive upper bound on one item's visualModels entries scanned by Kiln
inline constexpr uint32_t kMaxVisualModels = 512;
// kiln-game-value: not a game value: 16-byte UUID size
inline constexpr size_t kGuidBytes = 16;
// kiln-game-value: not a game value: Win64 null-guard page floor
inline constexpr uintptr_t kMinUserAddr = 0x10000;

// All offsets, strides, slot indices and bitmasks resolved from sigdb + kiln.types at on_ready.
struct BodyMaskLayout {
    uint32_t body_last = 0;          // body/slot.body_last (BodyPart_Feet)
    uint32_t hair_slot = 0;          // body/slot.hair (BodyPart_Hair)
    uint32_t beard_slot = 0;         // body/slot.beard (BodyPart_Beard)
    uint32_t visual_models_off = 0;  // ItemInfo.equipment.visualModels BlobArray { i32 rel; u32 count; }
    uint32_t vm_stride = 0;          // sizeof(keen::EquipmentModel)
    uint32_t vm_mask_off = 0;        // offset of mask within EquipmentModel
    uint32_t vm_model_off = 0;       // offset of 16-byte model GUID within EquipmentModel
    uint32_t result_ok_off = 0;      // offset of ok byte in SelectEquipmentModel's out struct
    uint32_t female_bit = 0;         // keen::BlendShapeFlags::Female bit
    uint32_t hat_bit = 0;            // keen::BlendShapeFlags::Hat bit
    uint32_t hood_bit = 0;           // keen::BlendShapeFlags::Hood bit
    uint32_t jaw_mask = 0;           // OR of keen::BlendShapeFlags::Jaw01..Jaw16 bits

    bool valid() const noexcept {
        return vm_stride >= vm_model_off + kGuidBytes && vm_stride >= vm_mask_off + sizeof(uint32_t) &&
               result_ok_off >= kGuidBytes && female_bit != 0 && hat_bit != 0 && hood_bit != 0 && jaw_mask != 0 &&
               (jaw_mask & (female_bit | hat_bit | hood_bit)) == 0 && hair_slot <= body_last &&
               beard_slot <= body_last && hair_slot != beard_slot;
    }
};

struct ReadOps {
    bool (*copy_in)(uintptr_t addr, void* dst, size_t n, void* user) = nullptr;
    void* user = nullptr;
};

// Body slots 0..body_last except Beard (which vanilla already masks with Female|Jaw01..Jaw16).
inline bool is_expanded_body_slot(const BodyMaskLayout& l, uint8_t visual_slot) noexcept {
    return visual_slot <= l.body_last && visual_slot != l.beard_slot;
}

// Slot blend-shape mask after GetSlotBlendShapeMask: OR in Jaw01..Jaw16 for expanded body slots so morph targets work.
inline uint32_t expand_slot_blend_mask(const BodyMaskLayout& l, uint8_t visual_slot, uint32_t original_mask) noexcept {
    return is_expanded_body_slot(l, visual_slot) ? (original_mask | l.jaw_mask) : original_mask;
}

// Base (non-Jaw) flags that SelectEquipmentModel checks for an expanded body slot.
inline uint32_t base_slot_mask(const BodyMaskLayout& l, uint8_t visual_slot) noexcept {
    return visual_slot == l.hair_slot ? (l.female_bit | l.hat_bit | l.hood_bit) : l.female_bit;
}

// Post-step for SelectEquipmentModel: when an expanded body slot has a Jaw bit raised in blend_mask AND the item's own
// visualModels contains at least one entry referencing any Jaw bit, re-select using (base_slot_mask | jaw_mask) & blend_mask.
// Returns true and writes the matched 16-byte GUID into out_model when an entry matched; returns false (leaving the game's
// original choice untouched) for every vanilla item, every mod item without Jaw variants, and when no entry matches want.
inline bool select_jaw_variant(const BodyMaskLayout& l, const ReadOps& ops, uintptr_t item, uint32_t blend_mask,
                               uint8_t visual_slot, uint8_t out_model[kGuidBytes]) {
    if (!ops.copy_in || !item || !is_expanded_body_slot(l, visual_slot)) return false;
    if ((blend_mask & l.jaw_mask) == 0) return false;

    struct BlobHeader {
        int32_t rel;
        uint32_t count;
    } hdr{};
    const uintptr_t hdr_addr = item + l.visual_models_off;
    if (!ops.copy_in(hdr_addr, &hdr, sizeof hdr, ops.user)) return false;
    if (hdr.count == 0 || hdr.rel == 0 || hdr.count > kMaxVisualModels) return false;

    const int64_t base_signed = static_cast<int64_t>(hdr_addr) + static_cast<int64_t>(hdr.rel);
    if (base_signed < static_cast<int64_t>(kMinUserAddr)) return false;
    const uintptr_t base = static_cast<uintptr_t>(base_signed);
    const uintptr_t array_bytes = static_cast<uintptr_t>(hdr.count) * static_cast<uintptr_t>(l.vm_stride);
    if (base > UINTPTR_MAX - array_bytes) return false;

    // First check whether this item declares ANY Jaw variant at all. Vanilla items never do (except Beard, skipped above),
    // so they exit here untouched and can never miss their {Female} or {Hat}/{Hood} models.
    const uint32_t want = (base_slot_mask(l, visual_slot) | l.jaw_mask) & blend_mask;
    bool has_jaw_entry = false;
    bool found_want = false;
    uint8_t matched[kGuidBytes]{};

    for (uint32_t i = 0; i < hdr.count; ++i) {
        const uintptr_t entry = base + static_cast<uintptr_t>(i) * l.vm_stride;
        uint32_t mask = 0;
        if (!ops.copy_in(entry + l.vm_mask_off, &mask, sizeof mask, ops.user)) return false;
        if ((mask & l.jaw_mask) != 0) has_jaw_entry = true;
        if (!found_want && mask == want) {
            if (!ops.copy_in(entry + l.vm_model_off, matched, kGuidBytes, ops.user)) return false;
            found_want = true;
        }
    }

    if (!has_jaw_entry || !found_want) return false;
    std::memcpy(out_model, matched, kGuidBytes);
    return true;
}

}  // namespace kbm
