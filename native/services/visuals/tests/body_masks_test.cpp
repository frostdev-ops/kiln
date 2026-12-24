// SPDX-License-Identifier: MIT
// Host unit tests for kiln.visuals body-slot head-shape masks (body_masks_core.h).
#include <cassert>
#include <cstdint>
#include <cstdio>
#include <cstring>
#include <vector>

#include "body_masks_core.h"

namespace {

constexpr uint32_t kFemale = 1u << 0;
constexpr uint32_t kHat = 1u << 1;
constexpr uint32_t kHood = 1u << 2;
constexpr uint32_t kJaw01 = 1u << 3;
constexpr uint32_t kJaw03 = 1u << 5;
constexpr uint32_t kJaw16 = 1u << 18;
constexpr uint32_t kJaws = 0x7fff8u;
constexpr uint32_t kShield = 1u << 20;

kbm::BodyMaskLayout test_layout() {
    kbm::BodyMaskLayout l{};
    l.body_last = 14;
    l.hair_slot = 1;
    l.beard_slot = 3;
    l.visual_models_off = 0x20;
    l.vm_stride = 20;
    l.vm_mask_off = 0;
    l.vm_model_off = 4;
    l.result_ok_off = 16;
    l.female_bit = kFemale;
    l.hat_bit = kHat;
    l.hood_bit = kHood;
    l.jaw_mask = kJaws;
    assert(l.valid());
    return l;
}

struct FakeVm {
    uint32_t mask;
    uint8_t guid[16];
};

// Packed fake ItemInfo buffer: BlobArray header at +0x20 pointing to entries right after at +0x28.
std::vector<uint8_t> make_item(const std::vector<FakeVm>& vms) {
    std::vector<uint8_t> buf(0x28 + vms.size() * 20, 0);
    const int32_t rel = vms.empty() ? 0 : 8;
    const uint32_t count = static_cast<uint32_t>(vms.size());
    std::memcpy(buf.data() + 0x20, &rel, 4);
    std::memcpy(buf.data() + 0x24, &count, 4);
    for (size_t i = 0; i < vms.size(); ++i) {
        uint8_t* p = buf.data() + 0x28 + i * 20;
        std::memcpy(p, &vms[i].mask, 4);
        std::memcpy(p + 4, vms[i].guid, 16);
    }
    return buf;
}

bool mem_copy_in(uintptr_t addr, void* dst, size_t n, void*) {
    std::memcpy(dst, reinterpret_cast<const void*>(addr), n);
    return true;
}

kbm::ReadOps live_ops() { return kbm::ReadOps{&mem_copy_in, nullptr}; }

uint8_t guid_byte(uint8_t tag) { return tag; }
FakeVm vm(uint32_t mask, uint8_t tag) {
    FakeVm f{};
    f.mask = mask;
    for (int i = 0; i < 16; ++i) f.guid[i] = static_cast<uint8_t>(tag + i);
    return f;
}

void test_slot_classification_and_morph_mask() {
    const auto l = test_layout();
    // All body slots 0..14 except Beard (3) are expanded; Beard already has Jaw01..16; armour slots 15..23 stay untouched.
    for (uint8_t slot = 0; slot <= 23; ++slot) {
        const bool want_expand = (slot <= 14 && slot != 3);
        assert(kbm::is_expanded_body_slot(l, slot) == want_expand);
        const uint32_t base = (slot == 1) ? 0x7u : (slot == 3) ? 0x7fff9u : 0x1u;
        const uint32_t got = kbm::expand_slot_blend_mask(l, slot, base);
        if (want_expand) {
            assert(got == (base | kJaws));
        } else {
            assert(got == base);
        }
    }
    // Armour UpperBody (16) and LowerBody (18) must keep exact vanilla masks (never risk > 4 blend shapes).
    assert(kbm::expand_slot_blend_mask(l, 16, 0x700001u) == 0x700001u);
    assert(kbm::expand_slot_blend_mask(l, 18, 0x3880001u) == 0x3880001u);
}

void test_vanilla_items_never_miss_their_model() {
    const auto l = test_layout();
    // Vanilla chest/head/eyebrow item with only a {Female} variant: Jaw03 raised in blend_mask must NOT override.
    auto vanilla_body = make_item({vm(kFemale, 0xA0)});
    uint8_t out[16]{};
    std::memset(out, 0x55, sizeof out);
    assert(!kbm::select_jaw_variant(l, live_ops(), reinterpret_cast<uintptr_t>(vanilla_body.data()),
                                    kFemale | kJaw03, /*EyeBrow*/ 2, out));
    assert(out[0] == 0x55);
    assert(!kbm::select_jaw_variant(l, live_ops(), reinterpret_cast<uintptr_t>(vanilla_body.data()),
                                    kFemale | kJaw03, /*Chest*/ 6, out));
    assert(out[0] == 0x55);

    // Vanilla hair item with {Hat}, {Hood}, {Female, Hood} (no Jaw variants): untouched.
    auto vanilla_hair = make_item({vm(kHat, 0xB0), vm(kHood, 0xB1), vm(kFemale | kHood, 0xB2)});
    assert(!kbm::select_jaw_variant(l, live_ops(), reinterpret_cast<uintptr_t>(vanilla_hair.data()),
                                    kFemale | kHood | kJaw03, /*Hair*/ 1, out));
    assert(out[0] == 0x55);
}

void test_mod_eyebrow_and_body_jaw_variants() {
    const auto l = test_layout();
    // Mod EyeBrow item with Female + Jaw03 variants (compiled like BodyPartBlocks.cs).
    auto brow = make_item({
        vm(kFemale, 0x10),
        vm(kJaw03, 0x20),
        vm(kFemale | kJaw03, 0x30),
        vm(kFemale | kJaw01, 0x10),  // Female fallback when Jaw01 has no dedicated file
    });
    uint8_t out[16]{};

    // Male + Jaw03 -> 0x20
    assert(kbm::select_jaw_variant(l, live_ops(), reinterpret_cast<uintptr_t>(brow.data()),
                                   kJaw03, /*EyeBrow*/ 2, out));
    assert(out[0] == guid_byte(0x20));

    // Female + Jaw03 -> 0x30
    assert(kbm::select_jaw_variant(l, live_ops(), reinterpret_cast<uintptr_t>(brow.data()),
                                   kFemale | kJaw03, /*EyeBrow*/ 2, out));
    assert(out[0] == guid_byte(0x30));

    // Female + Jaw01 -> 0x10 (Female fallback entry)
    assert(kbm::select_jaw_variant(l, live_ops(), reinterpret_cast<uintptr_t>(brow.data()),
                                   kFemale | kJaw01, /*EyeBrow*/ 2, out));
    assert(out[0] == guid_byte(0x10));

    // Extra unrelated flags (Hood, Shield) on EyeBrow are masked out: still matches Female | Jaw03.
    assert(kbm::select_jaw_variant(l, live_ops(), reinterpret_cast<uintptr_t>(brow.data()),
                                   kFemale | kHood | kShield | kJaw03, /*EyeBrow*/ 2, out));
    assert(out[0] == guid_byte(0x30));

    // Male + Jaw16 (not in visualModels) -> returns false, leaving vanilla plain visualModel in out.
    std::memset(out, 0x77, sizeof out);
    assert(!kbm::select_jaw_variant(l, live_ops(), reinterpret_cast<uintptr_t>(brow.data()),
                                    kJaw16, /*EyeBrow*/ 2, out));
    assert(out[0] == 0x77);

    // Same works on Head (0) and Hands (11).
    assert(kbm::select_jaw_variant(l, live_ops(), reinterpret_cast<uintptr_t>(brow.data()),
                                   kFemale | kJaw03, /*Head*/ 0, out));
    assert(out[0] == guid_byte(0x30));
    assert(kbm::select_jaw_variant(l, live_ops(), reinterpret_cast<uintptr_t>(brow.data()),
                                   kJaw03, /*Hands*/ 11, out));
    assert(out[0] == guid_byte(0x20));

    // Beard (3) and Armour (15) are not intercepted.
    std::memset(out, 0x88, sizeof out);
    assert(!kbm::select_jaw_variant(l, live_ops(), reinterpret_cast<uintptr_t>(brow.data()),
                                    kJaw03, /*Beard*/ 3, out));
    assert(!kbm::select_jaw_variant(l, live_ops(), reinterpret_cast<uintptr_t>(brow.data()),
                                    kJaw03, /*Armour_Head*/ 15, out));
    assert(out[0] == 0x88);
}

void test_mod_hair_combines_hat_hood_and_jaw() {
    const auto l = test_layout();
    auto hair = make_item({
        vm(kHood | kJaw03, 0x40),
        vm(kFemale | kHood | kJaw03, 0x41),
        vm(kHat | kJaw16, 0x42),
    });
    uint8_t out[16]{};
    assert(kbm::select_jaw_variant(l, live_ops(), reinterpret_cast<uintptr_t>(hair.data()),
                                   kHood | kJaw03, /*Hair*/ 1, out));
    assert(out[0] == 0x40);
    assert(kbm::select_jaw_variant(l, live_ops(), reinterpret_cast<uintptr_t>(hair.data()),
                                   kFemale | kHood | kJaw03 | kShield, /*Hair*/ 1, out));
    assert(out[0] == 0x41);
    assert(kbm::select_jaw_variant(l, live_ops(), reinterpret_cast<uintptr_t>(hair.data()),
                                   kHat | kJaw16, /*Hair*/ 1, out));
    assert(out[0] == 0x42);
}

void test_no_jaw_bit_or_empty_list_or_null() {
    const auto l = test_layout();
    auto brow = make_item({vm(kJaw03, 0x20)});
    auto empty = make_item({});
    uint8_t out[16]{};
    assert(!kbm::select_jaw_variant(l, live_ops(), reinterpret_cast<uintptr_t>(brow.data()), kFemale, 2, out));
    assert(!kbm::select_jaw_variant(l, live_ops(), reinterpret_cast<uintptr_t>(empty.data()), kJaw03, 2, out));
    assert(!kbm::select_jaw_variant(l, live_ops(), 0, kJaw03, 2, out));

    // Intentional zero-GUID Jaw variant (hides part for a specific jaw shape) still matches and writes all zeros.
    FakeVm zero_vm{};
    zero_vm.mask = kJaw03;
    auto hide_jaw = make_item({zero_vm});
    std::memset(out, 0x99, sizeof out);
    assert(kbm::select_jaw_variant(l, live_ops(), reinterpret_cast<uintptr_t>(hide_jaw.data()), kJaw03, 2, out));
    for (uint8_t b : out) assert(b == 0);
}

void test_bad_blob_rel_and_bounds() {
    const auto l = test_layout();
    // Construct a header whose rel points into the low null-guard page (< 0x10000); copy_in must never be called on it.
    struct BadReader {
        uintptr_t hdr_addr;
        int32_t rel;
        uint32_t count;
        int entry_reads = 0;
        static bool read(uintptr_t addr, void* dst, size_t n, void* user) {
            auto* r = static_cast<BadReader*>(user);
            if (addr == r->hdr_addr && n == 8) {
                std::memcpy(dst, &r->rel, 4);
                std::memcpy(static_cast<uint8_t*>(dst) + 4, &r->count, 4);
                return true;
            }
            ++r->entry_reads;
            return false;
        }
    };
    const uintptr_t fake_item = 0x20000;
    BadReader r{fake_item + l.visual_models_off, -static_cast<int32_t>(0x18000), 1};
    const kbm::ReadOps ops{&BadReader::read, &r};
    uint8_t out[16]{};
    assert(!kbm::select_jaw_variant(l, ops, fake_item, kJaw03, 2, out));
    assert(r.entry_reads == 0);
}

}  // namespace

int main() {
    test_slot_classification_and_morph_mask();
    test_vanilla_items_never_miss_their_model();
    test_mod_eyebrow_and_body_jaw_variants();
    test_mod_hair_combines_hat_hood_and_jaw();
    test_no_jaw_bit_or_empty_list_or_null();
    test_bad_blob_rel_and_bounds();
    std::printf("body-masks: PASS\n");
    return 0;
}
