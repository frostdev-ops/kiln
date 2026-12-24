// SPDX-License-Identifier: MIT
// gate: binder visuals (client body-slot Jaw01..Jaw16 mask extension on SelectEquipmentModel and GetSlotBlendShapeMask)
// gate: raw-function hooks visuals/SelectEquipmentModel and visuals/GetSlotBlendShapeMask via kiln::RawHook (no gameFunctions registry ids assigned)
// Enables Jaw01..Jaw16 head-shape morph targets and look.variants on BodyPartSlot.EyeBrow and all other humanoid body
// slots (0..body_last, excluding Beard which already has them in vanilla). Both world rendering (body/EquipmentWorker)
// and in-game previews (preview/AppearancePrefix, preview/Update) go through these two functions. Vanilla items never
// declare Jaw variants in visualModels, so SelectEquipmentModel's hook leaves every vanilla item untouched.
#include <windows.h>

#include <atomic>
#include <cstdarg>
#include <cstdint>
#include <cstdio>
#include <cstring>
#include <mutex>
#include <string>

#include "body_masks.h"
#include "body_masks_core.h"
#include "kiln_api.h"
#include "kiln_game_enum.hpp"
#include "kiln_hook.hpp"
#include "seh.h"
#include "services/kiln_caps.h"
#include "services/kiln_types.h"

namespace kbm {
namespace {

constexpr char kRow[] = "visuals.body_masks";
// kiln-game-value: not a game value: Win64 null-guard page floor
constexpr uintptr_t kMinUserAddr = 0x10000;

const KilnApi* g_api = nullptr;
KilnOwner g_owner = 0;
const KilnCapsApi* g_caps = nullptr;

BodyMaskLayout g_layout;
std::atomic<bool> g_ready{false};
std::atomic<bool> g_faulted{false};
std::mutex g_mu;
kiln::RawHook g_select_hook;
kiln::RawHook g_mask_hook;

KilnStr ks(const char* s) { return KilnStr{s, s ? std::strlen(s) : 0}; }

void logf(int level, const char* fmt, ...) {
    if (!g_api || !g_api->log) return;
    char buf[384];
    va_list ap;
    va_start(ap, fmt);
    const int n = std::vsnprintf(buf, sizeof buf, fmt, ap);
    va_end(ap);
    if (n > 0) g_api->log(g_owner, level, KilnStr{buf, static_cast<size_t>(n) < sizeof buf ? static_cast<size_t>(n) : sizeof buf - 1});
}

void report(uint32_t state, uint32_t reason, const std::string& text) {
    if (g_caps && g_caps->report) g_caps->report(g_owner, ks(kRow), state, reason, KilnStr{text.data(), text.size()});
}

bool feat(const char* name) { return g_api && g_api->feature && g_api->feature(ks(name)); }

bool cst(const char* name, uint32_t* out) {
    int64_t v = -1;
    if (!g_api || !g_api->constant || g_api->constant(ks(name), &v) != KILN_OK || v < 0) return false;
    *out = static_cast<uint32_t>(v);
    return true;
}

bool find_field(const KilnTypesApi* types, const KilnType* type, const char* name, uint32_t* out_off,
                const KilnType** out_type) {
    if (!types || !types->type_info || !types->type_field || !type || !name) return false;
    const size_t len = std::strlen(name);
    const KilnType* cur = type;
    for (int depth = 0; cur && depth < 16; ++depth) {
        KilnTypeInfo info{};
        info.size = sizeof info;
        if (types->type_info(cur, &info) != KILN_OK) return false;
        if (info.kind == KILN_TYPE_TYPEDEF) {
            cur = info.inner;
            continue;
        }
        for (uint32_t i = 0; i < info.field_count; ++i) {
            KilnTypeField f{};
            if (types->type_field(cur, i, &f) != KILN_OK) continue;
            if (f.name.len == len && f.name.ptr && std::memcmp(f.name.ptr, name, len) == 0) {
                if (out_off) *out_off = static_cast<uint32_t>(f.offset);
                if (out_type) *out_type = f.type;
                return true;
            }
        }
        cur = info.inner;
    }
    return false;
}

bool resolve_layout(const KilnTypesApi* types, BodyMaskLayout* out, std::string* why) {
    if (!types || !types->type_by_name) {
        *why = "kiln.types is unavailable";
        return false;
    }
    uint32_t body_last = 0, hair_slot = 0, beard_slot = 0;
    uint32_t sig_slot = 0, sig_hide = 0, sig_vm = 0, sig_vm_cnt = 0;
    uint32_t sig_stride = 0, sig_model_off = 0, sig_ok_off = 0;
    if (!cst("body/slot.body_last", &body_last) || !cst("body/slot.hair", &hair_slot) ||
        !cst("body/slot.beard", &beard_slot) || !cst("body_masks/item.slot", &sig_slot) ||
        !cst("body_masks/item.hide_mask", &sig_hide) || !cst("body_masks/item.visual_models", &sig_vm) ||
        !cst("body_masks/item.visual_models_count", &sig_vm_cnt) || !cst("body_masks/vm.stride", &sig_stride) ||
        !cst("body_masks/vm.model_off", &sig_model_off) || !cst("body_masks/result.ok_off", &sig_ok_off)) {
        *why = "sigdb constants for visuals.body_masks are incomplete";
        return false;
    }
    if (sig_vm_cnt != sig_vm + sizeof(int32_t)) {
        *why = "sigdb visualModels count offset mismatch";
        return false;
    }

    // Cross-check slot indices against keen::VisualEquippedItems.
    const int64_t v_hair = kiln::game_enum::value(types, "keen::VisualEquippedItems", "BodyPart_Hair");
    const int64_t v_beard = kiln::game_enum::value(types, "keen::VisualEquippedItems", "BodyPart_Beard");
    const int64_t v_feet = kiln::game_enum::value(types, "keen::VisualEquippedItems", "BodyPart_Feet");
    const int64_t v_brow = kiln::game_enum::value(types, "keen::VisualEquippedItems", "BodyPart_EyeBrow");
    if (v_hair != static_cast<int64_t>(hair_slot) || v_beard != static_cast<int64_t>(beard_slot) ||
        v_feet != static_cast<int64_t>(body_last) || v_brow < 0 || v_brow > static_cast<int64_t>(body_last)) {
        *why = "keen::VisualEquippedItems body slot indices disagree with sigdb";
        return false;
    }

    // Cross-check ItemInfo.equipment offsets against kiln.types.
    const KilnType* item_type = types->type_by_name(ks("keen::ItemInfo"));
    uint32_t eq_base = 0, off_slot = 0, off_hide = 0, off_vm = 0;
    const KilnType* eq_type = nullptr;
    if (!item_type || !find_field(types, item_type, "equipment", &eq_base, &eq_type) || !eq_type ||
        !find_field(types, eq_type, "slot", &off_slot, nullptr) ||
        !find_field(types, eq_type, "hideMask", &off_hide, nullptr) ||
        !find_field(types, eq_type, "visualModels", &off_vm, nullptr)) {
        *why = "keen::ItemInfo.equipment.{slot,hideMask,visualModels} missing from kiln.types";
        return false;
    }
    if (eq_base + off_slot != sig_slot || eq_base + off_hide != sig_hide || eq_base + off_vm != sig_vm) {
        *why = "keen::ItemInfo.equipment offsets disagree with sigdb";
        return false;
    }

    // Resolve BlendShapeFlags bits from kiln.types.
    const uint64_t b_female = kiln::game_enum::bit(types, "keen::BlendShapeFlags", "Female");
    const uint64_t b_hat = kiln::game_enum::bit(types, "keen::BlendShapeFlags", "Hat");
    const uint64_t b_hood = kiln::game_enum::bit(types, "keen::BlendShapeFlags", "Hood");
    static constexpr const char* kJawNames[] = {
        "Jaw01", "Jaw02", "Jaw03", "Jaw04", "Jaw05", "Jaw06", "Jaw07", "Jaw08",
        "Jaw09", "Jaw10", "Jaw11", "Jaw12", "Jaw13", "Jaw14", "Jaw15", "Jaw16",
    };
    uint64_t jaw_mask = 0;
    for (const char* jn : kJawNames) {
        const uint64_t b = kiln::game_enum::bit(types, "keen::BlendShapeFlags", jn);
        if (b == 0) {
            *why = std::string("keen::BlendShapeFlags::") + jn + " missing from kiln.types";
            return false;
        }
        jaw_mask |= b;
    }
    if (!b_female || !b_hat || !b_hood) {
        *why = "keen::BlendShapeFlags Female/Hat/Hood missing from kiln.types";
        return false;
    }

    BodyMaskLayout l{};
    l.body_last = body_last;
    l.hair_slot = hair_slot;
    l.beard_slot = beard_slot;
    l.visual_models_off = sig_vm;
    l.vm_stride = sig_stride;
    l.vm_mask_off = 0;
    l.vm_model_off = sig_model_off;
    l.result_ok_off = sig_ok_off;
    l.female_bit = static_cast<uint32_t>(b_female);
    l.hat_bit = static_cast<uint32_t>(b_hat);
    l.hood_bit = static_cast<uint32_t>(b_hood);
    l.jaw_mask = static_cast<uint32_t>(jaw_mask);
    if (!l.valid()) {
        *why = "resolved body-mask layout failed sanity check";
        return false;
    }
    *out = l;
    return true;
}

bool live_copy_in(uintptr_t addr, void* dst, size_t n, void*) {
    if (addr < kMinUserAddr || !dst) return false;
    return kvis::seh::copy_in(addr, dst, n);
}

void on_fault(const char* what) {
    if (g_faulted.exchange(true, std::memory_order_acq_rel)) return;
    g_ready.store(false, std::memory_order_release);
    logf(KILN_LOG_WARN, "visuals: %s; body-slot Jaw01..Jaw16 masks fall back to vanilla", what);
    report(KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_FAULTED, what);
}

int guarded_select_post(void* out, const void* item, uint32_t blend_mask, uint8_t visual_slot) noexcept {
    __try {
        auto* bytes = static_cast<uint8_t*>(out);
        if (bytes[g_layout.result_ok_off] == 0) return 0;
        const ReadOps ops{&live_copy_in, nullptr};
        uint8_t model[kGuidBytes]{};
        if (select_jaw_variant(g_layout, ops, reinterpret_cast<uintptr_t>(item), blend_mask, visual_slot, model)) {
            std::memcpy(bytes, model, kGuidBytes);
        }
        return 0;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return -1;
    }
}

int guarded_mask_post(uint32_t* out, uint8_t visual_slot) noexcept {
    __try {
        *out = expand_slot_blend_mask(g_layout, visual_slot, *out);
        return 0;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return -1;
    }
}

void* hk_select_equipment_model(void* out, const void* item, uint32_t blend_mask, uint8_t visual_slot) {
    void* ret = g_select_hook.call<void*>(out, item, blend_mask, visual_slot);
    if (!g_ready.load(std::memory_order_acquire) || g_faulted.load(std::memory_order_relaxed)) return ret;
    if (reinterpret_cast<uintptr_t>(out) < kMinUserAddr || reinterpret_cast<uintptr_t>(item) < kMinUserAddr) return ret;
    if (guarded_select_post(out, item, blend_mask, visual_slot) < 0) on_fault("SelectEquipmentModel hook faulted");
    return ret;
}

uint32_t* hk_get_slot_blend_shape_mask(uint32_t* out, uint8_t visual_slot, uint32_t item_hide_mask) {
    uint32_t* ret = g_mask_hook.call<uint32_t*>(out, visual_slot, item_hide_mask);
    if (!g_ready.load(std::memory_order_acquire) || g_faulted.load(std::memory_order_relaxed)) return ret;
    if (reinterpret_cast<uintptr_t>(out) < kMinUserAddr) return ret;
    if (guarded_mask_post(out, visual_slot) < 0) on_fault("GetSlotBlendShapeMask hook faulted");
    return ret;
}

}  // namespace

void body_masks_init(const KilnApi* api, KilnOwner owner) {
    g_api = api;
    g_owner = owner;
}

void body_masks_ready(const KilnCapsApi* caps, const KilnTypesApi* types) {
    g_caps = caps;
    if (g_api->size >= offsetof(KilnApi, side) + sizeof g_api->side && g_api->side && g_api->side() == KILN_SIDE_SERVER) {
        report(KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_WRONG_SIDE, "client drawing only");
        return;
    }
    if (g_caps && kiln_caps_held(g_caps, ks(kRow))) {
        report(KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_POLICY, "held by the client gate");
        return;
    }
    if (!feat("visuals.body_masks")) {
        report(KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_SYMBOL_MISSING,
               "sigdb feature visuals.body_masks is off on this build");
        return;
    }
    uintptr_t sel_addr = 0, mask_addr = 0;
    if (!g_api->symbol || g_api->symbol(ks("visuals/SelectEquipmentModel"), &sel_addr) != KILN_OK || !sel_addr ||
        g_api->symbol(ks("visuals/GetSlotBlendShapeMask"), &mask_addr) != KILN_OK || !mask_addr) {
        report(KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_SYMBOL_MISSING,
               "visuals/SelectEquipmentModel or visuals/GetSlotBlendShapeMask unresolved");
        return;
    }
    std::string why;
    BodyMaskLayout layout{};
    if (!resolve_layout(types, &layout, &why)) {
        report(KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_SYMBOL_MISSING, why);
        logf(KILN_LOG_WARN, "visuals: body-slot Jaw01..Jaw16 masks inactive: %s", why.c_str());
        return;
    }

    std::lock_guard lk(g_mu);
    g_layout = layout;
    if (!g_select_hook.install(g_api, g_owner, sel_addr, reinterpret_cast<void*>(&hk_select_equipment_model),
                               "visuals/SelectEquipmentModel")) {
        const std::string err = g_select_hook.error() ? g_select_hook.error() : "SelectEquipmentModel hook failed";
        report(KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_FAULTED, err);
        logf(KILN_LOG_WARN, "visuals: SelectEquipmentModel hook failed (%s); body-slot Jaw masks inactive", err.c_str());
        return;
    }
    if (!g_mask_hook.install(g_api, g_owner, mask_addr, reinterpret_cast<void*>(&hk_get_slot_blend_shape_mask),
                             "visuals/GetSlotBlendShapeMask")) {
        const std::string err = g_mask_hook.error() ? g_mask_hook.error() : "GetSlotBlendShapeMask hook failed";
        g_select_hook.revoke();
        report(KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_FAULTED, err);
        logf(KILN_LOG_WARN, "visuals: GetSlotBlendShapeMask hook failed (%s); body-slot Jaw masks inactive", err.c_str());
        return;
    }
    g_faulted.store(false, std::memory_order_release);
    g_ready.store(true, std::memory_order_release);
    report(KILN_CAP_AVAILABLE, KILN_CAP_REASON_NONE, "");
    logf(KILN_LOG_INFO,
         "visuals: body-slot Jaw01..Jaw16 masks active (SelectEquipmentModel 0x%llx, GetSlotBlendShapeMask 0x%llx)",
         static_cast<unsigned long long>(sel_addr), static_cast<unsigned long long>(mask_addr));
}

void body_masks_unload() {
    g_ready.store(false, std::memory_order_release);
    std::lock_guard lk(g_mu);
    g_select_hook.revoke();
    g_mask_hook.revoke();
}

}  // namespace kbm
