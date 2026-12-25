// SPDX-License-Identifier: MIT
// Execute the production hooks of GlideSteer's turn factor and held-forward dive (glide_input.cpp) on fake frames of the
// game's two places, with the real rule snapshots (rules.cpp's store and counters). First of all: no rule, no hook.
#define KILN_RULES_HOST_TEST
#include "rules.cpp"
#include "glide_input.cpp"
#include "fake_gf.h"

#include <string>
#include <vector>

namespace {
int failures = 0;
bool throw_lookup = false;
void check(bool ok, const char* why) { std::printf("%s %s\n", ok ? "PASS" : "FAIL", why); failures += !ok; }
uint32_t local = 0;
bool turn_feature = true, dive_feature = true;
kiln_rules_test::GfHost g_gf;
int entity_fn = 0, other_fn = 0;  // stand in for the game's functions
uintptr_t dive_context_target = 0;

bool KILN_CALL feature(KilnStr n) {
    const std::string s(n.ptr, n.len);
    return (turn_feature && s == "rules.glide_turn") || (dive_feature && s == "rules.glide_dive");
}
KilnResult KILN_CALL symbol(KilnStr n, uintptr_t* out) {
    const std::string s(n.ptr, n.len);
    if (s == "rules/GlideTurnStep") *out = 0x5000;
    else if (s == "rules/GlideDiveArm") *out = 0x6000;
    else if (s == "rules/GlideDiveEntityId") *out = dive_context_target;
    else if (s == "rules/GlideSteerEntityId" || s == "world/CurrentEntityId") *out = reinterpret_cast<uintptr_t>(&entity_fn);
    else return KILN_ERR_NOT_FOUND;
    return KILN_OK;
}
constexpr int64_t kCtxSlot = 0x1670, kPlayerInputSlot = 0x10, kMotionSlot = 0x58, kReady = 0xe0;
KilnResult KILN_CALL constant(KilnStr n, int64_t* out) {
    const std::string s(n.ptr, n.len);
    if (s == "rules/rot.ctx") *out = kCtxSlot;
    else if (s == "rules/rot.player_input") *out = kPlayerInputSlot;
    else if (s == "rules/glide_dive.motion") *out = kMotionSlot;
    else if (s == "rules/motion.glide_dive_ready") *out = kReady;
    else return KILN_ERR_NOT_FOUND;
    return KILN_OK;
}
const void* KILN_CALL service(KilnStr n, uint32_t) {
    return std::string_view(n.ptr, n.len) == KILN_GATE_FUNCTIONS_SERVICE ? g_gf.table() : nullptr;
}
void set_rule(uint32_t e, const KilnRulesPlayer* rule) { store(g_players[e], rule); }
KilnRulesPlayer steer_rule(float turn, bool dive) {
    auto r = kDefault;
    r.flags = KILN_RULES_GLIDE_STEER;
    r.glide_turn = turn;
    r.glide_options = dive ? KILN_RULES_GLIDE_DIVE_ON_HELD : 0u;
    return r;
}

// actor_rotation at the held yaw step: the frame's context and player input slots
float turn(uint32_t entity, float step, bool player = true) {
    static int input = 0;
    alignas(16) static uint8_t frame[0x2000];
    std::memset(frame, 0, sizeof frame);
    uint8_t* rbp = frame + 0x100;
    void* ctx = &entity;
    const void* pi = player ? &input : nullptr;
    std::memcpy(rbp + kCtxSlot, &ctx, sizeof ctx);
    std::memcpy(rbp + kPlayerInputSlot, &pi, sizeof pi);
    KilnRegisters r{};
    r.rbp = reinterpret_cast<uintptr_t>(rbp);
    std::memcpy(r.xmm7.bytes, &step, sizeof step);
    const float lanes[3] = {11.0f, 12.0f, 13.0f};
    std::memcpy(r.xmm7.bytes + 4, lanes, sizeof lanes);
    kiln_rules_glide_input::kBody[kiln_rules_glide_input::kTurn](r);
    if (std::memcmp(r.xmm7.bytes + 4, lanes, sizeof lanes) != 0) return -12345.0f;  // only the low lane may change
    float out = 0;
    std::memcpy(&out, r.xmm7.bytes, sizeof out);
    return out;
}

// player_control_locomotion after its gliding check, then its own test of the byte and the forward axis as it does them
struct Character {
    uint32_t entity = 3;
    alignas(16) uint8_t motion[0x200]{};
    uint8_t after_hook = 0;  // the byte as the hook left it, before the program's own test
    // one step with the stick's forward axis at `z`: the axis the program hands on
    float step(bool gliding, float z, uintptr_t high_bits = 0) {
        alignas(16) uint8_t frame[0x200]{};
        uint8_t* rbp = frame + 0x80;
        uint8_t* m = motion;
        std::memcpy(rbp + kMotionSlot, &m, sizeof m);
        KilnRegisters r{};
        r.rbp = reinterpret_cast<uintptr_t>(rbp);
        r.r13 = reinterpret_cast<uintptr_t>(&entity);
        r.rax = high_bits | (gliding ? 1u : 0u);
        kiln_rules_glide_input::kBody[kiln_rules_glide_input::kDive](r);
        after_hook = motion[kReady];
        // the game: not gliding clears the byte; a stick at or under half sets it; until then forward is capped at 0
        if (!gliding) {
            motion[kReady] = 0;
            return z;
        }
        if (motion[kReady]) return z;
        if (!(0.5f < z)) {
            motion[kReady] = 1;
            return z;
        }
        return z < 0.0f ? z : 0.0f;
    }
};

// A take-off with Forward held, let go and pressed again: what the program hands on, step by step
std::vector<float> flight(Character& c) {
    std::vector<float> path;
    path.push_back(c.step(false, 1.0f));
    for (float z : {1.0f, 1.0f, 1.0f, 0.0f, 1.0f, 1.0f, -1.0f}) path.push_back(c.step(true, z));
    path.push_back(c.step(false, 1.0f));
    path.push_back(c.step(true, 1.0f));
    return path;
}
}  // namespace

bool kiln_rules_bridge::program_rules(void* ctx, KilnRulesPlayer* out) {
    if (throw_lookup) throw 1;
    const uint32_t e = *static_cast<uint32_t*>(ctx);
    if (e == 0) return false;
    if (rules_of(e, out)) return true;
    return local_rules(out) && e == local;
}

int main() {
    namespace in = kiln_rules_glide_input;
    KilnApi api{};
    api.size = sizeof api;
    api.service = &service;
    api.feature = &feature;
    api.symbol = &symbol;
    api.constant = &constant;
    g_gf.custom_resolve = [](std::string_view name, uintptr_t* out) {
        return symbol(KilnStr{name.data(), name.size()}, out) == KILN_OK;
    };
    g_gf.custom_feature = [](std::string_view name) { return feature(KilnStr{name.data(), name.size()}); };
    g_gf.rebuild();
    dive_context_target = reinterpret_cast<uintptr_t>(&entity_fn);

    // ---- nobody uses the rule: nothing in the game ----
    std::string off;
    turn_feature = dive_feature = false;
    check(in::install(&api, 0, off) == 0 && off.find("rules.glide_turn") != std::string::npos &&
              off.find("rules.glide_dive") != std::string::npos,
          "without the features nothing is available and status says why");
    turn_feature = dive_feature = true;
    off.clear();
    const int installs = kiln::test::installs, revokes = kiln::test::revokes;
    constexpr uint32_t kBoth = KILN_RULES_HOOK2_GLIDE_TURN | KILN_RULES_HOOK2_GLIDE_DIVE;
    check(in::install(&api, 0, off) == kBoth && off.empty() && kiln::test::installs == installs,
          "with them both are available and nothing is hooked at boot");
    {
        auto steer = steer_rule(2, true);
        set_rule(3, &steer);
        check(in::tick() == 0 && kiln::test::installs == installs, "before the first world: no hook even with a rule");
        set_rule(3, nullptr);
    }
    in::world_started();
    check(in::tick() == 0 && kiln::test::installs == installs, "no rule set: no hook");
    {
        auto other = steer_rule(1, false);  // steering as before these members
        set_rule(6, &other);
        check(in::tick() == 0 && kiln::test::installs == installs, "GlideSteer without them hooks neither");
        other = steer_rule(3, true);
        other.flags = KILN_RULES_GLIDE_BOOST;  // without the steering neither counts
        set_rule(6, &other);
        check(in::tick() == 0 && kiln::test::installs == installs, "the values without GlideSteer hook neither");
        set_rule(6, nullptr);
    }
    check(dive_context_target != reinterpret_cast<uintptr_t>(&other_fn), "stubs differ");
    dive_context_target = reinterpret_cast<uintptr_t>(&other_fn);
    off.clear();
    check(in::install(&api, 0, off) == KILN_RULES_HOOK2_GLIDE_TURN && off.find("rules.glide_dive") != std::string::npos,
          "a context register that does not go to CurrentEntityId turns that hook off alone");
    dive_context_target = reinterpret_cast<uintptr_t>(&entity_fn);
    off.clear();
    in::install(&api, 0, off);
    in::world_started();

    // ---- each hook while a rule set asks for it ----
    auto fast = steer_rule(2, false);
    set_rule(3, &fast);
    check(in::tick() == 1 && in::turn_placed() && !in::dive_placed() && kiln::test::installs == installs + 1,
          "a turn factor: the turn's hook alone");
    set_rule(3, nullptr);
    check(in::tick() == 1 && !in::turn_placed() && kiln::test::revokes == revokes + 1, "the last rule gone: it comes out");
    auto dives = steer_rule(1, true);
    set_rule(5, &dives);
    check(in::tick() == 1 && in::dive_placed() && !in::turn_placed() && kiln::test::installs == installs + 2,
          "DiveOnHeldForward: the dive's hook alone");
    set_rule(3, &fast);
    check(in::tick() == 1 && in::dive_placed() && in::turn_placed(), "both while both are asked for");

    // ---- turning ----
    check(turn(3, 0.02f) == 0.04f && turn(3, -0.02f) == -0.04f && turn(3, 0.0f) == 0.0f, "the yaw step, times the factor");
    check(turn(4, 0.02f) == 0.02f && turn(5, 0.02f) == 0.02f, "a player without a factor turns as the game does");
    check(turn(3, 0.02f, false) == 0.02f, "what is no player is left alone");
    {
        auto slow = steer_rule(0.25f, false);
        set_rule(4, &slow);
        check(turn(4, 0.04f) == 0.01f, "a factor under 1 turns slower");
        auto huge = steer_rule(3e38f, false);
        set_rule(4, &huge);
        check(turn(4, 0.001f) == 3e38f * 0.001f && turn(4, 10.0f) == 10.0f, "large is taken; past a float the game's step stands");
        set_rule(4, nullptr);
    }
    check(in::turns() == 4, "changed steps are counted");
    {
        auto odd = steer_rule(-1, false);
        set_rule(4, &odd);
        check(turn(4, 0.02f) == -0.02f, "a factor below 0 turns the other way");
        odd = steer_rule(0, false);
        set_rule(4, &odd);
        check(turn(4, 0.02f) == 0.02f, "a 0 nobody marked as set says nothing");
        odd.glide_options = KILN_RULES_GLIDE_TURN_SET;
        set_rule(4, &odd);
        check(turn(4, 0.02f) == 0.0f && turn(4, -0.02f) == 0.0f, "a set 0 does not turn");
        set_rule(3, nullptr);
        in::tick();
        check(in::turn_placed(), "a set 0 alone asks for the hook");
        set_rule(3, &fast);
        set_rule(4, nullptr);
    }

    // ---- the plane's stick, read where the glide step finds it ----
    {
        alignas(16) uint8_t it[0x100]{}, input[0x40]{}, actor_input[0x40]{}, motion[0x200]{};
        const auto before = L;
        L.input_stick = 0x20, L.move_z = 0x10, L.glide_motion = 0xf8, L.dive_ready = kReady;
        uint8_t* m = motion;
        std::memcpy(it + L.glide_motion, &m, sizeof m);
        const float pressed[2] = {0.25f, 1.0f};
        std::memcpy(input + L.input_stick, pressed, sizeof pressed);
        auto forward = [&](float move, uint8_t ready, const uint8_t* ai) {
            std::memcpy(actor_input + L.move_z, &move, sizeof move);
            motion[kReady] = ready;
            float out[2] = {};
            read_plane_stick(it, input, ai, out);
            return out[0] == 0.25f ? out[1] : -100.0f;
        };
        check(forward(0, 0, actor_input) == 1.0f, "the game holds back a forward from before the glide: the plane dives by it");
        check(forward(1, 1, actor_input) == 1.0f && forward(0, 1, actor_input) == 0.0f, "a mod's hold centres it");
        check(forward(0, 1, nullptr) == 1.0f, "no ActorInput: as pressed");
        L.move_z = L.glide_motion = L.dive_ready = -1;
        float out[2] = {};
        read_plane_stick(it, input, actor_input, out);
        check(out[1] == 1.0f, "a build without the offsets: as pressed");
        L = before;
    }

    // ---- diving on a held forward ----
    {
        Character game, rule;
        game.entity = 4;
        rule.entity = 5;
        const std::vector<float> a = flight(game), b = flight(rule);
        check(a == std::vector<float>{1, 0, 0, 0, 0, 1, 1, -1, 1, 0}, "the game: held forward waits until it has been let go");
        check(b == std::vector<float>{1, 1, 1, 1, 0, 1, 1, -1, 1, 1}, "with the rule it dives from the first step, in every glide");
        Character other;
        other.entity = 3;  // the turn rule alone
        check(flight(other) == a, "a player without the switch: the game's");
        Character high;
        high.entity = 5;
        high.step(false, 1.0f, 0xABCDEF00u);
        check(high.after_hook == 0, "only al answers 'gliding': nothing is written for one that is not");
    }

    // ---- the server world and a joined player's game: the same input, the same path ----
    {
        std::vector<float> server, player;
        Character s, p;
        auto both = steer_rule(1.5f, true);
        set_rule(3, &both);
        set_rule(5, nullptr);
        s.entity = 3;
        for (int i = 0; i < 64; ++i) server.push_back(turn(3, 0.001f * static_cast<float>(i - 32)));
        for (float v : flight(s)) server.push_back(v);
        set_rule(3, nullptr);
        local = 9;
        store(g_local, &both);
        p.entity = 9;
        for (int i = 0; i < 64; ++i) player.push_back(turn(9, 0.001f * static_cast<float>(i - 32)));
        for (float v : flight(p)) player.push_back(v);
        check(server == player && server[0] == 0.001f * -32.0f * 1.5f, "the same path step by step");
        store(g_local, nullptr);
        local = 0;
    }

    // ---- a fault leaves the game's own ----
    set_rule(3, &fast);
    set_rule(5, &dives);
    in::tick();
    {
        const uint64_t before = in::faults();
        throw_lookup = true;
        Character c;
        c.entity = 5;
        check(turn(3, 0.02f) == 0.02f && c.step(true, 1.0f) == 0.0f && in::faults() == before + 2, "a fault counts, the game's stands");
        throw_lookup = false;
    }
    set_rule(3, nullptr);
    set_rule(5, nullptr);
    check(in::tick() == 1 && !in::turn_placed() && !in::dive_placed(), "no rule left: both out");

    // ---- a hook that cannot be placed ----
    off.clear();
    in::install(&api, 0, off);
    in::world_started();
    set_rule(3, &fast);
    set_rule(5, &dives);
    kiln::test::fail_target = 0x5000;
    check(in::tick() == -1 && !in::turn_placed() && in::dive_placed() && in::lost() == KILN_RULES_HOOK2_GLIDE_TURN,
          "one hook failing takes only its own rule away");
    check(in::tick() == 0, "and it is not tried again");
    kiln::test::fail_target = 0;
    set_rule(3, nullptr);
    set_rule(5, nullptr);

    std::printf("%s\n", failures ? "FAILED" : "all passed");
    return failures ? 1 : 0;
}
