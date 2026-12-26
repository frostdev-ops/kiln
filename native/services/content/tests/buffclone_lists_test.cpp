// SPDX-License-Identifier: MIT
// kiln.content gamedata, host test: a buff clone's lists are its own. Over the real gamedata_clones.cpp, gamedata_walk.cpp,
// gamedata_packs.cpp and gamedata_bootstruct.cpp, with a made-up buff collection in one arena (so every self-relative offset
// reaches) and a world whose BuffRegistry reads it:
//  - a clone of a buff that has a config, a value set on the clone: the clone has it; the base buff, Kiln's copy of it (what the
//    game reads) and a second clone keep the game's value; each clone's config is its own element;
//  - a clone of that clone, its own value set: it has its own; its base clone, a second clone of it and the game's buff keep theirs;
//  - what points at a buff by its id (a status, a program's ApplyBuff) finds each clone's record through the world's BuffRegistry
//    map, with the clone's own value, and the game's buff with the game's.
// Before: a buff clone's record pointed at its base's config elements, so the value was written into the base buff and every
// clone read it (kiln#387, from a game run on 33.30).
#include <windows.h>

#include <algorithm>
#include <array>
#include <atomic>
#include <cctype>
#include <chrono>
#include <cmath>
#include <cstdarg>
#include <cstdio>
#include <cstring>
#include <map>
#include <memory>
#include <mutex>
#include <set>
#include <stdexcept>
#include <string>
#include <unordered_map>
#include <unordered_set>
#include <vector>

#include "../gamedata.h"
#include "services/kiln_capacity_util.hpp"
#undef __try
#define __try if (true)
#define __except(x) else if (false)
inline long long _InterlockedOr64(volatile long long* p, long long v) {
    auto old = *p;
    *p = old | v;
    return old;
}
inline long long _InterlockedExchange64(volatile long long* p, long long v) {
    auto old = *p;
    *p = v;
    return old;
}
#include "../gamedata_clones.cpp"

// ============================================================================================= fake game & store ==
namespace fake {
using namespace kc::gd;

constexpr uintptr_t kWorld = 0x7000;  // the server world's handle, as kiln.api gives it
uintptr_t world_ptr = 0;              // active_world(): 0 until the world is there

// One arena for the game's buff collection and everything the near allocator hands out: every self-relative offset reaches.
alignas(64) uint8_t arena_mem[8u << 20];
size_t arena_used = 0;
uint8_t* arena(size_t n) {
    const size_t at = (arena_used + 15) & ~size_t(15);
    if (at + n > sizeof arena_mem) throw std::runtime_error("test arena full");
    arena_used = at + n;
    std::memset(arena_mem + at, 0, n);
    return arena_mem + at;
}
size_t near_left = SIZE_MAX;  // how many more blocks near memory gives (near_alloc_between), then none

// Simple in-memory store that writes effective bytes to live memory and preserves originals.
std::map<uintptr_t, kc::Slot> slots;
std::map<KilnOwner, std::string> owner_labels = {{1, "kiln"}, {2, "gamedata definitions"}, {10, "pack mod_a"}};

KilnAssetsApi assets = [] {
    KilnAssetsApi a{};
    a.header.size = sizeof a;
    return a;
}();

uintptr_t coll = 0;           // the game's BuffTypeCollectionResource
uint8_t* buff_registry = nullptr;  // the world's BuffRegistry: the collection at +0x20, as the game holds it

uintptr_t KILN_CALL api_world(uint32_t kind) { return kind == KILN_WORLD_SERVER ? world_ptr : 0; }
bool KILN_CALL api_on_world_thread(uint32_t) { return true; }
uint32_t KILN_CALL api_side() { return KILN_SIDE_SERVER; }
const void* KILN_CALL api_service(KilnStr, uint32_t) { return nullptr; }
uintptr_t KILN_CALL api_singleton(uintptr_t world, KilnStr name) {
    return world == kWorld && std::string(name.ptr, name.len) == "BuffRegistry" ? reinterpret_cast<uintptr_t>(buff_registry) : 0;
}

// ---- reflected type graph: the parts of keen::BuffType and its collection the clone path reads ---------------------
uintptr_t rec(const TType& t) { return reinterpret_cast<uintptr_t>(&t); }
std::vector<const TType*> all_types;
TType t_u32, t_s32, t_u64, t_u32_arr, t_u64_arr, t_variant, t_variants, t_configs, t_whole, t_buff, t_buff_arr, t_map, t_coll;

void init_types() {
    all_types.clear();
    auto named = [](TType& t, const char* name, const char* brief, uint32_t kind, uint32_t size) {
        t = TType{};
        t.name = name, t.brief = brief, t.kind = kind, t.size = size, t.hash = kc::fnv1a(t.name);
        all_types.push_back(&t);
    };
    named(t_u32, "keen::uint32", "uint32", K_U32, 4);
    named(t_s32, "keen::sint32", "sint32", K_S32, 4);
    named(t_u64, "keen::uint64", "uint64", K_U64, 8);
    named(t_u32_arr, "keen::BlobArray<keen::uint32>", "BlobArray<uint32>", K_BLOBARRAY, 8);
    t_u32_arr.inner_rec = rec(t_u32);
    named(t_u64_arr, "keen::BlobArray<keen::uint64>", "BlobArray<uint64>", K_BLOBARRAY, 8);
    t_u64_arr.inner_rec = rec(t_u64);
    named(t_variant, "keen::BlobVariant<keen::impact::ImpactConfig>", "BlobVariant<ImpactConfig>", K_BLOBVAR, 12);
    named(t_variants, "keen::BlobArray<keen::BlobVariant<keen::impact::ImpactConfig>>", "BlobArray", K_BLOBARRAY, 8);
    t_variants.inner_rec = rec(t_variant);
    named(t_configs, "keen::impact::Configurations", "Configurations", K_STRUCT, 16);
    t_configs.fields = {{"simple", rec(t_variants), 0}, {"scaled", rec(t_variants), 8}};
    named(t_whole, "keen::impact::Sint32ImpactConfig", "Sint32ImpactConfig", K_STRUCT, 8);
    t_whole.fields = {{"configId", rec(t_u32), 0}, {"value", rec(t_s32), 4}};
    named(t_buff, "keen::BuffType", "BuffType", K_STRUCT, 64);
    t_buff.fields = {{"buffTypeId", rec(t_u32), 0}, {"impactValues", rec(t_configs), 8}};
    named(t_buff_arr, "keen::BlobArray<keen::BuffType>", "BlobArray<BuffType>", K_BLOBARRAY, 8);
    t_buff_arr.inner_rec = rec(t_buff);
    named(t_map, "keen::StaticHashMap<keen::BuffTypeId,keen::uint32>", "StaticHashMap", K_STRUCT, 0x18);
    t_map.fields = {{"entries", rec(t_u64_arr), 0}, {"keys", rec(t_u32_arr), 8}, {"values", rec(t_u32_arr), 0x10}};
    named(t_coll, "keen::BuffTypeCollectionResource", "BuffTypeCollectionResource", K_STRUCT, 0x20);
    t_coll.fields = {{"buffMap", rec(t_map), 0}, {"buffs", rec(t_buff_arr), 0x18}};
}
}  // namespace fake

// ============================================================================================= kc:: & kc::gd:: ===
namespace kc {
KilnApi g_fake_api = [] {
    KilnApi a{};
    a.size = sizeof a;
    a.world = &fake::api_world;
    a.on_world_thread = &fake::api_on_world_thread;
    a.side = &fake::api_side;
    a.service = &fake::api_service;
    a.singleton = &fake::api_singleton;
    return a;
}();
const KilnApi* g_api = &g_fake_api;
KilnOwner g_owner = 1;
Engine E{};
StoreMutex g_mu_store;
StoreMutex& store_mutex() { return g_mu_store; }
void StoreMutex::lock() { m_.lock(); }
void StoreMutex::unlock() { m_.unlock(); }
bool StoreMutex::try_lock() { return m_.try_lock(); }
PhaseTimer::PhaseTimer(Phase) {}
PhaseTimer::~PhaseTimer() {}
LayerModScope::LayerModScope(const std::string&) {}
LayerModScope::~LayerModScope() {}
StoreLeafPuts::StoreLeafPuts() {}
StoreLeafPuts::~StoreLeafPuts() {}

bool rd(uintptr_t p, void* out, size_t n) {
    if (!p) return false;
    std::memcpy(out, reinterpret_cast<const void*>(p), n);
    return true;
}
std::string read_blob_string(uintptr_t addr) {
    int32_t rel = 0;
    uint32_t len = 0;
    if (!rd(addr, &rel, 4) || !rd(addr + 4, &len, 4) || !rel || !len || len > 4096) return {};
    std::string s(len, '\0');
    if (!rd(addr + rel, s.data(), len)) return {};
    return s;
}
std::string data_dir() { return "/nonexistent/kiln/data"; }
bool path_exists(const std::string&) { return false; }
std::string lower(std::string s) {
    for (char& c : s) c = static_cast<char>(std::tolower(static_cast<unsigned char>(c)));
    return s;
}
bool guid_parse(const std::string& s, uint8_t out[16]) {
    unsigned a, b, c, d[8];
    if (s.size() != 36 || std::sscanf(s.c_str(), "%8x-%4x-%4x-%2x%2x-%2x%2x%2x%2x%2x%2x",
                                      &a, &b, &c, &d[0], &d[1], &d[2], &d[3], &d[4], &d[5], &d[6], &d[7]) != 11)
        return false;
    const uint32_t aa = a;
    const uint16_t bb = static_cast<uint16_t>(b), cc = static_cast<uint16_t>(c);
    std::memcpy(out, &aa, 4);
    std::memcpy(out + 4, &bb, 2);
    std::memcpy(out + 6, &cc, 2);
    for (int i = 0; i < 8; ++i) out[8 + i] = static_cast<uint8_t>(d[i]);
    return true;
}
std::string guid_text(const uint8_t g[16]) {
    uint32_t a = 0;
    uint16_t b = 0, c = 0;
    std::memcpy(&a, g, 4);
    std::memcpy(&b, g + 4, 2);
    std::memcpy(&c, g + 6, 2);
    char t[40];
    std::snprintf(t, sizeof t, "%08x-%04x-%04x-%02x%02x-%02x%02x%02x%02x%02x%02x",
                  a, b, c, g[8], g[9], g[10], g[11], g[12], g[13], g[14], g[15]);
    return t;
}
std::string ref_text(const uint8_t g[16]) { return guid_text(g); }
uint32_t fnv1a(const void* data, size_t n) {
    uint32_t h = 2166136261u;
    for (size_t i = 0; i < n; ++i) h = (h ^ static_cast<const uint8_t*>(data)[i]) * 16777619u;
    return h;
}
void logf(int, const char* fmt, ...) {
    if (!std::getenv("CLONE_TEST_LOG")) return;
    va_list ap;
    va_start(ap, fmt);
    std::vfprintf(stderr, fmt, ap);
    std::fputc('\n', stderr);
    va_end(ap);
}
std::string owner_label(KilnOwner o) {
    auto it = fake::owner_labels.find(o);
    return it == fake::owner_labels.end() ? "kiln" : it->second;
}
const KilnAssetsApi* assets_api() { return &fake::assets; }
uintptr_t active_world() { return fake::world_ptr; }
uint32_t active_kind() { return KILN_WORLD_SERVER; }
bool map_read(uintptr_t, std::vector<uint32_t>*, std::vector<uint64_t>*) { return false; }
void* near_alloc(uintptr_t, size_t n) { return fake::arena(n); }
void* near_alloc_between(uintptr_t, uintptr_t, uintptr_t, size_t n) {
    if (!fake::near_left) return nullptr;
    if (fake::near_left != SIZE_MAX) --fake::near_left;
    return fake::arena(n);
}
void near_alloc_add(uintptr_t, size_t) {}
uint64_t next_code_seq() { static uint64_t s = 100; return ++s; }
uint64_t store_failed_flush_revision() { return 0; }
bool store_layout_pending() { return false; }
bool nc_is_new(uint32_t, uint32_t) { return false; }

bool store_put(KilnOwner owner, uint64_t seq, uint32_t kind, uint32_t id, int32_t field, int32_t sub,
               uintptr_t addr, uint8_t bytes, const uint8_t* data, const std::string& source) {
    auto& slot = fake::slots[addr];
    if (!slot.n) {
        slot.n = bytes, slot.kind = kind, slot.id = id, slot.field = field, slot.sub = sub;
        std::memcpy(slot.original, reinterpret_cast<const void*>(addr), bytes);
        std::memcpy(slot.current, slot.original, bytes);
    }
    auto it = std::find_if(slot.layers.begin(), slot.layers.end(), [&](const Layer& l) { return l.owner == owner; });
    Layer l{};
    l.owner = owner, l.seq = seq, l.source = source;
    std::memcpy(l.bytes, data, bytes);
    if (it != slot.layers.end()) *it = l;
    else slot.layers.push_back(l);
    return true;
}
// a config add's list layer: evaluated once over what memory holds, a plain layer of this fake
bool store_put_eval_below(KilnOwner owner, uint64_t seq, uint32_t kind, uint32_t id, int32_t field, int32_t sub, uintptr_t addr,
                          uint8_t n, LayerEval eval, const std::string& source) {
    uint8_t below[16] = {}, out[16] = {};
    std::memcpy(below, reinterpret_cast<const void*>(addr), n);
    std::string why;
    if (!eval(below, n, out, &why)) std::memcpy(out, below, n);
    return store_put(owner, seq, kind, id, field, sub, addr, n, out, source);
}
void store_set_gate(uintptr_t) {}
bool store_drop(KilnOwner owner, uintptr_t addr) {
    auto it = fake::slots.find(addr);
    if (it == fake::slots.end()) return false;
    auto& ls = it->second.layers;
    const size_t before = ls.size();
    std::erase_if(ls, [&](const Layer& l) { return l.owner == owner; });
    return ls.size() != before;
}
bool store_original(uintptr_t addr, uint8_t n, uint8_t* out) {
    auto it = fake::slots.find(addr);
    if (it == fake::slots.end()) return false;
    std::memcpy(out, it->second.original, std::min(n, it->second.n));
    return true;
}
bool store_slot_copy(uintptr_t addr, Slot* out) {
    auto it = fake::slots.find(addr);
    if (it == fake::slots.end()) return false;
    *out = it->second;
    return true;
}
bool store_below_registry(uintptr_t, uint8_t, uint8_t*) { return false; }  // attr-gear: memory as it is (no registry band here)
void store_originals(uintptr_t addr, size_t size, uint8_t* out) {
    for (const auto& [sa, slot] : fake::slots) {
        if (sa >= addr && sa + slot.n <= addr + size) {
            std::memcpy(out + (sa - addr), slot.original, slot.n);
        }
    }
}
size_t store_flush(std::string*) {
    size_t n = 0;
    for (auto it = fake::slots.begin(); it != fake::slots.end();) {
        const uintptr_t addr = it->first;
        Slot& s = it->second;
        const uint8_t* eff = s.layers.empty() ? s.original : s.layers.back().bytes;
        std::memcpy(reinterpret_cast<void*>(addr), eff, s.n);
        std::memcpy(s.current, eff, s.n);
        ++n;
        if (s.layers.empty()) it = fake::slots.erase(it);
        else ++it;
    }
    return n;
}
void store_for_each(const std::function<void(uintptr_t, const Slot&)>& fn) {
    for (const auto& [a, s] : fake::slots) fn(a, s);
}

// Minimal scalar decode / encode for tests
KilnContentValue decode(const Field& f, const uint8_t* p) {
    KilnContentValue v{};
    v.type = f.vt;
    if (f.vt == KILN_CV_BOOL) { v.i = p[0] ? 1 : 0; v.f = static_cast<double>(v.i); }
    else if (f.vt == KILN_CV_FLOAT) {
        if (f.bytes == 4) { float x; std::memcpy(&x, p, 4); v.f = x; }
        else { double x; std::memcpy(&x, p, 8); v.f = x; }
    } else if (f.vt == KILN_CV_INT) {
        if (f.bytes == 1) { v.i = f.is_signed ? int8_t(p[0]) : p[0]; }
        else if (f.bytes == 4) {
            if (f.is_signed) { int32_t x; std::memcpy(&x, p, 4); v.i = x; }
            else { uint32_t x; std::memcpy(&x, p, 4); v.i = x; }
        }
        v.f = static_cast<double>(v.i);
    }
    return v;
}
bool encode(const Field& f, const KilnContentValue& v, uint8_t* out, std::string* why) {
    if (f.vt == KILN_CV_BOOL) { out[0] = v.i ? 1 : 0; return true; }
    if (f.vt == KILN_CV_FLOAT) {
        if (f.bytes == 4) { float x = static_cast<float>(v.f); std::memcpy(out, &x, 4); return true; }
        if (f.bytes == 8) { double x = v.f; std::memcpy(out, &x, 8); return true; }
    }
    if (f.vt == KILN_CV_INT) {
        if (f.bytes == 1) { out[0] = static_cast<uint8_t>(v.i); return true; }
        if (f.bytes == 4) { uint32_t x = static_cast<uint32_t>(v.i); std::memcpy(out, &x, 4); return true; }
    }
    if (why) *why = "unsupported scalar in test";
    return false;
}
double as_double(const KilnContentValue& v) { return v.type == KILN_CV_FLOAT ? v.f : static_cast<double>(v.i); }

const Field* Schema::find(const std::string& name) const {
    for (const Field& f : fields)
        if (f.path == name) return &f;
    return nullptr;
}
const Entry* Registry::lookup(const std::string& key) const {
    for (const Entry& e : entries)
        if (e.name == key) return &e;
    return nullptr;
}
Registry& reg(uint32_t kind) {
    static std::map<uint32_t, Registry> regs;
    return regs[kind];
}

extern "C" void kc_nc_set_texts(uint32_t, const char*, size_t) {}
extern "C" void kc_nc_set_text_fallback(uint32_t, uint32_t) {}

namespace gd {
const TType* TType::inner() const { return reinterpret_cast<const TType*>(inner_rec); }
const TType* TType::resolved() const {
    const TType* t = this;
    for (int i = 0; i < 16 && t && t->kind == K_TYPEDEF; ++i) t = t->inner();
    return t;
}
const TType* TField::type() const { return reinterpret_cast<const TType*>(type_rec); }
const TField* TType::field(const std::string& n) const {
    for (const TField& f : fields)
        if (f.name == n) return &f;
    const std::string ln = lower(n);
    for (const TField& f : fields)
        if (lower(f.name) == ln) return &f;
    return nullptr;
}
const TType* type_at(uintptr_t r) { return reinterpret_cast<const TType*>(r); }
const TType* type_hash(uint32_t h) {
    for (const TType* t : fake::all_types)
        if (t->hash && t->hash == h) return t;
    return nullptr;
}
const TType* type_named(const std::string& qname) {
    for (const TType* t : fake::all_types)
        if (t->name == qname) return t;
    return nullptr;
}

bool res_ready() { return true; }
bool res_list(uint32_t type, std::vector<std::array<uint8_t, 16>>* out) {
    out->clear();
    if (type == fake::t_coll.hash && fake::coll) out->push_back(std::array<uint8_t, 16>{1});
    return true;
}
uintptr_t res_data(const uint8_t[16], uint32_t type, uint64_t* size) {
    if (type != fake::t_coll.hash) return 0;
    if (size) *size = fake::arena_used;
    return fake::coll;
}

void GRegistry::clear() { entries.clear(); by_id.clear(); by_name.clear(); by_lower.clear(); }
void GRegistry::add(GEntry e) {
    const uint32_t idx = static_cast<uint32_t>(entries.size());
    by_id[e.id] = idx;
    by_name.emplace(e.name, idx);
    by_lower.emplace(lower(e.name), idx);
    entries.push_back(std::move(e));
}
void GRegistry::rename(uint32_t id, const std::string& name) {  // gamedata_res.cpp's (1.0)
    const auto it = by_id.find(id);
    if (it == by_id.end()) return;
    GEntry& e = entries[it->second];
    if (const auto n = by_name.find(e.name); n != by_name.end() && n->second == it->second) by_name.erase(n);
    if (const auto n = by_lower.find(lower(e.name)); n != by_lower.end() && n->second == it->second) by_lower.erase(n);
    e.name = name;
    by_name.emplace(name, it->second);
    by_lower.emplace(lower(name), it->second);
}
const GEntry* GRegistry::get(uint32_t id) const {
    auto it = by_id.find(id);
    return it == by_id.end() ? nullptr : &entries[it->second];
}
const GEntry* GRegistry::lookup(const std::string& key) const {
    if (auto it = by_name.find(key); it != by_name.end()) return &entries[it->second];
    if (auto it = by_lower.find(lower(key)); it != by_lower.end()) return &entries[it->second];
    uint8_t g[16]{};
    if (key.size() == 36 && guid_parse(key, g)) return get(fnv1a(g, 16));
    if (key.size() > 2 && key[0] == '0' && (key[1] == 'x' || key[1] == 'X')) {
        uint32_t id = static_cast<uint32_t>(std::strtoul(key.c_str() + 2, nullptr, 16));
        return get(id);
    }
    return nullptr;
}
std::vector<const GEntry*> GRegistry::select(const std::string& sel) const {
    if (const GEntry* e = lookup(sel)) return {e};
    return {};
}

GRegistry& greg(uint32_t sec) {
    static std::map<uint32_t, GRegistry> rs;
    return rs[sec];
}
bool valid_section(uint32_t s) { return s >= KILN_GD_TEMPLATES && s <= KILN_GD_ITEMS; }
const char* section_name(uint32_t s) {
    switch (s) {
        case KILN_GD_TEMPLATES: return "templates";
        case KILN_GD_SEQUENCES: return "sequences";
        case KILN_GD_PERKS: return "perks";
        case KILN_GD_BUFFS: return "buffs";
        default: return "other";
    }
}
uint32_t section_of(const std::string& n) {
    if (n == "templates") return KILN_GD_TEMPLATES;
    if (n == "perks") return KILN_GD_PERKS;
    if (n == "buffs") return KILN_GD_BUFFS;
    return 0;
}
Node root_of(uint32_t section, const GEntry& e) { return Node{greg(section).type, e.addr}; }
std::string entry_key(uint32_t, const GEntry& e) { return guid_text(e.guid); }
uint64_t generation() { return 1; }
void sequence_clone_entries(GRegistry&, const uint8_t[16], const std::string&, uintptr_t, uint32_t, size_t) {}
}  // namespace gd
}  // namespace kc

// ============================================================================================= the tests =========
namespace {
using namespace kc;
using namespace kc::gd;
int checks = 0, failed = 0;
void check(bool ok, const std::string& what) {
    ++checks;
    if (!ok) {
        ++failed;
        std::printf("FAIL %s\n", what.c_str());
    }
}

constexpr uint32_t kGameBuffs = 8, kBuckets = 16, kStride = 64;
constexpr uint32_t HEALTH = 0x4ea1c0deu;
const char* const kBase = "0x9e3779b9";  // the game's first buff (record 0): the one with a config

// The game's collection: 8 records of 64 bytes (buffTypeId +0, impactValues +8: simple +8, scaled +16), the first with one
// Sint32ImpactConfig (HEALTH, 1) as a game food buff has its values; a map of 16 empty buckets. The world's BuffRegistry
// points at it (+0x20), and the buffs section lists the game's records, as build_sections does.
void make_game() {
    fake::arena_used = 0;
    BM.~BuffMirror();
    new (&BM) BuffMirror();
    g_defs.clear();
    fake::slots.clear();
    GRegistry& B = greg(KILN_GD_BUFFS);
    B = GRegistry{};
    B.section = KILN_GD_BUFFS, B.type = &fake::t_buff, B.available = true;
    uint8_t* coll = fake::arena(0x20);
    uint8_t* recs = fake::arena(size_t(kGameBuffs) * kStride);
    uint8_t* entries = fake::arena(size_t(kBuckets) * 8);
    uint8_t* el = fake::arena(12);
    uint8_t* cfg = fake::arena(8);
    auto rel_to = [](uint8_t* field, const uint8_t* target) {
        const int32_t r = static_cast<int32_t>(target - field);
        std::memcpy(field, &r, 4);
    };
    auto blob = [&](uint8_t* field, const uint8_t* data, uint32_t n) {
        rel_to(field, data);
        std::memcpy(field + 4, &n, 4);
    };
    blob(coll + 0, entries, kBuckets);
    blob(coll + 0x18, recs, kGameBuffs);
    for (uint32_t i = 0; i < kGameBuffs; ++i) {
        const uint32_t id = 0x9e3779b9u * (i + 1);
        std::memcpy(recs + size_t(i) * kStride, &id, 4);
    }
    blob(recs + 8, el, 1);  // record 0's impactValues.simple: one variant {type hash, rel from +4, size}
    const uint32_t hash = fake::t_whole.hash, size = 8;
    const int32_t one = 1;
    std::memcpy(el, &hash, 4), rel_to(el + 4, cfg), std::memcpy(el + 8, &size, 4);
    std::memcpy(cfg, &HEALTH, 4), std::memcpy(cfg + 4, &one, 4);
    fake::coll = reinterpret_cast<uintptr_t>(coll);
    fake::buff_registry = fake::arena(0x40);
    std::memcpy(fake::buff_registry + 0x20, &fake::coll, 8);
    for (uint32_t i = 0; i < kGameBuffs; ++i) {
        GEntry e;
        std::memcpy(&e.id, recs + size_t(i) * kStride, 4);
        char b[24];
        std::snprintf(b, sizeof b, "buff_%08x", e.id);
        e.name = b, e.addr = reinterpret_cast<uintptr_t>(recs + size_t(i) * kStride);
        B.add(std::move(e));
    }
    fake::world_ptr = fake::kWorld;
}

// A config of a buff record as the game reads it: through the record's impactValues.simple header to the element's data.
struct Cfg {
    uintptr_t data = 0;
    int32_t value = INT32_MIN;
};
Cfg config(uintptr_t rec, uint32_t id) {
    int32_t rel = 0;
    uint32_t n = 0;
    std::memcpy(&rel, reinterpret_cast<const void*>(rec + 8), 4), std::memcpy(&n, reinterpret_cast<const void*>(rec + 12), 4);
    const uintptr_t data = rel ? rec + 8 + static_cast<intptr_t>(rel) : 0;
    for (uint32_t i = 0; data && i < n; ++i) {
        const uintptr_t el = data + i * 12;
        int32_t r = 0;
        uint32_t cid = 0;
        std::memcpy(&r, reinterpret_cast<const void*>(el + 4), 4);
        const uintptr_t c = el + 4 + static_cast<intptr_t>(r);
        std::memcpy(&cid, reinterpret_cast<const void*>(c), 4);
        if (cid != id) continue;
        Cfg out;
        out.data = c;
        std::memcpy(&out.value, reinterpret_cast<const void*>(c + 4), 4);
        return out;
    }
    return {};
}
int32_t value(const char* entry) {
    const GEntry* e = greg(KILN_GD_BUFFS).lookup(entry);
    return e ? config(e->addr, HEALTH).value : INT32_MIN;
}
uintptr_t data(const char* entry) {
    const GEntry* e = greg(KILN_GD_BUFFS).lookup(entry);
    return e ? config(e->addr, HEALTH).data : 0;
}

// The game's getBuffType over the collection the world's BuffRegistry holds (as buffroom_test.cpp emulates it, server 0x933700):
// bucket = id & (entries.count - 1), entries[bucket] one u64 {start, count}, keys[start..start+count), index = values[k],
// record = buffs + index * stride. What points at a buff by its id reads this record: a player's status (playerstate.cpp's
// getBuffType), a program's or a sequence's ApplyBuff, a buff's onTimeout reference. 0 = not found.
uintptr_t game_lookup(uint32_t id) {
    auto u32 = [](uintptr_t a) { uint32_t v; std::memcpy(&v, reinterpret_cast<void*>(a), 4); return v; };
    auto rel = [&](uintptr_t a) { int32_t r; std::memcpy(&r, reinterpret_cast<void*>(a), 4); return r ? a + r : uintptr_t{0}; };
    uintptr_t coll = 0;
    std::memcpy(&coll, fake::buff_registry + 0x20, 8);
    if (!id || !coll) return 0;
    const uint32_t buckets = u32(coll + 4);
    if (!buckets) return 0;
    uint64_t q;
    std::memcpy(&q, reinterpret_cast<void*>(rel(coll) + (id & (buckets - 1)) * 8ull), 8);
    const uint32_t start = static_cast<uint32_t>(q), count = static_cast<uint32_t>(q >> 32);
    const uintptr_t keys = rel(coll + 8), values = rel(coll + 0x10);
    for (uint32_t i = 0; i < count; ++i)
        if (u32(keys + (start + i) * 4ull) == id) {
            const uint32_t index = u32(values + (start + i) * 4ull);
            return index < u32(coll + 0x1c) ? rel(coll + 0x18) + uint64_t{index} * BM.stride : 0;
        }
    return 0;
}
uint32_t id_of(const char* entry) {
    const GEntry* e = greg(KILN_GD_BUFFS).lookup(entry);
    return e ? e->id : 0;
}
int32_t value_by_id(const char* entry) {
    const uintptr_t r = game_lookup(id_of(entry));
    return r ? config(r, HEALTH).value : INT32_MIN;
}

KilnResult define(const char* guid, const char* name, const char* base, const gjson& fields) {
    gjson d = {{"guid", guid}, {"name", name}, {"base", base}};
    if (!fields.is_null()) d["fields"] = fields;
    std::string rep;
    const KilnResult rc = clones_define(10, KILN_GD_BUFFS, d.dump(), false, "content/test.json", &rep);
    if (rc != KILN_OK) std::printf("define %s: %s\n", name, rep.c_str());
    std::string why;
    store_flush(&why);
    return rc;
}

// kiln#387 (a game run on 33.30): 68 clones of a food buff, each setting other impactValues, all carried every value. A clone's
// record pointed at its base's config elements, so a value set on a config the base has was written into the base buff.
void test_a_clone_sets_its_own_values() {
    std::printf("-- test_a_clone_sets_its_own_values\n");
    make_game();
    check(define("4d3c2b1a-0f1e-4a2b-9c3d-5e6f7a8b9c01", "Ration_A", kBase, {{"impactValues.0x4ea1c0de", 130}}) == KILN_OK,
          "a clone of the buff, its value set: defined");
    check(define("4d3c2b1a-0f1e-4a2b-9c3d-5e6f7a8b9c02", "Ration_B", kBase, gjson()) == KILN_OK, "a second clone, no value set: defined");
    check(value("Ration_A") == 130, "the clone has the value it sets (" + std::to_string(value("Ration_A")) + ")");
    check(value(kBase) == 1, "the base buff keeps the game's value (it has " + std::to_string(value(kBase)) + ")");
    check(value("Ration_B") == 1, "the second clone keeps the base's value (it has " + std::to_string(value("Ration_B")) + ")");
    check(data("Ration_A") && data("Ration_A") != data(kBase) && data("Ration_B") != data(kBase) && data("Ration_A") != data("Ration_B"),
          "each clone's config is its own, not the base's element");
    check(value("Ration_A") == 130 && BM.array && config(BM.array, HEALTH).value == 1,
          "Kiln's copy of the base buff (what the game reads) keeps the game's value too");
}

// A clone of a clone takes its base clone's values, then its own: neither its base clone nor the game's buff changes.
void test_a_clone_of_a_clone_sets_its_own_values() {
    std::printf("-- test_a_clone_of_a_clone_sets_its_own_values\n");
    make_game();
    check(define("4d3c2b1a-0f1e-4a2b-9c3d-5e6f7a8b9c11", "Ration_A", kBase, {{"impactValues.0x4ea1c0de", 130}}) == KILN_OK, "clone A");
    check(define("4d3c2b1a-0f1e-4a2b-9c3d-5e6f7a8b9c12", "Ration_C", "Ration_A", {{"impactValues.0x4ea1c0de", 7}}) == KILN_OK,
          "a clone of clone A, its own value set: defined");
    check(define("4d3c2b1a-0f1e-4a2b-9c3d-5e6f7a8b9c13", "Ration_D", "Ration_A", gjson()) == KILN_OK, "a second clone of clone A");
    check(value("Ration_C") == 7, "the clone of the clone has its own value (" + std::to_string(value("Ration_C")) + ")");
    check(value("Ration_A") == 130, "its base clone keeps its value (it has " + std::to_string(value("Ration_A")) + ")");
    check(value("Ration_D") == 130, "a second clone of clone A has clone A's value (it has " + std::to_string(value("Ration_D")) + ")");
    check(value(kBase) == 1, "the game's buff keeps its value (it has " + std::to_string(value(kBase)) + ")");
    check(data("Ration_C") != data("Ration_A") && data("Ration_D") != data("Ration_A") && data("Ration_C") != data("Ration_D"),
          "each clone of the clone has its own config");
}
// kiln#387 review: a status or program that points at a clone reads the clone's lists. Whatever points at a buff by its id finds
// its record through the map the world's BuffRegistry holds; for each clone that record carries the clone's own value, for the
// base the game's.
void test_what_points_at_a_clone_reads_its_values() {
    std::printf("-- test_what_points_at_a_clone_reads_its_values\n");
    make_game();
    check(define("4d3c2b1a-0f1e-4a2b-9c3d-5e6f7a8b9c21", "Ration_A", kBase, {{"impactValues.0x4ea1c0de", 130}}) == KILN_OK, "clone A");
    check(define("4d3c2b1a-0f1e-4a2b-9c3d-5e6f7a8b9c22", "Ration_B", kBase, gjson()) == KILN_OK, "clone B, no value set");
    check(define("4d3c2b1a-0f1e-4a2b-9c3d-5e6f7a8b9c23", "Ration_C", "Ration_A", {{"impactValues.0x4ea1c0de", 7}}) == KILN_OK,
          "clone C, a clone of clone A");
    check(game_lookup(id_of("Ration_A")) && game_lookup(id_of("Ration_A")) == greg(KILN_GD_BUFFS).lookup("Ration_A")->addr,
          "the map the world's BuffRegistry holds finds clone A's record by its id");
    check(value_by_id("Ration_A") == 130, "found by its id, clone A reads its own value (" + std::to_string(value_by_id("Ration_A")) + ")");
    check(value_by_id("Ration_C") == 7, "found by its id, clone C reads its own value (" + std::to_string(value_by_id("Ration_C")) + ")");
    check(value_by_id("Ration_B") == 1, "found by its id, clone B reads the base's value (" + std::to_string(value_by_id("Ration_B")) + ")");
    check(value_by_id(kBase) == 1, "found by its id, the game's buff reads the game's value (" + std::to_string(value_by_id(kBase)) + ")");
}

constexpr uint32_t STAMINA = 0x57a31a00u, SCALED = 0x5ca1ed00u;
const char* const kLists = "0x3c6ef372";  // the game's second buff (record 1), given two simple configs and a scaled one

// Record 1's impactValues: simple {HEALTH 1, STAMINA 2}, scaled {SCALED 3}, as the game's own data.
void give_lists() {
    const uintptr_t rec = greg(KILN_GD_BUFFS).lookup(kLists)->addr;
    auto list = [](uintptr_t header, std::vector<std::pair<uint32_t, int32_t>> values) {
        const uint32_t n = static_cast<uint32_t>(values.size()), hash = fake::t_whole.hash, size = 8;
        const auto els = reinterpret_cast<uintptr_t>(fake::arena(n * 12));
        const int32_t hrel = static_cast<int32_t>(els - header);
        std::memcpy(reinterpret_cast<void*>(header), &hrel, 4), std::memcpy(reinterpret_cast<void*>(header + 4), &n, 4);
        for (uint32_t i = 0; i < n; ++i) {
            const uintptr_t el = els + i * 12;
            uint8_t* cfg = fake::arena(8);
            const int32_t rel = static_cast<int32_t>(reinterpret_cast<uintptr_t>(cfg) - (el + 4));
            std::memcpy(cfg, &values[i].first, 4), std::memcpy(cfg + 4, &values[i].second, 4);
            std::memcpy(reinterpret_cast<void*>(el), &hash, 4), std::memcpy(reinterpret_cast<void*>(el + 4), &rel, 4);
            std::memcpy(reinterpret_cast<void*>(el + 8), &size, 4);
        }
    };
    list(rec + 8, {{HEALTH, 1}, {STAMINA, 2}});
    list(rec + 16, {{SCALED, 3}});
}

// Every config of a record as the game walks it, simple then scaled: "id=value ...", "wild" for an offset that leads out of the
// test's memory (the game would read whatever lies there).
std::string configs_of(uintptr_t rec) {
    const auto arena = reinterpret_cast<uintptr_t>(fake::arena_mem);
    const auto in = [&](uintptr_t p, size_t n) { return p >= arena && p + n <= arena + fake::arena_used; };
    std::string out;
    if (!in(rec, kStride)) return "no record";
    for (const uintptr_t h : {rec + 8, rec + 16}) {
        int32_t rel = 0;
        uint32_t n = 0;
        std::memcpy(&rel, reinterpret_cast<const void*>(h), 4), std::memcpy(&n, reinterpret_cast<const void*>(h + 4), 4);
        for (uint32_t i = 0; rel && i < n; ++i) {
            const uintptr_t el = h + static_cast<intptr_t>(rel) + i * 12;
            if (!in(el, 12)) return "wild";
            int32_t r = 0;
            std::memcpy(&r, reinterpret_cast<const void*>(el + 4), 4);
            const uintptr_t c = el + 4 + static_cast<intptr_t>(r);
            if (!in(c, 8)) return "wild";
            uint32_t id = 0;
            int32_t v = 0;
            std::memcpy(&id, reinterpret_cast<const void*>(c), 4), std::memcpy(&v, reinterpret_cast<const void*>(c + 4), 4);
            out += (out.empty() ? "" : " ") + std::string(id == HEALTH ? "health" : id == STAMINA ? "stamina" : id == SCALED ? "scaled" : "wild") +
                   "=" + std::to_string(v);
        }
    }
    return out;
}
std::string configs_by_id(const char* entry) { return configs_of(game_lookup(id_of(entry))); }

// Near memory that runs out part of the way through a clone's lists: the clone is registered as before 0.2.0-dev.33.33 (a list
// that has no copy stays its base's, whole) and says so, and what the game reads through its map never leads astray.
void test_no_room_for_the_lists() {
    std::printf("-- test_no_room_for_the_lists\n");
    for (size_t left = 0; left <= 5; ++left) {  // 5 blocks: simple's two elements and their data, scaled's one and its data
        make_game();
        give_lists();
        check(define("4d3c2b1a-0f1e-4a2b-9c3d-5e6f7a8b9c31", "First", kLists, gjson()) == KILN_OK, "the first clone, with room");
        fake::near_left = left;
        define("4d3c2b1a-0f1e-4a2b-9c3d-5e6f7a8b9c32", "Tight", kLists, {{"impactValues.0x57a31a00", 20}});
        fake::near_left = SIZE_MAX;
        define("4d3c2b1a-0f1e-4a2b-9c3d-5e6f7a8b9c33", "Later", kLists, gjson());  // a header that lists Tight's record, also a refused one's
        uint8_t guid[16];
        guid_parse("4d3c2b1a-0f1e-4a2b-9c3d-5e6f7a8b9c32", guid);
        const std::string tight = configs_of(game_lookup(fnv1a(guid, 16)));
        const std::string at = std::to_string(left) + " blocks left: ";
        const auto it = std::find_if(g_defs.begin(), g_defs.end(), [](const Def& d) { return d.name == "Tight"; });
        check(it != g_defs.end() && it->state == "registered", at + "the clone is registered (" + (it == g_defs.end() ? "gone" : it->state + " " + it->problem) + ")");
        check(tight == "health=1 stamina=20 scaled=3", at + "found by its id it has every config (" + tight + ")");
        check(configs_by_id("First") == "health=1 stamina=2 scaled=3", at + "the clone before it keeps its own (" + configs_by_id("First") + ")");
        const bool warned = it != g_defs.end() && std::any_of(it->warnings.begin(), it->warnings.end(), [](const std::string& w) {
            return w.find("impactValues") != std::string::npos && w.find("base") != std::string::npos;
        });
        check(warned == (left < 5), at + "its definition " + (left < 5 ? "says which lists are still its base's" : "has nothing to say"));
        define("4d3c2b1a-0f1e-4a2b-9c3d-5e6f7a8b9c32", "Tight", kLists, gjson());
        check(configs_by_id(kLists) == "health=1 stamina=2 scaled=3", at + "its value taken back, the game's buff is as it was (" + configs_by_id(kLists) + ")");
    }
}

// Rules on the base: a clone starts from the game's own values whether the rule came before it or after it, two mods' clones of one
// base are apart, and what is taken back leaves each as it was.
void test_rules_on_the_base() {
    std::printf("-- test_rules_on_the_base\n");
    make_game();
    give_lists();
    std::string why;
    const auto rule = [&](const char* entry, const char* path, const gjson& v) {
        std::vector<std::string> errs;
        apply_value(20, 5, KILN_GD_BUFFS, *greg(KILN_GD_BUFFS).lookup(entry), path, v, "content/rules.json", &errs);
        check(errs.empty(), std::string("a rule on ") + entry + (errs.empty() ? "" : ": " + errs[0]));
        store_flush(&why);
    };
    rule(kLists, "impactValues.0x4ea1c0de", 50);
    check(define("4d3c2b1a-0f1e-4a2b-9c3d-5e6f7a8b9c41", "After", kLists, {{"impactValues.0x57a31a00", {{"mul", 10}}}}) == KILN_OK, "a clone after the rule");
    check(configs_by_id("After") == "health=1 stamina=20 scaled=3", "it starts from the game's own values (" + configs_by_id("After") + ")");
    rule(kLists, "impactValues.0x57a31a00", 60);
    check(configs_by_id("After") == "health=1 stamina=20 scaled=3", "a rule on the base after it leaves it alone (" + configs_by_id("After") + ")");
    check(clones_define(11, KILN_GD_BUFFS, R"({"guid":"4d3c2b1a-0f1e-4a2b-9c3d-5e6f7a8b9c42","name":"Other","base":"0x3c6ef372","fields":{"impactValues.0x4ea1c0de":9}})",
                        false, "other.json", &why) == KILN_OK, "another mod's clone of the same buff");
    store_flush(&why);
    rule("Other", "impactValues.0x5ca1ed00", 30);
    check(configs_by_id("Other") == "health=9 stamina=2 scaled=30", "it has its definition's value and a rule's (" + configs_by_id("Other") + ")");
    check(configs_by_id("After") == "health=1 stamina=20 scaled=3", "the first mod's clone has its own (" + configs_by_id("After") + ")");
    check(configs_by_id(kLists) == "health=50 stamina=60 scaled=3", "the game's buff has its rules' values (" + configs_by_id(kLists) + ")");
    std::vector<uintptr_t> all;
    for (const auto& [a, s] : fake::slots) all.push_back(a);
    for (const uintptr_t a : all) store_drop(20, a);
    store_flush(&why), after_changes();
    check(configs_by_id(kLists) == "health=1 stamina=2 scaled=3", "the rules taken off, the game's buff is the game's (" + configs_by_id(kLists) + ")");
    check(configs_by_id("Other") == "health=9 stamina=2 scaled=3" && configs_by_id("After") == "health=1 stamina=20 scaled=3",
          "and each clone is as its definition says (" + configs_by_id("Other") + "; " + configs_by_id("After") + ")");
    define("4d3c2b1a-0f1e-4a2b-9c3d-5e6f7a8b9c41", "After", kLists, gjson());
    check(configs_by_id("After") == "health=1 stamina=2 scaled=3", "a definition without values takes its own back (" + configs_by_id("After") + ")");
    check(configs_by_id("Other") == "health=9 stamina=2 scaled=3", "the other mod's clone keeps its own (" + configs_by_id("Other") + ")");
}
}  // namespace

int main() {
    fake::init_types();
    test_a_clone_sets_its_own_values();
    test_a_clone_of_a_clone_sets_its_own_values();
    test_what_points_at_a_clone_reads_its_values();
    test_no_room_for_the_lists();
    test_rules_on_the_base();
    std::printf("buffclone-lists-test: %d checks, %d failed\n", checks, failed);
    return failed ? 1 : 0;
}
