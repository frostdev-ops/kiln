// SPDX-License-Identifier: MIT
// kiln.profile v1 (abi/services/kiln_profile.h): the profile this process booted with, read once by profile.cpp.
// Answered in safe idle too (KilnApi.service special-cases it), so early native mods and the managed host can read it.
#include "../profile.h"

#include <memory>
#include <mutex>
#include <vector>

#include "../image.h"
#include "../launch.h"
#include "../mod_inventory.h"
#include "service.h"

namespace kiln::profile {
namespace {

KilnStr s(const std::string& v) { return KilnStr{v.data(), v.size()}; }

struct StateStamp {
    bool sf_exists = false;
    uintmax_t sf_size = 0;
    int64_t sf_mtime = 0;
    bool sfi_exists = false;
    uintmax_t sfi_size = 0;
    int64_t sfi_mtime = 0;
    bool operator==(const StateStamp&) const = default;
};

StateStamp read_state_stamp(const std::filesystem::path& state_dir) {
    StateStamp st;
    if (state_dir.empty()) return st;
    auto probe = [](const std::filesystem::path& p, bool& ex, uintmax_t& sz, int64_t& mt) {
        std::error_code ec;
        if (!std::filesystem::is_regular_file(p, ec)) return;
        ex = true;
        sz = std::filesystem::file_size(p, ec);
        if (ec) sz = 0;
        const auto wt = std::filesystem::last_write_time(p, ec);
        if (!ec) mt = wt.time_since_epoch().count();
    };
    probe(state_dir / "shroudforge.json", st.sf_exists, st.sf_size, st.sf_mtime);
    probe(state_dir / "sfi.json", st.sfi_exists, st.sfi_size, st.sfi_mtime);
    return st;
}

std::mutex g_known_mu;
bool g_known_built = false;
StateStamp g_known_stamp{};
// Retain every built buffer for the life of the process so previously returned KilnStr pointers remain valid.
std::vector<std::unique_ptr<std::string>> g_known_store;

bool read_hosted_mods_flag() {
    std::string raw;
    if (!kiln::read_file(kiln::paths().kiln / "kiln.json", &raw)) return true;
    try {
        const auto doc = nlohmann::json::parse(kiln::jsonc_to_json(raw));
        if (doc.is_object() && doc.contains("mods") && doc["mods"].is_object() &&
            doc["mods"].contains("hosted") && doc["mods"]["hosted"].is_boolean())
            return doc["mods"]["hosted"].get<bool>();
    } catch (...) {
    }
    return true;
}

KilnStr KILN_CALL p_known_mods() {
    std::lock_guard lock(g_known_mu);
    const StateStamp now_stamp = read_state_stamp(kiln::paths().state);
    if (!g_known_built || now_stamp != g_known_stamp) {
        const State& st = state();
        mod_inventory::Inputs in;
        in.profile_mode = st.mode;
        in.profile_dropins = st.dropins;
        if (st.mode == KILN_PROFILE_ACTIVE || st.mode == KILN_PROFILE_ONCE) in.profile_json = st.text;
        for (uint32_t k = 0; k < KILN_PROFILE_KINDS; ++k)
            for (const auto& e : st.mods[k])
                in.profile_entries.push_back({kind_name(k), e.id, e.version, e.path, e.enabled});
        for (uint32_t k = 0; k < kEngineKindCount; ++k)
            for (const auto& e : st.engine_mods[k])
                in.profile_entries.push_back({kEngineKinds[k], e.id, e.version, e.path, e.enabled});
        in.side = kiln::image().side;
        in.launch_backend = kiln::launch::backend();
        in.hosted_server_mods = read_hosted_mods_flag();
        in.game_dir = kiln::paths().game;
        in.kiln_dir = kiln::paths().kiln;
        in.state_dir = kiln::paths().state;
        in.current_pid = static_cast<uint32_t>(GetCurrentProcessId());
        g_known_store.push_back(std::make_unique<std::string>(mod_inventory::to_json(mod_inventory::collect(in))));
        g_known_stamp = now_stamp;
        g_known_built = true;
    }
    return s(*g_known_store.back());
}

uint32_t KILN_CALL p_mode() { return state().mode; }
KilnStr KILN_CALL p_id() { return s(state().id); }
KilnStr KILN_CALL p_name() { return s(state().name); }
uint64_t KILN_CALL p_generation() { return state().generation; }

uint32_t KILN_CALL p_count(uint32_t kind) {
    return kind < KILN_PROFILE_KINDS ? static_cast<uint32_t>(state().mods[kind].size()) : 0;
}

KilnResult KILN_CALL p_get(uint32_t kind, uint32_t index, KilnProfileMod* out) {
    if (!out || out->size < sizeof(KilnProfileMod)) return KILN_ERR_INVALID_ARGUMENT;
    if (kind >= KILN_PROFILE_KINDS || index >= state().mods[kind].size()) return KILN_ERR_NOT_FOUND;
    const Entry& e = state().mods[kind][index];
    out->kind = kind;
    out->id = s(e.id);
    out->version = s(e.version);
    out->path = s(e.path);
    out->enabled = e.enabled ? 1u : 0u;
    out->reserved = 0;
    return KILN_OK;
}

uint32_t KILN_CALL p_dropins() { return state().dropins; }
KilnStr KILN_CALL p_config_dir() { return s(state().config_dir); }
KilnStr KILN_CALL p_data_dir() { return s(state().data_dir); }
KilnStr KILN_CALL p_json() { return s(state().text); }

const KilnProfileApi kTable = {
    {sizeof(KilnProfileApi), KILN_PROFILE_VERSION},
    &p_mode, &p_id, &p_name, &p_generation, &p_count, &p_get, &p_dropins, &p_config_dir, &p_data_dir, &p_json,
    &p_known_mods,
};

}  // namespace

const KilnProfileApi* table() { return &kTable; }

}  // namespace kiln::profile

KILN_SERVICE(profile, KILN_PROFILE_SERVICE, KILN_PROFILE_VERSION, &kiln::profile::kTable, nullptr);
