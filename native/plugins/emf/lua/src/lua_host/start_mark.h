// SPDX-License-Identifier: MIT
// Private kiln.emf.start_mark v1 between kiln-emf and the bundled Lua host: Kiln's crash guard around one script's load,
// so a script that takes the game down is skipped alone and the other Lua mods still run. kiln-emf hands the table to
// lua.dll's export kiln_emf_start_mark_v1 before emf_mod_load. No addition to EmfApi; without the table (EMF's own core,
// or an older Kiln) every script just loads.
#pragma once

#include <atomic>
#include <cstdint>

namespace emf::lua {

struct StartMarkApi {
    uint32_t size;
    uint32_t version;  // 1
    // Null: load the script; its start is written down until end(*ticket). Else why it is not loaded (a constant text).
    const char* (*begin)(const char* id, const wchar_t* folder, uint64_t* ticket);
    void (*end)(uint64_t ticket);
};

inline std::atomic<const StartMarkApi*> g_start_mark{nullptr};

// One script's load: made before its first line runs, gone when the load returns.
class ScriptStartMark {
public:
    ScriptStartMark(const char* id, const wchar_t* folder) : api_(g_start_mark.load(std::memory_order_acquire)) {
        if (api_) skipped_ = api_->begin(id, folder, &ticket_);
    }
    ~ScriptStartMark() {
        if (api_ && ticket_) api_->end(ticket_);
    }
    ScriptStartMark(const ScriptStartMark&) = delete;
    ScriptStartMark& operator=(const ScriptStartMark&) = delete;
    const char* skipped() const { return skipped_; }  // null: load it

private:
    const StartMarkApi* api_;
    uint64_t ticket_ = 0;
    const char* skipped_ = nullptr;
};

}  // namespace emf::lua
