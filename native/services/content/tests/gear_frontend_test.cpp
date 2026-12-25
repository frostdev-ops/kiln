// SPDX-License-Identifier: MIT
// A data pack's "gearRules" as a registry front-end, on the host, with ASan/UBSan: generated gearRules, each lowered as the
// boot lowers it (gear.cpp lower_rules) and written into a balancing table both ways:
//   - as its resource patch: every value set the way gamedata_bootpatch.cpp's build sets it (gd::resolve, gd::parse_leaf on
//     the bytes as they are);
//   - by the registry: the document's rows as the boot bridge makes them (boot_bridge.cpp old_writes, front rows), the boot
//     resources the stage hands over for them (stage.cpp), and the boot back-end's write (boothook::write) through Kiln's
//     mapping (regmap/common/balance.json).
// Every document the registry takes gives the same bytes as its resource patch; the ones it does not take are named with
// their reason. Then the report (registry.json frontEnds, the writer's frontEnd mark) and the composition around a front-end
// (a registry edit of the same field, an exclusive one) as with the resource patch alone.
#include <algorithm>
#include <array>
#include <cmath>
#include <cstdio>
#include <cstring>
#include <memory>
#include <random>
#include <stdexcept>

#include "../gamedata.h"
#include "../gear.h"
#include "../registry/boot_hooks.h"
#include "../registry/formulas.h"
#include "../registry/schema_ir.h"
#include "../registry/stage.h"

namespace kc {
std::string guid_text(const uint8_t g[16]);
bool guid_parse(const std::string& s, uint8_t out[16]);
namespace rbtest {
size_t gear_balance_type();  // keen::BalancingTable with the gear rules' members (registry_model_fakes.cpp)
}
namespace gd {
std::map<std::string, const TType*>& named();  // registry_model_fakes.cpp: the build's types by name
}
}  // namespace kc

namespace {
using namespace kc::registry;
int checks = 0;
void check(bool ok, const std::string& why) {
    if (!ok) throw std::runtime_error(why);
    ++checks;
}
bool has(const std::string& s, const std::string& part) { return s.find(part) != std::string::npos; }
// A member or element of a report (null when it is missing): never nlohmann's assertion on a const document.
const json& at(const json& j, const char* k) {
    static const json none;
    if (!j.is_object()) return none;
    const auto it = j.find(k);
    return it == j.end() ? none : *it;
}
const json& nth(const json& j, size_t i) {
    static const json none;
    return j.is_array() && i < j.size() ? j[i] : none;
}
std::string text(const json& j) { return j.is_string() ? j.get<std::string>() : j.dump(); }
const char* kBalance = "82706b40-61b1-4b8f-8b23-dcec6971bda1";
const std::string kExe = "f0d824be7fcd48ebfe2458ff5c28da26060c2074e3ec1fcac587e5a1d508aeb2";
const char* kRarities[] = {"common", "uncommon", "rare", "epic", "legendary"};
const std::string kDoc = "gearmod/gearRules@gear.json";

KilnAssetKey key_of(const std::string& guid, const std::string& type) {
    KilnAssetKey k{};
    kc::guid_parse(guid, k.guid);
    k.type = kiln::boot_gd::fnv1a32(type);
    return k;
}

struct TreeView final : kiln::boot_view::BaseView {
    std::map<std::string, json> values;
    std::map<std::string, std::vector<std::string>> types;
    std::set<std::string> listed;  // every type a source listed (review-j2: what a start decodes)
    const char* source() const override { return "live"; }
    bool ready(std::string*) override { return true; }
    std::string digest() override { return kiln::boot_gd::hex_of(kiln::boot_gd::sha256(values.begin()->second.dump())); }
    KilnResult tree(std::string_view q, size_t cap, size_t, uint64_t, std::string* out, size_t* req, size_t*, std::string* why) override {
        const std::string guid(q.substr(9, 36));
        const auto it = values.find(guid);
        if (it == values.end()) return *why = "none", KILN_ERR_NOT_FOUND;
        const std::string text = json{{"value", it->second}}.dump();
        if (text.size() + 1 > cap) return *req = text.size() + 1, KILN_ERR_BUFFER_TOO_SMALL;
        *out = text;
        return KILN_OK;
    }
    KilnResult bytes(const KilnAssetKey&, size_t, std::string*, std::string* why) override { return *why = "trees", KILN_ERR_UNAVAILABLE; }
    void release() override {}
};

// The game's values (the balancing table the builds Kiln measures ship: content.md "Gear rules")
struct Game {
    float durability[5] = {0.9f, 0.95f, 1.0f, 1.05f, 1.1f};
    float socket[5] = {0.0f, 0.05f, 0.25f, 0.5f, 1.0f};
    float start = 145, growth = 2, creep = 0.15f, weapons = 1, armor = 1, rings = 1, advanced = 8;
    uint32_t seed = 8, advanced_from = 4, level_cap = 50;
};
std::vector<uint8_t> bytes_of(const Game& g, size_t size) {
    std::vector<uint8_t> b(size, 0);
    auto f = [&](size_t at, float v) { std::memcpy(b.data() + at, &v, 4); };
    auto u = [&](size_t at, uint32_t v) { std::memcpy(b.data() + at, &v, 4); };
    for (int i = 0; i < 5; ++i) f(4 * i, g.durability[i]), f(20 + 4 * i, g.socket[i]);
    f(40, g.start), f(44, g.growth), u(48, g.seed), f(52, g.creep), f(56, g.weapons), f(60, g.armor), f(64, g.rings), f(68, g.advanced);
    u(72, g.advanced_from), u(76, g.level_cap);
    return b;
}
json tree_of(const Game& g) {
    json d = json::object(), s = json::object();
    for (int i = 0; i < 5; ++i) d[kRarities[i]] = g.durability[i], s[kRarities[i]] = g.socket[i];
    return {{"rarityDurabilityMod", d}, {"gemSlotProbability", s}, {"durabilityStart", g.start}, {"durabilityGrowth", g.growth},
            {"perkUpgradeCostSeed", g.seed}, {"perkCostCreep", g.creep}, {"perkCostFactorWeaponsShield", g.weapons},
            {"perkCostFactorArmor", g.armor}, {"perkCostFactorRings", g.rings}, {"advancedPerkCostNominator", g.advanced},
            {"advancedPerkCostStartLevel", g.advanced_from}, {"playerLevelCap", g.level_cap},
            {"genericWeaponSeed", 10.0}, {"powerCreepWeapon", 0.15}, {"armorSetup", {{"offset", 23.0}, {"gradient", 15.0}}}};
}

struct Files {
    std::map<std::string, std::string> data;
    std::string report;
    std::vector<std::string> log;
};
stage::Env env_of(TreeView* view, Files* files, const std::string& regmap_dir) {
    stage::Env e;
    e.side = "server", e.exe_sha256 = kExe, e.kiln_version = "0.2.0-test", e.pid = 7;
    e.now = [] { return std::string("2026-11-26T00:00:00Z"); };
    e.source = [view](std::string*) {
        return model::tree_source(*view, [view](const std::string& type, std::vector<KilnAssetKey>* out, std::string*) {
            view->listed.insert(type);
            for (const std::string& gu : view->types[type]) out->push_back(key_of(gu, type));
            return true;
        });
    };
    e.regmap = [regmap_dir](map::RegMap* out, std::vector<std::string>* errs) { return map::load_dir(regmap_dir, "server", kExe, out, errs); };
    e.folders = [] { return std::vector<std::pair<std::string, std::string>>{{"gearmod", "1.0.0"}, {"bigmod", "2.0.0"}}; };
    e.write_report = [files](const std::string& t) { return files->report = t, true; };
    e.write_data = [files](const std::string& rel, const std::string& t) { return files->data[rel] = t, true; };
    e.read_data = [files](const std::string& rel) -> std::optional<std::string> {
        const auto it = files->data.find(rel);
        if (it == files->data.end()) return std::nullopt;
        return it->second;
    };
    e.log = [files](int level, const std::string& l) { files->log.push_back(std::to_string(level) + " " + l); };
    return e;
}

boothook::OldDoc doc_of(const json& patch, const std::string& mod = "gearmod", const std::string& key = "gearRules@gear.json") {
    boothook::OldDoc d;
    d.mod = mod, d.key = key;
    d.res = key_of(kBalance, "keen::BalancingTable");
    d.type = "keen::BalancingTable";
    for (auto& [path, value] : patch["set"].items()) d.sets.emplace_back(path, value);
    return d;
}

// The resource patch's way: every value set on the bytes as they are (gamedata_bootpatch.cpp build's sets). refused: collects the
// members whose value the field cannot hold. Any refusal rejects the whole document: apply rebuilds the original bytes without
// it, and will not substitute the registry's copy for that document, even if other fields could be written.
std::vector<uint8_t> patched(std::vector<uint8_t> b, const boothook::OldDoc& d, std::vector<std::string>* refused = nullptr) {
    const std::vector<uint8_t> original = b;
    const kc::gd::TType* t = kc::gd::type_named("keen::BalancingTable");
    const uintptr_t lo = reinterpret_cast<uintptr_t>(b.data());
    for (const auto& [path, value] : d.sets) {
        std::vector<kc::gd::Resolved> found;
        std::string err;
        check(kc::gd::resolve(kc::gd::Root::Plain, kc::gd::Node{t, lo}, path, &found, &err) && found.size() == 1, "the patch's member " + path + ": " + err);
        kc::Field f;
        check(kc::gd::leaf_of(found[0].node.t, &f), path + " is a scalar");
        uint8_t out[16] = {};
        bool reset = false;
        // parsed before the message is built: a call's arguments have no order, so `path + err` could read err before parse_leaf set it
        const bool parsed = kc::gd::parse_leaf(f, kc::gjson::parse(value.dump()), reinterpret_cast<const uint8_t*>(found[0].node.addr), out, &reset, &err);
        if (!parsed && refused && !err.empty()) {
            refused->push_back(path);
            continue;
        }
        check(parsed, path + " " + value.dump() + ": " + err);
        std::memcpy(reinterpret_cast<void*>(found[0].node.addr), out, f.bytes);
    }
    return refused && !refused->empty() ? original : b;
}

// One start of the stage with these documents below it (and a mod's registry section, when given), the front-end candidate
// kDoc unless fronts is off. *boot: what the stage hands the boot back-end; *fronts: its front-end verdicts before the apply.
// The start keeps its runner (and the view and files it reads): a boot resource's fields point into the runner's mapping, as
// they do in the process, where the stage's runner lives as long as the process.
struct Start {
    std::vector<stage::BootResource> boot;
    std::vector<stage::FrontEnd> fronts;
    json report;
    std::vector<std::string> log;
    std::unique_ptr<TreeView> view;
    std::unique_ptr<Files> files;
    std::unique_ptr<stage::Runner> runner;
};
Start start(const std::string& dir, const Game& g, const std::vector<boothook::OldDoc>& docs, bool fronts_on, const std::string& section = "",
            std::function<void(stage::Runner&, const std::vector<stage::BootResource>&)> finish = {},
            std::function<void(map::RegMap&)> adjust = {}) {
    Start out;
    out.view = std::make_unique<TreeView>();
    out.files = std::make_unique<Files>();
    TreeView& view = *out.view;
    Files& files = *out.files;
    view.types["keen::BalancingTable"].push_back(kBalance);
    view.values[kBalance] = tree_of(g);
    stage::Env e = env_of(&view, &files, dir);
    if (!section.empty())
        e.data = [section](const Schema& schema) { return stage::read_sections("bigmod", "2.0.0", {{"content/b.json", section}}, schema); };
    if (adjust) {
        auto load = e.regmap;
        e.regmap = [load, adjust](map::RegMap* rm, std::vector<std::string>* errs) {
            const bool ok = load(rm, errs);
            adjust(*rm);
            return ok;
        };
    }
    out.runner = std::make_unique<stage::Runner>(std::move(e));
    stage::Runner& r = *out.runner;
    std::vector<std::pair<std::string, std::string>> candidates;
    std::set<std::string> ids;
    if (fronts_on)
        for (const auto& d : docs)
            if (boothook::front_end_key(d.key)) candidates.emplace_back(d.mod + "/" + d.key, d.type), ids.insert(d.mod + "/" + d.key);
    out.boot = r.run([&](model::Model& m) { return boothook::old_writes(docs, m, &ids); }, {}, candidates);
    out.fronts = r.front_ends();
    if (finish) finish(r, out.boot);
    else r.finish({});
    out.report = files.report.empty() ? json() : json::parse(files.report);
    out.log = files.log;
    return out;
}

// A resource patch with one unencodable value is rejected as a document, not partially applied (the real build/apply).
void refused_document(size_t table) {
    const std::vector<uint8_t> base = bytes_of(Game{}, table);
    for (const char* member : {"durabilityStart", "playerLevelCap"}) {
        const boothook::OldDoc d = doc_of({{"set", {{member, 200}, {"perkUpgradeCostSeed", {{"add", -9}}}}}});
        std::vector<std::string> refused;
        const std::vector<uint8_t> copy = patched(base, d, &refused);
        check(refused == std::vector<std::string>{"perkUpgradeCostSeed"}, "the negative uint32 operation is named");
        check(copy == base, "a rejected resource-patch document keeps none of its valid sets (before or after the refusal)");
    }
}

// ---- generated gearRules ----
struct Gen {
    std::mt19937 rng{20261126};
    double uni(double a, double b) { return std::uniform_real_distribution<double>(a, b)(rng); }
    int pick(int n) { return std::uniform_int_distribution<int>(0, n - 1)(rng); }
    bool coin(double p = 0.5) { return uni(0, 1) < p; }
    // a value of [lo, hi] (whole: a whole number), or an op on the game's value; bad_clamp: may give min above max
    json value(double lo, double hi, bool whole, bool bad_clamp) {
        const int k = pick(10);
        if (k < 4) return whole ? json(static_cast<int64_t>(std::llround(uni(lo, hi)))) : json(uni(lo, hi));
        if (k == 4) return json{{"set", whole ? json(static_cast<int64_t>(std::llround(uni(lo, hi)))) : json(uni(lo, hi))}};
        json op = json::object();
        if (coin(0.7)) op["mul"] = coin(0.3) ? json(static_cast<int64_t>(pick(4))) : json(uni(0, 4));
        if (coin(0.4)) op["add"] = whole && coin(0.5) ? json(static_cast<int64_t>(pick(21) - 10)) : json(uni(-(hi - lo) / 10, (hi - lo) / 10));
        if (coin(0.3)) op["min"] = uni(lo, hi);
        if (coin(0.3)) op["max"] = uni(lo, hi);
        if (op.contains("min") && op.contains("max") && op["min"].get<double>() > op["max"].get<double>() && !bad_clamp) std::swap(op["min"], op["max"]);
        if (coin(0.2)) op["raiseOnly"] = true;
        else if (coin(0.2)) op["lowerOnly"] = true;
        if (op.empty()) op["mul"] = 1.5;
        return op;
    }
    json rarities(double lo, double hi, bool bad) {
        if (coin()) {
            json l = json::array();
            const int n = 1 + pick(5);
            for (int i = 0; i < n; ++i) l.push_back(coin(0.2) ? json(nullptr) : value(lo, hi, false, bad));
            return l;
        }
        json o = json::object();
        const int n = 1 + pick(3);
        for (int i = 0; i < n; ++i) o[coin(0.2) ? (coin() ? "Common" : "EPIC") : kRarities[pick(5)]] = value(lo, hi, false, bad);  // any case
        return o;
    }
    json rules(bool bad) {
        json r = json::object();
        while (r.empty()) {
            if (coin(0.5)) r["rarityDurability"] = rarities(0.01, 100, bad);
            if (coin(0.5)) r["socketChance"] = rarities(0, 1, bad);
            if (coin(0.4)) {
                json d = json::object();
                if (coin(0.7)) d["start"] = value(1, 100000, false, bad);
                if (coin(0.7)) d["growth"] = value(0, 100000, false, bad);
                if (!d.empty()) r["durability"] = d;
            }
            if (coin(0.4)) {
                json u = json::object();
                if (coin(0.5)) u["seed"] = value(0, 100000, true, bad);
                if (coin(0.4)) u["creep"] = value(0, 100, false, bad);
                for (const char* k : {"weapons", "armor", "rings"})
                    if (coin(0.3)) u[k] = value(0, 100, false, bad);
                if (coin(0.3)) u["advanced"] = value(0, 100000, false, bad);
                if (coin(0.3)) u["advancedFrom"] = value(0, 5, true, bad);
                if (!u.empty()) r["unlockCost"] = u;
            }
        }
        return r;
    }
};

// Every generated gearRules: byte-identical when writable; inverted clamps stay patches, unencodable documents are rejected.
void both_ways(const std::string& dir, size_t table) {
    Gen gen;
    const Game g;
    const std::vector<uint8_t> base = bytes_of(g, table);
    size_t same = 0, lowered = 0, kept_clamp = 0, unchanged = 0, rejected = 0;
    for (int n = 0; n < 1500; ++n) {
        const bool bad = n % 10 == 9;  // some with an op whose min is above its max: the registry does not take those
        const json rules = gen.rules(bad);
        std::vector<std::string> errors;
        const auto patch = kc::gear::lower_rules(kc::gear::json::parse(rules.dump()), &errors);
        if (!errors.empty()) continue;  // the boot leaves such a file out before any of this (bootpatch_test)
        ++lowered;
        const boothook::OldDoc d = doc_of(json::parse(patch.dump()));
        std::vector<std::string> refused;
        const std::vector<uint8_t> old_way = patched(base, d, &refused);
        const Start s = start(dir, g, {d}, true);
        check(s.fronts.size() == 1, "one candidate");
        const std::string what = "gearRules " + rules.dump();
        bool clamp = false;
        for (const auto& [path, value] : d.sets)
            clamp = clamp || (value.is_object() && value.contains("min") && value.contains("max") && value["min"].get<double>() > value["max"].get<double>());
        if (clamp) {
            check(s.fronts[0].state == "resourcePatch" && has(s.fronts[0].why, "an operation whose min is above its max") && s.boot.empty(),
                  "an op whose min is above its max stays a resource patch, named: " + what + ": " + s.fronts[0].why);
            ++kept_clamp;
            continue;
        }
        check(s.fronts[0].state == "pending" && s.fronts[0].fields == d.sets.size(), "the registry takes it, every value one field: " + what + " " + s.fronts[0].why);
        check(s.boot.size() == 1 && s.boot[0].front == std::vector<std::string>{kDoc} && s.boot[0].fields.size() == d.sets.size(),
              "one resource, one boot field per value, the document named: " + what);
        for (const auto& f : s.boot[0].fields)
            check(f.rows.size() == 1 && f.rows[0].front && f.rows[0].kind == WriterKind::OldPatch && f.rows[0].who == kDoc, "its rows are its own front rows: " + f.field.text());
        std::vector<uint8_t> registry_way = base;
        std::vector<stage::BootOutcome> out;
        std::vector<std::string> notes;
        // One outcome per value; a value the table already holds (a raiseOnly below the game's number) is not written again
        // (compare-before-write), so the writes can be fewer than the values. Refusals are checked separately below.
        const size_t written = boothook::write(s.boot[0].key, s.boot[0].type, &registry_way, s.boot[0], &out, &notes);
        const size_t not_ok = static_cast<size_t>(std::count_if(out.begin(), out.end(), [](const auto& o) { return !o.ok; }));
        check(out.size() == d.sets.size() && written <= d.sets.size() - refused.size() && not_ok == refused.size(),
              "every value's outcome ok but the ones the resource patch refuses too (" + std::to_string(refused.size()) + "): " + what);
        if (!refused.empty()) {
            std::set<std::string> failed_paths;
            for (const auto& o : out) {
                if (o.ok) continue;
                const auto f = std::find_if(s.boot[0].fields.begin(), s.boot[0].fields.end(), [&](const auto& f) { return f.field == o.field; });
                check(f != s.boot[0].fields.end() && f->row && f->row->paths.size() == 1 && !o.why.empty(), "every refused value names its field and reason");
                failed_paths.insert(f->row->paths[0]);
            }
            check(failed_paths == std::set<std::string>(refused.begin(), refused.end()), "the same fields refuse, not only the same count: " + what);
            check(old_way == base, "one unencodable value rejects the entire resource-patch document: " + what);
            // apply refuses this front-end before comparing copies (its old document failed), not a byte-identical success.
            // bootpatch_test's refused_front_end_document exercises that production path and its reported reason.
            ++rejected;
            continue;
        }
        unchanged += d.sets.size() - written;
        size_t at = 0;
        while (at < base.size() && old_way[at] == registry_way[at]) ++at;
        check(at == base.size(), "the same bytes both ways: " + what + " (first difference at byte " + std::to_string(at) + ")");
        ++same;
    }
    check(lowered > 1000 && same + kept_clamp + rejected == lowered && kept_clamp > 5 && rejected > 0,
          "most generated rules lower and every one is byte-identical, kept for an inverted clamp, or rejected as a whole");
    std::printf("gear-frontend: %zu generated gearRules: %zu byte-identical through the registry (%zu values already held, not rewritten), "
                "%zu kept as resource patches (min above max), %zu rejected documents (unencodable value)\n",
                lowered, same, unchanged, kept_clamp, rejected);
}

// The cases each key of gearRules has, at the edges of their ranges, one at a time.
void each_key(const std::string& dir, size_t table) {
    const Game g;
    const std::vector<uint8_t> base = bytes_of(g, table);
    const char* cases[] = {
        R"({"rarityDurability": [0.01, null, 1, 1.25, 100]})", R"({"rarityDurability": {"Legendary": {"mul": 2, "max": 2}}})",
        R"({"socketChance": [0, 0, 0, 0, 1]})",              R"({"socketChance": {"epic": {"add": 0.25, "max": 1}}})",
        R"({"durability": {"start": 1, "growth": 0}})",      R"({"durability": {"start": 100000, "growth": {"mul": 2.5}}})",
        R"({"unlockCost": {"seed": 0, "advancedFrom": 5}})", R"({"unlockCost": {"seed": {"mul": 1.5}}})",
        R"({"unlockCost": {"seed": {"mul": 1.3125}}})",      R"({"unlockCost": {"seed": {"add": 0.5}, "advancedFrom": {"add": -0.5}}})",
        R"({"unlockCost": {"creep": 100, "weapons": 0.5, "armor": 2, "rings": 0.25, "advanced": 100000}})",
        R"({"unlockCost": {"seed": {"set": 12}, "creep": {"raiseOnly": true, "mul": 0.5}, "rings": {"lowerOnly": true, "mul": 3}}})",
    };
    for (const char* text : cases) {
        std::vector<std::string> errors;
        const auto patch = kc::gear::lower_rules(kc::gear::json::parse(text), &errors);
        check(errors.empty(), std::string("lowers: ") + text);
        const boothook::OldDoc d = doc_of(json::parse(patch.dump()));
        const Start s = start(dir, g, {d}, true);
        check(s.fronts.size() == 1 && s.fronts[0].state == "pending" && s.boot.size() == 1, std::string("taken: ") + text + " " + (s.fronts.empty() ? "" : s.fronts[0].why));
        std::vector<uint8_t> registry_way = base;
        std::vector<stage::BootOutcome> out;
        std::vector<std::string> notes;
        boothook::write(s.boot[0].key, s.boot[0].type, &registry_way, s.boot[0], &out, &notes);
        check(registry_way == patched(base, d), std::string("the same bytes both ways: ") + text);
    }
    // every gearRules key names the registry field Kiln's mapping holds for the member it patches (gear.h kRuleFields)
    std::vector<std::string> errors;
    const auto all = kc::gear::lower_rules(kc::gear::json::parse(R"({"rarityDurability": [1, 1, 1, 1, 1], "socketChance": [0, 0, 0, 0, 0],
        "durability": {"start": 1, "growth": 1}, "unlockCost": {"seed": 1, "creep": 1, "weapons": 1, "armor": 1, "rings": 1, "advanced": 1, "advancedFrom": 1}})"), &errors);
    const Start s = start(dir, g, {doc_of(json::parse(all.dump()))}, true);
    std::set<std::string> fields;
    for (const auto& f : s.boot.at(0).fields) fields.insert(f.field.field);
    const std::set<std::string> want = {"rarityDurability.common", "rarityDurability.uncommon", "rarityDurability.rare", "rarityDurability.epic",
                                        "rarityDurability.legendary", "socketChance.common", "socketChance.uncommon", "socketChance.rare",
                                        "socketChance.epic", "socketChance.legendary", "durability.start", "durability.growth", "unlockCost.seed",
                                        "unlockCost.creep", "unlockCost.weapons", "unlockCost.armor", "unlockCost.rings", "unlockCost.advanced",
                                        "unlockCost.advancedFrom"};
    check(fields == want, "every gearRules key is the balance field of the same name (19 fields)");
}

// What the stage does not take, and why (Kiln words).
void not_taken(const std::string& dir) {
    const Game g;
    auto one = [&](const json& sets, const std::string& part, std::function<void(map::RegMap&)> adjust = {}) {
        const Start s = start(dir, g, {doc_of({{"set", sets}})}, true, "", {}, adjust);
        check(s.fronts.size() == 1 && s.fronts[0].state == "resourcePatch" && has(s.fronts[0].why, part) && s.boot.empty(),
              "kept (" + part + "): " + (s.fronts.empty() ? std::string("none") : s.fronts[0].why));
        const json fe = s.report.value("frontEnds", json::array());
        check(fe.size() == 1 && fe[0]["state"] == "resourcePatch" && has(fe[0].value("reason", ""), part), "registry.json frontEnds says so: " + fe.dump());
        for (const std::string& l : s.log)
            if (has(l, "gearRules@")) check(!has(l, "rarityDurabilityMod") && !has(l, "durabilityStart") && !has(l, "playerLevelCap"), "no game member in the log: " + l);
    };
    one({{"durabilityStart", 200}, {"noSuchMember", 1}}, "a value it sets has no registry field on this game build");
    one({{"durabilityStart", 200}}, "balance.durability.start is not proven on this game build",
        [](map::RegMap& rm) { rm.build.rows["balance.durability.start"] = map::BuildRow::Changed; });
    one({{"durabilityStart", {{"min", 300}, {"max", 200}}}}, "balance.durability.start: an operation whose min is above its max");
    // the switch off (front-ends.off, a lab's before): no candidate, no frontEnds, the resource patch as before
    const Start off = start(dir, g, {doc_of({{"set", {{"durabilityStart", 200}}}})}, false);
    check(off.fronts.empty() && off.boot.empty() && !off.report.contains("frontEnds"), "no candidates: nothing for the boot back-end, no frontEnds");
    // G4: a document of another kind (an OnBoot resource patch) is a candidate too since the Gate's front-ends were widened
    const Start other = start(dir, g, {doc_of({{"set", {{"durabilityStart", 200}}}}, "gearmod", "cap")}, true);
    check(other.fronts.size() == 1 && other.fronts[0].key == "cap" && other.fronts[0].state == "pending" && other.boot.size() == 1,
          "an OnBoot resource patch of mapped values is a front-end now: " + (other.fronts.empty() ? std::string("none") : other.fronts[0].why));
}

// The report after the apply: taken (frontEnd on its writer row, the fields with the base and the result) or kept.
void report(const std::string& dir) {
    const Game g;
    const boothook::OldDoc d = doc_of({{"set", {{"durabilityStart", 200}, {"gemSlotProbability.epic", 0.75}}}});
    auto finish_as = [](const std::string& state, const std::string& why) {
        return [state, why](stage::Runner& r, const std::vector<stage::BootResource>& boot) {
            std::vector<stage::BootOutcome> out;
            if (state == "registry")
                for (const auto& f : boot.at(0).fields)
                    out.push_back({f.field, true, f.field.field == "durability.start" ? Value::number(200) : Value::number(0.75f), ""});
            r.finish(out, {{"gearmod", "gearRules@gear.json", state, why, 0}});
        };
    };
    const Start taken = start(dir, g, {d}, true, "", finish_as("registry", ""));
    const json fe = at(taken.report, "frontEnds");
    check(fe.size() == 1 && fe[0] == json{{"mod", "gearmod"}, {"key", "gearRules@gear.json"}, {"state", "registry"}, {"fields", 2}}, "registry.json frontEnds: " + fe.dump());
    bool start_row = false;
    for (const auto& f : at(taken.report, "fields"))
        if (at(f, "registry") == "balance" && at(f, "field") == "durability.start") {
            const json& w = nth(at(f, "writers"), 0);
            start_row = at(at(f, "base"), "value") == 145 && at(f, "result") == 200 && at(f, "writers").size() == 1 && at(w, "kind") == "oldPatch" &&
                        at(w, "who") == kDoc && at(w, "frontEnd") == true;
        }
    check(start_row, "the field's row: base 145, result 200, its writer the document, marked frontEnd: " + at(taken.report, "fields").dump());
    bool said = false;
    for (const std::string& l : taken.log) said = said || has(l, "gearRules@gear.json is written by the registry's boot back-end (2 field(s)");
    check(said, "kiln.log says the registry wrote it");
    // the same start with the front-end off: the join's registry part is the same (front rows are no registry edits)
    const Start off = start(dir, g, {d}, false);
    check(!at(taken.report, "bootSync").is_null() && at(taken.report, "bootSync") == at(off.report, "bootSync"), "bootSync is the one a start without the front-end sends: front-end rows are no registry edits");
    // the apply kept the resource patch (the bytes differed): no frontEnd mark, the reason in frontEnds
    const Start kept = start(dir, g, {d}, true, "", finish_as("resourcePatch", "the registry's bytes differ from its resource patch's (byte 40 of the resource)"));
    const json& kfe = nth(at(kept.report, "frontEnds"), 0);
    check(at(kfe, "state") == "resourcePatch" && has(text(at(kfe, "reason")), "byte 40"), "kept, with the apply's reason: " + kfe.dump());
    for (const auto& f : at(kept.report, "fields"))
        for (const auto& w : at(f, "writers")) check(!w.contains("frontEnd"), "a kept document's rows are not marked: " + f.dump());
    // an apply that never named it (its resource could not be read): kept
    const Start silent = start(dir, g, {d}, true, "", [](stage::Runner& r, const std::vector<stage::BootResource>&) { r.finish({}); });
    const json& sfe = nth(at(silent.report, "frontEnds"), 0);
    check(at(sfe, "state") == "resourcePatch" && has(text(at(sfe, "reason")), "did not hand it to the registry"), "not named by the apply: kept: " + sfe.dump());
}

// The boot back-end's write of what the stage handed over, into these bytes (the copy the apply builds: without the front-end
// documents when there are any, else with every document), then finish with its outcomes and each front-end document as the
// registry's: what the apply does when both ways give the same bytes.
std::function<void(stage::Runner&, const std::vector<stage::BootResource>&)> written_finish(std::vector<uint8_t> bytes) {
    return [bytes](stage::Runner& r, const std::vector<stage::BootResource>& boot) {
        std::vector<uint8_t> copy = bytes;
        std::vector<stage::BootOutcome> out;
        std::vector<std::string> notes;
        std::vector<stage::FrontEnd> fronts;
        for (const auto& rb : boot) {
            boothook::write(rb.key, rb.type, &copy, rb, &out, &notes);
            for (const std::string& id : rb.front) fronts.push_back({id.substr(0, id.find('/')), id.substr(id.find('/') + 1), "registry", "", 0});
        }
        r.finish(out, fronts);
    };
}

// What the apply (gamedata_bootpatch.cpp) does when both ways give the same bytes, with the real write: the front-end's copy
// (base: built without the front-end documents, every row written), the old way's (patched: built with them, the registry's own
// rows written), the same bytes; finish hears the old way's outcomes for the fields it wrote and the front-end's for the fields
// only front rows write (review-j2: the values the join's registry part hashes are the old way's).
std::function<void(stage::Runner&, const std::vector<stage::BootResource>&)> apply_finish(std::vector<uint8_t> base, std::vector<uint8_t> patched) {
    return [base, patched](stage::Runner& r, const std::vector<stage::BootResource>& boot) {
        std::vector<stage::BootOutcome> out;
        std::vector<std::string> notes;
        std::vector<stage::FrontEnd> fronts;
        for (const auto& rb : boot) {
            std::vector<uint8_t> front = base, old = patched;
            std::vector<stage::BootOutcome> out_front, out_old;
            stage::BootResource rb_old = rb;
            rb_old.front.clear();
            for (auto& f : rb_old.fields) std::erase_if(f.rows, [](const ChainRow& c) { return c.front; });
            std::erase_if(rb_old.fields, [](const stage::BootField& f) { return f.rows.empty(); });
            boothook::write(rb.key, rb.type, &front, rb, &out_front, &notes);
            if (!rb_old.fields.empty()) boothook::write(rb.key, rb.type, &old, rb_old, &out_old, &notes);
            check(front == old, "the apply's two copies are the same bytes");
            out.insert(out.end(), out_old.begin(), out_old.end());
            for (const auto& o : out_front)
                if (std::none_of(rb_old.fields.begin(), rb_old.fields.end(), [&](const stage::BootField& f) { return f.field == o.field; })) out.push_back(o);
            for (const std::string& id : rb.front) fronts.push_back({id.substr(0, id.find('/')), id.substr(id.find('/') + 1), "registry", "", 0});
        }
        r.finish(out, fronts);
    };
}

// The composition around a front-end is the resource patch's: a registry edit of the same field composes on it and wins as
// over the resource patch alone, an exclusive one conflicts as with it; only the front rows are marked and carried.
void composition(const std::string& dir, size_t table) {
    const Game g;
    const std::vector<uint8_t> base = bytes_of(g, table);
    const boothook::OldDoc d = doc_of({{"set", {{"durabilityStart", 200}}}});
    auto strip = [](json j) {
        if (j.is_object() && j.contains("fields"))
            for (auto& f : j["fields"])
                if (f.contains("writers"))
                    for (auto& w : f["writers"]) w.erase("frontEnd");
        return j;
    };
    const std::string mul = R"({"registry": {"alter": [{"registry": "balance", "select": {"id": "game:balance"}, "field": "durability.start", "op": {"mul": 2}}]}})";
    // the apply's two copies: the front-end's built without the document, the old way's with its resource patch
    const Start on = start(dir, g, {d}, true, mul, written_finish(base)), off = start(dir, g, {d}, false, mul, written_finish(patched(base, d)));
    check(on.boot.size() == 1 && on.boot[0].fields.size() == 1 && on.boot[0].fields[0].rows.size() == 2 && on.boot[0].fields[0].rows[0].front &&
              on.boot[0].fields[0].rows[1].kind == WriterKind::Registry && on.boot[0].front == std::vector<std::string>{kDoc},
          "the field's boot rows: the front row, then the registry edit");
    check(off.boot.size() == 1 && off.boot[0].fields[0].rows.size() == 1 && off.boot[0].front.empty(), "without the front-end: the registry edit alone, as before");
    check(!at(on.report, "fields").empty() && at(strip(on.report), "fields") == at(strip(off.report), "fields") &&
              at(on.report, "conflicts") == at(off.report, "conflicts"),
          "the same rows and conflict lines as over the resource patch: " + at(on.report, "conflicts").dump());
    check(!at(on.report, "bootSync").is_null() && at(on.report, "bootSync") == at(off.report, "bootSync"),
          "and the same join part: " + at(on.report, "bootSync").dump() + " " + at(off.report, "bootSync").dump());
    bool doubled = false;
    for (const auto& f : at(on.report, "fields"))
        if (at(f, "field") == "durability.start") doubled = at(f, "result") == 400 && at(nth(at(f, "writers"), 0), "frontEnd") == true;
    check(doubled, "the registry's mul composes on the document's 200: 400, the document's row marked: " + at(on.report, "fields").dump());
    {
        // review-j2: a value the game's float cannot hold (1.1) under a registry mul 2. The real write gives the same bytes both
        // ways, but the value it evaluates is the document's double times 2 one way and the float's times 2 the other; the join's
        // registry part hashes the values written, so it is the old way's only with the old way's outcomes (the apply's)
        const boothook::OldDoc d11 = doc_of({{"set", {{"durabilityStart", 1.1}}}});
        const Start own = start(dir, g, {d11}, true, mul, written_finish(base));
        const Start applied = start(dir, g, {d11}, true, mul, apply_finish(base, patched(base, d11)));
        const Start older = start(dir, g, {d11}, false, mul, written_finish(patched(base, d11)));
        check(!at(older.report, "bootSync").is_null() && at(own.report, "bootSync") != at(older.report, "bootSync"),
              "the front-end's own evaluation is not the value the old way wrote (1.1 x 2 against float(1.1) x 2): a join part of its own");
        check(at(applied.report, "bootSync") == at(older.report, "bootSync"),
              "with the old way's outcomes, the join part of the front-end's start is the older start's: " + at(applied.report, "bootSync").dump() + " " +
                  at(older.report, "bootSync").dump());
        bool same_result = false;
        for (const auto& f : at(applied.report, "fields"))
            for (const auto& o : at(older.report, "fields"))
                if (at(f, "field") == "durability.start" && at(o, "field") == "durability.start") same_result = at(f, "result") == at(o, "result");
        check(same_result, "and registry.json's result of the field is the older start's");
    }
    const std::string excl = R"({"registry": {"alter": [{"registry": "balance", "select": {"id": "game:balance"}, "field": "durability.start", "op": 300, "exclusive": true}]}})";
    const Start eon = start(dir, g, {d}, true, excl), eoff = start(dir, g, {d}, false, excl);
    check(at(eon.report, "refused") == at(eoff.report, "refused") && at(eon.report, "conflicts") == at(eoff.report, "conflicts"),
          "an exclusive edit meets the front-end as it meets the resource patch: " + at(eon.report, "refused").dump() + " " + at(eoff.report, "refused").dump());
    // a front-end document and another mod's resource patch of another member: since G4 both are front-ends, each document's
    // rows its own (the capmod document carries levelCap, the gearRules file durability.start)
    const boothook::OldDoc cap = doc_of({{"set", {{"playerLevelCap", 60}}}}, "capmod", "cap");
    const Start mixed = start(dir, g, {cap, d}, true);
    bool own_rows = mixed.boot.size() == 1 && mixed.boot[0].fields.size() == 2 && mixed.boot[0].front.size() == 2;
    for (const auto& f : mixed.boot.empty() ? std::vector<stage::BootField>{} : mixed.boot[0].fields)
        for (const auto& c : f.rows)
            own_rows = own_rows && c.front && c.who == (f.field.field == "levelCap" ? std::string("capmod/cap") : kDoc);
    check(own_rows, "both documents are front-ends now, each one's rows its own");
}
// The gear section's vocabulary is the items registry's (registry BRIEF P5, "gear lowered to item fields"): each gear key writes
// the member Kiln's mapping (regmap/common/items.json) holds for the items field of the same meaning, and the power and armour it
// solves are the registry formulas' (one solver, the same constants). Where one registry edit per gear key would not give the
// same numbers, the case is named here (docs/kiln/services/content.md "Gear values and the items registry").
void gear_vocabulary(const std::string& dir) {
    map::RegMap rm;
    std::vector<std::string> errs;
    check(map::load_dir(dir, "server", kExe, &rm, &errs), "the regmap loads");
    const auto& rows = rm.registries.at("items").rows;
    using M = std::map<std::string, double>;
    auto reader = [](const M& m) {
        return [m](const std::string& p) -> std::optional<double> {
            const auto it = m.find(p);
            if (it == m.end()) return std::nullopt;
            return it->second;
        };
    };
    const M sword = {{"itemLevelRange.minLevel", 5}, {"itemLevelRange.maxLevel", 5}, {"damageSetup.isSet", 1}, {"damageSetup.dmgMod", 1},
                     {"damageSetup.speedMod", 1.25}, {"damageSetup.distribution.physicalCutDamage", 1}, {"armorSetup.isSet", 0}, {"blockSetup.quality", 0.5}};
    const M chest = {{"itemLevelRange.minLevel", 10}, {"itemLevelRange.maxLevel", 10}, {"damageSetup.isSet", 0}, {"armorSetup.isSet", 1},
                     {"armorSetup.distribution.physical", 0.18}, {"armorSetup.distribution.fog", 0.1}};
    struct Key {
        const char* rule;
        bool armour;
        std::vector<std::string> fields;
    };
    const Key keys[] = {
        {R"({"power": 30})", false, {"power"}},
        {R"({"speed": 1.5})", false, {"speed"}},
        {R"({"damage": {"cut": 0.5, "pierce": 0.1, "blunt": 0.1, "fire": 0.1, "ice": 0.1, "shroud": 0.05, "lightning": 0.05, "poison": 0, "healing": 0.2}})", false,
         {"damage.cut", "damage.pierce", "damage.blunt", "damage.fire", "damage.ice", "damage.shroud", "damage.lightning", "damage.poison", "damage.healing"}},
        {R"({"damage": {"wood": 20, "stone": 10, "metal": 5, "explosion": 1}})", false, {"damage.wood", "damage.stone", "damage.metal", "damage.explosion"}},
        {R"({"armor": {"physical": 40, "magical": 1, "cut": 1, "pierce": 1, "blunt": 1, "fire": 1, "ice": 1, "shroud": 5, "lightning": 1}})", true,
         {"armor.physical", "armor.magical", "armor.cut", "armor.pierce", "armor.blunt", "armor.fire", "armor.ice", "armor.shroud", "armor.lightning"}},
        {R"({"block": 0.75})", false, {"block"}},
        {R"({"rarity": "epic"})", false, {"rarity"}},
        {R"({"levels": [3, 9]})", false, {"levels.min", "levels.max"}},
        {R"({"rolled": false})", false, {"rolled"}},
        {R"({"socket": true})", false, {"socket"}},
        {R"({"maxStack": 5})", false, {"maxStack"}},
    };
    for (const Key& k : keys) {
        const kc::gear::Expansion x = kc::gear::expand(kc::gear::json::parse(k.rule), reader(k.armour ? chest : sword));
        check(x.errors.empty(), std::string("expands: ") + k.rule);
        std::set<std::string> got, want;
        for (auto& [path, v] : x.fields.items()) got.insert(path);
        for (const std::string& f : k.fields) {
            const auto& row = rows.at(f);
            std::string p = row.paths.at(0);
            // a struct with one bool is that bool at its parent's path in the store (pitfall P2): items.socket's flag
            if (row.conv == "bool" && p.size() > 6 && p.ends_with(".isSet") && f == "socket") p.resize(p.size() - 6);
            want.insert(p);
        }
        std::string g, w;
        for (const auto& p : got) g += p + " ";
        for (const auto& p : want) w += p + " ";
        check(got == want, std::string("gear ") + k.rule + " writes the members of items " + w + "(it writes " + g + ")");
    }
    {
        const kc::gear::Expansion x = kc::gear::expand(kc::gear::json::parse(R"({"staminaCost": 12})"), reader(sword));
        const auto& row = rows.at("staminaCost");
        check(x.fields.contains(row.paths.at(0) + "." + row.config) && row.conv == "impactConfig", "staminaCost is the item's StaminaCost config, as items.staminaCost maps it");
    }
    // power and armour: what the gear section solves is the registry formula's write at the same level and speed, and reads back
    const kc::gear::Constants game;
    size_t solved = 0;
    for (int level = 1; level <= 55; ++level)
        for (double speed : {0.8, 1.0, 1.25, 1.5}) {  // speeds a float holds exactly (the game's member is a float)
            M w = sword;
            w["itemLevelRange.minLevel"] = w["itemLevelRange.maxLevel"] = level;
            w["damageSetup.speedMod"] = speed;
            for (int power = 0; power <= 400; power += 7) {
                const kc::gear::Expansion x = kc::gear::expand(kc::gear::json{{"power", power}}, reader(w));
                double reg = 0, back = 0;
                check(formulas::write("gear.power", power, {0, speed, static_cast<double>(level)}, game, &reg) &&
                          x.fields["damageSetup.dmgMod"].get<double>() == reg,
                      "power " + std::to_string(power) + " at level " + std::to_string(level) + ": the gear section's dmgMod is items.power's");
                check(formulas::read("gear.power", {static_cast<float>(reg), speed, static_cast<double>(level)}, game, &back) && back == power, "and reads back");
                ++solved;
            }
            M a = chest;
            a["itemLevelRange.minLevel"] = a["itemLevelRange.maxLevel"] = level;
            for (int armor = 0; armor <= 300; armor += 11) {
                const kc::gear::Expansion x = kc::gear::expand(kc::gear::json{{"armor", {{"physical", armor}}}}, reader(a));
                double reg = 0;
                check(formulas::write("gear.armor", armor, {0, static_cast<double>(level)}, game, &reg) &&
                          x.fields["armorSetup.distribution.physical"].get<double>() == reg,
                      "armour " + std::to_string(armor) + " at level " + std::to_string(level) + ": the gear section's share is items.armor.physical's");
                ++solved;
            }
        }
    // Where one registry edit per gear key is not the same game value (why the gear section is not switched to the registry):
    // 1. speed and power in one rule: the gear section solves the power at the rule's number, the registry at the speed the
    //    game holds (a float); for a speed a float cannot hold exactly (1.1), about a third of the dmgMods differ by a bit
    size_t speed_differs = 0, speed_cases = 0;
    for (int level = 1; level <= 55; ++level) {
        M w = sword;
        w["itemLevelRange.minLevel"] = w["itemLevelRange.maxLevel"] = level;
        for (int power = 0; power <= 399; power += 3) {
            const kc::gear::Expansion x = kc::gear::expand(kc::gear::json{{"speed", 1.1}, {"power", power}}, reader(w));
            double reg = 0;
            check(formulas::write("gear.power", power, {0, static_cast<double>(static_cast<float>(1.1)), static_cast<double>(level)}, game, &reg), "solves");
            ++speed_cases;
            speed_differs += static_cast<float>(x.fields["damageSetup.dmgMod"].get<double>()) != static_cast<float>(reg);
        }
    }
    check(speed_differs > 0, "speed 1.1 with power: the gear section and the registry solve at different speeds (" + std::to_string(speed_differs) + " of " +
                                 std::to_string(speed_cases) + " differ)");
    // 2. a relative power (or armour) with levels in one rule: the gear section takes the game's tooltip number at the item's own
    //    level, the registry the number at the new level
    {
        const kc::gear::Expansion x = kc::gear::expand(kc::gear::json::parse(R"({"levels": [10, 10], "power": {"mul": 1.5}})"), reader(sword));
        const int gear_power = kc::gear::power_of(x.fields["damageSetup.dmgMod"].get<double>(), 1.25, 10);
        const int registry_power = static_cast<int>(std::llround(1.5 * kc::gear::power_of(1, 1.25, 10)));
        check(gear_power == static_cast<int>(std::llround(1.5 * kc::gear::power_of(1, 1.25, 5))) && gear_power != registry_power,
              "levels with a relative power: the gear section's base is the power at level 5 (" + std::to_string(gear_power) + "), the registry's at level 10 (" +
                  std::to_string(registry_power) + ")");
    }
    std::printf("gear-frontend: the gear section's 13 keys are items registry fields (member paths and formulas, %zu solved values equal)\n", solved);
}

// review-j2: in the process the stage prepares the live back-end's base too (Env::prepare_live), and a start with registry
// work decodes the whole base at resources-ready for it. A start whose only registry work is a front-end (a gearRules file:
// no registry content, no registry user) reads what its candidates need (the balance registry's boot fields), as the host's
// start without prepare_live does; the whole base waits for a first use (a registry view, a registry user), as at a start
// with no registry work, over a source that froze the old writers' resources before they wrote (review4 NS1).
void front_only_start(const std::string& dir, size_t table) {
    const Game g;
    TreeView view;
    view.types["keen::BalancingTable"].push_back(kBalance);
    view.values[kBalance] = tree_of(g);
    Files files;
    {  // the first start of this build writes its id table (a start without one lists every registry for it)
        stage::Runner first(env_of(&view, &files, dir));
        first.run({});
        first.finish({});
    }
    check(files.data.count("ids-server-" + kExe + ".json") == 1, "the build's id table");
    view.listed.clear();
    const boothook::OldDoc d = doc_of({{"set", {{"durabilityStart", {{"mul", 2}}}}}});
    stage::Env e = env_of(&view, &files, dir);
    e.prepare_live = true;
    // this fixture changes the view's values after the start (the boot writer's patch): no base cache of its synthetic digest
    // kept; the start itself writes none either (a first start of a build lists every registry for the id table, and a cache
    // of that read would make every later start touch all of those resources again to check it)
    size_t cache_writes = 0;
    e.write_data = [&files, &cache_writes](const std::string& rel, const std::string& text) {
        if (rel.rfind("cache/", 0) != 0) files.data[rel] = text;
        else ++cache_writes;
        return true;
    };
    stage::Runner r(std::move(e));
    stage::LiveHandoff live;
    r.set_live([&](const stage::LiveHandoff& h) { live = h; });
    const std::set<std::string> ids = {kDoc};
    const std::vector<stage::BootResource> boot =
        r.run([&](model::Model& m) { return boothook::old_writes({d}, m, &ids); }, {{d.res, d.type}}, {{kDoc, d.type}});
    const std::vector<stage::FrontEnd> fe = r.front_ends();
    check(boot.size() == 1 && boot[0].front == std::vector<std::string>{kDoc} && fe.size() == 1 && fe[0].state == "pending",
          "the front-end is taken at a start with prepare_live");
    std::string listed;
    for (const std::string& t : view.listed) listed += t + " ";
    check(view.listed == std::set<std::string>{"keen::BalancingTable"},
          "a front-end-only start lists the balancing table only, not every registry's resources (it listed: " + listed + ")");
    check(cache_writes == 0, "and keeps no base cache of its small read (" + std::to_string(cache_writes) + " written)");
    // the apply: the registry's copy (the same bytes as the resource patch's), then the boot writer's patch is in the game
    std::vector<uint8_t> copy = bytes_of(g, table);
    std::vector<stage::BootOutcome> out;
    std::vector<std::string> notes;
    boothook::write(boot[0].key, boot[0].type, &copy, boot[0], &out, &notes);
    check(copy == patched(bytes_of(g, table), d), "the same bytes as its resource patch");
    r.finish(out, {{"gearmod", "gearRules@gear.json", "registry", "", 0}});
    view.values[kBalance]["durabilityStart"] = 290;
    check(bool(live.prepare), "the whole base waits for a first use");
    stage::LiveData data;
    std::string why;
    check(live.prepare(&data, &why), "a first use prepares the whole base: " + why);
    check(view.listed.size() > 1, "and lists every registry then");
    const auto f = data.result.fields.find({"balance", "game:balance", "durability.start"});
    check(f != data.result.fields.end() && f->second.result.as_double() == 290 && !f->second.chain.empty() && f->second.chain[0].front,
          "over the pre-patch value: the document's mul 2 once (290, not 580), its row still the front-end's");
    std::string v0, v2;
    check(r.read(0, "balance", "game:balance", "durability.start", &v0) == KILN_OK && std::stod(v0) == 145 &&
              r.read(2, "balance", "game:balance", "durability.start", &v2) == KILN_OK && std::stod(v2) == 290,
          "the game's view holds the pre-patch 145, the resolved view the document's 290: " + v0 + " " + v2);
    std::printf("gear-frontend: a front-end-only start reads the balance registry only; the whole base at first use (%d checks so far)\n", checks);
}

// The integration of J2 with J3 (dev.32 INT): a start whose registry work is a front-end AND the recording of an archive
// writer's package (effect replay, D6: every package that ran is recorded, once per journal generation) is not a
// front-end-only start: the recording reads the whole base at the stage (need.all), so it is an ordinary eager start (its
// base cache kept, the live back-end prepared there), never one whose source the front-end's lazy first use let go of.
void front_end_with_a_recording(const std::string& dir, size_t table) {
    const Game g;
    TreeView view;
    view.types["keen::BalancingTable"].push_back(kBalance);
    view.values[kBalance] = tree_of(g);
    Files files;
    {  // the build's id table, as in front_only_start
        stage::Runner first(env_of(&view, &files, dir));
        first.run({});
        first.finish({});
    }
    view.listed.clear();
    const boothook::OldDoc d = doc_of({{"set", {{"durabilityStart", {{"mul", 2}}}}}});
    stage::Env e = env_of(&view, &files, dir);
    e.prepare_live = true;
    e.writer = "kiln-eml";
    const std::string generation(64, 'a');
    const json pkg = {{"id", "quiet"}, {"version", "1.0.0"}, {"kind", "shroudforge"}, {"contentSha256", std::string(64, '1')},
                      {"settingsSha256", std::string(64, '2')}, {"truncated", false}, {"changed", json::array()},
                      {"created", json::array()}, {"contents", json::array()}};
    const json journal = {{"format", 2}, {"stem", "enshrouded_server"}, {"generation", generation}, {"receiptSha256", std::string(64, 'b')},
                          {"dialect", "shroudforge"}, {"attempt", "first"}, {"truncated", false}, {"packages", json::array({pkg})},
                          {"notApplied", json::array()},
                          {"unattributed", {{"truncated", false}, {"changed", json::array()}, {"created", json::array()}, {"contents", json::array()}}}};
    const std::string text = journal.dump();
    e.archive_journal = [generation, text](std::string* gen, std::string*) -> std::optional<std::string> { return *gen = generation, text; };
    size_t cache_writes = 0;
    e.write_data = [&files, &cache_writes](const std::string& rel, const std::string& t) {
        if (rel.rfind("cache/", 0) == 0) ++cache_writes;
        files.data[rel] = t;
        return true;
    };
    stage::Runner r(std::move(e));
    stage::LiveHandoff live;
    r.set_live([&](const stage::LiveHandoff& h) { live = h; });
    const std::set<std::string> ids = {kDoc};
    const std::vector<stage::BootResource> boot =
        r.run([&](model::Model& m) { return boothook::old_writes({d}, m, &ids); }, {{d.res, d.type}}, {{kDoc, d.type}});
    check(boot.size() == 1 && boot[0].front == std::vector<std::string>{kDoc}, "the front-end is still taken at a recording start");
    check(view.listed.size() > 1, "a recording start reads the whole base at the stage");
    check(cache_writes > 0, "and keeps its base cache as any full start does (" + std::to_string(cache_writes) + " written): it is no front-end-only start");
    std::vector<uint8_t> copy = bytes_of(g, table);
    std::vector<stage::BootOutcome> out;
    std::vector<std::string> notes;
    boothook::write(boot[0].key, boot[0].type, &copy, boot[0], &out, &notes);
    check(copy == patched(bytes_of(g, table), d), "the same bytes as its resource patch");
    r.finish(out, {{"gearmod", "gearRules@gear.json", "registry", "", 0}});
    const json rep = json::parse(files.report);
    bool recorded = false;
    for (const json& row : rep.value("replay", json::array())) recorded = recorded || (row.value("who", "") == "shroudforge:quiet" && row.value("state", "") == "recorded");
    check(recorded, "the package is recorded: " + rep.value("replay", json()).dump());
    std::printf("gear-frontend: a front-end with a recording start reads the whole base, as any recording start (%d checks so far)\n", checks);
}
// ---- G4: the front-end widened to every boot document of a mod built before the Gate: an OnBoot resource patch, list elements
// and leaves (More Flame Altars), XHL's difficulty limits (a single entry's scalars), a list's clear (EMBER). Over a balancing
// table with the game's two lists and the game's difficulty presets; the same bytes both ways, or the old path with the reason.
const char* kPresets = "46e14df6-fb8f-4f66-9463-e23b9e19e48e";
// keen::BalancingTable as gear_balance_type, plus altarsPerFlameLevel BlobArray<uint8> +80, buildzoneSizesPerAltarLevel
// BlobArray<float3> +88 and flameLevelMax uint32 +96 (the altars' length is it + 1; the lists' data from +112);
// keen::GameSettingsPresetsResource {minValues, maxValues: each
// {playerHealthFactor, playerManaFactor} float32}
size_t lists_types() {
    using namespace kc::gd;
    static TType u8, u32, f32, rarities, f3, altars, sizes, bal, factors, presets;
    auto rec = [](const TType& t) { return reinterpret_cast<uintptr_t>(&t); };
    u8.name = u8.brief = "uint8", u8.kind = K_U8, u8.size = 1;
    u32.name = u32.brief = "uint32", u32.kind = K_U32, u32.size = 4;
    f32.name = f32.brief = "float32", f32.kind = K_F32, f32.size = 4;
    rarities.name = "keen::ItemRarityFloats", rarities.brief = "ItemRarityFloats", rarities.kind = K_STRUCT, rarities.size = 20;
    rarities.fields = {{"common", rec(f32), 0}, {"uncommon", rec(f32), 4}, {"rare", rec(f32), 8}, {"epic", rec(f32), 12}, {"legendary", rec(f32), 16}};
    f3.name = "keen::float3", f3.brief = "float3", f3.kind = K_STRUCT, f3.size = 12, f3.fields = {{"x", rec(f32), 0}, {"y", rec(f32), 4}, {"z", rec(f32), 8}};
    altars.name = altars.brief = "keen::BlobArray<uint8>", altars.kind = K_BLOBARRAY, altars.size = 8, altars.inner_rec = rec(u8);
    sizes.name = sizes.brief = "keen::BlobArray<keen::float3>", sizes.kind = K_BLOBARRAY, sizes.size = 8, sizes.inner_rec = rec(f3);
    bal.name = "keen::BalancingTable", bal.brief = "BalancingTable", bal.kind = K_STRUCT, bal.size = 96;
    bal.fields = {{"rarityDurabilityMod", rec(rarities), 0}, {"gemSlotProbability", rec(rarities), 20}, {"durabilityStart", rec(f32), 40},
                  {"durabilityGrowth", rec(f32), 44}, {"perkUpgradeCostSeed", rec(u32), 48}, {"perkCostCreep", rec(f32), 52},
                  {"perkCostFactorWeaponsShield", rec(f32), 56}, {"perkCostFactorArmor", rec(f32), 60}, {"perkCostFactorRings", rec(f32), 64},
                  {"advancedPerkCostNominator", rec(f32), 68}, {"advancedPerkCostStartLevel", rec(u32), 72}, {"playerLevelCap", rec(u32), 76},
                  {"altarsPerFlameLevel", rec(altars), 80}, {"buildzoneSizesPerAltarLevel", rec(sizes), 88}, {"flameLevelMax", rec(u32), 96}};
    bal.size = 100;
    named()["keen::BalancingTable"] = &bal;
    factors.name = "keen::GameSettingsFactors", factors.brief = "GameSettingsFactors", factors.kind = K_STRUCT, factors.size = 8;
    factors.fields = {{"playerHealthFactor", rec(f32), 0}, {"playerManaFactor", rec(f32), 4}};
    presets.name = "keen::GameSettingsPresetsResource", presets.brief = "GameSettingsPresetsResource", presets.kind = K_STRUCT, presets.size = 16;
    presets.fields = {{"minValues", rec(factors), 0}, {"maxValues", rec(factors), 8}};
    named()["keen::GameSettingsPresetsResource"] = &presets;
    return bal.size;
}
struct Lists {
    std::vector<uint8_t> altars = {1, 2, 3, 4, 5, 6, 7};
    std::vector<std::array<float, 3>> sizes = {{40, 40, 40}, {60, 60, 60}, {80, 80, 80}, {100, 100, 100}, {120.5f, 120.5f, 120.5f}};
};
constexpr size_t kAltarsAt = 112;  // the altars' data in lists_bytes
std::vector<uint8_t> lists_bytes(const Game& g, const Lists& l) {
    std::vector<uint8_t> b = bytes_of(g, 80);
    b.resize(kAltarsAt, 0);
    const uint32_t flame_max = static_cast<uint32_t>(l.altars.size() - 1);
    std::memcpy(b.data() + 96, &flame_max, 4);
    const size_t altars_at = kAltarsAt, sizes_at = (altars_at + l.altars.size() + 15) & ~size_t(15);
    b.resize(sizes_at + l.sizes.size() * 12, 0);
    auto s32 = [&](size_t at, int32_t v) { std::memcpy(b.data() + at, &v, 4); };
    auto u32 = [&](size_t at, uint32_t v) { std::memcpy(b.data() + at, &v, 4); };
    s32(80, static_cast<int32_t>(altars_at - 80)), u32(84, static_cast<uint32_t>(l.altars.size()));
    s32(88, static_cast<int32_t>(sizes_at - 88)), u32(92, static_cast<uint32_t>(l.sizes.size()));
    for (size_t i = 0; i < l.altars.size(); ++i) b[altars_at + i] = l.altars[i];
    for (size_t i = 0; i < l.sizes.size(); ++i) std::memcpy(b.data() + sizes_at + i * 12, l.sizes[i].data(), 12);
    return b;
}
json lists_tree(const Game& g, const Lists& l) {
    json t = tree_of(g);
    t["altarsPerFlameLevel"] = l.altars;
    json s = json::array();
    for (const auto& v : l.sizes) s.push_back({{"x", v[0]}, {"y", v[1]}, {"z", v[2]}});
    t["buildzoneSizesPerAltarLevel"] = s;
    t["flameLevelMax"] = l.altars.size() - 1;
    return t;
}
std::vector<uint8_t> presets_bytes(float hp_max, float mana_max) {
    std::vector<uint8_t> b(16, 0);
    const float lo = 0.25f;
    std::memcpy(b.data(), &lo, 4), std::memcpy(b.data() + 4, &lo, 4), std::memcpy(b.data() + 8, &hp_max, 4), std::memcpy(b.data() + 12, &mana_max, 4);
    return b;
}
json presets_tree(float hp_max, float mana_max) {
    return {{"minValues", {{"playerHealthFactor", 0.25f}, {"playerManaFactor", 0.25f}}}, {"maxValues", {{"playerHealthFactor", hp_max}, {"playerManaFactor", mana_max}}}};
}
// The resource patch's way for every member a path resolves to ("[*]" names every element), on the bytes as they are.
std::vector<uint8_t> patched_all(std::vector<uint8_t> b, const std::string& type, const boothook::OldDoc& d) {
    const kc::gd::TType* t = kc::gd::type_named(type);
    const uintptr_t lo = reinterpret_cast<uintptr_t>(b.data());
    for (const auto& [path, value] : d.sets) {
        std::vector<kc::gd::Resolved> found;
        std::string err;
        check(kc::gd::resolve(kc::gd::Root::Plain, kc::gd::Node{t, lo}, path, &found, &err) && !found.empty(), "the patch's member " + path + ": " + err);
        for (const auto& r : found) {
            kc::Field f;
            check(kc::gd::leaf_of(r.node.t, &f), path + " is a scalar");
            uint8_t out[16] = {};
            bool reset = false;
            // parsed before the message is built: a call's arguments have no order, so `path + err` could read err before parse_leaf set it
            const bool parsed = kc::gd::parse_leaf(f, kc::gjson::parse(value.dump()), reinterpret_cast<const uint8_t*>(r.node.addr), out, &reset, &err);
            check(parsed, path + " " + value.dump() + ": " + err);
            std::memcpy(reinterpret_cast<void*>(r.node.addr), out, f.bytes);
        }
    }
    return b;
}
boothook::OldDoc doc_on(const std::string& guid, const std::string& type, const json& sets, const std::string& mod, const std::string& key) {
    boothook::OldDoc d;
    d.mod = mod, d.key = key, d.res = key_of(guid, type), d.type = type;
    for (auto& [path, value] : sets.items()) d.sets.emplace_back(path, value);
    return d;
}
// one start over the balancing table with lists and the presets, every document a candidate (as stage_service.cpp picks them)
Start start_lists(const std::string& dir, const Game& g, const Lists& l, float hp_max, const std::vector<boothook::OldDoc>& docs) {
    Start out;
    out.view = std::make_unique<TreeView>();
    out.files = std::make_unique<Files>();
    out.view->types["keen::BalancingTable"].push_back(kBalance);
    out.view->values[kBalance] = lists_tree(g, l);
    out.view->types["keen::GameSettingsPresetsResource"].push_back(kPresets);
    out.view->values[kPresets] = presets_tree(hp_max, 2.0f);
    out.runner = std::make_unique<stage::Runner>(env_of(out.view.get(), out.files.get(), dir));
    std::vector<std::pair<std::string, std::string>> candidates;
    std::set<std::string> ids;
    for (const auto& d : docs)
        if (boothook::front_end(d)) candidates.emplace_back(d.mod + "/" + d.key, d.type), ids.insert(d.mod + "/" + d.key);
    for (const auto& d : docs)  // as stage_service.cpp: a mod built for the Gate's documents ride with the candidates (never front-ends)
        if (d.generation) candidates.emplace_back(d.mod + "/" + d.key, d.type);
    out.boot = out.runner->run([&](model::Model& m) { return boothook::old_writes(docs, m, &ids); }, {}, candidates);
    out.fronts = out.runner->front_ends();
    out.runner->finish({});
    out.report = out.files->report.empty() ? json() : json::parse(out.files->report);
    return out;
}
// the registry's way on one resource: its boot fields written over the base bytes
std::vector<uint8_t> registry_way(const Start& s, const std::string& guid, std::vector<uint8_t> base, std::vector<stage::BootOutcome>* out) {
    const KilnAssetKey k = key_of(guid, guid == kBalance ? "keen::BalancingTable" : "keen::GameSettingsPresetsResource");
    for (const auto& rb : s.boot) {
        if (std::memcmp(&rb.key, &k, sizeof k) != 0) continue;
        std::vector<std::string> notes;
        boothook::write(rb.key, rb.type, &base, rb, out, &notes);
    }
    return base;
}
void widened(const std::string& dir) {
    lists_types();
    const Game g;
    const Lists l;
    const std::vector<uint8_t> table = lists_bytes(g, l), presets = presets_bytes(4.0f, 2.0f);
    // More Flame Altars (its OnBoot "altars" patch): the altars of every Flame level raised, the build area scaled
    const boothook::OldDoc mfa = doc_on(kBalance, "keen::BalancingTable",
                                        {{"altarsPerFlameLevel[*]", {{"add", 2}, {"min", 4}, {"max", 16}, {"raiseOnly", true}}},
                                         {"buildzoneSizesPerAltarLevel[*].x", {{"mul", 1.5}, {"max", 256}}},
                                         {"buildzoneSizesPerAltarLevel[*].y", {{"mul", 1.5}, {"max", 256}}},
                                         {"buildzoneSizesPerAltarLevel[*].z", {{"mul", 1.5}, {"max", 256}}}},
                                        "more-flame-altars", "altars");
    {
        const Start s = start_lists(dir, g, l, 4.0f, {mfa});
        check(s.fronts.size() == 1 && s.fronts[0].state == "pending" && s.fronts[0].fields == 2,
              "More Flame Altars' lists: the registry takes the document, two list fields: " + (s.fronts.empty() ? std::string("none") : s.fronts[0].why));
        std::vector<stage::BootOutcome> out;
        const std::vector<uint8_t> reg = registry_way(s, kBalance, table, &out);
        check(!out.empty() && std::all_of(out.begin(), out.end(), [](const auto& o) { return o.ok; }),
              "every list written: " + (out.empty() ? std::string("none") : out[0].why));
        const std::vector<uint8_t> old = patched_all(table, "keen::BalancingTable", mfa);
        check(reg == old, "More Flame Altars: the same bytes both ways (altars 4,4,5,6,7,8,9; build zones x1.5)");
        check(old[kAltarsAt] == 4 && old[kAltarsAt + 6] == 9, "the patch raised the altars (4 at level 1, 9 at level 7)");
    }
    // XHL's world limits (EnemyDifficultyLimits): maxValues raised to at least 100, a single entry's scalars
    const boothook::OldDoc xhl = doc_on(kPresets, "keen::GameSettingsPresetsResource",
                                        {{"maxValues.playerHealthFactor", {{"min", 100}, {"raiseOnly", true}}},
                                         {"maxValues.playerManaFactor", {{"min", 100}, {"raiseOnly", true}}}},
                                        "xhl-enemy-difficulty-limits", "world-limits");
    {
        const Start s = start_lists(dir, g, l, 4.0f, {xhl});
        check(s.fronts.size() == 1 && s.fronts[0].state == "pending" && s.fronts[0].fields == 2,
              "XHL limits: the registry takes the document: " + (s.fronts.empty() ? std::string("none") : s.fronts[0].why));
        std::vector<stage::BootOutcome> out;
        const std::vector<uint8_t> reg = registry_way(s, kPresets, presets, &out);
        check(reg == patched_all(presets, "keen::GameSettingsPresetsResource", xhl), "XHL limits: the same bytes both ways (100, 100)");
    }
    // both mods and BigStacks' balance-free start: each document its own front-end, the same bytes on each resource
    {
        const Start s = start_lists(dir, g, l, 4.0f, {mfa, xhl});
        check(s.fronts.size() == 2 && std::all_of(s.fronts.begin(), s.fronts.end(), [](const auto& f) { return f.state == "pending"; }),
              "More Flame Altars and XHL together: both taken");
        std::vector<stage::BootOutcome> a, b;
        check(registry_way(s, kBalance, table, &a) == patched_all(table, "keen::BalancingTable", mfa) &&
                  registry_way(s, kPresets, presets, &b) == patched_all(presets, "keen::GameSettingsPresetsResource", xhl),
              "both resources: the same bytes both ways");
    }
    // a list's clear (EMBER clears lists this way): the boot back-end writes a list in place only (no resize row), so the
    // registry's copy is not the patch's: the apply keeps the resource patch (refused with the reason here, never written blind)
    {
        boothook::OldDoc clear = doc_on(kBalance, "keen::BalancingTable", json::object(), "ember", "build-anywhere");
        clear.lists.push_back({'x', "altarsPerFlameLevel", {}});
        const Start s = start_lists(dir, g, l, 4.0f, {clear});
        check(s.fronts.size() == 1 && s.fronts[0].state == "pending", "a list's clear is a candidate the stage takes: " + (s.fronts.empty() ? std::string("none") : s.fronts[0].why));
        std::vector<stage::BootOutcome> out;
        const std::vector<uint8_t> reg = registry_way(s, kBalance, table, &out);
        check(out.size() == 1 && !out[0].ok && has(out[0].why, "cannot change") && reg == table,
              "the clear is refused by the boot back-end (its length cannot change in place), the copy as it was: " + (out.empty() ? std::string("none") : out[0].why));
    }
    // a document a mod built for the Gate stages is never a front-end (it is its mod's registry edits)
    {
        boothook::OldDoc gate = mfa;
        gate.generation = 1;
        check(!boothook::front_end(gate) && boothook::front_end(mfa), "front_end(): generation 0 documents only");
    }
    std::printf("gear-frontend: the widened front-end: More Flame Altars, XHL limits, a list clear (%d checks so far)\n", checks);
}

// ---- G4: a boot document of a mod built for the Gate is that mod's registry edits (DESIGN 3.2, the gen-1 conversion)
void gate_documents(const std::string& dir) {
    lists_types();
    const Game g;
    const Lists l;
    const std::vector<uint8_t> table = lists_bytes(g, l);
    boothook::OldDoc mfa = doc_on(kBalance, "keen::BalancingTable",
                                  {{"altarsPerFlameLevel[*]", {{"add", 2}, {"min", 4}, {"max", 16}, {"raiseOnly", true}}},
                                   {"buildzoneSizesPerAltarLevel[*].x", {{"mul", 1.5}, {"max", 256}}},
                                   {"playerLevelCap", 60}, {"perkCostCreep", {{"mul", 2}}}},
                                  "more-flame-altars", "altars");
    mfa.generation = 1;
    const Start s = start_lists(dir, g, l, 4.0f, {mfa});
    // no front-end, no old-path row: the document is in the boot resource's edits (left out of the resource patch) and its
    // values are generation-1 Registry rows of the mod, named boot:altars
    check(s.fronts.empty(), "a Gate document is never a front-end: " + (s.fronts.empty() ? std::string() : s.fronts[0].state + " " + s.fronts[0].why));
    const stage::BootResource* rb = nullptr;
    for (const auto& b : s.boot)
        if (std::memcmp(&b.key, &mfa.res, sizeof mfa.res) == 0) rb = &b;
    check(rb && rb->edits == std::vector<std::string>{"more-flame-altars/altars"} && rb->front.empty(),
          "the boot resource names the document as its mod's registry edits");
    size_t gate_rows = 0;
    for (const auto& f : rb ? rb->fields : std::vector<stage::BootField>{})
        for (const auto& c : f.rows)
            if (c.kind == WriterKind::Registry && c.mod == "more-flame-altars" && c.generation == 1 && c.source == "boot:altars") ++gate_rows;
    check(gate_rows >= 3, "its values are generation-1 Registry rows of the mod (altars, build zones, level cap; " + std::to_string(gate_rows) + ")");
    // the registry's boot back-end writes them: the same numbers the resource patch gives alone (nothing beneath them)
    std::vector<stage::BootOutcome> out;
    const std::vector<uint8_t> reg = registry_way(s, kBalance, table, &out);
    check(!out.empty() && std::all_of(out.begin(), out.end(), [](const auto& o) { return o.ok; }), "every field written: " + (out.empty() ? std::string() : out[0].why));
    uint32_t cap = 0;
    std::memcpy(&cap, reg.data() + 76, 4);
    check(reg[kAltarsAt] == 4 && reg[kAltarsAt + 6] == 9 && cap == 60, "the values in the table: altars 4..9, level cap 60");
    // registry.json: the rows of the mod, generation 1, its document as the source
    bool reported = false;
    for (const auto& f : at(s.report, "fields"))
        if (at(f, "registry") == "balance" && at(f, "field") == "levelCap")
            for (const auto& w : at(f, "writers"))
                reported = reported || (at(w, "kind") == "registry" && at(w, "mod") == "more-flame-altars" && text(at(w, "source")) == "boot:altars");
    check(reported, "registry.json: levelCap's writer is the mod, from boot:altars: " + at(s.report, "fields").dump().substr(0, 600));
    // stacking: a generation-1 document's relative op lies above an older mod's registry edit of the same field
    {
        Start st;
        st.view = std::make_unique<TreeView>();
        st.files = std::make_unique<Files>();
        st.view->types["keen::BalancingTable"].push_back(kBalance);
        st.view->values[kBalance] = lists_tree(g, l);
        st.view->types["keen::GameSettingsPresetsResource"].push_back(kPresets);
        st.view->values[kPresets] = presets_tree(4.0f, 2.0f);
        stage::Env e = env_of(st.view.get(), st.files.get(), dir);
        const std::string section = R"({"registry": {"alter": [{"registry": "balance", "select": {"id": "game:balance"}, "field": "levelCap", "op": 70}]}})";
        e.data = [section](const Schema& schema) { return stage::read_sections("bigmod", "2.0.0", {{"content/b.json", section}}, schema); };
        st.runner = std::make_unique<stage::Runner>(std::move(e));
        boothook::OldDoc mul = doc_on(kBalance, "keen::BalancingTable", {{"playerLevelCap", {{"mul", 2}}}}, "gearmod", "cap");
        mul.generation = 1;
        const std::vector<boothook::OldDoc> docs = {mul};
        st.boot = st.runner->run([&](model::Model& m) { return boothook::old_writes(docs, m, nullptr); }, {}, {{"gearmod/cap", "keen::BalancingTable"}});
        st.runner->finish({});
        std::vector<stage::BootOutcome> o2;
        const std::vector<uint8_t> r2 = registry_way(st, kBalance, table, &o2);
        uint32_t c2 = 0;
        std::memcpy(&c2, r2.data() + 76, 4);
        check(c2 == 140, "an older mod's registry edit 70, then the Gate document's x2 on the value beneath: 140 (" + std::to_string(c2) + ")");
    }
    // a Gate document no registry edit says (a resource no registry holds) stays a resource patch, named in frontEnds
    {
        boothook::OldDoc other = doc_on("11111111-2222-3333-4444-555555555555", "keen::NoSuchResource", {{"a", 1}}, "gatemod", "odd");
        other.generation = 1;
        const Start o = start_lists(dir, g, l, 4.0f, {other});
        check(o.fronts.size() == 1 && o.fronts[0].state == "resourcePatch" && has(o.fronts[0].why, "a document of a mod built for the Gate that no registry edit says"),
              "it stays a resource patch, with the reason: " + (o.fronts.empty() ? std::string("none") : o.fronts[0].why));
    }
    // a Gate document that sets a reference stays a resource patch: no registry edit says one
    {
        boothook::OldDoc ref = mfa;
        ref.refs.insert("playerLevelCap");
        const Start o = start_lists(dir, g, l, 4.0f, {ref});
        check(o.fronts.size() == 1 && o.fronts[0].state == "resourcePatch" && has(o.fronts[0].why, "it sets a reference"),
              "a Gate document with a reference stays a resource patch: " + (o.fronts.empty() ? std::string("none") : o.fronts[0].why));
    }
    // the documents' identity keys a Gate document apart (a mod rebuilt for the Gate composes otherwise: the plan cache misses)
    {
        boothook::OldDoc old0 = mfa;
        old0.generation = 0;
        check(boothook::docs_key({old0}, {}) != boothook::docs_key({mfa}, {}), "docs_key: the generation is part of a Gate document's identity");
    }
    std::printf("gear-frontend: boot documents of mods built for the Gate as their registry edits (%d checks so far)\n", checks);
}

// Review of G4: a start whose only registry work is a boot document of a mod built for the Gate (it rides with the candidates, so
// the start is a front-end-only one: what the candidates need is read, the whole base waits for a first use) has that document's
// edits as its mod's input. Its first live use (a registry view, a pack reload, a generation-1 mod's ContentEntry.Set) prepares the
// whole base and composes those edits again over it, as a data-only start's first use does; it was refused ("the initial registry
// base failed; a restart is required"), so every later live change of the start failed.
void gate_document_first_use(const std::string& dir) {
    lists_types();
    const Game g;
    const Lists l;
    TreeView view;
    view.types["keen::BalancingTable"].push_back(kBalance);
    view.values[kBalance] = lists_tree(g, l);
    view.types["keen::GameSettingsPresetsResource"].push_back(kPresets);
    view.values[kPresets] = presets_tree(4.0f, 2.0f);
    Files files;
    {  // the build's id table, as in front_only_start
        stage::Runner first(env_of(&view, &files, dir));
        first.run({});
        first.finish({});
    }
    view.listed.clear();
    stage::Env e = env_of(&view, &files, dir);
    e.prepare_live = true;
    stage::Runner r(std::move(e));
    stage::LiveHandoff live;
    r.set_live([&](const stage::LiveHandoff& h) { live = h; });
    boothook::OldDoc mul = doc_on(kBalance, "keen::BalancingTable", {{"playerLevelCap", {{"mul", 2}}}}, "gearmod", "cap");
    mul.generation = 1;
    const std::vector<boothook::OldDoc> docs = {mul};
    const std::vector<stage::BootResource> boot = r.run([&](model::Model& m) { return boothook::old_writes(docs, m, nullptr); }, {{mul.res, mul.type}},
                                                        {{"gearmod/cap", "keen::BalancingTable"}});
    const stage::BootResource* rb = nullptr;
    for (const auto& b : boot)
        if (std::memcmp(&b.key, &mul.res, sizeof mul.res) == 0) rb = &b;
    check(rb && rb->edits == std::vector<std::string>{"gearmod/cap"}, "the document is its mod's registry edits");
    std::vector<uint8_t> copy = lists_bytes(g, l);
    std::vector<stage::BootOutcome> out;
    std::vector<std::string> notes;
    if (rb) boothook::write(rb->key, rb->type, &copy, *rb, &out, &notes);
    uint32_t cap = 0;
    std::memcpy(&cap, copy.data() + 76, 4);
    check(cap == 100, "the boot back-end wrote the mod's x2: 100 (" + std::to_string(cap) + ")");
    r.finish(out, {});
    check(bool(live.prepare), "the whole base waits for a first use");
    stage::LiveData data;
    std::string why;
    const bool prepared = live.prepare(&data, &why);
    check(prepared, "a first use prepares the whole base: " + why);
    const auto f = data.result.fields.find({"balance", "game:balance", "levelCap"});
    bool row = false;
    if (f != data.result.fields.end())
        for (const auto& c : f->second.chain) row = row || (c.kind == WriterKind::Registry && c.mod == "gearmod" && c.generation == 1 && c.source == "boot:cap");
    check(f != data.result.fields.end() && f->second.result.as_double() == 100 && row,
          "over the whole base: the document's x2 again, the mod's generation-1 row: " + (f == data.result.fields.end() ? std::string("no field") : f->second.result.to_json().dump()));
    std::printf("gear-frontend: a Gate document's start: its first use composes the document's edits over the whole base (%d checks so far)\n", checks);
}

// Review of G4: two boot documents of one mod built for the Gate, of the same field, compose in the order the boot plan has them
// (the later one wins, as their resource patches did): each document's batch is placed after the mod's earlier documents, all of
// them before its data files. They were each put first, so the earlier document won.
void gate_documents_keep_their_order(const std::string& dir) {
    lists_types();
    const Game g;
    const Lists l;
    boothook::OldDoc first = doc_on(kBalance, "keen::BalancingTable", {{"playerLevelCap", 60}}, "gearmod", "first");
    boothook::OldDoc second = doc_on(kBalance, "keen::BalancingTable", {{"playerLevelCap", 70}}, "gearmod", "second");
    first.generation = second.generation = 1;
    const Start s = start_lists(dir, g, l, 4.0f, {first, second});
    std::vector<stage::BootOutcome> out;
    const std::vector<uint8_t> reg = registry_way(s, kBalance, lists_bytes(g, l), &out);
    uint32_t cap = 0;
    std::memcpy(&cap, reg.data() + 76, 4);
    check(cap == 70, "the later document wins, as its resource patch did: 70 (" + std::to_string(cap) + ")");
    std::printf("gear-frontend: a Gate mod's documents compose in their order (%d checks so far)\n", checks);
}

// Review of G4: a start that took a kept plan (the plan cache) gives a Gate document's edits back as its mod's input, as the start
// that kept the plan composed them: the mod's first batches (before its data files), the mod placed in the load order when it has
// no other input. They came back as a GameStart callback's turns, after the mod's data files, and were dropped for a mod without
// another input: the live back-end's later compositions (a live change, a pack reload, the first use) lost them.
void gate_documents_from_a_kept_plan(const std::string& dir) {
    lists_types();
    const Game g;
    const Lists l;
    TreeView view;
    view.types["keen::BalancingTable"].push_back(kBalance);
    view.values[kBalance] = lists_tree(g, l);
    view.types["keen::GameSettingsPresetsResource"].push_back(kPresets);
    view.values[kPresets] = presets_tree(4.0f, 2.0f);
    Files files;
    {  // the build's id table, as in front_only_start
        stage::Runner first(env_of(&view, &files, dir));
        first.run({});
        first.finish({});
    }
    boothook::OldDoc mul = doc_on(kBalance, "keen::BalancingTable", {{"playerLevelCap", {{"mul", 2}}}}, "gearmod", "cap");
    mul.generation = 1;
    const std::vector<boothook::OldDoc> docs = {mul};
    struct Seen {
        std::vector<std::string> mods;     // the live back-end's inputs, in order
        std::vector<std::string> sources;  // gearmod's batches' sources, in order
        double cap = 0;
    };
    auto start = [&](std::string* how) {
        files.log.clear();
        stage::Env e = env_of(&view, &files, dir);
        e.prepare_live = true;
        const std::string section = R"({"registry": {"alter": [{"registry": "balance", "select": {"id": "game:balance"}, "field": "durability.start", "op": 150}]}})";
        e.data = [section](const Schema& schema) { return stage::read_sections("bigmod", "2.0.0", {{"content/b.json", section}}, schema); };
        stage::Runner r(std::move(e));
        // bigmod's code uses the registry API: the stage reads the whole base and keeps its plan (no data-only start)
        r.set_order(R"([{"mod": "gearmod", "version": "1.0.0", "gate": 1}, {"mod": "bigmod", "version": "2.0.0", "registry": true}])");
        Seen seen;
        r.set_live([&](const stage::LiveHandoff& h) {
            for (const ModInput& in : *h.inputs) {
                seen.mods.push_back(in.id);
                if (in.id == "gearmod")
                    for (const Batch& b : in.batches) seen.sources.push_back(b.source);
            }
            const auto f = h.result->fields.find({"balance", "game:balance", "levelCap"});
            if (f != h.result->fields.end()) seen.cap = f->second.result.as_double();
        });
        r.run([&](model::Model& m) { return boothook::old_writes(docs, m, nullptr); }, {{mul.res, mul.type}}, {{"gearmod/cap", "keen::BalancingTable"}},
              boothook::docs_key(docs, {}));
        r.finish({});
        for (const std::string& line : files.log)
            if (has(line, "plan cache") || has(line, "(composed)")) *how += " | " + line;
        return seen;
    };
    std::string how1, how2;
    const Seen a = start(&how1);
    const Seen b = start(&how2);
    check(a.mods == std::vector<std::string>{"gearmod", "bigmod"} && a.sources == std::vector<std::string>{"boot:cap"} && a.cap == 100,
          "the composing start: the Gate document is gearmod's input, x2 = 100 (" + how1 + ")");
    check(!has(how1, "(plan cache)") && has(how2, "(plan cache)"), "the second start took the kept plan: " + how1 + " / " + how2);
    check(b.mods == a.mods && b.sources == a.sources && b.cap == 100,
          "the start on the kept plan: the same inputs (" + std::to_string(b.mods.size()) + " mods, gearmod's batches " + std::to_string(b.sources.size()) + ")");
    std::printf("gear-frontend: a kept plan gives a Gate document's edits back as its mod's input (%d checks so far)\n", checks);
}

// Review of G4 (its lab C: 13.8 s, a whole base decode of 12.8 s, for one data pack section beside older mods' boot documents):
// a start whose registry work is data (a pack section, a mod built for the Gate's pack) beside old boot documents (More Flame Altars,
// XHL's world limits) is a data-only start too: the base read is what its edits change, the documents' fields (the front-ends' and
// what the old rows name), never every registry's resources; registry.json has the old rows and the edits as a whole read gives
// them; the whole base waits for a first use, over the resources frozen before any boot writer wrote, and composes the same there.
void data_start_with_old_documents(const std::string& dir) {
    lists_types();
    const Game g;
    const Lists l;
    TreeView view;
    view.types["keen::BalancingTable"].push_back(kBalance);
    view.values[kBalance] = lists_tree(g, l);
    view.types["keen::GameSettingsPresetsResource"].push_back(kPresets);
    view.values[kPresets] = presets_tree(4.0f, 2.0f);
    Files files;
    {  // the build's id table, as in front_only_start
        stage::Runner first(env_of(&view, &files, dir));
        first.run({});
        first.finish({});
    }
    view.listed.clear();
    stage::Env e = env_of(&view, &files, dir);
    e.prepare_live = true;
    const std::string section = R"({"registry": {"alter": [{"registry": "difficulty", "select": {"id": "game:difficulty"}, "field": "playerManaFactor.max", "op": {"mul": 3}}]}})";
    e.data = [section](const Schema& schema) { return stage::read_sections("bigmod", "2.0.0", {{"content/b.json", section}}, schema); };
    stage::Runner r(std::move(e));
    stage::LiveHandoff live;
    r.set_live([&](const stage::LiveHandoff& h) { live = h; });
    // More Flame Altars' document (a front-end candidate) and XHL's (with front-ends.off: an old path's rows only)
    const boothook::OldDoc mfa = doc_on(kBalance, "keen::BalancingTable", {{"altarsPerFlameLevel[*]", {{"add", 2}, {"min", 4}, {"max", 16}, {"raiseOnly", true}}}},
                                        "more-flame-altars", "altars");
    const boothook::OldDoc xhl = doc_on(kPresets, "keen::GameSettingsPresetsResource", {{"maxValues.playerHealthFactor", {{"min", 100}, {"raiseOnly", true}}}},
                                        "xhl-enemy-difficulty-limits", "world-limits");
    const std::vector<boothook::OldDoc> docs = {mfa, xhl};
    const std::set<std::string> ids = {"more-flame-altars/altars"};
    const std::vector<stage::BootResource> boot = r.run([&](model::Model& m) { return boothook::old_writes(docs, m, &ids); },
                                                        {{mfa.res, mfa.type}, {xhl.res, xhl.type}}, {{"more-flame-altars/altars", mfa.type}}, boothook::docs_key(docs, ids));
    std::string listed;
    for (const std::string& t : view.listed) listed += t + " ";
    check(view.listed == std::set<std::string>{"keen::BalancingTable", "keen::GameSettingsPresetsResource"},
          "the start reads the documents' and the edits' resources only, not every registry's (it listed: " + listed + ")");
    bool said = false;
    for (const std::string& line : files.log) said = said || has(line, "a data-only start");
    check(said, "kiln.log: a data-only start");
    const stage::BootResource* presets = nullptr;
    for (const auto& b : boot)
        if (std::memcmp(&b.key, &xhl.res, sizeof xhl.res) == 0) presets = &b;
    std::vector<stage::BootOutcome> out;
    std::vector<std::string> notes;
    std::vector<uint8_t> copy = presets_bytes(4.0f, 2.0f);
    check(presets != nullptr, "the registry's boot back-end writes the presets (bigmod's edit)");
    if (presets) boothook::write(presets->key, presets->type, &copy, *presets, &out, &notes);
    float mana = 0;
    std::memcpy(&mana, copy.data() + 12, 4);
    check(mana == 6.0f, "bigmod's x3 on the mana factor's 2: 6 (" + std::to_string(mana) + ")");
    r.finish(out, {{"more-flame-altars", "altars", "registry", "", 0}});
    const json rep = files.report.empty() ? json() : json::parse(files.report);
    bool hp_row = false, altars_row = false;
    for (const auto& f : at(rep, "fields")) {
        for (const auto& w : at(f, "writers")) {
            if (at(f, "field") == "playerHealthFactor.max") hp_row = hp_row || has(text(at(w, "who")), "xhl-enemy-difficulty-limits");
            if (at(f, "field") == "altarsPerFlameLevel") altars_row = altars_row || has(text(at(w, "who")), "more-flame-altars");
        }
    }
    check(hp_row && altars_row, "registry.json names both old documents' rows: " + at(rep, "fields").dump().substr(0, 800));
    check(bool(live.prepare) && live.partial_base, "the whole base waits for a first use");
    stage::LiveData data;
    std::string why;
    const bool prepared = live.prepare && live.prepare(&data, &why);
    check(prepared, "a first use prepares the whole base: " + why);
    const auto f = data.result.fields.find({"difficulty", "game:difficulty", "playerManaFactor.max"});
    check(f != data.result.fields.end() && f->second.result.as_double() == 6.0, "and composes bigmod's edit the same over it");
    std::printf("gear-frontend: a data start beside old boot documents reads what they touch (%d checks so far)\n", checks);
}
}  // namespace

int main(int argc, char** argv) {
    try {
        if (argc < 2) throw std::runtime_error("usage: gear-frontend-test <regmap dir>");
        std::setvbuf(stdout, nullptr, _IONBF, 0);  // progress lines survive an abort
        const std::string dir = argv[1];
        const size_t table = kc::rbtest::gear_balance_type();
        gear_vocabulary(dir);
        each_key(dir, table);
        refused_document(table);
        both_ways(dir, table);
        not_taken(dir);
        std::printf("gear-frontend: what the registry does not take is named (%d checks so far)\n", checks);
        report(dir);
        std::printf("gear-frontend: registry.json frontEnds and the frontEnd mark (%d checks so far)\n", checks);
        composition(dir, table);
        front_only_start(dir, table);
        front_end_with_a_recording(dir, table);
        widened(dir);
        gate_documents(dir);
    } catch (const std::exception& e) {
        std::fprintf(stderr, "FAIL %s\n", e.what());
        return 1;
    }
    // review of G4: each case on its own, so one red does not hide the next
    int failed = 0;
    for (const auto& [name, fn] : std::vector<std::pair<const char*, void (*)(const std::string&)>>{
             {"gate_document_first_use", gate_document_first_use},
             {"gate_documents_keep_their_order", gate_documents_keep_their_order},
             {"gate_documents_from_a_kept_plan", gate_documents_from_a_kept_plan},
             {"data_start_with_old_documents", data_start_with_old_documents}}) {
        try {
            fn(argv[1]);
        } catch (const std::exception& e) {
            ++failed;
            std::fprintf(stderr, "FAIL %s: %s\n", name, e.what());
        }
    }
    if (failed) return 1;
    std::printf("gear-frontend: %d checks, 0 failures\n", checks);
    return 0;
}
