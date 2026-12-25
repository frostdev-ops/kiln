// SPDX-License-Identifier: MIT
// kiln.content gamedata, host test: a data rule's changed reference takes its id with it, and references declared through typedefs
// are accepted (gamedata_walk.cpp parse_leaf, gamedata_packs.cpp apply_value), over the real walker, the real rules code and the
// real store (store.cpp, its own unit), with made-up types and resources. A "row" holds references beside their ids (the game's
// shapes: docs/re/resources.md) and references of the kinds no resource is loaded for.
//  - a rule's reference writes its id too (FNV-1a of the GUID): item, workshop (an editor's type), material, perk and sequence;
//  - "none" writes 0, and leaves an id that came from somewhere else (a collider with no material of its own);
//  - a rule that names the id itself keeps its value, in either order of the two in the rule;
//  - loca tags, state ids and UI images declared through typedefs are accepted without a line;
//  - a wrong or missing target is written with one warning a rule, a type only the editor has with one information line;
//  - two mods: the later load order wins each slot with a conflict line, and taking either away gives the other back, then both
//    gone gives the game's reference and id;
//  - code writes and resets, and a reset of a code path or of a whole list, take the id with the reference;
//  - the content sync sends the reference and its id, and lists what an older client would refuse;
//  - a joined client takes the server's ids as they are, and keeps the game's own for a target it lacks;
//  - an animation graph nothing has is refused, and a joined client keeps its own: a creature without its graph stands still.
// gd_rule_refs_test.sh builds and runs it. No game, no Wine.
#include "../gamedata_walk.cpp"
#include "../gamedata_packs.cpp"

#include <array>
#include <cstdarg>
#include <cstdio>
#include <set>

namespace kc {
Engine E{};
const KilnApi* g_api = nullptr;
bool rd(uintptr_t p, void* out, size_t n) {
    if (!p) return false;
    std::memcpy(out, reinterpret_cast<void*>(p), n);
    return true;
}
size_t write_batch(std::vector<Write>& writes, uintptr_t*) {
    for (const Write& w : writes) std::memcpy(reinterpret_cast<void*>(w.addr), w.bytes, w.n);
    return writes.size();
}
bool patch_code_byte(uintptr_t, uint8_t, uint8_t) { return false; }
std::string lower(std::string s) {
    for (char& c : s) c = static_cast<char>(std::tolower(static_cast<unsigned char>(c)));
    return s;
}
uint32_t fnv1a(const void* p, size_t n) {
    uint32_t h = 2166136261u;
    for (size_t i = 0; i < n; ++i) h = (h ^ static_cast<const uint8_t*>(p)[i]) * 16777619u;
    return h;
}
std::string guid_text(const uint8_t g[16]) {
    char b[40];
    std::snprintf(b, sizeof b, "%02x%02x%02x%02x-%02x%02x-%02x%02x-%02x%02x-%02x%02x%02x%02x%02x%02x", g[0], g[1], g[2], g[3], g[4], g[5], g[6],
                  g[7], g[8], g[9], g[10], g[11], g[12], g[13], g[14], g[15]);
    return b;
}
bool guid_parse(const std::string& s, uint8_t out[16]) {
    if (s.size() != 36 || s[8] != '-' || s[13] != '-' || s[18] != '-' || s[23] != '-') return false;
    int n = 0;
    for (size_t i = 0; i < s.size() && n < 16; ++i) {
        if (s[i] == '-') continue;
        unsigned v = 0;
        if (std::sscanf(s.substr(i, 2).c_str(), "%2x", &v) != 1) return false;
        out[n++] = static_cast<uint8_t>(v);
        ++i;
    }
    return n == 16;
}
std::string ref_text(const uint8_t g[16]) {
    for (int i = 0; i < 16; ++i)
        if (g[i]) return guid_text(g);
    return "none";
}
std::string read_blob_string(uintptr_t) { return {}; }
bool path_exists(const std::string&) { return false; }
std::string data_dir() { return "/nonexistent"; }
bool clones_registry_known(const uint8_t[16]) { return false; }
struct LogLine {
    int level;
    std::string text;
};
std::vector<LogLine> g_test_log;
void logf(int level, const char* fmt, ...) {
    char b[2048];
    va_list ap;
    va_start(ap, fmt);
    std::vsnprintf(b, sizeof b, fmt, ap);
    va_end(ap);
    g_test_log.push_back({level, b});
}
KilnContentValue decode(const Field& f, const uint8_t* b) {
    KilnContentValue v{};
    v.type = f.vt;
    if (f.vt == KILN_CV_GUID) {
        std::memcpy(v.guid, b, 16);
        return v;
    }
    uint64_t u = 0;
    std::memcpy(&u, b, f.bytes);
    v.i = static_cast<int64_t>(u);
    v.f = static_cast<double>(v.i);
    return v;
}
std::string show(const Field&, const KilnContentValue& v) { return std::to_string(v.i); }
bool encode(const Field& f, const KilnContentValue& v, uint8_t* bytes, std::string*) {
    const int64_t i = v.i;
    std::memcpy(bytes, &i, f.bytes);
    return true;
}
double as_double(const KilnContentValue& v) { return v.f; }
uint8_t* near_next = nullptr;
uint8_t* near_end = nullptr;
void* near_alloc(uintptr_t, size_t n) {
    n = (n + 15) & ~size_t(15);
    if (!near_next || n > static_cast<size_t>(near_end - near_next)) return nullptr;
    void* p = near_next;
    near_next += n;
    return std::memset(p, 0, n);
}
void* near_alloc_between(uintptr_t target, uintptr_t, uintptr_t, size_t n) { return near_alloc(target, n); }
Registry no_items;
Registry& reg(uint32_t) { return no_items; }
const Entry* Registry::get(uint32_t) const { return nullptr; }
std::string mods_item;  // the GUID of an item a mod adds: the item registry has it, no resource does
const Entry* Registry::lookup(const std::string& key) const {
    static const Entry added{};
    return key == mods_item && !key.empty() ? &added : nullptr;
}
const Field* Schema::find(const std::string&) const { return nullptr; }
bool nc_is_new(uint32_t, uint32_t) { return false; }

namespace gd {
std::map<std::string, TType> types;  // by name; a type's hash is FNV-1a of it, as the game's
std::map<std::pair<uint32_t, std::string>, std::vector<uint8_t>> resources;  // (type hash, the GUID's text)
GRegistry templates;
GRegistry& greg(uint32_t) { return templates; }
const GEntry* GRegistry::get(uint32_t id) const {
    for (const GEntry& e : entries)
        if (e.id == id) return &e;
    return nullptr;
}
const GEntry* GRegistry::lookup(const std::string& key) const {
    for (const GEntry& e : entries)
        if (e.name == key) return &e;
    return nullptr;
}
std::vector<const GEntry*> GRegistry::select(const std::string& sel) const {
    std::vector<const GEntry*> all;
    for (const GEntry& e : entries)
        if (sel == e.name || sel == "Row_*") all.push_back(&e);
    return all;
}
Node root_of(uint32_t, const GEntry& e) { return Node{&types.at("Row"), e.addr}; }
void buff_guid_note(const uint8_t[16]) {}
bool buff_guid(uint32_t, uint8_t[16]) { return false; }
const TType* TType::resolved() const {
    const TType* t = this;
    for (int i = 0; i < 8 && t->kind == K_TYPEDEF; ++i) t = t->inner();
    return t;
}
const TType* TType::inner() const { return reinterpret_cast<const TType*>(inner_rec); }
const TType* TField::type() const { return reinterpret_cast<const TType*>(type_rec); }
const TType* type_hash(uint32_t h) {
    for (const auto& [_, t] : types)
        if (t.hash == h) return &t;
    return nullptr;
}
const TType* type_named(const std::string& n) {
    const auto it = types.find(n);
    return it == types.end() ? nullptr : &it->second;
}
const TField* TType::field(const std::string& n) const {
    for (const auto& f : fields)
        if (f.name == n) return &f;
    return nullptr;
}
bool res_list(uint32_t type, std::vector<std::array<uint8_t, 16>>* guids) {
    guids->clear();
    for (const auto& [key, _] : resources)
        if (key.first == type) {
            std::array<uint8_t, 16> g{};
            guid_parse(key.second, g.data());
            guids->push_back(g);
        }
    return true;
}
uintptr_t res_data(const uint8_t guid[16], uint32_t type, uint64_t* size) {
    const auto it = resources.find({type, guid_text(guid)});
    if (it == resources.end()) return 0;
    if (size) *size = it->second.size();
    return reinterpret_cast<uintptr_t>(it->second.data());
}
bool valid_section(uint32_t s) { return s == KILN_GD_TEMPLATES; }
const char* section_name(uint32_t) { return "templates"; }
uint32_t section_of(const std::string& n) { return n == "templates" ? KILN_GD_TEMPLATES : 0; }
uint64_t generation() { return 1; }
void gd_pack_add(KilnOwner, uint32_t, const gjson&, const std::string&, ApplyResult*) {}
void clones_packs_begin() {}
gjson clones_export(uint32_t) { return gjson::object(); }
std::string entry_key(uint32_t, const GEntry& e) { return e.name; }
void clones_packs_end() {}
void buffs_sync() {}
}  // namespace gd
}  // namespace kc

namespace {
using namespace kc;
using namespace kc::gd;

int checks = 0;
std::vector<std::string> failures;
void check(bool ok, const std::string& why) {
    ++checks;
    if (!ok) failures.push_back(why);
}

const std::string G_OLD = "11111111-1111-1111-1111-111111111111", G_NEW = "22222222-2222-2222-2222-222222222222",
                  G_TWO = "33333333-3333-3333-3333-333333333333", W_OLD = "44444444-4444-4444-4444-444444444444",
                  W_NEW = "55555555-5555-5555-5555-555555555555", S_OLD = "66666666-6666-6666-6666-666666666666",
                  S_NEW = "77777777-7777-7777-7777-777777777777", P_OLD = "88888888-8888-8888-8888-888888888888",
                  P_NEW = "99999999-9999-9999-9999-999999999999", M_NEW = "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa",
                  L_NEW = "bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb", ST_NEW = "cccccccc-cccc-cccc-cccc-cccccccccccc",
                  I_NEW = "dddddddd-dddd-dddd-dddd-dddddddddddd", NOWHERE = "eeeeeeee-eeee-eeee-eeee-eeeeeeeeeeee",
                  NOWHERE2 = "f0f0f0f0-f0f0-f0f0-f0f0-f0f0f0f0f0f0", NOWHERE3 = "f1f1f1f1-f1f1-f1f1-f1f1-f1f1f1f1f1f1",
                  NOWHERE4 = "f2f2f2f2-f2f2-f2f2-f2f2-f2f2f2f2f2f2", MODS_ITEM = "f3f3f3f3-f3f3-f3f3-f3f3-f3f3f3f3f3f3",
                  I_OLD = "f4f4f4f4-f4f4-f4f4-f4f4-f4f4f4f4f4f4", R_OLD = "f5f5f5f5-f5f5-f5f5-f5f5-f5f5f5f5f5f5",
                  R_NEW = "f6f6f6f6-f6f6-f6f6-f6f6-f6f6f6f6f6f6", GR_OLD = "f7f7f7f7-f7f7-f7f7-f7f7-f7f7f7f7f7f7",
                  GR_NEW = "f8f8f8f8-f8f8-f8f8-f8f8-f8f8f8f8f8f8", NOWHERE5 = "f9f9f9f9-f9f9-f9f9-f9f9-f9f9f9f9f9f9";
constexpr uint32_t ELSEWHERE = 0x1234abcd;  // the id a collider holds from its template's material, not from its reference

std::array<uint8_t, 16> gb(const std::string& s) {
    std::array<uint8_t, 16> g{};
    guid_parse(s, g.data());
    return g;
}
uint32_t idof(const std::string& s) { return kc::fnv1a(gb(s).data(), 16); }

uintptr_t rec(const TType& t) { return reinterpret_cast<uintptr_t>(&t); }
TType& type(const std::string& name, uint32_t kind, uint32_t size, const TType* inner = nullptr) {
    TType& t = types[name];
    t.name = name, t.brief = name, t.kind = kind, t.size = size, t.hash = kc::fnv1a(name.data(), name.size());
    t.inner_rec = inner ? rec(*inner) : 0;
    return t;
}
// a reference field's type: ObjectReference<target>, behind a typedef of that name (when given)
const TType* ref_type(const std::string& target, const std::string& alias = "") {
    const TType& r = type("keen::ObjectReference<" + target + ">", K_REF, 16);
    return alias.empty() ? &r : &type(alias, K_TYPEDEF, 16, &r);
}

// the UI texture kiln.assets has (a client checks an icon's image; a loca tag and a state id are never loaded)
bool have_texture(const uint8_t g[16], uint32_t type) {
    static const std::string name = "keen::UiTextureResource";
    return type == kc::fnv1a(name.data(), name.size()) && kc::guid_text(g) == I_NEW;
}

// The row's members and where they are. The ids: the game's reference and its number beside it.
constexpr uint32_t ITEM_REF = 0, ITEM = 16, WORKSHOP = 20, WORKSHOP_ID = 36, SEQUENCE = 40, SEQUENCE_ID = 56, PERKS = 60, PERK_IDS = 92,
                   MATERIAL = 100, FEEDBACK_ID = 116, MODEL = 120, LOCA = 136, STATE = 152, ICON = 168, PROGRAM = 184, PROGRAM_ID = 200, GRAPH = 204, SIZE = 220;
constexpr uint32_t ROW_B = 512;  // a second row, for rules on several

std::vector<uint8_t> arena;
std::vector<uint8_t> pristine;
GEntry row;

void setup() {
    const TType& u32 = type("keen::uint32", K_U32, 4);
    TType& hashed = type("keen::WorkshopId", K_STRUCT, 4);  // an id in a struct of its own
    hashed.fields = {{"value", rec(u32), 0}};
    const TType& item_ref = *ref_type("keen::ItemInfo", "keen::ItemReference");
    const TType& workshop = *ref_type("keen::Workshop", "keen::WorkshopReference");
    const TType& sequence = *ref_type("keen::actor::ActorSequence", "keen::actor::SequenceReference");
    const TType& perk = *ref_type("keen::Perk", "keen::PerkReference");
    const TType& material = *ref_type("keen::RenderMaterialResource", "keen::MaterialReference");
    const TType& model = *ref_type("keen::RenderModel", "keen::ModelReference");
    const TType& loca = *ref_type("keen::LocaTag", "keen::LocaTagReference");
    const TType& state = *ref_type("keen::animationgraph::StateId", "keen::animationgraph::StateIdReference");
    const TType& icon = *ref_type("keen::UiImage", "keen::UiImageReference");
    type("keen::UiTextureResource", K_STRUCT, 56);
    const TType& program = *ref_type("keen::ImpactDefinition", "keen::ImpactProgramReference");
    const TType& graph = *ref_type("keen::anim_graph::tool_graph::AnimationGraph2_0");  // the tool type; what is loaded is the runtime form
    TType& perks = type("keen::PerkRefs", K_ARRAY, 32, &perk);
    perks.count = 2;
    TType& ids = type("keen::PerkIds", K_ARRAY, 8, &u32);
    ids.count = 2;
    TType& r = type("Row", K_STRUCT, SIZE);
    r.fields = {{"itemRef", rec(item_ref), ITEM_REF},     {"item", rec(u32), ITEM},
                {"workshop", rec(workshop), WORKSHOP},    {"workshopId", rec(hashed), WORKSHOP_ID},
                {"sequence", rec(sequence), SEQUENCE},    {"sequenceId", rec(u32), SEQUENCE_ID},
                {"perkReferences", rec(perks), PERKS},    {"perkIds", rec(ids), PERK_IDS},
                {"materialOverride", rec(material), MATERIAL}, {"materialFeedbackId", rec(u32), FEEDBACK_ID},
                {"model", rec(model), MODEL},             {"caption", rec(loca), LOCA},
                {"state", rec(state), STATE},             {"icon", rec(icon), ICON},
                {"program", rec(program), PROGRAM},       {"programId", rec(u32), PROGRAM_ID},
                {"animationGraph", rec(graph), GRAPH}};
    for (const auto& [t, g] : std::vector<std::pair<std::string, std::string>>{
             {"keen::ItemInfo", G_OLD}, {"keen::ItemInfo", G_NEW}, {"keen::ItemInfo", G_TWO},
             {"keen::actor::ActorSequenceResource", S_OLD}, {"keen::actor::ActorSequenceResource", S_NEW},
             {"keen::Perk", P_OLD}, {"keen::Perk", P_NEW}, {"keen::RenderMaterialResource", M_NEW}, {"keen::RenderModel", G_OLD},
             {"keen::UiTextureResource", I_OLD}, {"keen::ImpactProgram", R_OLD}, {"keen::ImpactProgram", R_NEW},
             {"keen::anim_graph::runtime_graph::AnimationGraphResource2_0", GR_OLD}, {"keen::anim_graph::runtime_graph::AnimationGraphResource2_0", GR_NEW}})
        resources[{kc::fnv1a(t.data(), t.size()), g}].assign(64, 0);

    arena.assign(1 << 16, 0);
    near_next = arena.data() + 1024, near_end = arena.data() + arena.size();
    auto ref = [&](uint32_t at, const std::string& g) { const auto b = gb(g); std::memcpy(arena.data() + at, b.data(), 16); };
    auto num = [&](uint32_t at, uint32_t v) { std::memcpy(arena.data() + at, &v, 4); };
    ref(ITEM_REF, G_OLD), num(ITEM, idof(G_OLD));
    ref(WORKSHOP, W_OLD), num(WORKSHOP_ID, idof(W_OLD));
    ref(SEQUENCE, S_OLD), num(SEQUENCE_ID, idof(S_OLD));
    ref(PERKS, P_OLD), num(PERK_IDS, idof(P_OLD));
    num(FEEDBACK_ID, ELSEWHERE);  // materialOverride is none
    ref(MODEL, G_OLD), ref(ICON, I_OLD);
    ref(PROGRAM, R_OLD), num(PROGRAM_ID, idof(R_OLD));
    ref(GRAPH, GR_OLD);
    std::copy(arena.begin(), arena.begin() + SIZE, arena.begin() + ROW_B);
    pristine.assign(arena.begin(), arena.begin() + SIZE);
    row.id = 7, row.name = "Row_A", row.addr = reinterpret_cast<uintptr_t>(arena.data());
    GEntry other = row;
    other.id = 8, other.name = "Row_B", other.addr = row.addr + ROW_B;
    templates.entries = {row, other};
    templates.type = &r, templates.root = Root::Plain, templates.available = true, templates.qtype = "Row";
    for (const auto& [o, mod] : std::vector<std::pair<KilnOwner, const char*>>{{21, "a"}, {22, "b"}}) set_owner_label(o, std::string("pack ") + mod);
    set_owner_label(31, "mod c"), set_owner_label(41, "server sync");
    mods_item = MODS_ITEM;
    res_exists = have_texture;
}

std::string ref_at(uint32_t at) { return ref_text(arena.data() + at); }
uint32_t num_at(uint32_t at) {
    uint32_t v = 0;
    std::memcpy(&v, arena.data() + at, 4);
    return v;
}
std::string hex(uint32_t v) {
    char b[16];
    std::snprintf(b, sizeof b, "0x%08x", v);
    return b;
}
// a reference and its id as the game reads them
void pair_is(uint32_t ref, uint32_t id, const std::string& want_ref, uint32_t want_id, const std::string& what) {
    const std::string r = want_ref.empty() ? "none" : want_ref;
    check(ref_at(ref) == r && num_at(id) == want_id,
          what + ": reads " + ref_at(ref) + " id " + hex(num_at(id)) + ", want " + r + " id " + hex(want_id));
}
void game_is_back(const std::string& what) {
    check(std::equal(pristine.begin(), pristine.end(), arena.begin()), what + ": the row is not the game's");
    check(std::equal(pristine.begin(), pristine.end(), arena.begin() + ROW_B), what + ": the other row is not the game's");
}

// ---- data packs, applied as content.cpp applies them
struct Pack {
    std::string mod;
    KilnOwner owner;
    gjson rule;  // the row's paths, in the pack's order
    std::string rows = "Row_A";
};
std::vector<std::string> pack_errors;
uint64_t pack_seq(uint64_t mod_index) { return ((mod_index + 1) << 44) | (1ull << 32); }  // packs.cpp pack_base
void apply_packs(const std::vector<Pack>& packs) {
    pack_errors.clear();
    gd_packs_begin();
    {
        std::lock_guard lock(store_mutex());
        for (KilnOwner o : {KilnOwner(21), KilnOwner(22)}) store_drop_owner(o);
        for (size_t i = 0; i < packs.size(); ++i) {
            const Pack& p = packs[i];
            std::string err;
            store_flush(&err);
            ApplyResult out;
            const gjson doc{{"templates", {{p.rows, p.rule}}}};
            gd_pack_sections(p.owner, pack_seq(i), doc, p.mod + "/content/rules.json", &out);
            for (const std::string& e : out.errors) pack_errors.push_back(p.mod + ": " + e);
            for (const std::string& e : out.warnings) pack_errors.push_back(p.mod + " (warning): " + e);
        }
    }
    gd_packs_end();
}
void no_errors(const std::string& what) {
    std::string all;
    for (const std::string& e : pack_errors) all += " [" + e + "]";
    check(pack_errors.empty(), what + " is refused:" + all);
}
Pack A(gjson rule) { return {"a", 21, std::move(rule)}; }
Pack B(gjson rule) { return {"b", 22, std::move(rule)}; }
void clean() {
    apply_packs({});
    std::lock_guard lock(store_mutex());
    std::string err;
    store_drop_owner(31), store_drop_owner(41);
    store_flush(&err);
    g_test_log.clear();
    game_is_back("after taking everything off");
}

std::vector<std::string> conflicts() {
    std::vector<std::string> out;
    for (const Conflict& c : store_conflicts()) out.push_back(c.what);
    std::sort(out.begin(), out.end());
    return out;
}
// the content sync's document on a joined client (ContentSync.Apply: what it had put is off first)
void server_says(const gjson& row_a) {
    pack_errors.clear();
    {
        std::lock_guard lock(store_mutex());
        store_drop_owner(41);
    }
    gd_owner_gone(41);
    ApplyResult out;
    gd_pack_sections(41, sync_seq_base(41, "server sync"), gjson{{"templates", {{"Row_A", row_a}}}}, "server sync", &out);
    for (const std::string& e : out.errors) pack_errors.push_back("server sync: " + e);
}
gjson sent() {
    gjson doc = gjson::object();
    gd_export(doc, KILN_CONTENT_EXPORT_GAMEDATA);
    return doc;
}
size_t logged(int level, const std::string& part) {
    size_t n = 0;
    for (const LogLine& l : g_test_log)
        if (l.level == level && l.text.find(part) != std::string::npos) ++n;
    return n;
}

// ================================================================================================================
void a_reference_takes_its_id() {
    apply_packs({A({{"itemRef", G_NEW}})});
    no_errors("a rule on itemRef");
    pair_is(ITEM_REF, ITEM, G_NEW, idof(G_NEW), "a rule on itemRef");
    apply_packs({A({{"materialOverride", M_NEW}})});
    no_errors("a rule on materialOverride");
    pair_is(MATERIAL, FEEDBACK_ID, M_NEW, idof(M_NEW), "a rule on materialOverride");
    apply_packs({A({{"workshop", W_NEW}})});
    no_errors("a rule on workshop (a type only the editor has)");
    pair_is(WORKSHOP, WORKSHOP_ID, W_NEW, idof(W_NEW), "a rule on workshop");
    apply_packs({A({{"sequence", S_NEW}})});
    no_errors("a rule on sequence");
    pair_is(SEQUENCE, SEQUENCE_ID, S_NEW, idof(S_NEW), "a rule on sequence");
    apply_packs({A({{"perkReferences[1]", P_NEW}})});
    no_errors("a rule on perkReferences[1]");
    pair_is(PERKS + 16, PERK_IDS + 4, P_NEW, idof(P_NEW), "a rule on perkReferences[1]");
    pair_is(PERKS, PERK_IDS, P_OLD, idof(P_OLD), "the other perk slot");
    clean();
}

void none_writes_no_id() {
    apply_packs({A({{"itemRef", "none"}, {"workshop", "none"}, {"sequence", "none"}, {"perkReferences[0]", "none"}})});
    no_errors("rules of \"none\"");
    pair_is(ITEM_REF, ITEM, "", 0, "\"none\" on itemRef");
    pair_is(WORKSHOP, WORKSHOP_ID, "", 0, "\"none\" on workshop");
    pair_is(SEQUENCE, SEQUENCE_ID, "", 0, "\"none\" on sequence");
    pair_is(PERKS, PERK_IDS, "", 0, "\"none\" on perkReferences[0]");
    clean();
    // an id that came from somewhere else (the game's reference is none, its id is not) stays
    apply_packs({A({{"materialOverride", "none"}})});
    pair_is(MATERIAL, FEEDBACK_ID, "", ELSEWHERE, "\"none\" on an id that was never the reference's");
    clean();
    // {"mul": 1}: the game's own reference, with the game's own id
    apply_packs({A({{"itemRef", {{"mul", 1}}}, {"materialOverride", {{"mul", 1}}}})});
    pair_is(ITEM_REF, ITEM, G_OLD, idof(G_OLD), "{\"mul\": 1}");
    pair_is(MATERIAL, FEEDBACK_ID, "", ELSEWHERE, "{\"mul\": 1} on an id from elsewhere");
    clean();
}

void the_rules_own_id_stays() {
    const std::vector<std::pair<std::string, gjson>> orders = {
        {"the id after the reference", {{"itemRef", G_NEW}, {"item", 5}, {"sequence", S_NEW}, {"sequenceId", 6}, {"perkReferences[0]", P_NEW}, {"perkIds[0]", 7}}},
        {"the id before the reference", {{"item", 5}, {"itemRef", G_NEW}, {"sequenceId", 6}, {"sequence", S_NEW}, {"perkIds[0]", 7}, {"perkReferences[0]", P_NEW}}}};
    for (const auto& [name, rule] : orders) {
        apply_packs({A(rule)});
        no_errors(name);
        pair_is(ITEM_REF, ITEM, G_NEW, 5, name + ", item");
        pair_is(SEQUENCE, SEQUENCE_ID, S_NEW, 6, name + ", sequence");
        pair_is(PERKS, PERK_IDS, P_NEW, 7, name + ", perk");
        clean();
    }
}

// an id in a struct of its own named by its member, and two clone definitions (the same owner, source and sequence number): the
// one that names the id keeps it, a later one's reference takes it again
void named_in_a_struct_and_definitions() {
    apply_packs({A({{"workshopId.value", 8}, {"workshop", W_NEW}})});
    no_errors("an id named by its struct's member");
    pair_is(WORKSHOP, WORKSHOP_ID, W_NEW, 8, "workshopId.value beside workshop");
    clean();
    std::vector<std::string> errs;
    // a clone of a clone: every definition's fields go on with the last one's source and one sequence number (gamedata_clones.cpp
    // apply_fields, over the real thing in clone_components_test.cpp)
    auto define = [&](const std::string& path, const gjson& v) {
        std::lock_guard lock(store_mutex());
        apply_value(31, 1, KILN_GD_TEMPLATES, row, path, v, "definition derived", &errs);
        after_changes();
    };
    define("item", 5);
    define("itemRef", G_NEW);
    pair_is(ITEM_REF, ITEM, G_NEW, 5, "one definition naming both");
    forget_named_ids(31);
    define("itemRef", G_TWO);
    pair_is(ITEM_REF, ITEM, G_TWO, idof(G_TWO), "a definition derived from it with another reference");
    // one source for two code calls (an object written at one path, twice): the second call's reference takes its id again
    const uint64_t first = next_code_seq();
    auto call = [&](uint64_t seq, const std::string& path, const gjson& v) {
        std::lock_guard lock(store_mutex());
        apply_value(31, seq, KILN_GD_TEMPLATES, row, path, v, "mod c: one source", &errs);
        after_changes();
    };
    call(first, "item", 5);
    call(first, "itemRef", G_NEW);
    pair_is(ITEM_REF, ITEM, G_NEW, 5, "one code call naming both");
    call(next_code_seq(), "itemRef", G_TWO);
    pair_is(ITEM_REF, ITEM, G_TWO, idof(G_TWO), "a later code call with the same source");
    check(errs.empty(), "no errors");
    clean();
}

void typedef_references() {
    apply_packs({A({{"caption", L_NEW}, {"state", ST_NEW}, {"icon", I_NEW}})});
    no_errors("loca tag, state id and UI image, declared through typedefs");
    check(ref_at(LOCA) == L_NEW && ref_at(STATE) == ST_NEW && ref_at(ICON) == I_NEW,
          "they are written: " + ref_at(LOCA) + " " + ref_at(STATE) + " " + ref_at(ICON));
    check(g_test_log.empty() || (logged(KILN_LOG_WARN, "") == 0), "no warning for a reference that is right");
    clean();
}

void what_is_wrong_is_written_and_said() {
    g_test_log.clear();
    apply_packs({A({{"model", NOWHERE}})});
    no_errors("a rule on a model nothing has");
    check(ref_at(MODEL) == NOWHERE, "it is written all the same: " + ref_at(MODEL));
    check(logged(KILN_LOG_WARN, NOWHERE) == 1, "one warning names it (" + std::to_string(logged(KILN_LOG_WARN, NOWHERE)) + ")");
    apply_packs({A({{"model", NOWHERE}})});
    apply_packs({A({{"model", NOWHERE}})});
    check(logged(KILN_LOG_WARN, NOWHERE) == 1, "a re-application says it once");
    apply_packs({A({{"model", P_NEW}})});  // the GUID of a perk (which type has it is asked of the types service: not here)
    no_errors("a rule with another type's GUID");
    check(ref_at(MODEL) == P_NEW && logged(KILN_LOG_WARN, P_NEW) == 1, "written, with its own warning");
    apply_packs({A({{"workshop", NOWHERE2}})});  // no resource of the workshop type at all
    no_errors("a rule on a type only the editor has");
    check(logged(KILN_LOG_INFO, NOWHERE2) == 1 && logged(KILN_LOG_WARN, NOWHERE2) == 0, "an information line, no warning");
    clean();
    // a picture nothing has: the line says what it does to the game, and names the mod, the file and the rule
    apply_packs({A({{"icon", NOWHERE}})});
    no_errors("a rule on a picture nothing has");
    check(ref_at(ICON) == NOWHERE, "it is written: " + ref_at(ICON));
    std::string line;
    for (const LogLine& l : g_test_log)
        if (l.level == KILN_LOG_WARN) line += l.text;
    for (const char* part : {"a/content/rules.json: templates Row_A", "Row_A.icon", NOWHERE.c_str(), "keen::UiTextureResource", "the game stops when it draws"})
        check(line.find(part) != std::string::npos, std::string("the picture's line says \"") + part + "\": " + line);
    clean();
    // an item a mod adds is no resource, and is there
    apply_packs({A({{"itemRef", MODS_ITEM}})});
    no_errors("a rule with a mod's new item");
    pair_is(ITEM_REF, ITEM, MODS_ITEM, idof(MODS_ITEM), "a mod's new item");
    check(g_test_log.empty(), "nothing is said of an item a mod adds" + (g_test_log.empty() ? std::string() : ": " + g_test_log[0].text));
    clean();
}

// one line a rule and GUID, however many entries the rule is on; another rule says its own
void a_rule_says_it_once() {
    apply_packs({{"a", 21, {{"model", NOWHERE3}}, "Row_*"}, B({{"model", NOWHERE3}})});
    check(logged(KILN_LOG_WARN, NOWHERE3) == 2 && logged(KILN_LOG_WARN, "a/content/rules.json: templates Row_*") == 1 &&
              logged(KILN_LOG_WARN, "b/content/rules.json: templates Row_A") == 1,
          "one line for a's rule on two rows, one for b's: " + std::to_string(logged(KILN_LOG_WARN, NOWHERE3)));
    clean();
    // code: one line a mod, however many entries it writes
    std::vector<std::string> errs;
    for (const GEntry& e : templates.entries) {
        std::lock_guard lock(store_mutex());
        apply_value(31, next_code_seq(), KILN_GD_TEMPLATES, e, "model", NOWHERE3, "mod c: templates " + e.name + ".model", &errs);
        after_changes();
    }
    check(errs.empty() && logged(KILN_LOG_WARN, NOWHERE3) == 1, "one line for a mod's writes on two rows: " + std::to_string(logged(KILN_LOG_WARN, NOWHERE3)));
    clean();
}

void two_mods() {
    const std::string both_slots[] = {"templates Row_A.item", "templates Row_A.itemRef"};
    const std::vector<std::string> both(both_slots, both_slots + 2);
    // a loads before b: b wins both slots, one conflict line each
    apply_packs({A({{"itemRef", G_NEW}}), B({{"itemRef", G_TWO}})});
    pair_is(ITEM_REF, ITEM, G_TWO, idof(G_TWO), "two mods on one reference: the later one");
    check(conflicts() == both, "two mods on one reference: a conflict line for the reference and its id");
    apply_packs({A({{"itemRef", G_NEW}})});  // b goes
    pair_is(ITEM_REF, ITEM, G_NEW, idof(G_NEW), "the later mod taken away");
    check(conflicts().empty(), "no conflict left");
    clean();
    apply_packs({A({{"itemRef", G_NEW}}), B({{"itemRef", G_TWO}})});
    apply_packs({B({{"itemRef", G_TWO}})});  // a goes
    pair_is(ITEM_REF, ITEM, G_TWO, idof(G_TWO), "the earlier mod taken away");
    clean();
    // one mod on the reference, one on its id: the conflict line on the id, the later load order wins it
    apply_packs({A({{"itemRef", G_NEW}}), B({{"item", 5}})});
    pair_is(ITEM_REF, ITEM, G_NEW, 5, "a's reference, b's id");
    check(conflicts() == std::vector<std::string>{"templates Row_A.item"}, "a conflict line on the id");
    apply_packs({B({{"item", 5}})});
    pair_is(ITEM_REF, ITEM, G_OLD, 5, "the reference's mod gone: the id's alone");
    clean();
    apply_packs({B({{"item", 5}}), A({{"itemRef", G_NEW}})});
    pair_is(ITEM_REF, ITEM, G_NEW, idof(G_NEW), "the reference's mod loads later: its id wins");
    apply_packs({B({{"item", 5}})});
    pair_is(ITEM_REF, ITEM, G_OLD, 5, "taken away again");
    clean();
}

void code_takes_and_gives_back() {
    std::vector<std::string> errs;
    auto set = [&](const std::string& path, const gjson& v) {
        std::lock_guard lock(store_mutex());
        const uint32_t n = apply_value(31, next_code_seq(), KILN_GD_TEMPLATES, row, path, v, "mod c: templates Row_A." + path, &errs);
        after_changes();
        return n;
    };
    auto reset = [&](const std::string& path) {
        std::lock_guard lock(store_mutex());
        reset_path(31, KILN_GD_TEMPLATES, row, path);
        after_changes();
    };
    for (const auto& [ref, id, path] : std::vector<std::tuple<uint32_t, uint32_t, std::string>>{
             {ITEM_REF, ITEM, "itemRef"}, {SEQUENCE, SEQUENCE_ID, "sequence"}, {PERKS, PERK_IDS, "perkReferences[0]"}}) {
        const std::string g = path == "itemRef" ? G_NEW : path == "sequence" ? S_NEW : P_NEW;
        check(set(path, g) == 1, "code sets " + path);
        pair_is(ref, id, g, idof(g), "code, " + path);
        set(path, {{"reset", true}});
        game_is_back("a reset value of " + path);
        set(path, g);
        reset(path);
        game_is_back("reset of the path " + path);
    }
    // imperative writes: the last one wins
    set("item", 5);
    set("itemRef", G_NEW);
    pair_is(ITEM_REF, ITEM, G_NEW, idof(G_NEW), "a reference set after its id");
    set("item", 5);
    pair_is(ITEM_REF, ITEM, G_NEW, 5, "an id set after its reference");
    // a code path reset takes the reference's id, but not one the mod set itself
    reset("itemRef");
    pair_is(ITEM_REF, ITEM, G_OLD, 5, "reset of the reference keeps the mod's own id");
    reset("item");
    game_is_back("both reset");
    // a list of references by its own path: the ids beside each go back too, not one the mod set itself
    set("perkReferences[0]", P_NEW), set("perkReferences[1]", P_NEW);
    reset("perkReferences");
    game_is_back("reset of the list perkReferences");
    set("perkReferences[0]", P_NEW), set("perkReferences[1]", P_NEW), set("perkIds[1]", 7);
    reset("perkReferences");
    pair_is(PERKS, PERK_IDS, P_OLD, idof(P_OLD), "the first perk after a reset of the list");
    pair_is(PERKS + 16, PERK_IDS + 4, "", 7, "the mod's own id after a reset of the list");
    check(errs.empty(), "no errors");
    clean();
}

void the_sync_sends_both() {
    apply_packs({A({{"itemRef", G_NEW}})});
    gjson doc = sent();
    const gjson body = doc.value("templates", gjson::object()).value("Row_A", gjson::object());
    check(body.value("itemRef", std::string()) == G_NEW && body.value("item", 0u) == idof(G_NEW), "the content sync sends both: " + doc.dump());
    check(!doc.contains("@unchecked"), "nothing unchecked: " + doc.dump());
    clean();
    // what a client before 33.33 would refuse is listed, for the server to send it apart (UncheckedReferences.cs)
    apply_packs({A({{"itemRef", G_NEW}, {"model", NOWHERE}, {"workshop", W_NEW}, {"icon", I_NEW}})});
    doc = sent();
    const gjson b2 = doc.value("templates", gjson::object()).value("Row_A", gjson::object());
    check(b2.value("model", std::string()) == NOWHERE && b2.value("workshop", std::string()) == W_NEW && b2.value("workshopId", gjson()) == gjson(idof(W_NEW)),
          "they are in the document: " + doc.dump());
    gjson paths = doc.value("@unchecked", gjson::object()).value("templates", gjson::object()).value("Row_A", gjson::array());
    std::sort(paths.begin(), paths.end());
    check(paths == gjson{"model", "workshop"}, "and listed: " + doc.dump());
    // a mod's new item too: no resource
    apply_packs({A({{"itemRef", MODS_ITEM}})});
    check(sent().value("@unchecked", gjson::object()).dump() == R"({"templates":{"Row_A":["itemRef"]}})", "a mod's new item: " + sent().dump());
    // there by now: no longer
    apply_packs({A({{"model", NOWHERE}})});
    const std::string model = "keen::RenderModel";
    const auto added = resources.emplace(std::pair{kc::fnv1a(model.data(), model.size()), NOWHERE}, std::vector<uint8_t>(64)).first;
    apply_packs({A({{"model", NOWHERE}})});
    check(!sent().contains("@unchecked"), "a target added since: " + sent().dump());
    resources.erase(added);
    clean();
}

// A joined client: what the server says, and only that.
void a_joined_client() {
    // a target this game has not got (the mod is not here): the game's own stays, said once, and it is no error, which would fail
    // the whole state
    for (int i = 0; i < 2; ++i) server_says({{"icon", NOWHERE4}, {"model", NOWHERE4}, {"itemRef", G_NEW}, {"item", idof(G_NEW)}});
    no_errors("a server's reference to a target this game lacks");
    check(ref_at(ICON) == I_OLD && ref_at(MODEL) == G_OLD, "the game's own picture and model stay: " + ref_at(ICON) + " " + ref_at(MODEL));
    pair_is(ITEM_REF, ITEM, G_NEW, idof(G_NEW), "the rest of the server's state");
    check(logged(KILN_LOG_WARN, NOWHERE4) == 2 && logged(KILN_LOG_WARN, "the game stops") == 0 && logged(KILN_LOG_WARN, "keeps its own") == 2,
          "one line each, and not that the game stops");
    clean();
    // a type nothing can check is written
    server_says({{"workshop", W_NEW}, {"workshopId", idof(W_NEW)}});
    pair_is(WORKSHOP, WORKSHOP_ID, W_NEW, idof(W_NEW), "the server's workshop");
    clean();
    // the server's ids are numbers of its state: one it does not name is the game's there (a rule's own value, or an older Kiln, where
    // few ids followed)
    server_says({{"itemRef", G_NEW}, {"sequence", S_NEW}});
    pair_is(ITEM_REF, ITEM, G_NEW, idof(G_OLD), "a server's reference without an id");
    pair_is(SEQUENCE, SEQUENCE_ID, S_NEW, idof(S_NEW), "a server's sequence without an id: made here on every Kiln");
    clean();
    // as is an id that is never sent
    server_says({{"program", R_NEW}});
    pair_is(PROGRAM, PROGRAM_ID, R_NEW, idof(R_NEW), "a server's program");
    clean();
    // an item's ids and references come in two sections: the id the server names stays
    {
        std::lock_guard lock(store_mutex());
        std::vector<std::string> errs;
        apply_value(41, kSyncSeq | 1, KILN_GD_TEMPLATES, row, "sequenceId", 6, "server sync: items Row_A", &errs);
        apply_value(41, kSyncSeq | 2, KILN_GD_TEMPLATES, row, "sequence", S_NEW, "server sync: itemdata Row_A", &errs);
        after_changes();
        check(errs.empty(), "no errors");
    }
    pair_is(SEQUENCE, SEQUENCE_ID, S_NEW, 6, "the server's sequence with an id of the server's");
    clean();
    // an id the server names stays, in either order
    server_says({{"item", 5}, {"itemRef", G_NEW}});
    pair_is(ITEM_REF, ITEM, G_NEW, 5, "the server's id before its reference");
    // a reference the client puts back to the game's (SyncedMoves.Filter: a sequence it cannot play) takes the server's id back too
    server_says({{"item", idof(G_NEW)}, {"itemRef", {{"mul", 1}}}});
    pair_is(ITEM_REF, ITEM, G_OLD, idof(G_OLD), "the game's own instead of the server's");
    // the game's own put back over a mod of this game's: its id too
    apply_packs({A({{"itemRef", G_TWO}})});
    server_says({{"itemRef", {{"mul", 1}}}});
    pair_is(ITEM_REF, ITEM, G_OLD, idof(G_OLD), "the game's own put back over a mod's");
    server_says(gjson::object());
    pair_is(ITEM_REF, ITEM, G_TWO, idof(G_TWO), "the mod's again");
    clean();
}

// The game never animates a creature whose graph is not there (docs/re/models.md). A graph a mod cooks on this machine can be missing (the
// cook failed), so the rule is refused and the game's graph stays, as before 0.2.0-dev.33.33.
void a_graph_nothing_has() {
    apply_packs({A({{"animationGraph", GR_NEW}})});
    no_errors("a graph a mod serves");
    check(ref_at(GRAPH) == GR_NEW && g_test_log.empty(), "it is written, without a line: " + ref_at(GRAPH));
    clean();
    apply_packs({A({{"animationGraph", NOWHERE5}, {"workshop", W_NEW}})});
    check(ref_at(GRAPH) == GR_OLD, "a graph nothing has: the game's own stays: " + ref_at(GRAPH));
    check(ref_at(WORKSHOP) == W_NEW, "the rule's other values are written");
    check(pack_errors.size() == 1 && pack_errors[0].find("animationGraph: " + NOWHERE5 + " is not a loaded") != std::string::npos,
          "one error names the graph" + (pack_errors.empty() ? std::string() : ": " + pack_errors[0]));
    check(logged(KILN_LOG_INFO, NOWHERE5) == 0, "and no line says that it can't be checked");
    clean();
    {
        std::lock_guard lock(store_mutex());
        std::vector<std::string> errs;
        apply_value(31, kCodeSeq | 1, KILN_GD_TEMPLATES, row, "animationGraph", NOWHERE5, "code", &errs);
        after_changes();
        check(errs.size() == 1, "code is told: " + std::to_string(errs.size()));
    }
    check(ref_at(GRAPH) == GR_OLD, "code: the game's own stays: " + ref_at(GRAPH));
    clean();
    server_says({{"animationGraph", NOWHERE5}, {"itemRef", G_NEW}, {"item", idof(G_NEW)}});
    no_errors("a server's graph this game lacks");
    check(ref_at(GRAPH) == GR_OLD && logged(KILN_LOG_WARN, "keeps its own") == 1, "a joined client keeps its own, one warning: " + ref_at(GRAPH));
    pair_is(ITEM_REF, ITEM, G_NEW, idof(G_NEW), "the rest of the server's state");
    clean();
}

}  // namespace

int main() {
    // a game client (before the first reference: parse_leaf reads it once). A dedicated server checks no model or UI image: the
    // typedef'd UI image is there because a client's kiln.assets has it.
    host_is_server = false;
    setup();
    const std::pair<const char*, void (*)()> all[] = {{"a reference takes its id", a_reference_takes_its_id},
                                                     {"none writes no id", none_writes_no_id},
                                                     {"the rule's own id stays", the_rules_own_id_stays},
                                                     {"named in a struct, definitions", named_in_a_struct_and_definitions},
                                                     {"typedef references", typedef_references},
                                                     {"wrong is written and said", what_is_wrong_is_written_and_said},
                                                     {"two mods", two_mods},
                                                     {"code", code_takes_and_gives_back},
                                                     {"once a rule", a_rule_says_it_once},
                                                     {"sync", the_sync_sends_both},
                                                     {"a joined client", a_joined_client},
                                                     {"a graph nothing has", a_graph_nothing_has}};
    for (const auto& [name, fn] : all) {
        const size_t before = failures.size();
        fn();
        clean();
        for (size_t i = before; i < failures.size(); ++i) std::printf("FAIL [%s] %s\n", name, failures[i].c_str());
    }
    std::printf("gd-rule-refs-test: %d checks, %zu failures\n", checks, failures.size());
    return failures.empty() ? 0 : 1;
}
