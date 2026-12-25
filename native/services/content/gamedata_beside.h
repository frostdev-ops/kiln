// SPDX-License-Identifier: MIT
// The id the game keeps beside some of its references (docs/re/resources.md): one place for every writer of a reference.
#pragma once

#include <algorithm>
#include <cstring>
#include <string>
#include <vector>

#include "gamedata.h"

namespace kc::gd::beside {

inline std::string folded(std::string s) {
    for (char& c : s)
        if (c >= 'A' && c <= 'Z') c = static_cast<char>(c - 'A' + 'a');
    return s;
}
inline std::string last_member(const std::string& path) {  // without its index
    const size_t dot = path.find_last_of('.');
    const std::string last = dot == std::string::npos ? path : path.substr(dot + 1);
    return last.substr(0, last.find('['));
}
// The ids the game keeps beside its references, each the FNV-1a of the reference's 16 bytes, 0 for none. The game mostly reads the
// id and never the reference (a drop table's stack, a recipe, a station: docs/re/resources.md), so a reference written alone would
// change nothing. The members (any case) and their ids, from the game's types and data: every struct with both has this pair, and
// no value of the game's says otherwise.
inline constexpr struct {
    const char *ref, *id;
} kBeside[] = {
    {"sequence", "sequenceId"},
    {"deathsequence", "deathSequenceId"},
    {"program", "programId"},
    {"perkreferences", "perkIds"},
    {"itemref", "item"},
    {"itemref", "itemId"},
    {"itemrefs", "items"},
    {"requireditemref", "requiredItem"},
    {"activeskillunlockref", "activeSkillUnlock"},
    {"type", "typeId"},
    {"type", "craftingPropId"},
    {"workshop", "workshopId"},
    {"workshopguid", "workshopId"},
    {"buff", "buffId"},
    {"material", "materialId"},
    {"materialref", "materialId"},
    {"materialoverride", "materialFeedbackId"},
    {"collisionfeedbackmaterial", "materialFeedbackId"},
    {"product", "productId"},
    {"product", "id"},
    {"commerceproduct", "commerceProductId"},
    {"characterpresetreference", "characterPresetId"},
    {"categoryref", "category"},
    {"defaultanimation", "defaultAnimationStateId"},
    {"pose", "poseId"},
    {"animation", "animationHash"},
    {"additivereferenceanimation", "additiveReferenceAnimationHash"},
    {"rootmotionanimation", "rootMotionAnimationHash"},
};
// Where the id of the reference at `path` may be: the first of these that is a plain 4-byte number (an id in a struct of its own
// is that struct's one member). None is: nothing follows this reference.
inline std::vector<std::string> of(const std::string& path) {
    const size_t dot = path.find_last_of('.');
    const std::string head = dot == std::string::npos ? "" : path.substr(0, dot + 1);
    const size_t index = path.find('[', head.size());
    const std::string at = index == std::string::npos ? "" : path.substr(index), name = folded(last_member(path));
    std::vector<std::string> out;
    for (const auto& b : kBeside)
        if (name == b.ref)
            for (const char* in : {"", ".id", ".value"}) out.push_back(head + b.id + at + in);
    return out;
}
// Whether `path` names one of those ids (any case, in a struct of its own too): what a rule that names one itself is remembered by.
inline bool names_an_id(const std::string& path) {
    auto is = [](const std::string& member) {
        const std::string name = folded(member);
        for (const auto& b : kBeside)
            if (name == folded(b.id)) return true;
        return false;
    };
    const std::string last = folded(last_member(path));
    const size_t dot = path.find_last_of('.');
    return is(last) || (last == "value" && dot != std::string::npos && is(last_member(path.substr(0, dot))));
}
// The id of the reference `ref` where the game's reference is `was` with the id `id`: the game's own for the game's reference, 0 for
// none (an id that was never the reference's stays: a collider without a material of its own holds its template's), else its hash.
inline uint32_t value(const uint8_t ref[16], const uint8_t was[16], uint32_t id) {
    if (std::memcmp(ref, was, 16) == 0) return id;
    if (std::all_of(ref, ref + 16, [](uint8_t b) { return !b; })) return id == fnv1a(was, 16) ? 0 : id;
    return fnv1a(ref, 16);
}
// Whether the id at `path` followed its reference before 0.2.0-dev.33.33 too (with programId, which no rule names, and a logic
// graph's typeId).
inline bool followed_before(const std::string& path) {
    const std::string last = folded(last_member(path));
    return last == "sequenceid" || last == "perkids";
}
inline bool is_id(const Field& f) { return f.vt == KILN_CV_INT && f.enum_kind == KILN_CONTENT_PLAIN && f.bytes == 4; }

}  // namespace kc::gd::beside
