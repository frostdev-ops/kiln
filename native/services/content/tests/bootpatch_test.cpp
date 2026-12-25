// SPDX-License-Identifier: MIT
// Real collector and apply, with fake boot/assets tables, a few made-up types and an 8-byte resource. No game or Wine.
#include "../gamedata_bootpatch.cpp"
#include <cstdarg>
#include <cstdio>
#include <stdexcept>
#include <unistd.h>
namespace kc {
const KilnApi* g_api = nullptr;
KilnOwner g_owner = 7;
std::vector<std::pair<int, std::string>> logs;
void logf(int level, const char* fmt, ...) {
    char text[4096];
    va_list args;
    va_start(args, fmt);
    std::vsnprintf(text, sizeof text, fmt, args);
    va_end(args);
    logs.emplace_back(level, text);
}
std::vector<std::filesystem::path> g_mod_dirs;  // gear_rule_files() gives one
std::vector<std::filesystem::path> mod_folder_list() { return g_mod_dirs; }
// "fixture" is the patched resource; any other text a GUID of its own (by its length), "bad" none
bool guid_parse(const std::string& s, uint8_t out[16]) {
    if (s == "bad") return false;
    if (s.size() == 36 && s[8] == '-') {  // a GUID as written, one hex digit repeated (reference_sets): that digit twice, 16 times
        std::memset(out, (s[0] <= '9' ? s[0] - '0' : (s[0] | 32) - 'a' + 10) * 17, 16);
        return true;
    }
    std::memset(out, s == "fixture" ? 1 : static_cast<int>(2 + s.size() % 200), 16);
    return true;
}
std::string guid_text(const uint8_t* g) { return g[0] == 1 ? "fixture" : "g" + std::to_string(g[0]); }
uint32_t fnv1a(const void*, size_t) { return 1; }
namespace gd {
// The types (g_types: the exe's reflection is readable). "fixture" {value: u32 at 0, list: BlobArray<u32>}; a template
// {name, components}; components Alpha {x, steps: BlobArray<u32>}, Beta, CurrentTransform below keen::ecs::Component.
bool g_types = false;
TType scalar, resource, list_u32, tmpl, var_list, variant, comp_base, alpha, beta, transform;
// reference_sets: a reference, a drop-table reference, a plain GUID, a list of references, "cast" {sequence, sequenceId}, an id in
// a struct of its own and "reffy" {mat, cast, perkReferences, perkIds, objectId, cfg (a variant), itemRef, item, type, typeId}
TType refty, table_ref, guidty, list_ref, cast, id_struct, reffy;
const TType* TType::resolved() const { return this; }
const TType* TType::inner() const { return reinterpret_cast<const TType*>(inner_rec); }
const TField* TType::field(const std::string& n) const {
    for (const TField& f : fields) if (f.name == n) return &f;
    for (const TField& f : fields) if (folded(f.name) == folded(n)) return &f;
    return nullptr;
}
const TType* TField::type() const { return reinterpret_cast<const TType*>(type_rec); }
const TType* type_named(const std::string& name) {
    if (name == "fixture") return &resource;
    if (name == "reffy") return g_types ? &reffy : nullptr;
    if (name == "keen::ecs::TemplateResource") return &tmpl;
    if (!g_types) return nullptr;
    if (name == "keen::ItemInfo") return &resource;
    for (const TType* t : {&comp_base, &alpha, &beta, &transform}) if (t->name == name) return t;
    return nullptr;
}
bool leaf_of(const TType* t, Field* f) {
    if (t == &refty || t == &table_ref || t == &guidty) {
        f->bytes = 16, f->vt = KILN_CV_GUID, f->ref = t != &guidty, f->type_name = t->name;
        return true;
    }
    if (t != &scalar) return false;
    f->bytes = 4; f->vt = KILN_CV_INT; return true;
}
// "value" and every other path: the u32 at the resource's start; "missing...": no such member; "past...": no such element;
// "empty...[*]": an empty list
bool resolve(Root, Node root, const std::string& path, std::vector<Resolved>* out, std::string* err, bool*) {
    if (path.rfind("missing", 0) == 0) return *err = "no member missing", false;
    if (path.rfind("past", 0) == 0 || path.rfind("empty", 0) == 0) return true;
    if (root.t == &reffy) {
        static const std::map<std::string, std::pair<const TType*, size_t>> at = {
            {"mat", {&refty, 0}},           {"cast.sequence", {&refty, 32}}, {"cast.sequenceId", {&scalar, 48}},
            {"perkReferences[0]", {&refty, 52}}, {"perkIds[0]", {&scalar, 68}}, {"objectId", {&guidty, 72}},
            {"cfg.ref", {&refty, 88}},      {"itemRef", {&refty, 104}},      {"item", {&scalar, 120}},
            {"type", {&refty, 124}},        {"typeId", {&id_struct, 140}},   {"typeId.id", {&scalar, 140}}};
        const auto it = at.find(path);
        if (it == at.end()) return *err = "no member " + path, false;
        out->push_back({});
        out->back().node = {it->second.first, root.addr + it->second.second}, out->back().path = path;
        return true;
    }
    Resolved r{}; r.node = {&scalar, root.addr}; r.path = path; out->push_back(r); return true;
}
gjson leaf_json(const Field&, const uint8_t* b, bool) { uint32_t n; std::memcpy(&n, b, 4); return n; }  // baserules.hpp's reads (no base rule here)
bool parse_leaf(const Field&, const gjson& v, const uint8_t*, uint8_t* out, bool* reset, std::string* err) {
    if (!v.is_number()) return *err = "not a number", false;
    uint32_t n = v.get<uint32_t>(); std::memcpy(out, &n, 4); *reset = false; return true;
}
// The structural edits have their own test (bootstruct_test.cpp). Here each leaves a mark in the resource's second u32:
// removing Alpha +100, adding Beta +1000, appending to "list" +10000; removing "Stuck", adding "Broken" and appending to "bad" fail, "huge" grows the copy over 64 MiB.
std::vector<std::string> trace;  // the structural edits in the order they were made
void mark(std::vector<uint8_t>* b, uint32_t add) { uint32_t v; std::memcpy(&v, b->data() + 4, 4); v += add; std::memcpy(b->data() + 4, &v, 4); }
bool boot_remove_components(const TType*, const std::vector<std::string>& names, std::vector<uint8_t>* b, size_t* n, std::string* err) {
    *n = 0;
    trace.push_back("remove");
    for (const auto& x : names) {
        if (x == "Stuck") return *err = "\"removeComponents\": Stuck cannot go", false;
        if (x == "Alpha") mark(b, 100), ++*n;
    }
    return true;
}
bool boot_add_components(const TType*, const std::vector<std::string>& names, std::vector<uint8_t>* b, size_t* n, std::string* err) {
    *n = 0;
    trace.push_back("add");
    for (const auto& x : names) {
        if (x == "Broken") return *err = "\"addComponents\": \"Broken\" cannot be added", false;
        if (x == "Beta") mark(b, 1000), ++*n;
    }
    return true;
}
// villager combat bodies' collider merge (since 0.2.0-dev.31.33): not exercised here (mergecolliders_test.cpp is its test)
bool boot_merge_colliders(const TType*, const MergeSource&, std::vector<uint8_t>*, size_t* n, std::string*, size_t, size_t*) { return *n = 0, true; }
bool boot_copy_components(const TType*, const std::vector<CopySource>& copies, std::vector<uint8_t>* b, size_t* n, std::string* err, size_t) {
    *n = 0;
    for (const auto& c : copies) {
        trace.push_back("copy " + c.brief);
        if (c.brief == "Broken") return *err = "\"copyComponents\": Broken: the template has no Broken", false;
        if (!c.data) return *err = "\"copyComponents\": MissingResource", false;
        mark(b, 100000), ++*n;
    }
    return true;
}
bool boot_clear(Root, const TType*, const std::string& path, std::vector<uint8_t>* b, size_t* n, std::string* err) {
    trace.push_back("clear " + path);
    if (path == "bad") return *err = "\"clear\": bad is not a list", false;
    mark(b, 1000000), *n = 1;
    return true;
}
// EMBER #22: a list remove (its bytes: bootstruct_test.cpp); the trace shows its place in the order of the edits
bool boot_remove(Root, const TType*, const std::string& path, const gjson&, const std::vector<gjson>&, std::vector<uint8_t>*, size_t* n, std::string* err) {
    trace.push_back("remove " + path);
    if (path == "bad") return *err = "\"remove\": bad is not a list", false;
    *n = 1;
    return true;
}
bool boot_replace(Root, const TType*, const std::string& path, const std::vector<gjson>& v, std::vector<uint8_t>* b, size_t* n, std::string* err) {
    trace.push_back("replace " + path);
    if (path == "bad") return *err = "\"replace\": bad is not a list", false;
    mark(b, 10000000), *n = v.size();
    return true;
}
bool boot_append(Root, const TType*, const std::string& path, const std::vector<gjson>&, bool, std::vector<uint8_t>* b, size_t* n, std::string* err,
                 size_t* first) {
    if (first) *first = 2;  // "list" holds 2 elements: an append adds element 2
    trace.push_back("append " + path);
    *n = 0;
    if (path == "bad") return *err = "\"append\": bad: not a list", false;
    if (path == "huge") b->resize((64u << 20) + 16), *n = 1;
    else if (path == "list") mark(b, 10000), *n = 1;
    return true;
}
}
}
namespace {
using namespace kc;
int checks = 0, put_count = 0;
uint32_t put_flags = 0;  // the last put's flags
bool put_fail = false;
struct Res { uint32_t value, marks; } vanilla{10, 0}, patched{};
size_t patched_len = 0;
const void* active = nullptr;
std::string row_text;
struct Fault { std::string mod, key, reason; };
std::vector<Fault> faults;
KilnBootApiV1 boot{};
KilnAssetsApi asset{};
KilnCapsApi caps{};
KilnApi api{};
uint32_t process_side = KILN_SIDE_CLIENT;
std::string issue_reason();
void check(bool ok, const char* why) { if (!ok) throw std::runtime_error(std::string(why) + " [" + issue_reason() + "]"); ++checks; }
std::string str(KilnStr s) { return std::string(s.ptr, s.len); }
bool has(const std::string& s, const std::string& part) { return s.find(part) != std::string::npos; }
const void* KILN_CALL service(KilnStr name, uint32_t) {
    if (str(name) == KILN_BOOT_SERVICE) return &boot;
    if (str(name) == KILN_ASSETS_SERVICE) return &asset;
    if (str(name) == KILN_CAPS_SERVICE) return &caps;
    return nullptr;
}
KilnBootPreparedV1 prepare(nlohmann::json ir, KilnBootIssueV1* issue) {
    const std::string text = ir.dump();
    KilnBootPrepareInputV1 in{sizeof(in), 1, 1, {text.data(), text.size()}};
    KilnBootPreparedV1 out{}; out.size = sizeof(out);
    check(prepare_boot(nullptr, &in, &out, issue) == KILN_OK, "collector result");
    return out;
}
nlohmann::json envelope() {
    return {{"owners", {{{"id", "a"}}, {{"id", "b"}}, {{"id", "empty"}}}},
        {"collectors", {{"patches", {
            {{"owner", "a"}, {"key", "one"}, {"document", {{"resource", "fixture"}, {"type", "fixture"}, {"set", {{"value", 42}}}}}},
            {{"owner", "b"}, {"key", "two"}, {"document", {{"resource", "fixture"}, {"type", "fixture"}, {"set", {{"value", 42}}}}}}
        }}}}};
}
// documents of mods a and b (in that order), each {owner, key, document}
nlohmann::json docs_of(std::initializer_list<std::tuple<const char*, const char*, nlohmann::json>> docs) {
    nlohmann::json list = nlohmann::json::array();
    for (const auto& [owner, key, doc] : docs) list.push_back({{"owner", owner}, {"key", key}, {"document", doc}});
    return {{"owners", {{{"id", "a"}}, {{"id", "b"}}}}, {"collectors", {{"patches", list}}}};
}
nlohmann::json plain(nlohmann::json body) { body["resource"] = "fixture"; body["type"] = "fixture"; return body; }
nlohmann::json templ(nlohmann::json body) { body["resource"] = "fixture"; body["type"] = "keen::ecs::TemplateResource"; return body; }
KilnBootIssueV1 issue{};
std::string issue_reason() { return issue.reason; }
// prepare only: true when the plan is accepted (issue holds the refusal otherwise)
bool accepted(const nlohmann::json& e) {
    issue = {}; issue.size = sizeof(issue);
    auto p = prepare(e, &issue);
    if (p.ok) p.destroy(p.plan);
    return p.ok;
}
bool refused(const nlohmann::json& e, const char* mod, const std::string& part) {
    return !accepted(e) && std::string(issue.mod_id) == mod && has(issue.reason, part);
}
// prepare and apply: the resource the game would read is in `patched` (put_count counts the puts)
void run(const nlohmann::json& e) {
    faults.clear(); put_count = 0; patched = {}; patched_len = 0;
    issue = {}; issue.size = sizeof(issue);
    auto p = prepare(e, &issue);
    if (!p.ok) throw std::runtime_error(std::string("the plan is refused: ") + issue.mod_id + "/" + issue.key + ": " + issue.reason);
    ++checks;
    active = p.plan;
    apply(nullptr);
    active = nullptr;
    p.destroy(p.plan);
}

void types() {
    using namespace gd;
    auto rec = [](const TType& t) { return reinterpret_cast<uintptr_t>(&t); };
    scalar.name = "uint32", scalar.kind = K_U32, scalar.size = 4;
    list_u32.name = "keen::BlobArray<uint32>", list_u32.kind = K_BLOBARRAY, list_u32.size = 8, list_u32.inner_rec = rec(scalar);
    resource.name = "fixture", resource.brief = "fixture", resource.kind = K_STRUCT, resource.size = 8;
    resource.fields = {{"value", rec(scalar), 0}, {"list", rec(list_u32), 0}};
    variant.name = "keen::BlobVariant", variant.kind = K_BLOBVAR, variant.size = 12;
    var_list.name = "keen::BlobArray<keen::BlobVariant>", var_list.kind = K_BLOBARRAY, var_list.size = 8, var_list.inner_rec = rec(variant);
    tmpl.name = "keen::ecs::TemplateResource", tmpl.brief = "TemplateResource", tmpl.kind = K_STRUCT, tmpl.size = 8;
    tmpl.fields = {{"name", 0, 0}, {"components", rec(var_list), 0}};
    comp_base.name = "keen::ecs::Component", comp_base.brief = "Component", comp_base.kind = K_STRUCT, comp_base.size = 1;
    auto comp = [&](TType& t, const char* brief, uint32_t hash) {
        t.name = std::string("keen::ecs::") + brief, t.brief = brief, t.kind = K_STRUCT, t.size = 8, t.hash = hash, t.inner_rec = rec(comp_base);
    };
    comp(alpha, "Alpha", 0xa1);
    alpha.fields = {{"x", rec(scalar), 0}, {"steps", rec(list_u32), 0}};
    comp(beta, "Beta", 0xb2);
    beta.fields = {{"y", rec(scalar), 0}};
    comp(transform, "CurrentTransform", 0xd4);
    refty.name = "keen::ObjectReference<keen::RenderMaterialResource>", refty.kind = K_REF, refty.size = 16;
    table_ref.name = "keen::ecs::DefaultInventoryReference", table_ref.kind = K_REF, table_ref.size = 16;
    guidty.name = "keen::Guid", guidty.kind = K_GUID, guidty.size = 16;
    list_ref.name = "keen::BlobArray<keen::PerkReference>", list_ref.kind = K_BLOBARRAY, list_ref.size = 8, list_ref.inner_rec = rec(refty);
    cast.name = "keen::Cast", cast.kind = K_STRUCT, cast.size = 20;
    cast.fields = {{"sequence", rec(refty), 0}, {"sequenceId", rec(scalar), 16}};
    id_struct.name = "keen::LogicEntityTypeId", id_struct.kind = K_STRUCT, id_struct.size = 4, id_struct.fields = {{"id", rec(scalar), 0}};
    reffy.name = "reffy", reffy.brief = "reffy", reffy.kind = K_STRUCT, reffy.size = 144;
    reffy.fields = {{"mat", rec(refty), 0},       {"cast", rec(cast), 32},      {"perkReferences", rec(list_ref), 52},
                    {"perkIds", rec(list_u32), 68}, {"objectId", rec(guidty), 72}, {"cfg", rec(variant), 88},
                    {"itemRef", rec(refty), 104},   {"item", rec(scalar), 120},    {"type", rec(refty), 124}, {"typeId", rec(id_struct), 140}};
    alpha.fields.push_back({"table", rec(table_ref), 0});
}

// A "set" of a reference (what the walker says of a target is faked here: bootrefs_test.cpp is its test): what prepare takes
// and refuses, what is written and what follows it, two mods, and what the registry stage is told.
std::vector<uint8_t> g_refs_vanilla(144, 7), g_refs_patched;
const KilnAssetsApi* g_read_through = nullptr;
gd::BootRef fake_reference(const Field&, const std::string& text, gd::BootNames*) {
    gd::BootRef r;
    g_read_through = gd::early_reads;
    if (text == "none") return r;
    if (!guid_parse(text, r.guid)) r.error = "no template named " + text;
    else if (text[0] == 'e') r.warning = "that target is not there";
    else if (text[0] == 'f') r.note = "nothing can check that target";
    return r;
}
bool fake_identity(const std::string& member) { return member == "objectId"; }
const gd::BootRefHooks kFakeRefs{&fake_identity, &fake_reference};

// a flags member set by names, where the start's data view shows the flags as a list: the bytes decide
void flags_against_view() {
    std::vector<Seg> segs;
    std::string err, why;
    check(segments("flags", &segs, &err), "a flags path");
    const nlohmann::json view = {{"flags", {"A"}}};
    Walk w;
    walk(view, segs, 0, "", &w);
    check(set_verdict(w, nlohmann::json::array({"B"}), &why) == Seen::Unknown, "a list on a list is left to the write");
    check(set_verdict(w, nlohmann::json(3), &why) == Seen::Refused, "a number on a list is refused as before");
}

void reference_sets() {
    using nlohmann::json;
    auto guid = [](char d) {
        std::string s(36, d);
        for (const int at : {8, 13, 18, 23}) s[static_cast<size_t>(at)] = '-';
        return s;
    };
    const std::string A = guid('a'), B = guid('b');
    auto doc = [](const json& sets) { return json{{"resource", "reffy-resource"}, {"type", "reffy"}, {"set", sets}}; };
    auto one = [&](const json& sets) { return accepted(docs_of({{"a", "k", doc(sets)}})); };
    auto both = [&](const json& a, const json& b) { return docs_of({{"a", "k1", doc(a)}, {"b", "k2", doc(b)}}); };
    auto bytes_at = [](size_t at, uint8_t v) {
        if (g_refs_patched.size() < at + 16) return false;
        for (size_t i = 0; i < 16; ++i)
            if (g_refs_patched[at + i] != v) return false;
        return true;
    };
    auto u32_at = [](size_t at) {
        uint32_t v = 0;
        if (g_refs_patched.size() >= at + 4) std::memcpy(&v, g_refs_patched.data() + at, 4);
        return v;
    };
    auto said = [](int level, const char* text) {
        return std::count_if(logs.begin(), logs.end(), [&](const auto& line) { return line.first == level && has(line.second, text); });
    };
    auto vanilla_id = [](size_t at, uint32_t v) { std::memcpy(g_refs_vanilla.data() + at, &v, 4); };
    gd::g_types = true;
    // without the walker there is no check of a target: a reference is refused, as before references
    gd::boot_ref_hooks = nullptr;
    check(!one({{"mat", A}}) && has(issue.reason, "NotScalar") && has(issue.reason, "set scalar members"), "no walker, no references");
    gd::boot_ref_hooks = &kFakeRefs;

    check(one({{"mat", A}}) && one({{"mat", "none"}}) && one({{"mat", {{"set", A}}}}), "a GUID, none, {set}");
    check(!one({{"mat", 5}}) && has(issue.reason, "a reference takes a GUID"), "a number is no reference");
    check(!one({{"mat", {{"mul", 2}}}}) && has(issue.reason, "a reference takes a GUID"), "nor an operation");
    check(!one({{"objectId", A}}) && has(issue.reason, "identity"), "an identity field is read-only");
    check(refused(docs_of({{"a", "k", templ({{"set", {{"Alpha.table", A}}}})}}), "a", "drop table"), "a game template keeps its drop table");

    run(docs_of({{"a", "k1", doc({{"mat", A}})}}));
    check(put_count == 1 && faults.empty() && bytes_at(0, 0xaa) && g_refs_patched[32] == 7, "the reference is written, nothing else");
    check(g_read_through == &asset && gd::early_reads == nullptr, "the walker reads through kiln.assets, and only while it checks");
    run(docs_of({{"a", "k1", doc({{"mat", "none"}})}}));
    check(put_count == 1 && bytes_at(0, 0), "none clears it");
    // the id beside a reference follows it (fnv1a here is 1), also one in a struct of its own
    run(docs_of({{"a", "k1", doc({{"cast.sequence", A}, {"perkReferences[0]", B}})}}));
    check(faults.empty() && bytes_at(32, 0xaa) && u32_at(48) == 1 && bytes_at(52, 0xbb) && u32_at(68) == 1, "sequenceId and perkIds follow");
    run(docs_of({{"a", "k1", doc({{"itemRef", A}, {"type", B}})}}));
    check(faults.empty() && bytes_at(104, 0xaa) && u32_at(120) == 1 && bytes_at(124, 0xbb) && u32_at(140) == 1, "item and typeId.id follow");
    // no reference: the id is 0, when it was this reference's; an id from elsewhere (a collider's, its template's material) stays
    vanilla_id(48, 1), vanilla_id(120, 1);
    run(docs_of({{"a", "k1", doc({{"cast.sequence", "none"}, {"itemRef", "none"}, {"perkReferences[0]", "none"}})}}));
    check(faults.empty() && bytes_at(32, 0) && u32_at(48) == 0 && bytes_at(104, 0) && u32_at(120) == 0, "the id of no reference is 0");
    check(bytes_at(52, 0) && u32_at(68) == 0x07070707, "an id that was not the reference's stays");
    vanilla_id(48, 0x07070707), vanilla_id(120, 0x07070707);
    // and it is the game's own that says so, not what an earlier patch of the mod left (as for a data rule)
    const std::vector<uint8_t> game = g_refs_vanilla;
    std::fill_n(g_refs_vanilla.begin() + 32, 16, uint8_t(0));  // no sequence, its id from elsewhere
    run(docs_of({{"a", "k1", doc({{"cast.sequence", A}})}, {"a", "k2", doc({{"cast.sequence", "none"}})}}));
    check(faults.empty() && bytes_at(32, 0) && u32_at(48) == 0x07070707, "none after the mod's own reference: the game's id from elsewhere is back");
    g_refs_vanilla = game;
    // the patch's own id beside its own reference is the author's, though "item" sorts before "itemRef"
    run(docs_of({{"a", "k1", doc({{"item", 5}, {"itemRef", A}})}}));
    check(faults.empty() && bytes_at(104, 0xaa) && u32_at(120) == 5, "an id the patch sets itself stays");
    // what cannot be written faults its document only
    run(docs_of({{"a", "k1", doc({{"mat", "bad"}})}, {"b", "k2", doc({{"cast.sequence", B}})}}));
    check(faults.size() == 1 && faults[0].mod == "a" && has(faults[0].reason, "no template named") && put_count == 1 && bytes_at(32, 0xbb) && g_refs_patched[0] == 7,
          "a's fault is a's, b is served");
    // a warning is written and said once
    logs.clear();
    run(docs_of({{"a", "k1", doc({{"mat", guid('e')}})}}));
    check(put_count == 1 && faults.empty() && bytes_at(0, 0xee) && said(KILN_LOG_WARN, "that target is not there") == 1, "a warned reference is written and said once");
    run(docs_of({{"a", "k1", doc({{"mat", guid('f')}})}}));
    check(put_count == 1 && faults.empty() && bytes_at(0, 0xff) && said(KILN_LOG_INFO, "nothing can check that target") == 1 &&
              said(KILN_LOG_WARN, "nothing can check that target") == 0, "what nothing could check is written and is no warning");

    // two mods on one reference: the same one from both, however written, is one; another is refused
    std::string upper = A;
    for (char& c : upper) c = c == 'a' ? 'A' : c;
    check(accepted(both({{"mat", A}}, {{"mat", upper}})) && accepted(both({{"mat", A}}, {{"mat", {{"set", A}}}})), "one GUID, two spellings");
    check(accepted(both({{"mat", "none"}}, {{"mat", guid('0')}})), "none is the zero GUID");
    check(refused(both({{"mat", A}}, {{"mat", B}}), "b", "sets this field"), "two references on one field are refused");
    check(refused(both({{"mat", A}}, {{"mat", "none"}}), "b", "sets this field"), "a clear against a reference too");
    check(refused(both({{"cast.sequence", A}}, {{"cast.sequenceId", 5}}), "b", "sets this field"), "the id that follows is the first mod's");
    check(refused(both({{"cast.sequenceId", 5}}, {{"cast.sequence", A}}), "b", "sets this field"), "in either order");
    check(accepted(both({{"cast.sequence", A}}, {{"cast.sequence", A}})), "the same sequence from both is one");
    check(refused(both({{"itemRef", A}}, {{"item", 5}}), "b", "sets this field") && refused(both({{"typeId.id", 5}}, {{"type", A}}), "b", "sets this field"),
          "every id that follows");

    // the registry stage is told which paths set references (a path through a variant: a string that says it is one)
    issue = {}; issue.size = sizeof(issue);
    auto plan = prepare(docs_of({{"a", "k1", doc({{"mat", A}, {"cfg.ref", B}, {"cast.sequenceId", 3}})}}), &issue);
    check(plan.ok, "the plan for the registry stage");
    if (plan.ok) {
        const auto below = old_docs(static_cast<const BootPlan*>(plan.plan));
        check(below.size() == 1 && below[0].refs == std::set<std::string>{"mat", "cfg.ref"} && below[0].sets.size() == 3, "its references are named");
        plan.destroy(plan.plan);
    }
    // through a variant "none" may be an enum's member: the registry stage reads it as before references, and the order stays
    issue = {}; issue.size = sizeof(issue);
    plan = prepare(docs_of({{"a", "k1", doc({{"cfg.list[*].mode", "Some"}, {"cfg.list[0].mode", "none"}, {"cfg.ref", B}})}}), &issue);
    check(plan.ok, "the plan with an enum's none");
    if (plan.ok) {
        const auto below = old_docs(static_cast<const BootPlan*>(plan.plan));
        check(below.size() == 1 && below[0].refs == std::set<std::string>{"cfg.ref"} && below[0].sets.size() == 3 && below[0].sets[1].first == "cfg.list[*].mode" &&
                  below[0].sets[2].first == "cfg.list[0].mode", "an enum's none is no reference and stays behind its [*]");
        plan.destroy(plan.plan);
    }
    run(docs_of({{"a", "k1", doc({{"cfg.ref", B}})}}));
    check(faults.empty() && bytes_at(88, 0xbb), "a reference through a variant is written");
    gd::boot_ref_hooks = nullptr;
    gd::g_types = false;
}

// copyComponents, clear and replace: their shapes, the order of the edits, all or nothing, and two mods.
void copy_clear_replace() {
    auto one = [&](nlohmann::json doc) { return accepted(docs_of({{"a", "k", doc}})); };
    check(one(templ({{"copyComponents", {{"Stock", "magic-chest"}}}})), "a copy alone is a patch");
    check(one(plain({{"clear", {"list"}}})) && one(plain({{"replace", {{"list", {{"values", {1, 2}}}}}}})), "a clear alone, a replace alone");
    check(!one(plain({{"copyComponents", {{"Stock", "magic-chest"}}}})) && has(issue.reason, "only a template"), "a copy on a non-template is refused");
    check(!one(templ({{"copyComponents", {{"Stock", "bad"}}}})) && has(issue.reason, "takes the GUID"), "a copy takes a GUID");
    check(!one(templ({{"copyComponents", {{"Stock", "fixture"}}}})) && has(issue.reason, "the template it patches"), "a copy from itself is refused");
    check(!one(templ({{"copyComponents", {{"currentTransform", "magic-chest"}}}})) && has(issue.reason, "CurrentTransform"), "CurrentTransform is never copied over");
    check(!one(templ({{"copyComponents", {"Stock"}}})), "copyComponents is an object");
    check(!one(plain({{"clear", "list"}})) && has(issue.reason, "a list of list paths"), "clear is a list");
    check(!one(plain({{"clear", {"list[*]"}}})) && has(issue.reason, "one list"), "a clear names one list");
    check(one(plain({{"clear", {"outer[2].list"}}})), "[i] on the way is fine");
    check(!one(plain({{"replace", {{"list", {{"values", nlohmann::json::array()}}}}}})) && has(issue.reason, "\"clear\" empties"), "a replace without values points to clear");
    check(!one(plain({{"replace", {{"list", {{"values", {1}}, {"aboveLast", true}}}}}})) && has(issue.reason, "unknown member \"aboveLast\""),
          "aboveLast is append's only");
    check(!one(plain({{"replace", {{"list", {{"values", {{{"mul", 2}}}}}}}}})), "a replace takes plain values");
    check(!one(plain({{"clear", {"list"}}, {"clears", {"list"}}})) && has(issue.reason, "unknown member \"clears\""), "a misspelt member is refused");
    // apply: the order is remove, add, copy, clear, replace, append (whatever order the document wrote them in)
    gd::trace.clear();
    run(docs_of({{"a", "k1", templ({{"append", {{"list", {{"values", {1}}}}}}, {"replace", {{"steps", {{"values", {1}}}}}}, {"clear", {"zones"}},
                                    {"copyComponents", {{"Stock", "magic-chest"}}}, {"addComponents", {"Beta"}}, {"removeComponents", {"Alpha"}}})}}));
    check(faults.empty() && put_count == 1 && patched.marks == 100 + 1000 + 100000 + 1000000 + 10000000 + 10000, "every edit made, once");
    check(gd::trace == std::vector<std::string>{"remove", "add", "copy Stock", "clear zones", "replace steps", "append list"}, "in the order of the docs");
    // EMBER #22: a list remove comes after the clears, before the replaces and appends
    gd::trace.clear();
    run(docs_of({{"a", "k1", templ({{"append", {{"list", {{"values", {1}}}}}}, {"remove", {{"Alpha.steps", {{"values", {2}}}}}}, {"clear", {"zones"}}})}}));
    check(gd::trace == std::vector<std::string>{"clear zones", "remove Alpha.steps", "append list"}, "a remove after the clears, before the appends");
    run(docs_of({{"a", "k1", plain({{"remove", {{"bad", {{"values", {3}}}}}}, {"set", {{"value", 5}}}})}}));
    check(faults.size() == 1 && has(faults[0].reason, "bad is not a list") && put_count == 0, "a failing remove: nothing of its patch");
    // all or nothing: a failing copy, clear or replace takes its document's other edits with it; the other mod's stay
    run(docs_of({{"a", "k1", templ({{"clear", {"zones"}}, {"copyComponents", {{"Broken", "magic-chest"}}}})}, {"b", "k2", templ({{"replace", {{"list", {{"values", {3}}}}}}})}}));
    check(faults.size() == 1 && faults[0].mod == "a" && has(faults[0].reason, "Broken") && patched.marks == 10000000, "a's clear is not kept, b's replace is");
    run(docs_of({{"a", "k1", plain({{"replace", {{"bad", {{"values", {3}}}}}}, {"set", {{"value", 5}}}})}}));
    check(faults.size() == 1 && has(faults[0].reason, "bad is not a list") && put_count == 0, "a failing replace: nothing of its patch");
    // another mod's set of an element this mod appended faults the setter, in either load order (review); the list's own
    // elements and the mod's own appended ones are fine
    for (int order = 0; order < 2; ++order) {
        auto app = std::make_tuple("a", "k1", plain({{"append", {{"list", {{"values", {99}}}}}}}));
        auto set = std::make_tuple("b", "k2", plain({{"set", {{"list[2]", 0}}}}));
        run(order ? docs_of({set, app}) : docs_of({app, set}));
        check(faults.size() == 1 && faults[0].mod == "b" && has(faults[0].reason, "element 2") && has(faults[0].reason, "mod a appended"),
              "a set over another mod's appended element is refused at apply");
        check(put_count == 1 && patched.marks == 10000 && patched.value == 10, "the append is kept, the set is not");
    }
    run(docs_of({{"a", "k1", plain({{"append", {{"list", {{"values", {99}}}}}}})}, {"b", "k2", plain({{"set", {{"list[0]", 5}}}})}}));
    check(faults.empty() && patched.value == 5 && patched.marks == 10000, "a set of an element the list already had stays allowed");
    run(docs_of({{"a", "k1", plain({{"append", {{"list", {{"values", {99}}}}}}, {"set", {{"list[2]", 5}}}})}}));
    check(faults.empty() && patched.value == 5, "a mod's set of its own appended element is fine");
    // a clear of a list that changes nothing else is still a change that is served
    run(docs_of({{"a", "k1", plain({{"clear", {"list"}}})}}));
    check(faults.empty() && put_count == 1 && patched.marks == 1000000, "a clear alone is served");
}

// Two mods on one component copied, or one list cleared or replaced: the later is refused; the same outcome is combined.
void reshape_conflicts() {
    auto both = [&](nlohmann::json a, nlohmann::json b) { return docs_of({{"a", "k1", a}, {"b", "k2", b}}); };
    check(refused(both(templ({{"copyComponents", {{"Stock", "magic-chest"}}}}), templ({{"removeComponents", {"Stock"}}})), "b", "copies Stock"),
          "removing a component another mod copies is refused");
    check(refused(both(templ({{"removeComponents", {"Stock"}}}), templ({{"copyComponents", {{"stock", "magic-chest"}}}})), "b", "removes stock"),
          "copying a component another mod removes is refused");
    check(refused(both(templ({{"copyComponents", {{"Stock", "magic-chest"}}}}), templ({{"copyComponents", {{"Stock", "other-chest-of-another-length"}}}})), "b",
                  "copies from another template"), "one component copied from two templates is refused");
    check(accepted(both(templ({{"copyComponents", {{"Stock", "magic-chest"}}}}), templ({{"copyComponents", {{"Stock", "magic-chest"}}}}))),
          "the same copy from both is combined");
    check(accepted(both(templ({{"addComponents", {"Stock"}}}), templ({{"copyComponents", {{"Stock", "magic-chest"}}}}))), "an add and a copy combine (the copy's data stays)");
    check(accepted(both(templ({{"copyComponents", {{"Stock", "magic-chest"}}}}), templ({{"set", {{"Stock.x", 1}}}}))), "another mod's set on the copy is fine");
    check(accepted(both(templ({{"set", {{"Stock.x", 1}}}}), templ({{"copyComponents", {{"Stock", "magic-chest"}}}}))), "a plain set before the copy is fine too");
    // a copy pulls the component from under another mod's path that counts on what it holds: the later mod is refused (review)
    check(refused(both(templ({{"set", {{"Stock.items[5].x", 1}}}}), templ({{"copyComponents", {{"Stock", "magic-chest"}}}})), "b", "counts on what Stock holds"),
          "a copy after another mod's indexed path into the component is refused");
    check(refused(both(templ({{"copyComponents", {{"Stock", "magic-chest"}}}}), templ({{"set", {{"Stock.items[5].x", 1}}}})), "b", "copies the component Stock"),
          "an indexed path into a component another mod copies is refused");
    check(refused(both(templ({{"set", {{"Stock.x", {{"mul", 2}}}}}}), templ({{"copyComponents", {{"Stock", "magic-chest"}}}})), "b", "counts on"),
          "a copy after another mod's change of the game's value is refused");
    check(refused(both(templ({{"copyComponents", {{"Stock", "magic-chest"}}}}), templ({{"set", {{"stock.x", {{"mul", 2}}}}}})), "b", "copies the component"),
          "a change of the game's value on a component another mod copies is refused");
    check(refused(both(templ({{"append", {{"Stock.list", {{"values", {1}}}}}}}), templ({{"copyComponents", {{"Stock", "magic-chest"}}}})), "b", "appends to"),
          "a copy after another mod's append into the component is refused");
    check(refused(both(templ({{"copyComponents", {{"Stock", "magic-chest"}}}}), templ({{"clear", {"Stock.list"}}})), "b", "copies the component"),
          "a clear in a component another mod copies is refused");
    check(refused(both(templ({{"copyComponents", {{"Stock", "magic-chest"}}}}), templ({{"replace", {{"Stock.list", {{"values", {2}}}}}}})), "b", "copies the component"),
          "a replace in a component another mod copies is refused");
    check(accepted(docs_of({{"a", "k1", templ({{"copyComponents", {{"Stock", "magic-chest"}}}, {"set", {{"Stock.items[0].x", {{"mul", 2}}}}}})}})),
          "one mod's own copy and paths into it are fine (made after the copy)");
    check(accepted(both(plain({{"replace", {{"list", {{"values", {1, 2}}}}}}}), plain({{"replace", {{"list", {{"values", {1.0, 2.0}}}}}}}))),
          "1 and 1.0 are the same replace");
    check(refused(both(templ({{"set", {{"components[0].x", 1}}}}), templ({{"copyComponents", {{"Stock", "magic-chest"}}}})), "b", "by its place"),
          "a copy after another mod's components[i] is refused");
    // lists
    check(refused(both(plain({{"clear", {"list"}}}), plain({{"append", {{"list", {{"values", {1}}}}}}})), "b", "clears this list"), "an append to a cleared list is refused");
    check(refused(both(plain({{"append", {{"list", {{"values", {1}}}}}}}), plain({{"clear", {"List"}}})), "b", "appends to"), "a clear of an appended list is refused");
    check(accepted(both(plain({{"clear", {"list"}}}), plain({{"clear", {"list."}}}))), "the same clear from both is combined");
    check(refused(both(plain({{"clear", {"list"}}}), plain({{"replace", {{"list", {{"values", {1}}}}}}})), "b", "clears this list"), "a clear and a replace are refused");
    check(refused(both(plain({{"replace", {{"list", {{"values", {1}}}}}}}), plain({{"replace", {{"list", {{"values", {2}}}}}}})), "b", "replaces this list"),
          "two replaces with other values are refused");
    check(accepted(both(plain({{"replace", {{"list", {{"values", {1, 2}}}}}}}), plain({{"replace", {{"list", {{"values", {1, 2}}}}}}}))), "the same values from both are combined");
    check(refused(both(plain({{"replace", {{"list", {{"values", {1}}}}}}}), plain({{"set", {{"list[0]", 2}}}})), "b", "goes through"),
          "a set of an element of a replaced list is refused");
    check(refused(both(plain({{"set", {{"list[*]", 2}}}}), plain({{"clear", {"list"}}})), "b", "sets \"list[*]\""), "a clear of a list another mod sets is refused");
    check(refused(both(plain({{"clear", {"outer"}}}), plain({{"set", {{"outer[2].x", 1}}}})), "b", "goes through"), "a path through a cleared list is refused");
    check(refused(both(plain({{"clear", {"outer[1].inner"}}}), plain({{"clear", {"outer"}}})), "b", "goes through or holds"), "a clear of a list that holds a cleared one is refused");
    check(accepted(both(plain({{"clear", {"list"}}}), plain({{"set", {{"value", 1}}}}))), "a set elsewhere is fine");
    check(accepted(docs_of({{"a", "k1", plain({{"clear", {"list"}}, {"append", {{"list", {{"values", {1}}}}}}, {"set", {{"list[0]", 4}}}})}})),
          "one mod's own clear, append and set of one list are fine (made in that order)");
    check(refused(both(templ({{"clear", {"Alpha.steps"}}}), templ({{"removeComponents", {"Alpha"}}})), "b", "clears \"Alpha.steps\""),
          "removing a component another mod clears a list of is refused");
}

// EMBER #22: "remove" takes the elements that match out of a list ({"where": {...}} for structs and variants, {"values": [...]}
// for scalars): its shape, and two mods: removes and appends of one list compose (every remove is made before any append),
// a clear, a replace or a set of an element of a list another mod removes from is refused, the later mod.
void list_remove() {
    auto one = [&](nlohmann::json doc) { return accepted(docs_of({{"a", "k", doc}})); };
    check(one(plain({{"remove", {{"list", {{"values", {1, 2}}}}}}})), "a remove by value alone is a patch");
    check(one(plain({{"remove", {{"outer[1].inner", {{"where", {{"configId", 5}}}}}}}})), "a remove by members, [i] on the way");
    check(!one(plain({{"remove", {{"list", nlohmann::json::object()}}}})) && has(issue.reason, "\"where\""), "a remove names where or values");
    check(!one(plain({{"remove", {{"list", {{"where", {{"id", 1}}}, {"values", {1}}}}}}})) && has(issue.reason, "\"where\""), "not both");
    check(!one(plain({{"remove", {{"list", {{"values", nlohmann::json::array()}}}}}})), "no values is refused");
    check(!one(plain({{"remove", {{"list", {{"where", {{"id", {{"mul", 2}}}}}}}}}})) && has(issue.reason, "a value is"), "a condition is a plain value");
    check(!one(plain({{"remove", {{"list", {{"values", {1}}, {"limit", 1}}}}}})) && has(issue.reason, "unknown member \"limit\""), "an unknown member");
    check(!one(plain({{"remove", {{"list[*]", {{"values", {1}}}}}}})) && has(issue.reason, "one list"), "a remove names one list");
    auto both = [&](nlohmann::json a, nlohmann::json b) { return docs_of({{"a", "k1", a}, {"b", "k2", b}}); };
    check(accepted(both(plain({{"remove", {{"list", {{"values", {1}}}}}}}), plain({{"remove", {{"list", {{"values", {2}}}}}}}))),
          "two mods' removes of one list compose");
    check(accepted(both(plain({{"remove", {{"list", {{"values", {1}}}}}}}), plain({{"append", {{"list", {{"values", {3}}}}}}}))),
          "a remove and another mod's append compose");
    check(accepted(both(plain({{"append", {{"list", {{"values", {3}}}}}}}), plain({{"remove", {{"list", {{"values", {1}}}}}}}))),
          "an append and another mod's remove compose");
    check(refused(both(plain({{"clear", {"list"}}}), plain({{"remove", {{"list", {{"values", {1}}}}}}})), "b", "clears this list"),
          "a remove from a list another mod clears is refused");
    check(refused(both(plain({{"remove", {{"list", {{"values", {1}}}}}}}), plain({{"replace", {{"list", {{"values", {1}}}}}}})), "b", "removes elements of"),
          "a replace of a list another mod removes from is refused");
    check(refused(both(plain({{"remove", {{"outer", {{"where", {{"id", 1}}}}}}}}), plain({{"set", {{"outer[2].x", 1}}}})), "b", "goes through"),
          "a set of an element of a list another mod removes from is refused (its elements move)");
    check(refused(both(plain({{"set", {{"outer[2].x", 1}}}}), plain({{"remove", {{"outer", {{"where", {{"id", 1}}}}}}}})), "b", "sets \"outer[2].x\""),
          "a remove from a list another mod sets an element of is refused");
    check(accepted(docs_of({{"a", "k1", plain({{"remove", {{"list", {{"values", {1}}}}}}, {"append", {{"list", {{"values", {1}}}}}}, {"set", {{"list[0]", 4}}}})}})),
          "one mod's own remove, append and set of one list are fine (made in that order)");
    // review of jace-b1: a remove moves the elements after the ones it takes out, so another mod's [i] through that list names
    // another element once it is made: a remove, an append, or (made after every remove) an earlier mod's append through it
    // conflicts, the later mod refused. Removes and appends of the same list still compose (above).
    check(refused(both(plain({{"remove", {{"outer", {{"where", {{"id", 1}}}}}}}}), plain({{"remove", {{"outer[2].inner", {{"values", {1}}}}}}})), "b",
                  "goes through"),
          "a remove from a list inside an element of a list another mod removes from is refused (its elements move)");
    check(refused(both(plain({{"remove", {{"outer", {{"where", {{"id", 1}}}}}}}}), plain({{"append", {{"outer[2].inner", {{"values", {1}}}}}}})), "b",
                  "goes through"),
          "an append to a list inside an element of a list another mod removes from is refused (its elements move)");
    check(refused(both(plain({{"append", {{"outer[2].inner", {{"values", {1}}}}}}}), plain({{"remove", {{"outer", {{"where", {{"id", 1}}}}}}}})), "b",
                  "appends to \"outer[2].inner\""),
          "a remove from a list another mod appends inside an element of is refused (the append is made after it, on a moved element)");
    check(accepted(both(plain({{"remove", {{"outer[2].inner", {{"values", {1}}}}}}}), plain({{"remove", {{"outer", {{"where", {{"id", 1}}}}}}}}))),
          "an earlier mod's remove inside an element, then another mod's remove of elements: made in that order, they compose");
    check(accepted(both(plain({{"remove", {{"list", {{"values", {1}}}}}}}), plain({{"set", {{"value", 1}}}}))), "a set elsewhere is fine");
}

// A document is applied whole or not at all, and the resource is what the other documents make it.
void all_or_nothing() {
    // template: a's remove would succeed, its add fails: neither is kept; b's add is
    run(docs_of({{"a", "k1", templ({{"removeComponents", {"Alpha"}}, {"addComponents", {"Broken"}}})},
                 {"b", "k2", templ({{"addComponents", {"Beta"}}})}}));
    check(faults.size() == 1 && faults[0].mod == "a" && faults[0].key == "k1", "one fault, naming the mod and the key");
    check(has(faults[0].reason, "Broken") && has(faults[0].reason, "nothing of this patch was applied"), "the fault says why and that nothing was applied");
    check(put_count == 1 && patched.marks == 1000, "only b's add is in the served copy (a's remove is not)");
    // a set that fails takes the document's append with it; b's set stays
    run(docs_of({{"a", "k1", plain({{"append", {{"list", {{"values", {1}}}}}}, {"set", {{"missing.x", 5}}}})},
                 {"b", "k2", plain({{"set", {{"value", 42}}}})}}));
    check(faults.size() == 1 && faults[0].mod == "a" && has(faults[0].reason, "\"missing.x\""), "the failing set names its path");
    check(put_count == 1 && patched.value == 42 && patched.marks == 0, "b's set is served, a's append is not");
    // an index past the list's end at apply: the same
    run(docs_of({{"a", "k1", templ({{"removeComponents", {"Alpha"}}, {"set", {{"past[9]", 1}}}})}}));
    check(faults.size() == 1 && has(faults[0].reason, "IndexPastEnd") && put_count == 0, "nothing of the document, nothing to serve");
    // [*] over an empty list is not a failure
    run(docs_of({{"a", "k1", templ({{"removeComponents", {"Alpha"}}, {"set", {{"empty[*]", 1}}}})}}));
    check(faults.empty() && put_count == 1 && patched.marks == 100, "an empty [*] changes nothing and is no fault");
    // every document fails: the game's bytes stay
    run(docs_of({{"a", "k1", templ({{"addComponents", {"Broken"}}})}, {"b", "k2", templ({{"removeComponents", {"Stuck"}}})}}));
    check(faults.size() == 2 && faults[0].mod == "b" && faults[1].mod == "a" && put_count == 0, "two faults (removes are made first), nothing served");
    check(vanilla.value == 10 && vanilla.marks == 0, "the game's own bytes are never written");
}

// A failed scalar set rejects the entire document before the registry can substitute its partially successful copy.
void refused_front_end_document() {
    namespace hook = registry::boothook;
    namespace stage = registry::stage;
    std::vector<stage::FrontEnd> fronts;
    size_t registry_calls = 0;
    hook::Hooks hooks;
    hooks.run = [](const std::vector<hook::OldDoc>& docs) {
        stage::BootResource rb;
        rb.key = docs.at(0).res;
        rb.type = docs.at(0).type;
        rb.front = {docs.at(0).mod + "/" + docs.at(0).key};
        return std::vector<stage::BootResource>{rb};
    };
    hooks.write = [&](const KilnAssetKey&, const std::string&, std::vector<uint8_t>*, const stage::BootResource&,
                      std::vector<stage::BootOutcome>*, std::vector<std::string>*) {
        ++registry_calls;
        return size_t{0};
    };
    hooks.fronts = [&](const std::vector<stage::FrontEnd>& result) { fronts = result; };
    hook::set(&hooks);
    run(docs_of({{"a", "bad-scalar", plain({{"set", {{"a-good", 42}, {"value", "not-a-number"}}}})}}));
    hook::set(nullptr);
    check(faults.size() == 1 && has(faults[0].reason, "not a number"), "the failed scalar set faults its document");
    check(put_count == 0 && vanilla.value == 10, "none of the rejected document is served");
    check(registry_calls == 0, "a rejected document never attempts the registry substitute");
    check(fronts.size() == 1 && fronts[0].state == "resourcePatch" && has(fronts[0].why, "its resource patch was not applied"),
          "the failed document remains a resource patch, with the reason, never a successful front-end");
}

// A structural-only document is faulted when kiln.assets refuses the copy, and when the copy would be over 64 MiB.
void put_and_size_faults() {
    put_fail = true;
    run(docs_of({{"a", "k1", templ({{"removeComponents", {"Alpha"}}})}, {"b", "k2", templ({{"set", {{"value", 3}}}})}}));
    put_fail = false;
    check(faults.size() == 2 && faults[0].mod == "a" && faults[0].key == "k1" && faults[1].mod == "b", "both documents are faulted, the structural one too");
    check(has(faults[0].reason, "kiln.assets refused"), "the fault says kiln.assets refused the copy");
    run(docs_of({{"a", "big", plain({{"append", {{"huge", {{"values", {1}}}}}}})}, {"b", "k2", plain({{"set", {{"value", 42}}}})}}));
    check(faults.size() == 1 && faults[0].mod == "a" && faults[0].key == "big" && has(faults[0].reason, "64 MiB"), "the append over 64 MiB is faulted");
    check(put_count == 1 && patched.value == 42 && patched_len == 8, "the other document is served, at the resource's own size");
}

// Two mods that would change one thing two ways: the later is refused, in prepare.
void conflicts() {
    // a component one mod removes, and another mod's path that starts at it (either order, any case, "#0")
    check(refused(docs_of({{"a", "k1", templ({{"removeComponents", {"Alpha"}}})}, {"b", "k2", templ({{"set", {{"alpha#0.x", 1}}}})}}), "b",
                  "removes the component alpha"), "a set on a component another mod removes is refused");
    check(refused(docs_of({{"a", "k1", templ({{"set", {{"Alpha.x", 1}}}})}, {"b", "k2", templ({{"removeComponents", {"Alpha"}}})}}), "b",
                  "\"Alpha.x\""), "removing a component another mod's set starts at is refused");
    check(refused(docs_of({{"a", "k1", templ({{"append", {{"Alpha.steps", {{"values", {1}}}}}}})}, {"b", "k2", templ({{"removeComponents", {"Alpha"}}})}}),
                  "b", "appends to"), "removing a component another mod appends to is refused");
    check(accepted(docs_of({{"a", "k1", templ({{"removeComponents", {"Alpha"}}})}, {"b", "k2", templ({{"set", {{"Beta.y", 1}}}})}})),
          "a set on another component is fine");
    // components[i] on a template whose components change: any mod, either order
    check(refused(docs_of({{"a", "k1", templ({{"addComponents", {"Beta"}}})}, {"b", "k2", templ({{"set", {{"components[1].y", 1}}}})}}), "b",
                  "by its place in the list"), "components[i] after another mod's add is refused");
    check(refused(docs_of({{"a", "k1", templ({{"set", {{"Components[0].x", 1}}}})}, {"b", "k2", templ({{"removeComponents", {"Alpha"}}})}}), "b",
                  "by its place in the list"), "a remove after another mod's components[i] is refused");
    check(refused(docs_of({{"a", "k1", templ({{"addComponents", {"Beta"}}, {"set", {{"components[2].y", 1}}}})}}), "a", "by its place in the list"),
          "one document that adds and indexes components is refused");
    check(accepted(docs_of({{"a", "k1", templ({{"set", {{"components[0].x", 1}}}})}})), "components[i] on a template nobody changes is fine");
    // append and another mod's [*] on the same list: the later is refused; [i] is not
    check(refused(docs_of({{"a", "k1", plain({{"append", {{"list", {{"values", {1}}}}}}})}, {"b", "k2", plain({{"set", {{"list[*]", 2}}}})}}), "b",
                  "appends to this list"), "[*] over a list another mod appends to is refused");
    check(refused(docs_of({{"a", "k1", plain({{"set", {{"List[*]", 2}}}})}, {"b", "k2", plain({{"append", {{"list.", {{"values", {1}}}}}}})}}), "b",
                  "sets every element"), "an append to a list another mod sets with [*] is refused");
    check(accepted(docs_of({{"a", "k1", plain({{"append", {{"list", {{"values", {1}}}}}}})}, {"b", "k2", plain({{"set", {{"list[0]", 2}}}})}})),
          "an element by index is fine");
    check(accepted(docs_of({{"a", "k1", plain({{"append", {{"list", {{"values", {1}}}}}}, {"set", {{"list[*]", 2}}}})}})),
          "one mod's own append and [*] are fine (the set sees the appended values)");
    // the keys are the normalised paths: case, a trailing dot, an index's zeros
    check(refused(docs_of({{"a", "k1", plain({{"append", {{"Steps", {{"values", {1}}}}}}})}, {"b", "k2", plain({{"append", {{"steps.", {{"values", {2}}}}}}})}}),
                  "b", "appends to this list"), "two appends to one list, written two ways, are refused");
    check(refused(docs_of({{"a", "k1", plain({{"set", {{"Value", 1}}}})}, {"b", "k2", plain({{"set", {{"value", 2}}}})}}), "b", "sets this field"),
          "two sets of one field, written two ways, are refused");
    check(refused(docs_of({{"a", "k1", plain({{"set", {{"list[03]", 1}}}})}, {"b", "k2", plain({{"set", {{"list[3]", 2}}}})}}), "b", "sets this field"),
          "[03] is [3]");
    check(refused(docs_of({{"a", "k1", plain({{"append", {{"list[*]", {{"values", {1}}}}}}})}}), "a", "one list"), "an append names one list");
    check(refused(docs_of({{"a", "k1", plain({{"set", {{"value", 1}}}, {"sett", {{"value", 1}}}})}}), "a", "unknown member \"sett\""),
          "an unknown member is refused");
}

// Every change counts against the limit of 4096: sets, appends, components.
void limit() {
    nlohmann::json sets = nlohmann::json::object();
    for (int i = 0; i < 4094; ++i) sets["v" + std::to_string(i)] = 1;
    check(accepted(docs_of({{"a", "k1", templ({{"removeComponents", {"Alpha"}}, {"append", {{"list", {{"values", {1}}}}}}, {"set", sets}})}})),
          "4096 changes are accepted");
    check(refused(docs_of({{"a", "k1", templ({{"removeComponents", {"Alpha", "Gamma"}}, {"append", {{"list", {{"values", {1}}}}}}, {"set", sets}})}}), "a",
                  "more than 4096 changes"), "a component over the limit is refused");
    check(refused(docs_of({{"a", "k1", templ({{"append", {{"list", {{"values", {1}}}}, {"list2", {{"values", {1}}}}, {"list3", {{"values", {1}}}}}}, {"set", sets}})}}),
                  "a", "more than 4096 changes"), "appends count against the limit");
    check(refused(docs_of({{"a", "k1", templ({{"clear", {"l1", "l2"}}, {"replace", {{"l3", {{"values", {1, 2, 3}}}}}}, {"set", sets}})}}), "a", "more than 4096 changes"),
          "a clear and a replace count one each against the limit");
    check(accepted(docs_of({{"a", "k1", templ({{"clear", {"l1"}}, {"replace", {{"l3", {{"values", {1, 2, 3}}}}}}, {"set", sets}})}})), "4096 with a clear and a replace");
    check(refused(docs_of({{"a", "k1", templ({{"copyComponents", {{"A", "x1"}, {"B", "x22"}, {"C", "x333"}}}, {"set", sets}})}}), "a", "more than 4096 changes"),
          "each copied component counts");
}

// With the game's types: what can be checked before the game starts is.

// A data pack's "gearRules" (content/*.json) become one BalancingTable patch per file; one that does not lower is left out (an
// optional mod) or refuses the mod (a required one).
void gear_rule_files() {
    namespace fs = std::filesystem;
    const char* base = std::getenv("KILN_OUT");
    const fs::path root = fs::path(base ? base : fs::temp_directory_path().string()) / "content-tests" / ("gear-mods-" + std::to_string(::getpid()));
    fs::remove_all(root);
    fs::create_directories(root / "gearmod" / "content");
    auto put = [](const fs::path& p, const std::string& s) { std::ofstream(p, std::ios::binary) << s; };
    put(root / "gearmod" / "kiln.mod.json", R"({"id": "gearmod", "boot": true})");
    put(root / "gearmod" / "content" / "Gear.JSON",
        "{ // comments are fine, as in every pack\n \"format\": 1, \"gear\": {}, \"gearRules\": {\"rarityDurability\": [1, 1, 1, 1.25, 1.5], \"socketChance\": {\"epic\": 1}}}");
    put(root / "gearmod" / "content" / "items.json", R"({"items": {"Material_T1_Wood_Logs": {"maxStackSize": 1000}}})");
    put(root / "gearmod" / "content" / "zbad.json", R"({"gearRules": {"lootRarityRates": {"common": 1}}})");
    g_mod_dirs = {root / "gearmod"};
    auto docs = file_docs(nullptr);
    check(docs.size() == 1 && docs[0].owner == "gearmod" && docs[0].key == "gearRules@Gear.JSON", "one patch from the file with gearRules; the bad one is left out");
    const nlohmann::json& d = docs[0].document;
    check(d["resource"] == "82706b40-61b1-4b8f-8b23-dcec6971bda1" && d["type"] == "keen::BalancingTable" &&
              d["set"]["rarityDurabilityMod.legendary"] == 1.5 && d["set"]["gemSlotProbability.epic"] == 1,
          "the patch sets the BalancingTable's members");
    kiln::boot::Input strict;
    strict.ok = true;
    strict.required = {"gearmod"};
    bool refused_mod = false;
    try {
        file_docs(&strict);
    } catch (const kiln::boot::Refusal& r) {
        refused_mod = r.mod == "gearmod" && r.key == "content/zbad.json" && std::string(r.what()).find("lootRarityRates: not supported yet") != std::string::npos;
    }
    check(refused_mod, "a required mod whose gearRules do not lower is refused, naming the file and the reason");
    g_mod_dirs.clear();
    fs::remove_all(root);
}

// EMBER #11 step 1: locality belongs to a document, and follows the physical process, not an owner's roles.
void personal_patches() {
    using nlohmann::json;
    const auto personal = plain({{"personal", true}, {"set", {{"value", 21}}}});
    const auto shared = plain({{"set", {{"value", 42}}}});
    run(docs_of({{"a", "local-look", personal}}));
    check(put_count == 1 && patched.value == 21 && faults.empty(), "a client (including a host) applies a personal document");
    auto skips = []() {
        return std::count_if(logs.begin(), logs.end(), [](const auto& line) {
            return line.first == KILN_LOG_INFO && has(line.second, "personal resource patch");
        });
    };
    check(skips() == 0, "a client never logs a dedicated-server skip");
    // Absent and false stay shared; only a JSON boolean is accepted on either process side.
    for (uint32_t side : {KILN_SIDE_CLIENT, KILN_SIDE_SERVER}) {
        process_side = side;
        auto unmarked = shared;
        unmarked["personal"] = false;
        run(docs_of({{"a", "shared", unmarked}}));
        check(put_count == 1 && patched.value == 42 && faults.empty(), "false applies like an absent marker");
        for (const auto& marker : {json(nullptr), json(0), json(1), json("true"), json::array(), json::object()}) {
            auto bad = personal;
            bad["personal"] = marker;
            check(refused(docs_of({{"a", "bad-marker", bad}}), "a", "\"personal\": a boolean"), "a non-boolean personal marker is refused");
            check(std::string(issue.key) == "bad-marker", "a marker refusal names its document");
        }
    }
    // A skipped document claims no field; a shared document of this mod still prepares and applies.
    logs.clear();
    run(docs_of({{"a", "local-look", personal}, {"a", "shared", shared}, {"b", "same-shared", shared}}));
    check(put_count == 1 && patched.value == 42 && faults.empty(), "a server skips personal work without claims and applies the shared half");
    check(skips() == 1, "one INFO skip per personal document");
    check(std::any_of(logs.begin(), logs.end(), [](const auto& line) {
        return line.first == KILN_LOG_INFO && has(line.second, "personal resource patch a/local-look");
    }), "the INFO skip names the mod and key");
    // Missing client-only types/resources and changes beyond the budget never reach server preparation.
    gd::g_types = true;
    auto missing = personal;
    missing["type"] = "client::MissingType";
    logs.clear();
    run(docs_of({{"a", "client-only-type", missing}}));
    check(put_count == 0 && faults.empty() && skips() == 1, "a missing client-only type is skipped with no resource write or error");
    check(std::none_of(logs.begin(), logs.end(), [](const auto& line) { return line.first == KILN_LOG_WARN || line.first == KILN_LOG_ERROR; }),
          "skipping a client-only type logs no warning or error");
    static int base_requests = 0;
    static const bootview::Source source{[](std::string*) -> bootview::BaseView* { ++base_requests; return nullptr; }};
    bootview::set_source(&source);
    check(accepted(docs_of({{"a", "local-look", personal}})) && base_requests == 0, "a server never asks the base view for a personal-only plan");
    bootview::set_source(nullptr);
    process_side = KILN_SIDE_CLIENT;
    check(refused(docs_of({{"a", "client-only-type", missing}}), "a", "UnknownType"), "a client still validates a personal patch's type");
    gd::g_types = false;
    process_side = KILN_SIDE_SERVER;
    auto many = personal;
    for (size_t i = 0; i <= kMaxSets; ++i) many["set"]["v" + std::to_string(i)] = 1;
    issue = {}; issue.size = sizeof(issue);
    auto plan = prepare(docs_of({{"a", "many-local", many}, {"a", "shared", shared}}), &issue);
    check(plan.ok && static_cast<const BootPlan*>(plan.plan)->sets == 1, "personal changes consume no server budget");
    // step 2b: the registry stage's old documents come from the plan, so a dedicated server hands it no personal one
    if (plan.ok) {
        const auto below = old_docs(static_cast<const BootPlan*>(plan.plan));
        check(below.size() == 1 && below[0].key == "shared" && !below[0].personal, "a server's registry stage sees no personal old document");
        plan.destroy(plan.plan);
    }
    // a client hands both over, each with its own marker
    process_side = KILN_SIDE_CLIENT;
    issue = {}; issue.size = sizeof(issue);
    plan = prepare(docs_of({{"a", "local-look", personal}, {"a", "shared", shared}}), &issue);
    check(plan.ok, "a client prepares both");
    if (plan.ok) {
        const auto below = old_docs(static_cast<const BootPlan*>(plan.plan));
        check(below.size() == 2 && below[0].key == "local-look" && below[0].personal && below[1].key == "shared" && !below[1].personal,
              "a client's old documents carry each document's personal marker");
        plan.destroy(plan.plan);
    }
}

void personal_file_shadowing() {
    namespace fs = std::filesystem;
    const fs::path root = fs::path(std::getenv("KILN_OUT")) / "content-tests" / ("personal-mods-" + std::to_string(::getpid()));
    fs::create_directories(root / "a" / "blocks");
    std::ofstream(root / "a" / "kiln.mod.json") << R"({"id":"a","boot":true,"side":"both"})";
    auto write = [&](const nlohmann::json& doc) {
        std::ofstream(root / "a" / "blocks" / "looks.json") << nlohmann::json{{"resourcePatches", {{"same-key", doc}}}}.dump();
    };
    const auto shared = plain({{"set", {{"value", 42}}}});
    auto personal = shared;
    personal["personal"] = true;
    personal["set"]["value"] = 21;
    g_mod_dirs = {root / "a"};
    write(personal);
    for (uint32_t side : {KILN_SIDE_SERVER, KILN_SIDE_CLIENT}) {
        process_side = side;
        run(docs_of({{"a", "same-key", shared}}));
        check(faults.empty() && (side == KILN_SIDE_SERVER ? put_count == 0 : put_count == 1 && patched.value == 21),
              "a winning personal file shadows shared staged work on both sides (no resurrection on a server)");
        // step 2b: nor in the registry stage's old documents: the file's personal document alone (a client), or nothing (a server)
        issue = {}; issue.size = sizeof(issue);
        auto plan = prepare(docs_of({{"a", "same-key", shared}}), &issue);
        check(plan.ok, "the shadowing plan prepares");
        if (plan.ok) {
            const auto below = old_docs(static_cast<const BootPlan*>(plan.plan));
            check(side == KILN_SIDE_SERVER ? below.empty()
                                           : below.size() == 1 && below[0].key == "same-key" && below[0].personal && below[0].sets.size() == 1 &&
                                                 below[0].sets[0].second == 21,
                  "the shadowed staged document is no old document of the registry stage either");
            plan.destroy(plan.plan);
        }
        // The shadowed marker is not validated: only the winning document decides locality.
        auto bad = personal;
        bad["personal"] = "not a boolean";
        run(docs_of({{"a", "same-key", bad}}));
        check(faults.empty(), "a shadowed staged marker is not parsed");
    }
    write(shared);
    process_side = KILN_SIDE_SERVER;
    run(docs_of({{"a", "same-key", personal}}));
    check(put_count == 1 && patched.value == 42 && faults.empty(), "a shared file shadows a personal staged document");
    g_mod_dirs.clear();
    fs::remove_all(root);
    process_side = KILN_SIDE_CLIENT;
}

void typed_prepare() {
    gd::g_types = true;
    check(refused(docs_of({{"a", "k1", templ({{"addComponents", {"Component"}}})}}), "a", "not a component type"), "the base type Component is refused");
    check(refused(docs_of({{"a", "k1", templ({{"addComponents", {"Nope"}}})}}), "a", "not a component type"), "an unknown type is refused");
    check(accepted(docs_of({{"a", "k1", templ({{"addComponents", {"Beta"}}, {"set", {{"Beta.y", 2}}}})}})), "a component of the game, and its member");
    check(refused(docs_of({{"a", "k1", templ({{"removeComponents", {"CurrentTransform"}}})}}), "a", "CurrentTransform"),
          "CurrentTransform is refused in prepare");
    // a set-only template patch is checked as a plain one is
    check(refused(docs_of({{"a", "k1", templ({{"set", {{"Alpah.x", 1}}}})}}), "a", "not a component type"), "a misspelt component is refused");
    check(refused(docs_of({{"a", "k1", templ({{"set", {{"Alpha.nope", 1}}}})}}), "a", "has no member nope"), "a misspelt member is refused");
    check(refused(docs_of({{"a", "k1", templ({{"set", {{"Alpha", 1}}}})}}), "a", "names a member of a component"), "a path that stops at the component is refused");
    check(refused(docs_of({{"a", "k1", templ({{"set", {{"Alpha.steps", 1}}}})}}), "a", "NotScalar"), "a list is no scalar");
    check(refused(docs_of({{"a", "k1", templ({{"set", {{"Alpha#x.x", 1}}}})}}), "a", "is a number"), "a bad #k is refused");
    check(accepted(docs_of({{"a", "k1", templ({{"set", {{"Alpha#1.x", 1}, {"components[0]", 1}}}})}})), "#k and the template's own member pass to the bytes");
    // an append's path is a list of scalars, its values fit the element
    check(accepted(docs_of({{"a", "k1", templ({{"append", {{"Alpha.steps", {{"values", {1, 2}}}}}}})}})), "an append to a component's list");
    check(refused(docs_of({{"a", "k1", templ({{"append", {{"Alpha.x", {{"values", {1}}}}}}})}}), "a", "NotAList"), "an append to a scalar is refused");
    check(refused(docs_of({{"a", "k1", plain({{"append", {{"list", {{"values", {"Hard"}}}}}}})}}), "a", "not a number"), "a value that does not fit is refused");
    check(refused(docs_of({{"a", "k1", plain({{"append", {{"value", {{"values", {1}}}}}}})}}), "a", "NotAList"), "a plain resource's scalar is no list");
    // clear: a list of anything; replace: a list of scalars, its values fit; copy: a component of the game's
    check(accepted(docs_of({{"a", "k1", plain({{"clear", {"list"}}, {"replace", {{"list", {{"values", {4, 5}}}}}}})}})), "a clear and a replace of a list");
    check(refused(docs_of({{"a", "k1", plain({{"clear", {"value"}}})}}), "a", "NotAList"), "a scalar is not cleared");
    check(refused(docs_of({{"a", "k1", plain({{"replace", {{"list", {{"values", {"Hard"}}}}}}})}}), "a", "not a number"), "a replace's value that does not fit is refused");
    check(refused(docs_of({{"a", "k1", plain({{"clear", {"nope"}}})}}), "a", "has no member nope"), "an unknown list is refused");
    // EMBER #22: a remove's path is a list (any element: the bytes say which elements match)
    check(accepted(docs_of({{"a", "k1", templ({{"remove", {{"Alpha.steps", {{"values", {1}}}}}}})}})), "a remove from a component's list");
    check(refused(docs_of({{"a", "k1", plain({{"remove", {{"value", {{"values", {1}}}}}}})}}), "a", "NotAList"), "a scalar is no list to remove from");
    check(refused(docs_of({{"a", "k1", plain({{"remove", {{"nope", {{"values", {1}}}}}}})}}), "a", "has no member nope"), "an unknown list is refused");
    check(accepted(docs_of({{"a", "k1", templ({{"copyComponents", {{"Beta", "magic-chest"}}}, {"set", {{"Beta.y", 1}}}})}})), "a copy of a component of the game's, then a set");
    check(refused(docs_of({{"a", "k1", templ({{"copyComponents", {{"Nope", "magic-chest"}}}})}}), "a", "not a component type"), "a copy of an unknown type is refused");
    check(refused(docs_of({{"a", "k1", templ({{"clear", {"Alpha.x"}}})}}), "a", "NotAList"), "a component's scalar is not cleared");
    check(accepted(docs_of({{"a", "k1", templ({{"clear", {"Alpha.steps"}}})}})), "a component's list is cleared");
    gd::g_types = false;
}
}
int main() {
    try {
        types();
        boot.header.size = sizeof(boot);
        boot.active_plan = [](KilnStr, uint64_t*) -> const void* { return active; };
        boot.activation_fault = [](KilnOwner, KilnStr mod, KilnStr, KilnStr key, KilnStr reason) -> KilnResult {
            faults.push_back({str(mod), str(key), str(reason)}); return KILN_OK;
        };
        asset.header.size = sizeof(asset);
        asset.when_resources_ready = [](void(KILN_CALL*)(void*), void*) -> KilnResult { return KILN_OK; };
        asset.resource_data = [](const KilnAssetKey* key, const void** data, size_t* len) -> KilnResult {
            const bool refs = key->guid[0] == 16;  // "reffy-resource" (reference_sets)
            *data = refs ? static_cast<const void*>(g_refs_vanilla.data()) : &vanilla;
            *len = refs ? g_refs_vanilla.size() : sizeof vanilla;
            return KILN_OK;
        };
        asset.resource_put = [](KilnOwner, const KilnAssetKey* key, const void* data, size_t len, uint32_t flags) -> KilnResult {
            if (put_fail) return KILN_ERR_UNAVAILABLE;
            if (key->guid[0] == 16) g_refs_patched.assign(static_cast<const uint8_t*>(data), static_cast<const uint8_t*>(data) + len);
            put_flags = flags;
            if (len >= sizeof patched) std::memcpy(&patched, data, sizeof patched);
            patched_len = len;
            ++put_count; return KILN_OK;
        };
        caps.report = [](KilnOwner, KilnStr, uint32_t, uint32_t, KilnStr text) -> KilnResult { row_text = str(text); return KILN_OK; };
        api.build_info = [](KilnBuildInfo* out) -> KilnResult { out->side = process_side; return KILN_OK; };
        api.service = &service; g_api = &api;
        auto ir = envelope();
        auto plan = prepare(ir, &issue);
        check(plan.ok, "normal prepare succeeds"); active = plan.plan;
        apply(nullptr);
        check(put_count == 1 && patched.value == 42 && vanilla.value == 10, "published readiness writes the override, preserves vanilla");
        check(put_flags == (KILN_ASSET_PUT_OVERRIDE | KILN_ASSET_PUT_GAME_LAYOUT),
              "the patched copy keeps the game's layout: kiln.assets keeps it in step with the game's copy (served-knowledge-writes)");
        plan.destroy(plan.plan); active = nullptr;
        // The structural edits' shapes (their bytes: bootstruct_test.cpp).
        auto one = [&](nlohmann::json doc) { return accepted(docs_of({{"a", "k", doc}})); };
        check(one({{"resource", "fixture"}, {"type", "fixture"}, {"append", {{"list", {{"values", {1, 2}}, {"aboveLast", true}}}}}}),
              "an append alone is a patch");
        check(!one({{"resource", "fixture"}, {"type", "fixture"}, {"addComponents", {"Alpha"}}}) &&
              std::string(issue.reason).find("only a template") != std::string::npos, "components on a non-template are refused");
        check(!one({{"resource", "fixture"}, {"type", "fixture"}, {"append", {{"list", {{"values", "x"}}}}}}), "a bad append is refused");
        check(!one({{"resource", "fixture"}, {"type", "fixture"}, {"append", {{"list", {{"values", {1}}, {"more", 1}}}}}}),
              "an unknown append member is refused");
        check(!one({{"resource", "fixture"}, {"type", "fixture"}, {"set", nlohmann::json::object()}}), "nothing to do is refused");
        check(one({{"resource", "fixture"}, {"type", "keen::ecs::TemplateResource"}, {"removeComponents", {"SpawnTime"}}}),
              "a template's components (types unchecked here)");
        check(!one({{"resource", "fixture"}, {"type", "keen::ecs::TemplateResource"}, {"removeComponents", {"currentTransform"}}}),
              "CurrentTransform is refused without the types too");
        all_or_nothing();
        refused_front_end_document();
        put_and_size_faults();
        conflicts();
        copy_clear_replace();
        reshape_conflicts();
        list_remove();
        limit();
        typed_prepare();
        reference_sets();
        flags_against_view();
        gear_rule_files();
        personal_patches();
        personal_file_shadowing();
        // Readiness without a published plan (also the immediate callback at a late bind).
        put_count = 0;
        apply(nullptr);
        for (const char* mod : {"a", "b"}) {
            issue = {}; issue.size = sizeof(issue);
            plan = prepare(ir, &issue);
            if (plan.ok) plan.destroy(plan.plan);
            check(!plan.ok, "early readiness refuses a writer");
            check(std::string(issue.mod_id) == mod && std::string(issue.kind) == "resourcePatches", "refusal names writer");
            check(std::string(issue.reason).find("resource service was already up before the boot generation was published") != std::string::npos,
                  "refusal explains missed deadline");
            ir["excluded"].push_back(mod); // kiln.boot retries collectors without each refused optional owner
        }
        plan = prepare(ir, &issue);
        check(plan.ok && static_cast<const BootPlan*>(plan.plan)->sets == 0, "no remaining writes is accepted");
        plan.destroy(plan.plan);
        check(row_text.find("resource service was already up") != std::string::npos, "capability row explains missed deadline");
        check(put_count == 0, "missed readiness never retries writes");
    } catch (const std::exception& e) { std::printf("bootpatch-test: FAIL %s (after %d checks)\n", e.what(), checks); return 1; }
    std::printf("bootpatch-test: %d checks passed\n", checks);
}
