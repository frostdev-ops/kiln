// SPDX-License-Identifier: MIT
// make_noise & last_noise (since 1.0, kiln#425): emit keen::ecs::NoiseEvent with sender EntityTagContainer tags and
// read back enemy01's DynamicEnemy01BehaviorState noise fields, all resolved at runtime from shifted reflection layouts
// (proving zero hardcoded offsets, sizes, or enum values).
#include "../program.cpp"

#include <cmath>
#include <cstdarg>
#include <cstdio>
#include <limits>
#include <map>
#include <set>
#include <string>
#include <vector>

namespace kcr {
const KilnApi* g_api = nullptr;
KilnOwner g_owner = 1;
uint64_t g_step = 0;
Layout L;
Fns fn;
Features F;

std::vector<std::string> g_logs;
void logf(int, const char* fmt, ...) {
    char buf[512];
    va_list ap;
    va_start(ap, fmt);
    std::vsnprintf(buf, sizeof buf, fmt, ap);
    va_end(ap);
    g_logs.emplace_back(buf);
}
int64_t m_to_fixed(double m) { return static_cast<int64_t>(m * 4294967296.0); }
void motion_emit(const std::function<bool(const KilnNpcCommand&)>&) {}
bool marks_pending() { return false; }
void mark_snapshot(std::unordered_map<KilnEntity, uint32_t>* out) { out->clear(); }
void mark_done(const std::vector<KilnEntity>&, uint32_t) {}
void marks_clear() {}

// ---- shifted reflection layouts (different from live build to prove dynamic resolution) ----------------------------
constexpr uint32_t kNoiseEventSize = 192;
constexpr uint32_t kOffSender = 16;
constexpr uint32_t kOffTags = 24;
constexpr uint32_t kTagsBytes = 64;  // 4 x 16 B
constexpr uint32_t kOffPos = 104;
constexpr uint32_t kOffRange = 120;
constexpr uint32_t kOffAwareness = 128;
constexpr uint32_t kOffFlags = 136;
constexpr int64_t kSneakingBit = 3;  // shifted from 0 to 3!

constexpr uint32_t kEtcSize = 16;
constexpr uint32_t kOffEtcTags = 4;

constexpr uint32_t kDynSize = 0x520;
constexpr uint32_t kOffLastPos = 0x410;
constexpr uint32_t kOffReactPos = 0x424;
constexpr uint32_t kOffNoiseEnt = 0x3A0;
constexpr uint32_t kOffSuspType = 0x260;
constexpr uint32_t kOffSuspTime = 0x268;
constexpr int64_t kNoiseEnumVal = 4;  // shifted from 1 to 4!

constexpr uintptr_t kEnumNoiseFlags = 0x101;
constexpr uintptr_t kEnumSuspType = 0x102;

bool g_tick = true;
uintptr_t g_world = 0x4000;
bool g_refl_noise = true;
bool g_refl_dyn = true;
bool g_refl_take_off = true;

struct FakeEnemy {
    bool has_dyn = true;
    uint8_t dyn[kDynSize] = {};
};
std::map<KilnEntity, FakeEnemy> g_enemies;
std::set<KilnEntity> g_others;

// Sender EntityTagContainer blob: header at +kOffEtcTags holds {rel_offset, count}, followed by up to 6 16-byte tags.
struct FakeEtcBlob {
    uint8_t bytes[128] = {};
};
std::map<KilnEntity, FakeEtcBlob> g_etc;

bool on_tick() { return g_tick; }
uintptr_t world() { return g_world; }
bool entity_exists(KilnEntity e) { return e && g_world && (g_enemies.count(e) || g_others.count(e)); }

void* component(KilnEntity e, uint32_t hash, uint32_t* size) {
    if (size) *size = 0;
    if (!g_world || hash != H::Dyn) return nullptr;
    auto it = g_enemies.find(e);
    if (it == g_enemies.end() || !it->second.has_dyn) return nullptr;
    if (size) *size = kDynSize;
    return it->second.dyn;
}

bool seh_read(const void* p, void* out, size_t n) {
    if (!p) return false;
    std::memcpy(out, p, n);
    return true;
}

bool type_info(std::string_view qname, TypeInfo* out, std::string* err) {
    if (qname == "keen::ecs::NoiseEvent") {
        if (!g_refl_noise) { *err = "missing NoiseEvent"; return false; }
        out->qname = std::string(qname);
        out->size = kNoiseEventSize;
        out->record = 1;
        return true;
    }
    if (qname == "keen::ecs::EntityTagContainer") {
        out->qname = std::string(qname);
        out->size = kEtcSize;
        out->record = 2;
        return true;
    }
    if (qname == "keen::ecs::DynamicEnemy01BehaviorState") {
        if (!g_refl_dyn) { *err = "missing DynamicEnemy01BehaviorState"; return false; }
        out->qname = std::string(qname);
        out->size = kDynSize;
        out->record = 3;
        return true;
    }
    if (qname == "keen::ecs::StartFlyingEvent" && g_refl_take_off) {
        out->qname = std::string(qname);
        out->size = 24;
        out->record = 4;
        return true;
    }
    *err = "unknown type";
    return false;
}

bool field_layout(const TypeInfo& t, std::string_view name, uint32_t* offset, uint32_t* size) {
    if (t.qname == "keen::ecs::NoiseEvent") {
        if (name == "senderId") { *offset = kOffSender; *size = 4; return true; }
        if (name == "senderEntityTags") { *offset = kOffTags; *size = kTagsBytes; return true; }
        if (name == "position") { *offset = kOffPos; *size = 12; return true; }
        if (name == "range") { *offset = kOffRange; *size = 4; return true; }
        if (name == "awareness") { *offset = kOffAwareness; *size = 4; return true; }
        if (name == "flags") { *offset = kOffFlags; *size = 1; return true; }
        return false;
    }
    if (t.qname == "keen::ecs::StartFlyingEvent") {
        *offset = 12;
        *size = 4;
        return name == "targetId";
    }
    if (t.qname == "keen::ecs::EntityTagContainer") {
        if (name == "tags") { *offset = kOffEtcTags; *size = 8; return true; }
        return false;
    }
    if (t.qname == "keen::ecs::DynamicEnemy01BehaviorState") {
        if (name == "lastNoisePosition") { *offset = kOffLastPos; *size = 12; return true; }
        if (name == "reactToNoisePosition") { *offset = kOffReactPos; *size = 12; return true; }
        if (name == "noiseEntityId") { *offset = kOffNoiseEnt; *size = 4; return true; }
        return false;
    }
    return false;
}

bool resolve_path(const TypeInfo& t, std::string_view path, FieldRef* out, std::string* err) {
    if (t.qname == "keen::ecs::NoiseEvent" && path == "flags") {
        out->offset = kOffFlags;
        out->bytes = 1;
        out->kind = VKind::Flags;
        out->enum_type = kEnumNoiseFlags;
        return true;
    }
    if (t.qname == "keen::ecs::DynamicEnemy01BehaviorState") {
        if (path == "awarenessData.lastSuspiciousEventType") {
            out->offset = kOffSuspType;
            out->bytes = 1;
            out->kind = VKind::Enum;
            out->enum_type = kEnumSuspType;
            return true;
        }
        if (path == "awarenessData.lastSuspiciousPositionUpdate") {
            out->offset = kOffSuspTime;
            out->bytes = 8;
            out->kind = VKind::Time;
            return true;
        }
    }
    *err = "unknown path";
    return false;
}

bool enum_value(uintptr_t enum_type, std::string_view name, int64_t* out) {
    if (enum_type == kEnumNoiseFlags && name == "IsSneaking") { *out = kSneakingBit; return true; }
    if (enum_type == kEnumSuspType && name == "Noise") { *out = kNoiseEnumVal; return true; }
    return false;
}
}  // namespace kcr

namespace {
using namespace kcr;
int checks = 0, failures = 0;
#define CHECK(c) do { ++checks; if (!(c)) { ++failures; std::printf("FAIL %s:%d: %s\n", __FILE__, __LINE__, #c); } } while (0)

uint32_t g_program_state = KILN_PROGRAM_ACTIVE;
uint32_t g_noise_state = KILN_PROGRAM_ACTIVE;
const void* KILN_CALL fake_template_component(KilnEntity entity, uint32_t hash, uint32_t* size) {
    if (size) *size = 0;
    if (hash != H::EntityTagContainer) return nullptr;
    auto it = g_etc.find(entity);
    if (it == g_etc.end()) return nullptr;
    if (size) *size = sizeof it->second.bytes;
    return it->second.bytes;
}

KilnResult KILN_CALL fake_program_info(KilnHandle h, KilnWorldProgramInfo* out) {
    out->state = (h == g_noise_prog) ? g_noise_state : g_program_state;
    return KILN_OK;
}

struct EmittedEvent {
    uint32_t hash = 0;
    uint32_t size = 0;
    std::vector<uint8_t> bytes;
};
std::vector<EmittedEvent> g_emitted;
int64_t g_prog_time = 9876543210LL;

KilnResult KILN_CALL fake_gf_call(KilnOwner, uint32_t id, KilnCallFrame* f) {
    namespace gf = kiln::gate::functions;
    if (id == gf::gameplay::jobEventBuffer::kStableId) {
        gf::detail::write_ret<void*>(f, reinterpret_cast<void*>(0xBEEF));
        return KILN_OK;
    }
    if (id == gf::gameplay::jobProgramId::kStableId) {
        gf::detail::write_ret<uint16_t>(f, 7u);
        return KILN_OK;
    }
    if (id == gf::gameplay::emitEvent::kStableId) {
        const uint32_t h = gf::detail::read_arg<uint32_t, 1>(f);
        const uint32_t sz = gf::detail::read_arg<uint32_t, 2>(f);
        EmittedEvent ev;
        ev.hash = h;
        ev.size = sz;
        ev.bytes.assign(sz, 0xCC);
        g_emitted.push_back(std::move(ev));
        gf::detail::write_ret<void*>(f, g_emitted.back().bytes.data());
        return KILN_OK;
    }
    if (id == gf::gameplay::programTime::kStableId) {
        int64_t* dst = gf::detail::read_arg<int64_t*, 1>(f);
        if (dst) *dst = g_prog_time;
        return KILN_OK;
    }
    return KILN_ERR_UNAVAILABLE;
}

void run_step() {
    alignas(16) uint64_t iter[8] = {0, 0x5678, 0, 0, 0, 0, 0, 0};
    noise_each(nullptr, iter, 0, nullptr);
}

void reset_all() {
    std::lock_guard lock(g_mu);
    g_noise_queue.clear();
    g_noise_pending.store(false, std::memory_order_release);
    g_noise_range_warned = false;
    g_noise_awareness_warned = false;
    g_noise_queue_warned = false;
    g_noise_layout = {};
    g_noise_logged = false;
    g_last_noise_layout = {};
    g_last_noise_logged = false;
    g_enemies.clear();
    g_others.clear();
    g_etc.clear();
    g_emitted.clear();
    g_tick = true;
    g_world = 0x4000;
    g_refl_noise = true;
    g_refl_dyn = true;
    g_program_state = KILN_PROGRAM_ACTIVE;
    g_noise_state = KILN_PROGRAM_ACTIVE;
}

void test_make_noise_validation_and_emission() {
    reset_all();
    KilnCreatureNoiseRequest req{};
    req.size = sizeof req;
    req.position = {12.5, 4.0, -8.25};
    req.range = 25.0f;
    req.awareness = 0.1f;

    // Validation
    CHECK(program_make_noise(nullptr) == KILN_ERR_INVALID_ARGUMENT);
    auto bad = req; bad.size = 12;
    CHECK(program_make_noise(&bad) == KILN_ERR_INVALID_ARGUMENT);
    bad = req; bad.range = 0.0f;
    CHECK(program_make_noise(&bad) == KILN_ERR_INVALID_ARGUMENT);
    bad = req; bad.range = -5.0f;
    CHECK(program_make_noise(&bad) == KILN_ERR_INVALID_ARGUMENT);
    bad = req; bad.awareness = -0.1f;
    CHECK(program_make_noise(&bad) == KILN_ERR_INVALID_ARGUMENT);
    bad = req; bad.position.x = std::numeric_limits<double>::quiet_NaN();
    CHECK(program_make_noise(&bad) == KILN_ERR_INVALID_ARGUMENT);
    bad = req; bad.position.x = 1e40;  // overflows float32 to +Inf
    CHECK(program_make_noise(&bad) == KILN_ERR_INVALID_ARGUMENT);
    bad = req; bad.position.z = -2e6;  // outside safe world coordinate range
    CHECK(program_make_noise(&bad) == KILN_ERR_INVALID_ARGUMENT);
    bad = req; bad.flags = 2;
    CHECK(program_make_noise(&bad) == KILN_ERR_INVALID_ARGUMENT);
    bad = req; bad.reserved = 1;
    CHECK(program_make_noise(&bad) == KILN_ERR_INVALID_ARGUMENT);

    // Off-tick refusal
    g_tick = false;
    CHECK(program_make_noise(&req) == KILN_ERR_WRONG_THREAD);
    g_tick = true;

    // Reflection missing -> UNAVAILABLE
    g_refl_noise = false;
    CHECK(program_make_noise(&req) == KILN_ERR_UNAVAILABLE);
    g_refl_noise = true;

    // Anonymous noise with sneaking flag
    req.flags = KILN_NOISE_SNEAKING;
    CHECK(program_make_noise(&req) == KILN_OK);
    run_step();
    CHECK(g_emitted.size() == 1);
    const auto& ev = g_emitted[0];
    CHECK(ev.hash == 0xd079d101u && ev.size == kNoiseEventSize);
    int64_t ts = 0; std::memcpy(&ts, ev.bytes.data(), 8);
    CHECK(ts == g_prog_time);
    uint32_t sender = 99; std::memcpy(&sender, ev.bytes.data() + kOffSender, 4);
    CHECK(sender == 0);
    float pos[3]{}; std::memcpy(pos, ev.bytes.data() + kOffPos, 12);
    CHECK(pos[0] == 12.5f && pos[1] == 4.0f && pos[2] == -8.25f);
    float rng = 0, aw = 0;
    std::memcpy(&rng, ev.bytes.data() + kOffRange, 4);
    std::memcpy(&aw, ev.bytes.data() + kOffAwareness, 4);
    CHECK(rng == 25.0f && aw == 0.1f);
    CHECK(ev.bytes[kOffFlags] == (1u << kSneakingBit));
    // All tag bytes zeroed
    bool all_zero = true;
    for (uint32_t i = 0; i < kTagsBytes; ++i) if (ev.bytes[kOffTags + i] != 0) all_zero = false;
    CHECK(all_zero);

    // Sourced noise copies EntityTagContainer BlobArray tags on tick thread, surviving sender despawn
    g_emitted.clear();
    const KilnEntity sender_id = 42;
    g_others.insert(sender_id);
    auto& blob = g_etc[sender_id];
    const int32_t rel = 16;   // data begins at kOffEtcTags + 16 = 20
    const uint32_t cnt = 2;   // 2 tags = 32 bytes
    std::memcpy(blob.bytes + kOffEtcTags, &rel, 4);
    std::memcpy(blob.bytes + kOffEtcTags + 4, &cnt, 4);
    for (int i = 0; i < 32; ++i) blob.bytes[kOffEtcTags + rel + i] = static_cast<uint8_t>(0x10 + i);

    req.source = sender_id;
    req.flags = 0;
    req.awareness = 0.5f;
    CHECK(program_make_noise(&req) == KILN_OK);
    // Despawn sender before sim step runs
    g_etc.erase(sender_id);
    g_others.erase(sender_id);
    run_step();
    CHECK(g_emitted.size() == 1);
    const auto& ev2 = g_emitted[0];
    std::memcpy(&sender, ev2.bytes.data() + kOffSender, 4);
    CHECK(sender == sender_id && ev2.bytes[kOffFlags] == 0);
    bool tags_match = true;
    for (uint32_t i = 0; i < 32; ++i) if (ev2.bytes[kOffTags + i] != static_cast<uint8_t>(0x10 + i)) tags_match = false;
    for (uint32_t i = 32; i < kTagsBytes; ++i) if (ev2.bytes[kOffTags + i] != 0) tags_match = false;
    CHECK(tags_match);

    // Range > 50 m and awareness > 1.0 each warn once per world and still emit cleanly
    g_logs.clear();
    g_emitted.clear();
    auto loud = req;
    loud.source = 0;
    loud.range = 120.0f;
    loud.awareness = 2.5f;
    CHECK(program_make_noise(&loud) == KILN_OK);
    CHECK(program_make_noise(&loud) == KILN_OK);
    auto count_logs = [](const char* needle) {
        size_t n = 0;
        for (const auto& s : g_logs) if (s.find(needle) != std::string::npos) ++n;
        return n;
    };
    CHECK(count_logs("tested 50 m") == 1);
    CHECK(count_logs("tested 1.0") == 1);
    run_step();
    CHECK(g_emitted.size() == 2);

    // World stop clears pending noise queue (no cross-world leak) and resets one-time warnings
    g_emitted.clear();
    CHECK(program_make_noise(&req) == KILN_OK);
    KilnWorldEvent stop{};
    stop.size = sizeof stop;
    stop.event = KILN_WORLD_STOPPING;
    stop.kind = KILN_WORLD_SERVER;
    world_event(&stop, nullptr);
    run_step();
    CHECK(g_emitted.empty());
    CHECK(program_make_noise(&loud) == KILN_OK);
    CHECK(count_logs("tested 50 m") == 2);
    CHECK(count_logs("tested 1.0") == 2);
    run_step();
    g_emitted.clear();

    // Dedicated noise program refused/inactive leaves kiln_creatures commands active while MakeNoise returns UNAVAILABLE
    g_noise_state = KILN_PROGRAM_REFUSED;
    CHECK(program_commands_active());
    CHECK(!program_noise_active());
    CHECK(program_make_noise(&req) == KILN_ERR_UNAVAILABLE);
    g_noise_state = KILN_PROGRAM_ACTIVE;
}

// The take-off of circle orders: one StartFlyingEvent per creature and step, where the build's reflection puts the target;
// nothing on a step without one, and nothing across worlds.
void test_take_off() {
    reset_all();
    g_logs.clear();
    g_take_off_slot = 1;
    alignas(16) uint64_t iter[8] = {0, 0x5678, 0, 0, 0, 0, 0, 0};
    auto run = [&] { take_off_each(nullptr, iter, 0, nullptr); };
    g_refl_take_off = false;
    CHECK(!program_take_off_active() && !program_take_off_active());
    CHECK(g_logs.size() == 1 && g_logs[0].find("StartFlyingEvent") != std::string::npos);  // said once
    g_refl_take_off = true;
    g_take_off_tried = false;
    CHECK(program_take_off_active());
    run();
    CHECK(g_emitted.empty());
    program_take_off(42);
    program_take_off(43);
    program_take_off(42);
    run();
    run();
    CHECK(g_emitted.size() == 2);
    for (size_t i = 0; i < g_emitted.size(); ++i) {
        const auto& ev = g_emitted[i];
        int64_t at = 0;
        uint32_t rest = 1, target = 0, tail = 1;
        std::memcpy(&at, ev.bytes.data(), 8);
        std::memcpy(&rest, ev.bytes.data() + 8, 4);
        std::memcpy(&target, ev.bytes.data() + 12, 4);
        std::memcpy(&tail, ev.bytes.data() + 16, 4);
        CHECK(ev.hash == 0xabdb7892u && ev.size == 24 && at == g_prog_time && rest == 0 && target == 42 + i && tail == 0);
    }
    g_emitted.clear();
    program_take_off(42);
    KilnWorldEvent stop{};
    stop.size = sizeof stop;
    stop.event = KILN_WORLD_STOPPING;
    stop.kind = KILN_WORLD_SERVER;
    world_event(&stop, nullptr);
    run();
    CHECK(g_emitted.empty());
    g_program_state = KILN_PROGRAM_REFUSED;
    CHECK(!program_take_off_active());
    g_program_state = KILN_PROGRAM_ACTIVE;
}

void test_last_noise_readback() {
    reset_all();
    const KilnEntity enemy = 100, wildlife = 200, player = 7;
    g_enemies[enemy].has_dyn = true;
    g_enemies[wildlife].has_dyn = false;
    g_others.insert(player);

    KilnCreatureLastNoise out{};
    out.size = sizeof out;

    // Validation & thread & missing world/entity
    CHECK(program_last_noise(enemy, nullptr) == KILN_ERR_INVALID_ARGUMENT);
    KilnCreatureLastNoise tiny{}; tiny.size = 8;
    CHECK(program_last_noise(enemy, &tiny) == KILN_ERR_INVALID_ARGUMENT);
    g_tick = false;
    CHECK(program_last_noise(enemy, &out) == KILN_ERR_WRONG_THREAD);
    g_tick = true;
    CHECK(program_last_noise(999, &out) == KILN_ERR_NOT_FOUND);
    g_world = 0;
    CHECK(program_last_noise(enemy, &out) == KILN_ERR_NOT_FOUND);
    g_world = 0x4000;

    // Reflection missing -> UNAVAILABLE
    g_refl_dyn = false;
    CHECK(program_last_noise(enemy, &out) == KILN_ERR_UNAVAILABLE);
    g_refl_dyn = true;

    // Wildlife (no DynamicEnemy01BehaviorState) -> OK with flags == 0
    CHECK(program_last_noise(wildlife, &out) == KILN_OK && out.flags == 0);

    // Unheard enemy (zeroed fields) -> OK with flags == 0
    CHECK(program_last_noise(enemy, &out) == KILN_OK && out.flags == 0);

    // Heard noise: write shifted DynamicEnemy01BehaviorState fields
    auto& d = g_enemies[enemy].dyn;
    const float lp[3] = {10.5f, 2.0f, -3.5f};
    const float rp[3] = {11.0f, 2.0f, -3.0f};
    const uint8_t susp_t = static_cast<uint8_t>(kNoiseEnumVal);
    const int64_t susp_time = 555000000LL;
    std::memcpy(d + kOffLastPos, lp, 12);
    std::memcpy(d + kOffReactPos, rp, 12);
    std::memcpy(d + kOffNoiseEnt, &player, 4);
    d[kOffSuspType] = susp_t;
    std::memcpy(d + kOffSuspTime, &susp_time, 8);

    out = {}; out.size = sizeof out;
    CHECK(program_last_noise(enemy, &out) == KILN_OK);
    CHECK(out.flags == (KILN_CREATURE_NOISE_HEARD | KILN_CREATURE_NOISE_LATEST_SUSPICION | KILN_CREATURE_NOISE_HAS_REACT_POS));
    CHECK(out.source == player);
    CHECK(out.position.x == 10.5 && out.position.y == 2.0 && out.position.z == -3.5);
    CHECK(out.react_position.x == 11.0 && out.react_position.y == 2.0 && out.react_position.z == -3.0);
    CHECK(out.last_suspicious_time == susp_time);

    // Later non-noise suspicion clears LATEST_SUSPICION while keeping HEARD
    d[kOffSuspType] = static_cast<uint8_t>(kNoiseEnumVal + 1);
    out = {}; out.size = sizeof out;
    CHECK(program_last_noise(enemy, &out) == KILN_OK);
    CHECK((out.flags & KILN_CREATURE_NOISE_HEARD) != 0 && (out.flags & KILN_CREATURE_NOISE_LATEST_SUSPICION) == 0);

    // Despawned source entity clears source and sets SOURCE_GONE
    g_others.erase(player);
    out = {}; out.size = sizeof out;
    CHECK(program_last_noise(enemy, &out) == KILN_OK);
    CHECK(out.source == 0 && (out.flags & KILN_CREATURE_NOISE_SOURCE_GONE) != 0);
}
}  // namespace

int main() {
    static KilnWorldApi world_api{};
    world_api.header = {sizeof world_api, KILN_WORLD_VERSION};
    world_api.program_info = &fake_program_info;
    world_api.template_component = &fake_template_component;
    W = &world_api;
    g_cmd_prog = 1;
    g_cmd_ok = true;
    g_noise_prog = 2;
    g_noise_ok = true;
    g_noise_slot = 1;
    g_noise_hash = ecs_hash("NoiseEvent");

    static KilnGateFunctionsApi gf_api{};
    gf_api.header = {sizeof gf_api, KILN_GATE_FUNCTIONS_VERSION};
    gf_api.call = &fake_gf_call;
    kiln::gate::functions::detail::g_api.store(&gf_api, std::memory_order_release);

    test_make_noise_validation_and_emission();
    test_last_noise_readback();
    test_take_off();

    std::printf("noise_test: %d checks, %d failures\n", checks, failures);
    return failures ? 1 : 0;
}
