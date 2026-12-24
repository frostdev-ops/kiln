// SPDX-License-Identifier: MIT
// gate: binder visuals (client body-slot Jaw01..Jaw16 mask extension on SelectEquipmentModel and GetSlotBlendShapeMask)
// gate: raw-function hooks visuals/SelectEquipmentModel and visuals/GetSlotBlendShapeMask via kiln.hooks raw_detour (no gameFunctions registry ids assigned)
// Enables Jaw01..Jaw16 head-shape morph targets and look.variants on BodyPartSlot.EyeBrow and all other humanoid body
// slots (0..body_last, excluding Beard which already has them in vanilla). Both world rendering (body/EquipmentWorker)
// and in-game previews (preview/AppearancePrefix, preview/Update) go through these two functions. Both hooks stay
// uninstalled until at least one entity has an active custom hair or body-part item override in kiln.visuals, and are
// revoked when none remain. Even while armed, vanilla items never declare Jaw variants in visualModels so
// SelectEquipmentModel's hook leaves every vanilla item untouched.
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
constexpr uint32_t kFaultSelect = 1;
constexpr uint32_t kFaultMask = 2;

const KilnApi* g_api = nullptr;
KilnOwner g_owner = 0;
const KilnCapsApi* g_caps = nullptr;

// Written once in body_masks_ready() before hooks can ever be armed; read lock-free by worker threads after g_active acquire.
BodyMaskLayout g_layout;
// Continuation pointers written once by the first raw_detour before the link enters the chain; revived links keep the same
// continuation stub, so subsequent re-arms never mutate these pointers while a worker thread may still be in flight.
void* g_select_orig = nullptr;
void* g_mask_orig = nullptr;

std::atomic<bool> g_active{false};
std::atomic<uint32_t> g_fault_code{0};

// Heap-allocated so static destruction at DLL unload never races hooked game worker threads.
struct MaskState {
    std::mutex mu;
    bool can_arm = false;
    bool armed = false;
    bool said_armed = false;
    bool reported_fault = false;
    uintptr_t sel_addr = 0;
    uintptr_t mask_addr = 0;
    const KilnHooksApi* hooks = nullptr;
    KilnHandle sel_handle = 0;
    KilnHandle mask_handle = 0;
    KilnHandle pre_sub = 0;
};
MaskState& g_state = *new MaskState();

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

// Called inside guarded_select_post's __try frame: direct memcpy on Win64 avoids nested noinline SEH frames per entry
// and lets a real access violation reach __except to trip record_fault(). Host tests delegate to kvis::seh::copy_in
// so fault injection works without SIGSEGV.
bool guarded_copy_in(uintptr_t addr, void* dst, size_t n, void*) {
    if (addr < kMinUserAddr || !dst) return false;
#ifdef _WIN32
    std::memcpy(dst, reinterpret_cast<const void*>(addr), n);
    return true;
#else
    return kvis::seh::copy_in(addr, dst, n);
#endif
}

// Worker-thread fault path: lock-free, no logging and no kiln.caps report on the game's equipment worker thread.
void record_fault(uint32_t code) noexcept {
    uint32_t expected = 0;
    g_fault_code.compare_exchange_strong(expected, code, std::memory_order_acq_rel, std::memory_order_relaxed);
    g_active.store(false, std::memory_order_release);
}

int guarded_select_post(void* out, const void* item, uint32_t blend_mask, uint8_t visual_slot) noexcept {
    __try {
        auto* bytes = static_cast<uint8_t*>(out);
        if (bytes[g_layout.result_ok_off] == 0) return 0;
        const ReadOps ops{&guarded_copy_in, nullptr};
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
    void* (*orig)(void*, const void*, uint32_t, uint8_t) = nullptr; std::memcpy(&orig, &g_select_orig, sizeof orig);
    void* ret = orig(out, item, blend_mask, visual_slot);
    if (!g_active.load(std::memory_order_acquire)) return ret;
    if (!is_expanded_body_slot(g_layout, visual_slot) || (blend_mask & g_layout.jaw_mask) == 0) return ret;
    if (reinterpret_cast<uintptr_t>(out) < kMinUserAddr || reinterpret_cast<uintptr_t>(item) < kMinUserAddr) return ret;
    if (guarded_select_post(out, item, blend_mask, visual_slot) < 0) record_fault(kFaultSelect);
    return ret;
}

uint32_t* hk_get_slot_blend_shape_mask(uint32_t* out, uint8_t visual_slot, uint32_t item_hide_mask) {
    uint32_t* (*orig)(uint32_t*, uint8_t, uint32_t) = nullptr; std::memcpy(&orig, &g_mask_orig, sizeof orig);
    uint32_t* ret = orig(out, visual_slot, item_hide_mask);
    if (!g_active.load(std::memory_order_acquire)) return ret;
    if (!is_expanded_body_slot(g_layout, visual_slot) || reinterpret_cast<uintptr_t>(out) < kMinUserAddr) return ret;
    if (guarded_mask_post(out, visual_slot) < 0) record_fault(kFaultMask);
    return ret;
}

void revoke_hooks_locked() {
    g_active.store(false, std::memory_order_release);
    if (g_state.hooks && g_state.hooks->revoke) {
        if (g_state.sel_handle) g_state.hooks->revoke(g_state.sel_handle);
        if (g_state.mask_handle) g_state.hooks->revoke(g_state.mask_handle);
    }
    g_state.sel_handle = 0;
    g_state.mask_handle = 0;
    g_state.armed = false;
}

// Control-thread fault drain: revokes both hooks and reports the fault once, unlocked.
void drain_fault() {
    const uint32_t code = g_fault_code.load(std::memory_order_acquire);
    if (code == 0) return;
    bool notify = false;
    {
        std::lock_guard lk(g_state.mu);
        if (!g_state.reported_fault) {
            g_state.reported_fault = true;
            g_state.can_arm = false;
            revoke_hooks_locked();
            notify = true;
        }
    }
    if (!notify) return;
    const char* what =
        code == kFaultSelect ? "SelectEquipmentModel hook faulted" : "GetSlotBlendShapeMask hook faulted";
    logf(KILN_LOG_WARN, "visuals: %s; body-slot Jaw01..Jaw16 masks fall back to vanilla", what);
    report(KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_FAULTED, what);
}

void KILN_CALL on_client_pre(const KilnTickInfo*, void*) {
    if (g_fault_code.load(std::memory_order_relaxed) != 0) drain_fault();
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
    const KilnHooksApi* hooks = kiln::hooks_v2(g_api);
    if (!hooks || !hooks->revoke) {
        report(KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_SERVICE_MISSING, "kiln.hooks v2 is unavailable");
        return;
    }
    std::string why;
    BodyMaskLayout layout{};
    if (!resolve_layout(types, &layout, &why)) {
        report(KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_SYMBOL_MISSING, why);
        logf(KILN_LOG_WARN, "visuals: body-slot Jaw01..Jaw16 masks inactive: %s", why.c_str());
        return;
    }

    KilnHandle pre_sub = 0;
    if (g_api->subscribe_world_tick) {
        (void)g_api->subscribe_world_tick(g_owner, KILN_WORLD_CLIENT, KILN_TICK_PRE, &on_client_pre, nullptr, &pre_sub);
    }
    {
        std::lock_guard lk(g_state.mu);
        g_layout = layout;
        g_state.sel_addr = sel_addr;
        g_state.mask_addr = mask_addr;
        g_state.hooks = hooks;
        g_state.pre_sub = pre_sub;
        g_state.can_arm = true;
        g_state.armed = false;
        g_state.reported_fault = false;
        g_fault_code.store(0, std::memory_order_release);
        g_active.store(false, std::memory_order_release);
    }
    report(KILN_CAP_AVAILABLE, KILN_CAP_REASON_NONE,
           "ready on this build; hooks arm while a character wears a custom hair or body part");
    logf(KILN_LOG_INFO,
         "visuals: body-slot Jaw01..Jaw16 masks ready (SelectEquipmentModel 0x%llx, GetSlotBlendShapeMask 0x%llx; lazy)",
         static_cast<unsigned long long>(sel_addr), static_cast<unsigned long long>(mask_addr));
}

void body_masks_sync(bool want) {
    drain_fault();
    std::string fail_err;
    bool log_armed = false;
    uintptr_t sel_addr = 0, mask_addr = 0;
    {
        std::lock_guard lk(g_state.mu);
        const bool target = want && g_state.can_arm && g_fault_code.load(std::memory_order_acquire) == 0;
        if (target == g_state.armed) return;
        if (!target) {
            revoke_hooks_locked();
            return;
        }
        sel_addr = g_state.sel_addr;
        mask_addr = g_state.mask_addr;
        const KilnHooksApi* hooks = g_state.hooks;
        KilnHookOrder sel_ord{};
        sel_ord.size = sizeof sel_ord;
        sel_ord.label = ks("visuals/SelectEquipmentModel");
        void* sel_tmp = nullptr;
        void** sel_orig_out = g_select_orig ? &sel_tmp : &g_select_orig;
        const KilnResult rc1 = hooks->raw_detour(
            g_owner, sel_addr, &sel_ord, reinterpret_cast<void*>(&hk_select_equipment_model), sel_orig_out,
            &g_state.sel_handle);
        if (rc1 != KILN_OK) {
            g_state.sel_handle = 0;
            g_state.can_arm = false;
            fail_err = "SelectEquipmentModel hook failed (rc=" + std::to_string(static_cast<int>(rc1)) + ")";
        } else {
            KilnHookOrder mask_ord{};
            mask_ord.size = sizeof mask_ord;
            mask_ord.label = ks("visuals/GetSlotBlendShapeMask");
            void* mask_tmp = nullptr;
            void** mask_orig_out = g_mask_orig ? &mask_tmp : &g_mask_orig;
            const KilnResult rc2 = hooks->raw_detour(
                g_owner, mask_addr, &mask_ord, reinterpret_cast<void*>(&hk_get_slot_blend_shape_mask), mask_orig_out,
                &g_state.mask_handle);
            if (rc2 != KILN_OK) {
                g_state.mask_handle = 0;
                revoke_hooks_locked();
                g_state.can_arm = false;
                fail_err = "GetSlotBlendShapeMask hook failed (rc=" + std::to_string(static_cast<int>(rc2)) + ")";
            } else {
                g_active.store(true, std::memory_order_release);
                g_state.armed = true;
                if (!g_state.said_armed) {
                    g_state.said_armed = true;
                    log_armed = true;
                }
            }
        }
    }
    if (!fail_err.empty()) {
        report(KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_FAULTED, fail_err);
        logf(KILN_LOG_WARN, "visuals: %s; body-slot Jaw masks inactive", fail_err.c_str());
    } else if (log_armed) {
        logf(KILN_LOG_INFO,
             "visuals: body-slot Jaw01..Jaw16 masks armed (SelectEquipmentModel 0x%llx, GetSlotBlendShapeMask 0x%llx)",
             static_cast<unsigned long long>(sel_addr), static_cast<unsigned long long>(mask_addr));
    }
}

void body_masks_unload() {
    g_active.store(false, std::memory_order_release);
    KilnHandle pre_sub = 0;
    {
        std::lock_guard lk(g_state.mu);
        g_state.can_arm = false;
        revoke_hooks_locked();
        pre_sub = g_state.pre_sub;
        g_state.pre_sub = 0;
    }
    if (pre_sub && g_api && g_api->unsubscribe) (void)g_api->unsubscribe(pre_sub);
    drain_fault();
}

}  // namespace kbm
