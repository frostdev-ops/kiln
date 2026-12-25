// SPDX-License-Identifier: MIT
// Host test of prop_scale.h (since 0.2.0-dev.32.17): the factor a place request asks for (a v1 request and 0 mean the
// template's own size; anything not finite or not above 0 is refused) and Kiln's view of keen::WorldTransform and
// keen::ecs::ScaleComponent checked against a fake kiln.types with the layout of all 7 sigdb builds (sigdb/types).
#include <cmath>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <limits>
#include <string>
#include <vector>

#include "../prop_scale.h"

namespace {
int failures = 0;
#define CHECK(c)                                                       \
    do {                                                               \
        if (!(c)) {                                                    \
            std::fprintf(stderr, "%s:%d: CHECK(%s)\n", __FILE__, __LINE__, #c); \
            ++failures;                                                \
        }                                                              \
    } while (0)

struct FakeType;
struct FakeField {
    const char* name;
    const FakeType* type;
    uint64_t offset;
};
struct FakeType {
    const char* qualified;
    uint32_t size;
    uint8_t kind;
    std::vector<FakeField> fields;
};
FakeType t_f32{"keen::float32", 4, KILN_TYPE_F32, {}};
FakeType t_pos{"keen::WorldPosition", 24, KILN_TYPE_STRUCT, {}};
FakeType t_quat{"keen::Quaternion", 16, KILN_TYPE_STRUCT, {}};
FakeType t_f3{"keen::float3", 12, KILN_TYPE_STRUCT, {{"x", &t_f32, 0}, {"y", &t_f32, 4}, {"z", &t_f32, 8}}};
FakeType t_wt{"keen::WorldTransform", 56, KILN_TYPE_STRUCT,
              {{"position", &t_pos, 0}, {"orientation", &t_quat, 24}, {"scale", &t_f3, 40}}};
FakeType t_sc{"keen::ecs::ScaleComponent", 4, KILN_TYPE_STRUCT, {{"uniformScale", &t_f32, 0}}};
std::vector<FakeType*> all{&t_f32, &t_pos, &t_quat, &t_f3, &t_wt, &t_sc};

const KilnType* KILN_CALL by_name(KilnStr n) {
    for (FakeType* t : all)
        if (std::strlen(t->qualified) == n.len && std::memcmp(t->qualified, n.ptr, n.len) == 0)
            return reinterpret_cast<const KilnType*>(t);
    return nullptr;
}
KilnResult KILN_CALL info(const KilnType* type, KilnTypeInfo* out) {
    const auto* t = reinterpret_cast<const FakeType*>(type);
    out->name = out->qualified_name = KilnStr{t->qualified, std::strlen(t->qualified)};
    out->type_size = t->size;
    out->kind = t->kind;
    out->field_count = static_cast<uint32_t>(t->fields.size());
    out->inner = nullptr;
    return KILN_OK;
}
KilnResult KILN_CALL field(const KilnType* type, uint32_t i, KilnTypeField* out) {
    const auto* t = reinterpret_cast<const FakeType*>(type);
    if (i >= t->fields.size()) return KILN_ERR_NOT_FOUND;
    out->name = KilnStr{t->fields[i].name, std::strlen(t->fields[i].name)};
    out->type = reinterpret_cast<const KilnType*>(t->fields[i].type);
    out->offset = t->fields[i].offset;
    return KILN_OK;
}

// Kiln's view (props.cpp's WorldTransform): scale at +40 of 56 bytes
kb::PropScaleView check(const KilnTypesApi* T) { return kb::prop_scale_view(T, 56, 0, 24, 40); }

void request_factor() {
    // the absolute uniform scale a request asks for; 0 = the template's own scale, untouched
    KilnBuildProp p{};
    float s = 9.f;
    p.size = static_cast<uint32_t>(offsetof(KilnBuildProp, scale));  // a v1 request: no scale member
    p.scale = 7.f;                                                      // (not read)
    p.reserved = 5;                                                     // (not read either)
    CHECK(kb::prop_scale_arg(&p, &s) == KILN_OK && s == 0.f);
    p.size = sizeof p;
    p.reserved = 0;
    p.scale = 0.f;  // a zeroed record: the template's own scale
    s = 9.f;
    CHECK(kb::prop_scale_arg(&p, &s) == KILN_OK && s == 0.f);
    p.scale = 1.f;  // absolute: one is a scale like any other (a template's own may be 1.4)
    CHECK(kb::prop_scale_arg(&p, &s) == KILN_OK && s == 1.f);
    p.scale = 2.5f;
    CHECK(kb::prop_scale_arg(&p, &s) == KILN_OK && s == 2.5f);
    p.scale = 1e-3f;
    CHECK(kb::prop_scale_arg(&p, &s) == KILN_OK && s == 1e-3f);
    p.scale = 1e9f;  // no upper limit: a huge scale is the calling mod's to judge
    CHECK(kb::prop_scale_arg(&p, &s) == KILN_OK && s == 1e9f);
    p.scale = std::numeric_limits<float>::max();
    CHECK(kb::prop_scale_arg(&p, &s) == KILN_OK && s == std::numeric_limits<float>::max());
    for (float bad : {-1.f, -0.f, std::numeric_limits<float>::quiet_NaN(),
                      std::numeric_limits<float>::infinity(), -std::numeric_limits<float>::infinity()}) {
        p.scale = bad;
        s = 9.f;
        // -0 compares equal to 0: the template's own scale, like 0
        const KilnResult want = bad == 0.f ? KILN_OK : KILN_ERR_INVALID_ARGUMENT;
        CHECK(kb::prop_scale_arg(&p, &s) == want);
        CHECK(want == KILN_OK ? s == 0.f : true);
    }
    p.scale = 2.f;
    p.reserved = 1;  // reserved must be 0
    CHECK(kb::prop_scale_arg(&p, &s) == KILN_ERR_INVALID_ARGUMENT);
    p.scale = 0.f;
    CHECK(kb::prop_scale_arg(&p, &s) == KILN_ERR_INVALID_ARGUMENT);
    p.reserved = 0;
    CHECK(sizeof(KilnBuildProp) == 120 && offsetof(KilnBuildProp, scale) == 104);
}

void views() {
    KilnTypesApi T{};
    T.header = {sizeof T, KILN_TYPES_VERSION};
    T.type_by_name = &by_name;
    T.type_info = &info;
    T.type_field = &field;
    kb::PropScaleView v = check(&T);
    CHECK(v.ok && v.why.empty());
    CHECK(v.scale_component_offset == 0 && v.scale_component_size == 4);

    CHECK(!check(nullptr).ok && check(nullptr).why == "kiln.types is not available");

    t_wt.size = 64;  // a transform of another size
    v = check(&T);
    CHECK(!v.ok && v.why.find("keen::WorldTransform") != std::string::npos);
    t_wt.size = 56;
    t_wt.fields[2].offset = 44;  // the scale moved
    v = check(&T);
    CHECK(!v.ok && v.why.find("scale") != std::string::npos);
    t_wt.fields[2].offset = 40;
    t_wt.fields[2].type = &t_quat;  // not three float32 (16 bytes)
    CHECK(!check(&T).ok);
    t_wt.fields[2].type = &t_f3;
    t_f3.fields[1].offset = 8;  // a float3 whose y is not at 4
    CHECK(!check(&T).ok);
    t_f3.fields[1].offset = 4;
    t_wt.fields[0].offset = 8;  // the position moved
    CHECK(!check(&T).ok);
    t_wt.fields[0].offset = 0;
    CHECK(check(&T).ok);

    t_sc.fields[0].type = &t_quat;  // uniformScale not a float32
    v = check(&T);
    CHECK(!v.ok && v.why.find("ScaleComponent") != std::string::npos);
    t_sc.fields[0].type = &t_f32;
    t_sc.fields[0].name = "scale";  // the field renamed
    CHECK(!check(&T).ok);
    t_sc.fields[0].name = "uniformScale";
    t_sc.fields[0].offset = 4;  // outside the component
    CHECK(!check(&T).ok);
    t_sc.fields[0].offset = 0;
    t_sc.qualified = "keen::ecs::ScaleComponent2";  // the type is gone
    CHECK(!check(&T).ok);
    t_sc.qualified = "keen::ecs::ScaleComponent";
    CHECK(check(&T).ok);
}
}  // namespace

int main() {
    request_factor();
    views();
    if (failures) {
        std::fprintf(stderr, "prop_scale_test: %d failure(s)\n", failures);
        return 1;
    }
    std::puts("prop_scale_test: ok");
    return 0;
}
