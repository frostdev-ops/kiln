// SPDX-License-Identifier: MIT
// Hidden body regions without the game (body_regions_core.h): the region files a player's cook wrote, joined into one copy
// of a model, and the blend shape list an instance gets. The fixtures in data/ are a made-up head as the game keeps a model
// (two LODs of one vertex group, one blend shape of its own) and two region files tools/modelcook/cook/region.py made of
// it, so that the two real sides meet. Run: body_regions_test <data directory>.
#include "body_regions_core.h"

#include <cstdio>
#include <fstream>
#include <iterator>

using namespace kbr;

static int failures = 0;
#define CHECK(c)                                                    \
    do {                                                            \
        if (!(c)) {                                                 \
            std::printf("FAIL %s:%d %s\n", __FILE__, __LINE__, #c); \
            ++failures;                                             \
        }                                                           \
    } while (0)

// keen::RenderModel, RenderModelMesh and RenderModelLod as kiln.types gives them (the same as the cook's type fixture)
static Layout layout() {
    Layout l;
    l.model_size = 352, l.mesh_size = 56, l.lod_size = 12;
    l.meshes = 108, l.lods = 116, l.shapes = 144, l.shape_mask = 152, l.render_hash = 272;
    l.index_data = 304, l.meshlet_data = 312, l.vertex_data = 320, l.skinning_data = 328, l.blend_data = 336;
    l.vertex_count = 20, l.index_offset = 24, l.index_count = 28, l.vertex_offset = 40, l.blend_offset = 44, l.skin_offset = 48;
    l.format = 52, l.stride = 53, l.cloth = 54, l.quantization = 55;
    l.lod_first = 0, l.lod_count = 4;
    l.pntct = 4, l.x21 = 1;
    return l;
}

static Bytes file(const std::string& path) {
    std::ifstream in(path, std::ios::binary);
    Bytes b((std::istreambuf_iterator<char>(in)), std::istreambuf_iterator<char>());
    if (b.empty()) {
        std::printf("FAIL cannot read %s\n", path.c_str());
        ++failures;
    }
    return b;
}

struct MeshView {
    uint32_t vertices, index_offset, index_count, vertex_offset, blend_offset, skin_offset;
};
static MeshView mesh(const Bytes& model, uint32_t i) {
    const Layout l = layout();
    int32_t rel;
    std::memcpy(&rel, model.data() + l.meshes, 4);
    const uint8_t* p = model.data() + l.meshes + rel + i * l.mesh_size;
    return {u32(p + 20), u32(p + 24), u32(p + 28), u32(p + 40), u32(p + 44), u32(p + 48)};
}
static std::vector<Guid> shapes(const Bytes& model) {
    int32_t rel;
    std::memcpy(&rel, model.data() + 144, 4);
    std::vector<Guid> out;
    for (uint32_t i = 0; i < u32(model.data() + 148); ++i) out.push_back(Guid::of(model.data() + 144 + rel + i * 16));
    return out;
}
static uint32_t at(const Bytes& model, uint32_t field, bool count = false) { return u32(model.data() + field + (count ? 4 : 0)); }
static bool same(const uint8_t* a, const uint8_t* b, size_t n) { return std::memcmp(a, b, n) == 0; }
static bool zeros(const uint8_t* p, size_t n) {
    for (size_t i = 0; i < n; ++i)
        if (p[i]) return false;
    return true;
}
static std::vector<uint16_t> indices(const Bytes& model, const Bytes& blob, uint32_t i) {
    const MeshView m = mesh(model, i);
    std::vector<uint16_t> out(m.index_count);
    if (m.index_count) std::memcpy(out.data(), blob.data() + at(model, 304) + m.index_offset * 2, m.index_count * 2);
    return out;
}

// The join put on the model, checked against its sources: the patches behind the group's own vertices, one shape a region.
static void check_join(const Bytes& model, const Bytes& blob, const std::vector<const Region*>& in, const Joined& j) {
    const uint32_t old_n = mesh(model, 0).vertices;
    uint32_t add = 0;
    for (const Region* r : in) add += r->vertices;
    const uint32_t n = old_n + add, own = static_cast<uint32_t>(shapes(model).size()), total = own + static_cast<uint32_t>(in.size());

    const uint32_t v = at(j.model, 320), s = at(j.model, 328), b = at(j.model, 336), i = at(j.model, 304);
    CHECK(v == 0 && at(j.model, 320, true) == n * 24);
    CHECK(s == n * 24 && at(j.model, 328, true) == n * 8);
    CHECK(b == n * 32 && at(j.model, 336, true) == total * n * 6);
    CHECK(i == ((b + total * n * 6 + 3) & ~3u));
    CHECK(j.blob.size() == i + at(j.model, 304, true));
    CHECK(at(j.model, 312) == ((j.blob.size() + 3) & ~size_t{3}) && at(j.model, 312, true) == 0);

    // every stream: the model's own, then each patch
    const uint32_t ov = at(model, 320), os = at(model, 328), ob = at(model, 336);
    size_t stream = 0;
    for (const uint32_t width : kStreams) {
        const uint8_t* to = j.blob.data() + stream * n;
        CHECK(same(to, blob.data() + ov + stream * old_n, size_t{old_n} * width));
        size_t behind = old_n;
        for (const Region* r : in) {
            CHECK(same(to + behind * width, r->stream.data() + stream * r->vertices, size_t{r->vertices} * width));
            behind += r->vertices;
        }
        stream += width;
    }
    CHECK(same(j.blob.data() + s, blob.data() + os, size_t{old_n} * 8));
    uint32_t behind = old_n;
    for (const Region* r : in) {
        CHECK(same(j.blob.data() + s + size_t{behind} * 8, r->skin.data(), r->skin.size()));
        behind += r->vertices;
    }
    for (uint32_t k = 0; k < own; ++k) {
        CHECK(same(j.blob.data() + b + size_t{k} * n * 6, blob.data() + ob + size_t{k} * old_n * 6, size_t{old_n} * 6));
        CHECK(zeros(j.blob.data() + b + size_t{k} * n * 6 + size_t{old_n} * 6, size_t{add} * 6));
    }
    behind = old_n;
    for (size_t a = 0; a < in.size(); ++a) {
        const Region& r = *in[a];
        Bytes want(size_t{n} * 6, 0);
        for (const Moved& m : r.moved) std::memcpy(want.data() + size_t{m.vertex} * 6, m.delta, 6);
        std::memcpy(want.data() + size_t{behind} * 6, r.deltas.data(), r.deltas.size());
        CHECK(same(j.blob.data() + b + (own + a) * size_t{n} * 6, want.data(), want.size()));
        behind += r.vertices;
    }

    // every LOD's mesh draws its own triangles, then each patch's of that LOD
    uint32_t offset = 0;
    for (uint32_t li = 0; li < 2; ++li) {
        std::vector<uint16_t> want = indices(model, blob, li);
        uint32_t base = old_n;
        for (const Region* r : in) {
            for (const uint16_t x : r->lods[li]) want.push_back(static_cast<uint16_t>(base + x));
            base += r->vertices;
        }
        CHECK(indices(j.model, j.blob, li) == want);
        const MeshView m = mesh(j.model, li);
        CHECK(m.vertices == n && m.vertex_offset == 0 && m.skin_offset == 0 && m.blend_offset == 0 && m.index_offset == offset);
        offset += m.index_count;
    }
    CHECK(at(j.model, 304, true) == offset * 2);

    std::vector<Guid> want = shapes(model);
    for (const Region* r : in) want.push_back(r->shape);
    CHECK(shapes(j.model) == want);
    CHECK(u32(j.model.data() + 152) == (uint32_t{1} << total) - 1);
    CHECK(j.shapes.size() == in.size());
    // the rest of the resource is the model's own
    CHECK(j.model.size() == ((model.size() + 3) & ~size_t{3}) + total * 16u);
    CHECK(same(j.model.data(), model.data(), 108) && same(j.model.data() + 272, model.data() + 272, 16));
}

int main(int argc, char** argv) {
    const std::string data = argc > 1 ? argv[1] : "data";
    const Bytes model = file(data + "/body_regions_head.model"), blob = file(data + "/body_regions_head.blob");
    const Bytes sides = file(data + "/body_regions_head_sides.region"), top = file(data + "/body_regions_head_top.region");
    if (failures) return 1;
    const Layout l = layout();
    CHECK(model.size() >= l.model_size && mesh(model, 0).vertices == 425 && shapes(model).size() == 1);

    // ---- the files ----
    const char* why = "";
    Region a, b;
    CHECK(parse(sides.data(), sides.size(), &a, &why));
    CHECK(parse(top.data(), top.size(), &b, &why));
    CHECK(a.vertices == 51 && a.moved.size() == 21 && a.lods.size() == 2 && a.lods[0].size() == 180 && a.lods[1].size() == 36);
    CHECK(b.vertices == 112 && b.moved.size() == 74 && b.lods[0].size() == 360 && b.lods[1].size() == 108);
    CHECK(a.model == b.model && a.shape != b.shape && a.group == 0 && same(a.base_hash, model.data() + 272, 16));

    Region out;
    for (size_t n = 0; n < sides.size(); ++n) CHECK(!parse(sides.data(), n, &out, &why));  // cut anywhere
    const auto bad = [&](size_t at_byte, uint8_t value) {
        Bytes x = sides;
        x[at_byte] = value;
        return !parse(x.data(), x.size(), &out, &why);
    };
    CHECK(bad(0, 'X'));
    CHECK(bad(4, 2));                                   // another version
    CHECK(bad(6, 0) && bad(6, 17));                     // LODs
    CHECK(bad(62, 0xff) && bad(63, 0x7f));              // vertex count
    CHECK(bad(66, 0xff));                               // moved count
    CHECK(bad(sides.size() - 36 * 2 - 4, 37));          // a LOD that is no triangles
    CHECK(bad(sides.size() - 1, 0xff));                 // an index past the patch
    Bytes longer = sides;
    longer.push_back(0);
    CHECK(!parse(longer.data(), longer.size(), &out, &why));

    // ---- one file, two files ----
    std::vector<std::string> left;
    std::string no;
    Joined j;
    CHECK(join(l, model, blob, {&a}, &j, &left, &no) && left.empty());
    check_join(model, blob, {&a}, j);
    CHECK(join(l, model, blob, {&a, &b}, &j, &left, &no) && left.empty());
    check_join(model, blob, {&a, &b}, j);
    // two mods, one region: once
    CHECK(join(l, model, blob, {&a, &a, &b, &a}, &j, &left, &no) && left.empty());
    check_join(model, blob, {&a, &b}, j);

    // two regions that move the same vertex are named; two apart are not
    Region twin = a;
    twin.shape.lo ^= 1;
    CHECK(join(l, model, blob, {&a, &twin}, &j, &left, &no) && left.empty());
    CHECK((j.overlaps == std::vector<std::pair<Guid, Guid>>{{a.shape, twin.shape}}));
    bool shared = false;
    for (const Moved& x : a.moved)
        for (const Moved& y : b.moved) shared |= x.vertex == y.vertex;
    CHECK(join(l, model, blob, {&a, &b}, &j, &left, &no) && j.overlaps.empty() == !shared);

    // ---- what is left out ----
    Region other = a;
    other.base_hash[5] ^= 1;
    CHECK(!join(l, model, blob, {&other}, &j, &left, &no) && left.size() == 1 && left[0].find("cook again") != std::string::npos);
    left.clear();
    CHECK(join(l, model, blob, {&other, &b}, &j, &left, &no) && left.size() == 1);
    check_join(model, blob, {&b}, j);
    Region outside = a;
    outside.moved[0].vertex = 425;
    Region group = a;
    group.group = 24;
    Region lods = a;
    lods.lods.pop_back();
    Region many = a;
    many.vertices = 65535;
    for (const Region* r : {&outside, &group, &lods, &many}) {
        left.clear();
        CHECK(join(l, model, blob, {r, &b}, &j, &left, &no) && left.size() == 1 && j.shapes == std::vector<Guid>{b.shape});
    }
    // a model that is cut short, or whose lists point outside it, is left alone
    left.clear();
    CHECK(!join(l, Bytes(model.begin(), model.begin() + 300), blob, {&a}, &j, &left, &no));
    CHECK(!join(l, model, Bytes(blob.begin(), blob.end() - 2), {&a}, &j, &left, &no));
    Bytes wild = model;
    put_u32(wild.data() + 108, 0x40000000);  // the mesh list
    CHECK(!join(l, wild, blob, {&a}, &j, &left, &no));
    wild = model;
    put_u32(wild.data() + 328 + 4, 100);  // the skin section holds less than the group needs
    CHECK(!join(l, wild, blob, {&a}, &j, &left, &no));

    // ---- the 33rd shape ----
    Bytes full = model, full_blob = blob;
    full.resize((full.size() + 3) & ~size_t{3});
    const size_t list = full.size();
    full.resize(list + 31 * 16);
    for (int k = 0; k < 31; ++k) full[list + k * 16] = static_cast<uint8_t>(k + 1);  // 31 shapes of the model's own
    const int32_t rel = static_cast<int32_t>(list - 144);
    std::memcpy(full.data() + 144, &rel, 4);
    put_u32(full.data() + 148, 31);
    put_u32(full.data() + 152, 0x7fffffffu);
    put_u32(full.data() + 336, static_cast<uint32_t>(full_blob.size()));
    put_u32(full.data() + 340, 31 * 425 * 6);
    full_blob.resize(full_blob.size() + 31 * 425 * 6);
    left.clear();
    CHECK(join(l, full, full_blob, {&a, &b}, &j, &left, &no) && left.size() == 1 && left[0].find("32 blend shapes") != std::string::npos);
    CHECK(j.shapes == std::vector<Guid>{a.shape} && shapes(j.model).size() == 32 && u32(j.model.data() + 152) == 0xffffffffu);

    // ---- the list an instance gets ----
    const Guid game1{1, 1}, game2{2, 2}, k1{10, 1}, k2{11, 1}, k3{12, 1}, unknown{13, 1};
    const std::vector<Guid> mine{k1, k2, k3};
    Blend have[kMaxRaised]{}, list_out[kMaxRaised]{};
    const auto entry = [](const Guid& g, float w) {
        Blend x{};
        g.put(x.shape);
        x.weight = w;
        return x;
    };
    const auto is = [](const Blend& x, const Guid& g, float w) { return Guid::of(x.shape) == g && x.weight == w; };
    bool over = false;
    have[0] = entry(game1, 0.25f);
    uint32_t n = raise(have, 1, mine, {k2, unknown, k1, k2}, list_out, &over);
    CHECK(n == 3 && !over && is(list_out[0], game1, 0.25f) && is(list_out[1], k2, 1.0f) && is(list_out[2], k1, 1.0f));
    // the same again changes nothing: the game's entries are kept, Kiln's of the last step are not the game's
    Blend again[kMaxRaised]{};
    const uint32_t m = raise(list_out, n, mine, {k2, k1}, again, &over);
    CHECK(m == n && std::memcmp(again, list_out, m * sizeof(Blend)) == 0);
    // nothing wanted any more: Kiln's go
    CHECK(raise(list_out, n, mine, {}, again, &over) == 1 && is(again[0], game1, 0.25f));
    have[1] = entry(game2, 0.5f);
    have[2] = entry(game1, 1.0f);
    n = raise(have, 3, mine, {k1, k2}, list_out, &over);
    CHECK(n == 4 && over && is(list_out[3], k1, 1.0f));
    CHECK(raise(have, 200, mine, {}, list_out, &over) == kMaxRaised);  // never past the four entries an instance holds

    if (failures) std::printf("body_regions_test: %d failure(s)\n", failures);
    else std::printf("body_regions_test: ok\n");
    return failures ? 1 : 0;
}
