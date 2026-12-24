// SPDX-License-Identifier: MIT
// gd::boot_reference (gamedata_walk.cpp): what a boot resource patch's "set" writes into a reference, and what it says
// (resource-patches.md "References"): the data rules' words and target check before any world, where a target that is not
// there, or is another type, is written and warned about. Made-up types and resources.
// gamedata_bootrefs.cpp is included for the patcher's hooks. No game, no Wine.
#include "../gamedata_bootrefs.cpp"
#include "../gamedata_walk.cpp"

#include <cstdarg>
#include <cstdio>
#include <list>
#include <stdexcept>

namespace kc {
const KilnApi* g_api = nullptr;
KilnOwner g_owner = 7;
void logf(int, const char*, ...) {}
std::string data_dir() { return "/nonexistent"; }
bool path_exists(const std::string&) { return false; }
bool rd(uintptr_t address, void* out, size_t n) {
    std::memcpy(out, reinterpret_cast<const void*>(address), n);
    return true;
}
std::string read_blob_string(uintptr_t field) {
    int32_t off = 0;
    uint32_t len = 0;
    std::memcpy(&off, reinterpret_cast<const void*>(field), 4);
    std::memcpy(&len, reinterpret_cast<const void*>(field + 4), 4);
    return off && len ? std::string(reinterpret_cast<const char*>(field + off), len) : std::string();
}
std::string lower(std::string s) {
    for (char& c : s)
        if (c >= 'A' && c <= 'Z') c = static_cast<char>(c - 'A' + 'a');
    return s;
}
// a GUID of the test is 36 characters, one hex digit repeated: its 16 bytes are that digit twice
bool guid_parse(const std::string& s, uint8_t out[16]) {
    if (s.size() != 36 || s[8] != '-') return false;
    const int d = s[0] <= '9' ? s[0] - '0' : (s[0] | 32) - 'a' + 10;
    std::memset(out, d * 17, 16);
    return true;
}
std::string guid_text(const uint8_t* g) {
    const char d = "0123456789abcdef"[g[0] & 15];
    std::string s(36, d);
    for (const int at : {8, 13, 18, 23}) s[static_cast<size_t>(at)] = '-';
    return s;
}
uint32_t fnv1a(const void* data, size_t n) {
    uint32_t h = 2166136261u;
    for (size_t i = 0; i < n; ++i) h = (h ^ static_cast<const uint8_t*>(data)[i]) * 16777619u;
    return h;
}
namespace gd {
std::map<std::string, TType> g_types;  // by name; a type's hash is fnv1a of it, as the game's
std::map<std::pair<uint32_t, uint8_t>, std::vector<uint8_t>> g_resources;  // (type hash, the GUID's byte) -> bytes
const TType* TType::resolved() const { return this; }
const TType* TType::inner() const { return reinterpret_cast<const TType*>(inner_rec); }
const TType* TField::type() const { return reinterpret_cast<const TType*>(type_rec); }
const TField* TType::field(const std::string& n) const {
    for (const TField& f : fields)
        if (lower(f.name) == lower(n)) return &f;
    return nullptr;
}
const TType* type_named(const std::string& name) {
    const auto it = g_types.find(name);
    return it == g_types.end() ? nullptr : &it->second;
}
const TType* type_hash(uint32_t hash) {
    for (const auto& [name, t] : g_types)
        if (t.hash == hash) return &t;
    return nullptr;
}
bool res_list(uint32_t type, std::vector<std::array<uint8_t, 16>>* guids) {
    guids->clear();
    for (const auto& [key, bytes] : g_resources)
        if (key.first == type) {
            std::array<uint8_t, 16> g;
            g.fill(key.second);
            guids->push_back(g);
        }
    return true;
}
uintptr_t res_data(const uint8_t guid[16], uint32_t type, uint64_t* size) {
    const auto it = g_resources.find({type, guid[0]});
    if (it == g_resources.end()) return 0;
    if (size) *size = it->second.size();
    return reinterpret_cast<uintptr_t>(it->second.data());
}
}  // namespace gd
}  // namespace kc

namespace {
using namespace kc;
using namespace kc::gd;
int checks = 0;
void check(bool ok, const std::string& why) {
    if (!ok) throw std::runtime_error(why);
    ++checks;
}
bool has(const std::string& s, const std::string& part) { return s.find(part) != std::string::npos; }
const char* const kMaterial = "keen::RenderMaterialResource";
const char* const kModel = "keen::RenderModel";
const char* const kTexture = "keen::UiTextureResource";
const char* const kTemplate = "keen::ecs::TemplateResource";
std::string guid_of(char d) {
    std::string s(36, d);
    for (const int at : {8, 13, 18, 23}) s[static_cast<size_t>(at)] = '-';
    return s;
}

TType& add_type(const std::string& name, uint32_t kind = K_STRUCT, uint32_t size = 8) {
    TType& t = g_types[name];
    t.name = t.brief = name, t.kind = kind, t.size = size, t.hash = kc::fnv1a(name.data(), name.size());
    return t;
}
// a resource of `type` under the GUID of digit d, with a name at +0 (a BlobString: offset, length, then the text)
void resource(const char* type, char d, const std::string& name = "") {
    uint8_t g[16];
    kc::guid_parse(guid_of(d), g);
    std::vector<uint8_t>& b = g_resources[{kc::fnv1a(type, std::strlen(type)), g[0]}];
    b.assign(64, 0);
    const int32_t off = name.empty() ? 0 : 16;
    const uint32_t len = static_cast<uint32_t>(name.size());
    std::memcpy(b.data(), &off, 4);
    std::memcpy(b.data() + 4, &len, 4);
    std::memcpy(b.data() + 16, name.data(), name.size());
}
// the reference field whose type is ObjectReference<target>
Field ref_to(const std::string& target) {
    const std::string name = "keen::ObjectReference<" + target + ">";
    add_type(name, K_REF, 16);
    Field f;
    f.type_name = name, f.bytes = 16, f.vt = KILN_CV_GUID, f.ref = true;
    return f;
}
// the same, declared through a typedef, as most of the game's structs have it (keen::LocaTagReference)
Field typedef_to(const std::string& name, const std::string& target) {
    Field f = ref_to(target);
    add_type(name, K_TYPEDEF, 16).inner_rec = reinterpret_cast<uintptr_t>(type_named(f.type_name));
    f.type_name = name;
    return f;
}
bool written(const BootRef& r, char d) {
    uint8_t g[16] = {};
    if (d != '0') kc::guid_parse(guid_of(d), g);
    return r.error.empty() && std::memcmp(r.guid, g, 16) == 0;
}

// ---- the services boot_reference asks: the side, and every type of the game (for what a wrong GUID is) ----
std::vector<const TType*> g_all;
std::vector<std::string> g_all_names;
uint32_t KILN_CALL t_count() { return static_cast<uint32_t>(g_all.size()); }
const KilnType* KILN_CALL t_at(uint32_t i) { return reinterpret_cast<const KilnType*>(g_all[i]); }
KilnResult KILN_CALL t_info(const KilnType* k, KilnTypeInfo* out) {
    const TType* t = reinterpret_cast<const TType*>(k);
    out->kind = t->kind == K_STRUCT ? KILN_TYPE_STRUCT : KILN_TYPE_OBJECT_REFERENCE;
    out->hash = t->hash;
    out->qualified_name = KilnStr{t->name.data(), t->name.size()};
    return KILN_OK;
}
KilnTypesApi types_api{};
KilnApi api{};
const void* KILN_CALL service(KilnStr name, uint32_t) {
    return std::string(name.ptr, name.len) == KILN_TYPES_SERVICE ? &types_api : nullptr;
}
uint32_t KILN_CALL side() { return KILN_SIDE_CLIENT; }

void setup() {
    for (const char* t : {kMaterial, kModel, kTexture, kTemplate, "keen::Perk", "keen::ItemInfo", "keen::actor::ActorSequenceResource",
                          "keen::actor::ActorSubSequenceResource", "keen::VoxelModelResource", "keen::ecs::DefaultInventoryResource",
                          "keen::ItemRegistryResource", "keen::WorkshopDefinition"})
        add_type(t);
    g_types[kTemplate].fields = {{"name", 0, 0}};
    g_types["keen::ItemInfo"].fields = {{"debugName", 0, 0}};
    g_types["keen::Perk"].fields = {{"debugName", 0, 0}};
    resource(kMaterial, '1');
    resource(kModel, '2');
    resource(kTexture, '3');
    resource(kTemplate, '4', "Explosion_Big");
    resource("keen::ItemInfo", '5', "Weapon_Sword");
    resource("keen::Perk", '6', "Perk_Fire");
    resource(kTemplate, '7', "Perk_Storm");
    resource("keen::Perk", '8', "perk_storm");
    for (const auto& [name, t] : g_types) g_all.push_back(&t);
    types_api.type_count = &t_count, types_api.type_at = &t_at, types_api.type_info = &t_info;
    api.service = &service, api.side = &side;
    kc::g_api = &api;
    host_is_server = false;  // before the first reference: boot_reference reads it once
}

void references() {
    BootNames names;
    auto ref = [&](const Field& f, const std::string& text) { return boot_reference(f, text, &names); };
    const Field material = ref_to(kMaterial);
    check(written(ref(material, guid_of('1')), '1') && ref(material, guid_of('1')).warning.empty(), "a loaded target is written and nothing is said");
    for (const char* none : {"", "none", "00000000-0000-0000-0000-000000000000"}) {
        const BootRef r = ref(material, none);
        check(written(r, '0') && r.warning.empty(), "none clears the reference");
    }
    BootRef r = ref(material, guid_of('9'));
    check(written(r, '9') && has(r.warning, "nothing in the game or the mods has a keen::RenderMaterialResource"), "a GUID nobody has is written and warned about");
    r = ref(material, guid_of('2'));
    check(written(r, '2') && has(r.warning, "is a keen::RenderModel, not a keen::RenderMaterialResource"), "a wrong type names both types");
    // a UI image that is something else stops the game when it is drawn: said, and written all the same
    const Field image = ref_to("keen::UiImage");
    check(written(ref(image, guid_of('3')), '3'), "a UI texture is a UI image's target");
    r = ref(image, guid_of('1'));
    check(written(r, '1') && has(r.warning, "is a keen::RenderMaterialResource, not a keen::UiTextureResource") && has(r.warning, "the game stops when it draws this"),
          "another type as a UI image is written and warned about, naming both");
    r = ref(image, guid_of('9'));
    check(written(r, '9') && has(r.warning, "the game stops"), "a UI image nobody has yet is written and warned about");
    // names, as the data rules take them
    const Field spawn = ref_to("keen::ecs::Template");
    check(written(ref(spawn, "Explosion_Big"), '4') && written(ref(spawn, "explosion_big"), '4'), "a template by its name, in any case");
    check(written(ref(ref_to("keen::Perk"), "Perk_Fire"), '6'), "a perk by its name");
    check(written(ref(ref_to("keen::ItemInfo"), "item:Weapon_Sword"), '5'), "an item by item:<name>");
    check(has(ref(spawn, "No_Such_Thing").error, "No_Such_Thing"), "a name nothing has writes nothing");
    check(has(ref(ref_to("keen::ItemInfo"), "item:Weapon_Sword.icon").error, "give the GUID"), "an item's field is read only in a world");
    r = ref(material, "Explosion_Big");
    check(written(r, '4') && has(r.warning, "\"Explosion_Big\"") && has(r.warning, "is a keen::ecs::TemplateResource"), "a name of the wrong type warns too");
    // section by section, as the data rules look: a template in any case comes before a sequence spelled exactly, and "0x<id>" is a name
    const uint8_t four[16] = {0x44, 0x44, 0x44, 0x44, 0x44, 0x44, 0x44, 0x44, 0x44, 0x44, 0x44, 0x44, 0x44, 0x44, 0x44, 0x44};
    char id[16];
    std::snprintf(id, sizeof id, "0x%08x", kc::fnv1a(four, 16));
    check(written(ref(ref_to("keen::Perk"), "perk_storm"), '7'), "a template's name in another case, before a perk's own");
    check(written(ref(spawn, id), '4') && written(ref(spawn, std::to_string(kc::fnv1a(four, 16))), '4'), "a template by its id");
    check(has(ref(spawn, "0x1").error, "0x1"), "an id nothing has writes nothing");
    // ids that only a world's registries can answer
    const Field buff = ref_to("keen::BuffType");
    r = ref(buff, guid_of('a'));
    check(written(r, 'a') && r.warning.empty() && has(r.note, "known only in a world"), "a buff's GUID is written unchecked, and said");
    check(has(ref(buff, "Some_Buff").error, "GUID"), "a buff's name is not known here");
    // hashed ids that take any GUID say nothing
    r = ref(ref_to("keen::animationgraph::StateId"), guid_of('b'));
    check(written(r, 'b') && r.warning.empty() && r.note.empty(), "a state id takes any GUID");
    r = ref(typedef_to("keen::LocaTagReference", "keen::LocaTag"), guid_of('b'));
    check(written(r, 'b') && r.warning.empty() && r.note.empty(), "a loca tag too, through its typedef");
    // a type of the game's editor that no resource has: a right GUID looks as a wrong one does, so it is no warning
    r = ref(ref_to("keen::WorkshopDefinition"), guid_of('b'));
    check(written(r, 'b') && r.warning.empty() && has(r.note, "no resource of the type keen::WorkshopDefinition at all"), "nothing can check an editor type");
    // a drop table: a GUID, or the drops registry's id
    const Field table = ref_to("keen::ecs::DefaultInventorySetup");
    r = ref(table, guid_of('c'));
    check(written(r, 'c') && has(r.warning, "no drop table"), "a drop table nobody has yet is warned about");
    check(has(ref(table, "mymod:loot").error, "no drop table"), "an id the drops registry does not know writes nothing");
    registry_drop_table_guid = [](const std::string& id, uint8_t out[16], std::string*) {
        return id == "mymod:loot" && kc::guid_parse(guid_of('d'), out);
    };
    resource("keen::ecs::DefaultInventoryResource", 'd');
    r = ref(table, "mymod:loot");
    check(written(r, 'd') && r.warning.empty(), "a drops registry id");
    registry_drop_table_guid = nullptr;
    // a plain keen::Guid takes any GUID
    Field plain;
    plain.type_name = "keen::Guid", plain.bytes = 16, plain.vt = KILN_CV_GUID, plain.ref = false;
    r = ref(plain, guid_of('e'));
    check(written(r, 'e') && r.warning.empty(), "a plain GUID is not checked");
    check(boot_ref_hooks && boot_ref_hooks->identity("objectId") && !boot_ref_hooks->identity("material"), "the patcher's hooks are set");
}
}  // namespace

int main() {
    try {
        setup();
        references();
    } catch (const std::exception& e) {
        std::printf("bootrefs-test: FAIL %s (after %d checks)\n", e.what(), checks);
        return 1;
    }
    std::printf("bootrefs-test: %d checks passed\n", checks);
}
