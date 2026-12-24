// SPDX-License-Identifier: MIT
// The outline service's stage (outline.cpp) against a stand-in game. It needs a program's RenderScene, and
// dynamic_render_model has no slice where no body has one of its five components: move_model and pose_model_2 give it
// then (docs/re/models.md section 10). One scenario per process (argv[1]).
#undef NDEBUG
#include <windows.h>  // stubs/windows.h

#include <cassert>
#include <cstdarg>
#include <cstdio>
#include <cstring>
#include <string_view>
#include <vector>

#include "../outline.cpp"

namespace {

constexpr KilnEntity kCreature = 7;
constexpr uint32_t kModel = 0x0100000Au, kRendererAt = 8, kGroupAt = 0x10;
constexpr const char* kPrograms[] = {"dynamic_render_model", "move_model", "pose_model_2"};

uint64_t g_renderer_object[4];
uint8_t g_scene[64], g_instance[64];
bool g_runs[3] = {false, false, false};  // which programs have a slice
struct Wrap {
    KilnHandle handle;
    int32_t program;
    KilnWrapStageFn fn;
    void* user;
};
std::vector<Wrap>& g_wraps = *new std::vector<Wrap>;
KilnHandle g_next = 1;
KilnTickFn g_pre_fn = nullptr;
uint64_t g_step_no = 0;
bool g_stopped = false;  // kiln.world has stopped the drawing program's stage

KilnWorldApi g_fake_world{};
KilnGateFunctionsApi g_gate{};
KilnApi g_core{};

const void* service(KilnStr key, uint32_t) {
    const std::string_view name(key.ptr, key.len);
    if (name == KILN_WORLD_SERVICE) return &g_fake_world;
    if (name == KILN_GATE_FUNCTIONS_SERVICE) return &g_gate;
    return nullptr;
}

void fakes() {
    auto& w = g_fake_world;
    w.header = {sizeof w, KILN_WORLD_VERSION};
    w.capabilities = []() -> uint32_t { return KILN_WORLD_CAP_ECS_READ; };
    w.component_hash = [](KilnStr name) -> uint32_t { return static_cast<uint32_t>(name.len); };
    w.game_world_session = [](uint32_t) { return uint64_t{5}; };
    w.entity_open = [](KilnOwner, uint64_t, uint32_t, uint64_t, KilnEntity e, KilnObjectRef* ref) -> KilnResult {
        ref->entity = e;
        return KILN_OK;
    };
    w.entity_validate = [](KilnOwner, const KilnObjectRef*, KilnObjectInfo*) -> KilnResult { return KILN_OK; };
    w.ecs_snapshot = [](KilnOwner, const KilnObjectRef*, uint32_t, void* out, uint32_t cap, uint32_t* need) -> KilnResult {
        assert(cap >= 4);
        std::memcpy(out, &kModel, 4);
        *need = 4;
        return KILN_OK;
    };
    w.game_program_find = [](uint32_t, KilnStr name) -> int32_t {
        for (int32_t i = 0; i < 3; ++i)
            if (std::string_view(name.ptr, name.len) == kPrograms[i]) return i;
        return -1;
    };
    w.game_program_list = [](uint32_t, int32_t, int32_t list, KilnStr* names, uint32_t) -> int32_t {
        const char* name = list == KILN_GAME_LIST_SYS_WRITE ? "RenderScene" : "ModelComponent";
        names[0] = KilnStr{name, std::strlen(name)};
        return 1;
    };
    w.game_program_wrap = [](KilnOwner, uint32_t, int32_t program, int32_t, int32_t, KilnWrapStageFn fn, void* user,
                             KilnHandle* out) -> KilnResult {
        g_wraps.push_back({g_next, program, fn, user});
        *out = g_next++;
        return KILN_OK;
    };
    w.game_program_unwrap = [](KilnHandle h) -> KilnResult {
        return std::erase_if(g_wraps, [&](const Wrap& x) { return x.handle == h; }) ? KILN_OK : KILN_ERR_NOT_FOUND;
    };
    w.game_wrap_info = [](KilnHandle h, KilnGameWrapInfo* out) -> KilnResult {
        out->state = KILN_WRAP_ACTIVE;
        out->disabled = KILN_WRAP_OK;
        for (const Wrap& x : g_wraps)
            if (x.handle == h && x.program == 0 && g_stopped) out->disabled = KILN_WRAP_BUDGET;
        return KILN_OK;
    };
    w.game_slice_iterate = [](KilnGameSlice*, KilnSliceEntityFn each, void* user) -> KilnResult {
        uint64_t iter = 0;
        each(&iter, 0, kCreature, user);
        return KILN_OK;
    };
    w.game_slice_slot = [](KilnGameSlice*, const uint64_t*, int32_t list, int32_t, uint32_t* size, uint8_t*) -> void* {
        assert(list == KILN_GAME_LIST_SYS_WRITE);
        *size = sizeof g_scene;
        return g_scene;
    };

    g_gate.header = {sizeof g_gate, KILN_GATE_FUNCTIONS_VERSION};
    g_gate.state = [](uint32_t) -> uint32_t { return KILN_GF_STATE_RESOLVED; };
    g_gate.tap_state = [](uint32_t, uint32_t) -> uint32_t { return KILN_GF_STATE_RESOLVED; };
    g_gate.subscribe_tap = [](KilnOwner, const KilnGameFuncTapDesc*, KilnGameTapFn, void*, KilnHandle* out) -> KilnResult {
        *out = g_next++;
        return KILN_OK;
    };
    g_gate.unsubscribe = [](KilnHandle) -> KilnResult { return KILN_OK; };
    g_gate.call = [](KilnOwner, uint32_t id, KilnCallFrame* frame) -> KilnResult {
        namespace gf = kiln::gate::functions::render;
        assert(frame->gpr[0] == reinterpret_cast<uintptr_t>(g_renderer_object));
        if (id == gf::outlineInstance::kStableId) {
            assert(static_cast<uint32_t>(frame->gpr[1]) == kModel);
            frame->rax = reinterpret_cast<uintptr_t>(g_instance);
        } else {
            assert(id == gf::outlineSetGroups::kStableId);
            const auto* models = reinterpret_cast<const Span*>(static_cast<uintptr_t>(frame->gpr[1]));
            const auto* groups = reinterpret_cast<const Span*>(static_cast<uintptr_t>(frame->gpr[2]));
            assert(models->count == 1 && *static_cast<const uint32_t*>(models->data) == kModel);
            g_instance[kGroupAt] = *static_cast<const uint8_t*>(groups->data);
        }
        return KILN_OK;
    };

    g_core.abi_version = KILN_ABI_VERSION;
    g_core.size = sizeof g_core;
    g_core.service = &service;
    g_core.side = [] { return static_cast<uint32_t>(KILN_SIDE_CLIENT); };
    g_core.log = [](KilnOwner, int32_t, KilnStr) {};
    g_core.feature = [](KilnStr name) { return std::string_view(name.ptr, name.len) == "ui.world_outline"; };
    g_core.constant = [](KilnStr name, int64_t* out) -> KilnResult {
        const std::string_view n(name.ptr, name.len);
        if (n == "outline/scene.renderer") *out = kRendererAt;
        else if (n == "outline/inst.group") *out = kGroupAt;
        else return KILN_ERR_NOT_FOUND;
        return KILN_OK;
    };
    g_core.path = [](int32_t, char*, size_t, size_t*) -> KilnResult { return KILN_ERR_UNAVAILABLE; };
    g_core.post_world = [](KilnOwner, uint32_t, KilnTaskFn, void*) -> KilnResult { return KILN_OK; };
    g_core.subscribe_world_tick = [](KilnOwner, uint32_t, int32_t, KilnTickFn fn, void*, KilnHandle*) -> KilnResult {
        g_pre_fn = fn;
        return KILN_OK;
    };
    kui::g_api = &g_core;
    kiln::gate::functions::bind_from(&g_core);
    const uintptr_t renderer = reinterpret_cast<uintptr_t>(g_renderer_object);
    std::memcpy(g_scene + kRendererAt, &renderer, sizeof renderer);
}

void step(int times = 1) {
    while (times--) {
        KilnTickInfo tick{};
        tick.size = sizeof tick;
        tick.step = ++g_step_no;
        g_pre_fn(&tick, nullptr);
        for (int32_t p = 0; p < 3; ++p) {
            if (!g_runs[p]) continue;
            const uint32_t id[4] = {static_cast<uint32_t>(kCreature), 0, 0, 0};
            KilnGameSlice s{};
            s.size = sizeof s;
            s.world_kind = KILN_WORLD_CLIENT;
            s.count = 1;
            s.thread_is_world = 1;
            s.entity_ids = id;
            s.entity_stride = 16;
            s.program_index = p;
            s.step = g_step_no;
            for (const Wrap& w : std::vector<Wrap>(g_wraps))
                if (w.program == p) w.fn(&s, w.user);
        }
    }
}

}  // namespace

namespace kui {
const KilnApi* g_api = nullptr;
KilnOwner g_owner = 9;
KilnHandle next_handle() { return g_next++; }
void logf(int, const char* fmt, ...) {
    va_list ap;
    va_start(ap, fmt);
    std::vfprintf(stderr, fmt, ap);
    va_end(ap);
    std::fputc('\n', stderr);
}
}  // namespace kui

int main(int argc, char** argv) {
    const std::string_view what = argc > 1 ? argv[1] : "";
    fakes();
    assert(kui::outline_init());
    if (what == "drawn") g_runs[0] = g_runs[1] = g_runs[2] = true;
    else if (what == "moved_only") g_runs[1] = true;
    else if (what == "posed_only") g_runs[2] = true;
    else if (what == "stopped") g_runs[0] = g_runs[1] = true;
    else return 2;
    KilnRenderOutline o{};
    o.size = sizeof o;
    o.rgba = 0xFF0000FFu;
    KilnHandle h = 0;
    assert(kui::outline_add(100, kCreature, &o, &h) == KILN_OK);
    step(8);  // the palette hooks go in one a step, then the stage
    assert(g_instance[kGroupAt] != 0);
    if (what == "stopped") {
        g_stopped = true;
        step(40);
        for (const Wrap& w : g_wraps) assert(w.program == 0);  // off: nothing of it is left in the other two programs
        std::printf("outline stage, %s: passed\n", argv[1]);
        return 0;
    }
    assert(kui::outline_remove(h) == KILN_OK);
    step(3);
    assert(g_instance[kGroupAt] == 0);  // given back
    assert(g_wraps.empty());            // and nothing stays in the game's programs
    std::printf("outline stage, %s: passed\n", argv[1]);
    return 0;
}
