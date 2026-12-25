// SPDX-License-Identifier: MIT
// Hidden body regions (kiln.visuals, body_regions.cpp): the region files a player's cook wrote (tools/modelcook/cook/
// region.py), joined into one copy of each game model they touch, and the blend shape list a slot's instance gets. No game
// access here (tests/body_regions_test.cpp): the model's resource and its renderData blob come in as bytes, with the
// offsets of the game's reflection.
//
// A region file, little-endian: char[4] "KRGN", u16 version 1, u16 lods, u8 model[16], u8 shape[16], u8 base_hash[16] (the
// renderData hash of the model it was made from), u32 group (vertexDataByteOffset of the vertex group), u32 vertices, u32
// moved; then the patch's vertices as a group holds them (all positions, then normals, tangents, colours, texture
// coordinates: 24 bytes a vertex), 8 bytes of skin a vertex, the shape's delta of each (3 x f16), moved x {u32 vertex of the
// group, 3 x f16 delta, u16 0}, and per LOD u32 n, then n x u16 patch-local indices.
//
// The join: the patches go at the end of their group, the groups behind move, every region becomes one blend shape after
// the model's own (weight 0: the game's model; weight 1: the region hidden). The files come from the player's disk: every
// length and offset is checked before it is used, in the file and in the model.
#pragma once
#include <algorithm>
#include <cstdint>
#include <cstring>
#include <iterator>
#include <map>
#include <string>
#include <vector>

#include "body_places_core.h"

namespace kbr {

using kpl::Guid;
using Bytes = std::vector<uint8_t>;

// kiln-game-value: kiln.types keen::RenderModel.blendShapeMask has 32 bits; the indices a mesh takes are u16
constexpr uint32_t kMaxShapes = 32, kMaxGroupVertices = 65535;
// kiln-game-value: sigdb body/InstanceSetBlendShapes: the instance's list holds 4 entries, more are refused
constexpr uint32_t kMaxRaised = 4;
// kiln-game-value: not a game value: Kiln's bounds on what it reads from a mod's folder
constexpr uint32_t kMaxLods = 16;
constexpr size_t kMaxFile = 16u << 20;

// kiln-game-value: kiln.types keen::RenderModelMesh.vertexStride: a PNTCT group's streams (position, normal, tangent,
// colour, texture coordinate), whose sum each mesh's stride is checked against
constexpr uint32_t kStreams[5] = {8, 4, 4, 4, 4};
constexpr uint32_t kVertexBytes = 24, kSkinBytes = 8, kDeltaBytes = 6, kShapeBytes = 16, kBlobArrayBytes = 8;

inline uint16_t u16(const uint8_t* p) {
    uint16_t v;
    std::memcpy(&v, p, sizeof v);
    return v;
}
inline uint32_t u32(const uint8_t* p) {
    uint32_t v;
    std::memcpy(&v, p, sizeof v);
    return v;
}
inline void put_u32(uint8_t* p, uint32_t v) { std::memcpy(p, &v, sizeof v); }

struct Moved {
    uint32_t vertex = 0;
    uint8_t delta[kDeltaBytes]{};
};

struct Region {
    Guid model, shape;
    uint8_t base_hash[16]{};
    uint32_t group = 0, vertices = 0;
    Bytes stream, skin, deltas;  // 24, 8 and 6 bytes a patch vertex
    std::vector<Moved> moved;
    std::vector<std::vector<uint16_t>> lods;
};

// False (and why) for anything that isn't a whole region file of version 1.
inline bool parse(const uint8_t* p, size_t n, Region* out, const char** why) {
    constexpr size_t kHead = 4 + 2 + 2 + 16 * 3 + 4 * 3;
    const auto no = [&](const char* text) {
        *why = text;
        return false;
    };
    if (n < kHead || n > kMaxFile || std::memcmp(p, "KRGN", 4) != 0) return no("not a region file");
    if (u16(p + 4) != 1) return no("a region file of another version");  // kiln-game-value: not a game value: the region file's own header (region.py)
    const uint32_t lods = u16(p + 6);  // kiln-game-value: not a game value: the region file's own header (region.py)
    if (!lods || lods > kMaxLods) return no("its LOD count is out of range");
    Region r;
    r.model = Guid::of(p + 8);
    r.shape = Guid::of(p + 24);
    std::memcpy(r.base_hash, p + 40, sizeof r.base_hash);
    r.group = u32(p + 56);  // kiln-game-value: not a game value: the region file's own header (region.py)
    r.vertices = u32(p + 60);  // kiln-game-value: not a game value: the region file's own header (region.py)
    const uint32_t moved = u32(p + 64);  // kiln-game-value: not a game value: the region file's own header (region.py)
    if (r.model.zero() || r.shape.zero()) return no("it names no model or no shape");
    if (r.vertices > kMaxGroupVertices || moved > kMaxGroupVertices) return no("more vertices than a model can have");
    size_t at = kHead;
    const auto take = [&](size_t bytes) -> const uint8_t* {
        if (bytes > n - at) return nullptr;
        const uint8_t* q = p + at;
        at += bytes;
        return q;
    };
    const uint8_t* stream = take(size_t{r.vertices} * kVertexBytes);
    const uint8_t* skin = stream ? take(size_t{r.vertices} * kSkinBytes) : nullptr;
    const uint8_t* deltas = skin ? take(size_t{r.vertices} * kDeltaBytes) : nullptr;
    const uint8_t* rows = deltas ? take(size_t{moved} * 12) : nullptr;
    if (!rows) return no("cut short");
    r.stream.assign(stream, stream + size_t{r.vertices} * kVertexBytes);
    r.skin.assign(skin, skin + size_t{r.vertices} * kSkinBytes);
    r.deltas.assign(deltas, deltas + size_t{r.vertices} * kDeltaBytes);
    r.moved.resize(moved);
    for (uint32_t i = 0; i < moved; ++i) {
        r.moved[i].vertex = u32(rows + size_t{i} * 12);
        std::memcpy(r.moved[i].delta, rows + size_t{i} * 12 + 4, kDeltaBytes);
    }
    r.lods.resize(lods);
    for (auto& lod : r.lods) {
        const uint8_t* count = take(4);
        if (!count) return no("cut short");
        const uint32_t indices = u32(count);
        if (indices % 3 || indices > (n - at) / 2) return no("cut short, or a LOD's indices aren't triangles");
        const uint8_t* q = take(size_t{indices} * 2);
        lod.resize(indices);
        for (uint32_t i = 0; i < indices; ++i) {
            lod[i] = u16(q + size_t{i} * 2);
            if (lod[i] >= r.vertices) return no("an index past the patch's vertices");
        }
    }
    if (at != n) return no("bytes after the last LOD");
    *out = std::move(r);
    return true;
}

// Where the game's reflection puts what the join reads and writes (kiln.types; keen::RenderModel, RenderModelMesh,
// RenderModelLod and RenderBlendResourceData), and the two values of the vertex groups a patch can be added to.
struct Layout {
    uint32_t model_size = 0, mesh_size = 0, lod_size = 0;
    uint32_t meshes = 0, lods = 0, shapes = 0, shape_mask = 0, render_hash = 0;
    uint32_t index_data = 0, meshlet_data = 0, vertex_data = 0, skinning_data = 0, blend_data = 0;
    uint32_t vertex_count = 0, index_offset = 0, index_count = 0, vertex_offset = 0, blend_offset = 0, skin_offset = 0;
    uint32_t format = 0, stride = 0, cloth = 0, quantization = 0;
    uint32_t lod_first = 0, lod_count = 0;
    uint32_t pntct = 0, x21 = 0;
};

struct Joined {
    Bytes model, blob;         // the model's new resource and renderData (the caller puts the blob's hash into the model)
    std::vector<Guid> shapes;  // the shapes added, in the model's order
    std::vector<std::pair<Guid, Guid>> overlaps;  // pairs of added shapes that move a vertex of the model both
};

namespace detail {

struct Mesh {
    uint32_t at = 0;  // the mesh's offset in the resource
    uint32_t vertices = 0, index_offset = 0, index_count = 0, vertex_offset = 0, blend_offset = 0, skin_offset = 0;
    std::vector<uint16_t> indices;
};
struct Range {
    uint32_t start = 0, count = 0;
};
struct Group {
    uint32_t offset = 0, vertices = 0, skin = 0, blend = 0, bytes = 0;
    bool patchable = true;  // PNTCT x21y21z21, no cloth
    uint32_t added = 0;     // patch vertices
    std::vector<size_t> files;
};

// A BlobArray: i32 offset from the field itself, u32 count. False when it leaves the resource.
inline bool array(const Bytes& b, uint32_t field, uint32_t element, uint32_t* first, uint32_t* count) {
    if (field > b.size() || b.size() - field < kBlobArrayBytes) return false;
    int32_t rel;
    std::memcpy(&rel, b.data() + field, sizeof rel);
    *count = u32(b.data() + field + 4);
    const int64_t at = int64_t{field} + rel;
    if (!*count) {
        *first = 0;
        return true;
    }
    if (at < 0 || uint64_t(at) > b.size() || *count > (b.size() - uint64_t(at)) / element) return false;
    *first = static_cast<uint32_t>(at);
    return true;
}

}  // namespace detail

// One model with its region files (in the order they win: the first of a shape counts). `left` gets a line for each file
// left out. False, with why: nothing was joined (the model is left as it is).
inline bool join(const Layout& l, const Bytes& model, const Bytes& blob, const std::vector<const Region*>& files, Joined* out,
                 std::vector<std::string>* left, std::string* why) {
    using namespace detail;
    const auto no = [&](const char* text) {
        *why = text;
        return false;
    };
    if (l.model_size < 64 || l.mesh_size < 32 || l.lod_size < 8 || model.size() < l.model_size || model.size() > kMaxFile ||
        blob.size() > (256u << 20))
        return no("the model or its layout is not what Kiln knows");
    const auto fits = [&](uint32_t at, uint32_t bytes) { return at <= l.model_size && l.model_size - at >= bytes; };
    for (const uint32_t at : {l.meshes, l.lods, l.shapes, l.index_data, l.meshlet_data, l.vertex_data, l.skinning_data, l.blend_data})
        if (!fits(at, 8)) return no("the model's layout is not what Kiln knows");
    if (!fits(l.shape_mask, 4) || !fits(l.render_hash, 16)) return no("the model's layout is not what Kiln knows");
    for (const uint32_t at : {l.vertex_count, l.index_offset, l.index_count, l.vertex_offset, l.blend_offset, l.skin_offset})
        if (at > l.mesh_size - 4) return no("the mesh layout is not what Kiln knows");
    for (const uint32_t at : {l.format, l.stride, l.cloth, l.quantization})
        if (at >= l.mesh_size) return no("the mesh layout is not what Kiln knows");
    if (l.lod_first > l.lod_size - 4 || l.lod_count > l.lod_size - 4) return no("the LOD layout is not what Kiln knows");

    uint32_t mesh_at = 0, mesh_count = 0, lod_at = 0, lod_count = 0, shape_at = 0, shape_count = 0;
    if (!array(model, l.meshes, l.mesh_size, &mesh_at, &mesh_count) || !array(model, l.lods, l.lod_size, &lod_at, &lod_count) ||
        !array(model, l.shapes, kShapeBytes, &shape_at, &shape_count) || !mesh_count || mesh_count > 4096 || !lod_count ||
        lod_count > kMaxLods || shape_count > kMaxShapes)
        return no("the model's lists are not what Kiln knows");

    const auto range = [&](uint32_t field) { return Range{u32(model.data() + field), u32(model.data() + field + 4)}; };
    const Range vertex = range(l.vertex_data), skin = range(l.skinning_data), blend = range(l.blend_data),
                index = range(l.index_data);
    const auto inside = [&](const Range& r) { return r.start <= blob.size() && r.count <= blob.size() - r.start; };
    if (!inside(vertex) || !inside(skin) || !inside(blend) || !inside(index)) return no("the model's data is cut short");

    std::vector<Mesh> meshes(mesh_count);
    std::map<uint32_t, Group> groups;  // by vertexDataByteOffset
    for (uint32_t i = 0; i < mesh_count; ++i) {
        Mesh& m = meshes[i];
        m.at = mesh_at + i * l.mesh_size;
        const uint8_t* p = model.data() + m.at;
        m.vertices = u32(p + l.vertex_count);
        m.index_offset = u32(p + l.index_offset);
        m.index_count = u32(p + l.index_count);
        m.vertex_offset = u32(p + l.vertex_offset);
        m.blend_offset = u32(p + l.blend_offset);
        m.skin_offset = u32(p + l.skin_offset);
        if (m.vertices > kMaxGroupVertices || m.index_offset > index.count / 2 || m.index_count > index.count / 2 - m.index_offset ||
            m.vertex_offset >= std::max(vertex.count, 1u))
            return no("a mesh points outside the model's data");
        m.indices.resize(m.index_count);
        if (m.index_count)
            std::memcpy(m.indices.data(), blob.data() + index.start + size_t{m.index_offset} * 2, size_t{m.index_count} * 2);
        auto [it, fresh] = groups.try_emplace(m.vertex_offset);
        Group& g = it->second;
        if (fresh) {
            g.offset = m.vertex_offset;
            g.skin = m.skin_offset;
            g.blend = m.blend_offset;
        } else if (g.skin != m.skin_offset || g.blend != m.blend_offset) {
            return no("meshes that share their vertices disagree about them");
        }
        g.vertices = std::max(g.vertices, m.vertices);
        g.patchable = g.patchable && p[l.format] == l.pntct && p[l.stride] == kVertexBytes && p[l.quantization] == l.x21 && !p[l.cloth];
    }
    for (auto it = groups.begin(); it != groups.end(); ++it) {
        Group& g = it->second;
        const auto next = std::next(it);
        g.bytes = (next == groups.end() ? vertex.count : next->first) - g.offset;
        if (skin.count && (g.skin > skin.count / kSkinBytes || g.vertices > skin.count / kSkinBytes - g.skin))
            return no("a mesh's skin is outside the model's data");
        if (shape_count && (g.blend > blend.count || uint64_t{g.vertices} * shape_count * kDeltaBytes > blend.count - g.blend))
            return no("a mesh's blend shapes are outside the model's data");
        for (const auto& [offset, other] : groups)  // a patch's skin goes between two groups' entries
            if (skin.count && other.skin > g.skin && other.skin < uint64_t{g.skin} + g.vertices)
                return no("the model's vertex groups share skin entries");
    }

    // which files go in
    std::vector<Guid> have;
    for (uint32_t i = 0; i < shape_count; ++i) have.push_back(Guid::of(model.data() + shape_at + i * kShapeBytes));
    std::vector<const Region*> in;
    std::vector<Guid> added;
    const auto leave = [&](const Region& r, const char* text) {
        uint8_t bytes[16];
        r.shape.put(bytes);
        char hex[33];
        for (int i = 0; i < 16; ++i) {
            hex[i * 2] = "0123456789abcdef"[bytes[i] >> 4];
            hex[i * 2 + 1] = "0123456789abcdef"[bytes[i] & 15];
        }
        hex[32] = 0;
        left->push_back(std::string("shape ") + hex + ": " + text);
    };
    for (const Region* r : files) {
        if (std::memcmp(r->base_hash, model.data() + l.render_hash, 16) != 0) {
            leave(*r, "it was made from another version of this model (the game changed, or a mod replaces the model): cook again");
            continue;
        }
        if (std::find(have.begin(), have.end(), r->shape) != have.end()) continue;  // two mods, one region
        const auto found = groups.find(r->group);
        if (found == groups.end() || r->lods.size() != lod_count) {
            leave(*r, "it does not fit this model's vertex groups and LODs: cook again");
            continue;
        }
        Group& g = found->second;
        if (!g.patchable || g.bytes < uint64_t{g.vertices} * kVertexBytes) {
            leave(*r, "its vertex group is in a format no patch can be added to");
            continue;
        }
        if (std::any_of(r->moved.begin(), r->moved.end(), [&](const Moved& v) { return v.vertex >= g.vertices; })) {
            leave(*r, "it moves vertices the model does not have: cook again");
            continue;
        }
        bool drawn = true;
        for (uint32_t li = 0; li < lod_count && drawn; ++li) {
            if (r->lods[li].empty()) continue;
            const uint8_t* lod = model.data() + lod_at + li * l.lod_size;
            const uint32_t first = u32(lod + l.lod_first), count = u32(lod + l.lod_count);
            drawn = false;
            for (uint32_t i = first; i < mesh_count && i - first < count; ++i) drawn |= meshes[i].vertex_offset == r->group;
        }
        if (!drawn) {
            leave(*r, "a LOD it draws into has no mesh of its vertex group: cook again");
            continue;
        }
        if (shape_count + added.size() >= kMaxShapes) {
            leave(*r, "the model has 32 blend shapes already, as many as the game takes");
            continue;
        }
        if (uint64_t{g.vertices} + g.added + r->vertices > kMaxGroupVertices) {
            leave(*r, "with it the vertex group would pass 65535 vertices");
            continue;
        }
        g.added += r->vertices;
        g.files.push_back(in.size());
        in.push_back(r);
        have.push_back(r->shape);
        added.push_back(r->shape);
    }
    if (in.empty()) return no("no region file fits it");

    const uint32_t total_shapes = shape_count + static_cast<uint32_t>(added.size());
    std::vector<uint32_t> base(in.size());  // a file's first patch vertex in its group
    for (const auto& [offset, g] : groups) {
        uint32_t at = g.vertices;
        for (const size_t f : g.files) {
            base[f] = at;
            at += in[f]->vertices;
        }
    }

    // the vertex groups, each patch at the end of its group's streams
    Bytes vertices(blob.begin() + vertex.start, blob.begin() + vertex.start + (groups.empty() ? 0 : groups.begin()->first));
    std::map<uint32_t, uint32_t> moved_to;  // a group's new offset
    for (const auto& [offset, g] : groups) {
        moved_to[offset] = static_cast<uint32_t>(vertices.size());
        const uint8_t* from = blob.data() + vertex.start + offset;
        if (!g.added) {
            vertices.insert(vertices.end(), from, from + g.bytes);
            continue;
        }
        size_t stream_at = 0;  // in the group's and in a patch's streams, a vertex
        for (const uint32_t width : kStreams) {
            const uint8_t* s = from + stream_at * g.vertices;
            vertices.insert(vertices.end(), s, s + size_t{g.vertices} * width);
            for (const size_t f : g.files) {
                const uint8_t* q = in[f]->stream.data() + stream_at * in[f]->vertices;
                vertices.insert(vertices.end(), q, q + size_t{in[f]->vertices} * width);
            }
            stream_at += width;
        }
    }

    // the skin stream: each patch's entries behind its group's
    Bytes skins(blob.begin() + skin.start, blob.begin() + skin.start + skin.count);
    std::map<uint32_t, uint32_t> skin_to;
    for (const auto& [offset, g] : groups) skin_to[offset] = g.skin;
    if (skin.count) {
        std::vector<const Group*> order;
        for (const auto& [offset, g] : groups)
            if (g.added) order.push_back(&g);
        std::sort(order.begin(), order.end(), [](const Group* a, const Group* b) { return a->skin > b->skin; });
        for (const Group* g : order) {
            const uint32_t end = g->skin + g->vertices;
            Bytes more;
            for (const size_t f : g->files) more.insert(more.end(), in[f]->skin.begin(), in[f]->skin.end());
            skins.insert(skins.begin() + size_t{end} * kSkinBytes, more.begin(), more.end());
            for (const auto& [offset, other] : groups)
                if (other.skin >= end && offset != g->offset) skin_to[offset] += g->added;
        }
    }

    // the blend shapes: per group, the model's own shapes (zeros for the patch), then one a region
    Bytes blends;
    std::map<uint32_t, uint32_t> blend_to;
    for (const auto& [offset, g] : groups) {
        blend_to[offset] = static_cast<uint32_t>(blends.size());
        const size_t old_block = size_t{g.vertices} * kDeltaBytes, block = size_t{g.vertices + g.added} * kDeltaBytes;
        for (uint32_t s = 0; s < shape_count; ++s) {
            const uint8_t* from = blob.data() + blend.start + g.blend + s * old_block;
            blends.insert(blends.end(), from, from + old_block);
            blends.insert(blends.end(), block - old_block, 0);
        }
        for (size_t a = 0; a < added.size(); ++a) {
            const size_t at = blends.size();
            blends.insert(blends.end(), block, 0);
            for (const size_t f : g.files) {
                const Region& r = *in[f];
                if (r.shape != added[a]) continue;
                for (const Moved& v : r.moved) std::memcpy(blends.data() + at + size_t{v.vertex} * kDeltaBytes, v.delta, kDeltaBytes);
                if (r.vertices)
                    std::memcpy(blends.data() + at + size_t{base[f]} * kDeltaBytes, r.deltas.data(), size_t{r.vertices} * kDeltaBytes);
            }
        }
    }

    // the patches' triangles, into the first mesh of their group in each LOD
    for (size_t f = 0; f < in.size(); ++f) {
        const Region& r = *in[f];
        for (uint32_t li = 0; li < lod_count; ++li) {
            if (r.lods[li].empty()) continue;
            const uint8_t* lod = model.data() + lod_at + li * l.lod_size;
            const uint32_t first = u32(lod + l.lod_first), count = u32(lod + l.lod_count);
            for (uint32_t i = first; i < mesh_count && i - first < count; ++i) {
                if (meshes[i].vertex_offset != r.group) continue;
                for (const uint16_t v : r.lods[li]) meshes[i].indices.push_back(static_cast<uint16_t>(base[f] + v));
                break;
            }
        }
    }

    Bytes resource = model;
    Bytes data;
    data.insert(data.end(), vertices.begin(), vertices.end());
    const uint32_t skin_at = static_cast<uint32_t>(data.size());
    data.insert(data.end(), skins.begin(), skins.end());
    const uint32_t blend_at = static_cast<uint32_t>(data.size());
    data.insert(data.end(), blends.begin(), blends.end());
    while (data.size() % 4) data.push_back(0);
    const uint32_t index_at = static_cast<uint32_t>(data.size());
    uint32_t indices = 0;
    for (const Mesh& m : meshes) {
        const Group& g = groups.at(m.vertex_offset);
        uint8_t* p = resource.data() + m.at;
        // every mesh of the group that had all its vertices has all of them again (the blend shapes' stride)
        const bool more = g.added && (m.vertices == g.vertices || m.indices.size() != m.index_count);
        put_u32(p + l.vertex_count, more ? g.vertices + g.added : m.vertices);
        put_u32(p + l.index_offset, indices);
        put_u32(p + l.index_count, static_cast<uint32_t>(m.indices.size()));
        put_u32(p + l.vertex_offset, moved_to.at(m.vertex_offset));
        put_u32(p + l.skin_offset, skin_to.at(m.vertex_offset));
        put_u32(p + l.blend_offset, blend_to.at(m.vertex_offset));
        const size_t end = data.size();
        data.resize(end + m.indices.size() * 2);
        if (!m.indices.empty()) std::memcpy(data.data() + end, m.indices.data(), m.indices.size() * 2);
        indices += static_cast<uint32_t>(m.indices.size());
    }
    const auto set = [&](uint32_t field, uint32_t start, uint32_t count) {
        put_u32(resource.data() + field, start);
        put_u32(resource.data() + field + 4, count);
    };
    set(l.vertex_data, 0, static_cast<uint32_t>(vertices.size()));
    set(l.skinning_data, skins.empty() ? 0 : skin_at, static_cast<uint32_t>(skins.size()));
    set(l.blend_data, blends.empty() ? 0 : blend_at, static_cast<uint32_t>(blends.size()));
    set(l.index_data, index_at, indices * 2);
    set(l.meshlet_data, static_cast<uint32_t>((data.size() + 3) & ~size_t{3}), 0);

    // the shape list moves behind the resource's end, with the new shapes on it
    while (resource.size() % 4) resource.push_back(0);
    const size_t list = resource.size();
    for (const Guid& g : have) {
        uint8_t bytes[16];
        g.put(bytes);
        resource.insert(resource.end(), bytes, bytes + 16);
    }
    const int32_t rel = static_cast<int32_t>(list - l.shapes);
    std::memcpy(resource.data() + l.shapes, &rel, sizeof rel);
    put_u32(resource.data() + l.shapes + 4, total_shapes);
    const uint64_t bits = ((uint64_t{1} << added.size()) - 1) << shape_count;
    put_u32(resource.data() + l.shape_mask, u32(resource.data() + l.shape_mask) | static_cast<uint32_t>(bits));

    // two regions that move the same vertex add up wrongly when both are raised: the caller says so
    out->overlaps.clear();
    for (const auto& [offset, g] : groups) {
        std::vector<std::vector<uint32_t>> moved;
        for (const size_t f : g.files) {
            std::vector<uint32_t> v;
            v.reserve(in[f]->moved.size());
            for (const Moved& m : in[f]->moved) v.push_back(m.vertex);
            std::sort(v.begin(), v.end());
            moved.push_back(std::move(v));
        }
        for (size_t a = 0; a < moved.size(); ++a)
            for (size_t b = a + 1; b < moved.size(); ++b) {
                std::vector<uint32_t> both;
                std::set_intersection(moved[a].begin(), moved[a].end(), moved[b].begin(), moved[b].end(), std::back_inserter(both));
                if (!both.empty()) out->overlaps.emplace_back(in[g.files[a]]->shape, in[g.files[b]]->shape);
            }
    }

    out->model = std::move(resource);
    out->blob = std::move(data);
    out->shapes = std::move(added);
    return true;
}

// ---- the list a slot's instance gets ----

struct Blend {
    uint8_t shape[16];
    float weight;
};
static_assert(sizeof(Blend) == 20);  // kiln-game-value: sigdb body/InstanceSetBlendShapes: {GUID, f32} an entry

// The game's entries as they are, then the wanted shapes this model has (in the order wanted), each at weight 1, at most 4
// together. `mine`: every shape Kiln added to the model (its entries of the last step are not the game's). Answers the
// count; `over` when a wanted shape did not fit.
inline uint32_t raise(const Blend* have, uint32_t count, const std::vector<Guid>& mine, const std::vector<Guid>& wanted,
                      Blend (&out)[kMaxRaised], bool* over) {
    const auto in = [](const std::vector<Guid>& list, const Guid& g) { return std::find(list.begin(), list.end(), g) != list.end(); };
    uint32_t n = 0;
    *over = false;
    for (uint32_t i = 0; i < count && i < kMaxRaised; ++i)
        if (!in(mine, Guid::of(have[i].shape))) out[n++] = have[i];
    std::vector<Guid> done;
    for (const Guid& g : wanted) {
        if (!in(mine, g) || in(done, g)) continue;
        if (n == kMaxRaised) {
            *over = true;
            break;
        }
        g.put(out[n].shape);
        out[n++].weight = 1.0f;
        done.push_back(g);
    }
    return n;
}

}  // namespace kbr
