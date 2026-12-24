// SPDX-License-Identifier: MIT
// kiln.content registry stage: what gamedata_bootpatch.cpp's resources-ready apply asks of the registry (slices S10, S11).
// Plain hooks set by kiln-content.dll (boot_bridge.cpp, from stage::bind_service): the resource patches' unit links none of
// the registry's code, so its host tests run it as before without the hooks (nothing of the registry runs then).
//   run      the stage, before any patch of this start is written: the old documents are the old-path writes below it;
//            answers the resources the registry writes (restart fields)
//   write    the registry's writes on one resource's copy, after the old documents (evaluated over what they left there)
//   fronts   (0.2.0-dev.32) what the apply did with each front-end document the stage handed it, just before finish
//   finish   what each boot field became; registry.json, phase START, the ready callbacks
// Threads: set() once when the DLL binds; the hooks run on the resources-ready thread.
#pragma once
#include <atomic>
#include <functional>
#include <set>
#include <string>
#include <vector>

#include "nlohmann/json.hpp"
#include "stage.h"

namespace kc::registry::boothook {

// One old document of the published boot plan, as the stage reads it.
struct OldDoc {
    std::string mod, key;
    KilnAssetKey res{};
    std::string type;
    std::vector<std::pair<std::string, nlohmann::json>> sets;  // "set": path -> value or op
    // the paths of `sets` that write a reference (a GUID or a name): the registry reads no value of them and has no edit for them
    std::set<std::string> refs;
    struct List {
        char op = 0;  // 'x' clear, 'r' replace, 'a' append, 'd' remove by condition (EMBER #22: no values; its conditions name game members)
        std::string path;
        std::vector<nlohmann::json> values;
    };
    std::vector<List> lists;
    // dev.32 R3c: a template's component edits ('+' addComponents, 'c' copyComponents, '-' removeComponents) and the
    // component each names: the older writers below a hasComponent field (storage.craftingStock: EMBER's copy)
    std::vector<std::pair<char, std::string>> components;
    // The Gate (G4, DESIGN 3.2): the generation of the document's mod as the stage has it (stage.h Runner::generation_of). 0: built
    // before the Gate, an old path below every registry edit (a front-end candidate); 1: built for the Gate, its values are its
    // mod's registry edits (old_writes gives them as one batch, stage.cpp takes them into the mod's input).
    uint8_t generation = 0;
    // EMBER #11: the document says "personal": true (gamedata_bootpatch.cpp DocPatch::personal; a dedicated server skips such a
    // document before this, so only a client's plan hands one over). Everything the stage makes of it applies here as before and
    // counts in no join output (compose.h OldWrite::personal).
    bool personal = false;
};

struct Hooks {
    std::function<std::vector<stage::BootResource>(const std::vector<OldDoc>&)> run;
    std::function<size_t(const KilnAssetKey& key, const std::string& type, std::vector<uint8_t>* copy, const stage::BootResource& rb,
                         std::vector<stage::BootOutcome>* outcomes, std::vector<std::string>* notes)>
        write;
    std::function<void(const std::vector<stage::BootOutcome>&)> finish;
    // the restart fields of the hooks registries (one BootResource of type model::kHooksType, no resource): Kiln's hooks take the
    // values (limits.h); returns how many were set
    std::function<size_t(const stage::BootResource& rb, std::vector<stage::BootOutcome>* outcomes, std::vector<std::string>* notes)> hooks;
    // The front-end documents of this start (stage.h FrontEnd, BootResource::front) as the apply decided them, told just before
    // finish. An apply that does not call it leaves every front-end the resource patch's (stage.cpp finish).
    std::function<void(const std::vector<stage::FrontEnd>&)> fronts;
    std::function<std::string(const std::string&, const void*, size_t, const std::vector<uint8_t>&, bool)> reward_copy_refusal;
};

inline std::atomic<const Hooks*>& slot() {
    static std::atomic<const Hooks*> s{nullptr};
    return s;
}
inline void set(const Hooks* h) { slot().store(h, std::memory_order_release); }
inline const Hooks* get() { return slot().load(std::memory_order_acquire); }

// The documents the registry's boot back-end may write itself (front-ends): since the Gate's front-ends were widened (G4) every
// boot document of a mod built before the Gate: a data pack's "gearRules" (gear.h, "gearRules@<file>"), an OnBoot or blocks
// file resource patch (its name), Kiln's base rules ("baseRules/<name>", gamedata_bootpatch.cpp rule_docs). Whether the
// registry writes one is decided per document (old_writes: every value one proven boot field, else it stays a resource
// patch, named) and by its bytes at each start (gamedata_bootpatch.cpp apply: the same bytes both ways, or the old path).
inline bool front_end_key(const std::string&) { return true; }
inline bool front_end(const OldDoc& d) { return d.generation == 0 && front_end_key(d.key); }
// The source of a mod built for the Gate's boot document as its registry edits (registry.json's rows): "boot:<key>".
inline std::string edits_source(const std::string& key) { return "boot:" + key; }

// The old documents' identity for the plan cache (plan_cache.h; stage.h Runner::run old_key): a SHA-256 over every document's mod,
// key, resource, type, sets and list ops, its generation and personal marker, and the front-end candidates. Empty: a value Kiln cannot write as JSON (then the start
// composes its edits every time).
std::string docs_key(const std::vector<OldDoc>& docs, const std::set<std::string>& fronts);

// The bridge's own functions (boot_bridge.cpp), host-tested on their own.
std::string reward_copy_refusal(const std::string& type, const void* before, size_t len, const std::vector<uint8_t>& copy, bool wide);
std::vector<OldWrite> old_writes(const std::vector<OldDoc>& docs, model::Model& m, const std::set<std::string>* fronts = nullptr);
size_t write(const KilnAssetKey& key, const std::string& type, std::vector<uint8_t>* copy, const stage::BootResource& rb,
             std::vector<stage::BootOutcome>* outcomes, std::vector<std::string>* notes);

}  // namespace kc::registry::boothook
