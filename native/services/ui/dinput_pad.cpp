// SPDX-License-Identifier: MIT
// gate: binder localRender (kiln.ui's own reading of the game client's controller input, as input.cpp's: one mid hook that
// reads and changes the state a DirectInput device just gave the game; nothing of it reaches another player)
// gate: raw-function one checked kiln.hooks mid link at the code anchor dinput/PadStateRead, inside a function and after a DirectInput call: it takes the addresses of the game's reader and state buffer from registers, stands before mods' links there and is tried again while another link cannot be checked
// kiln.ui: the game's DirectInput reads of a wired DualSense (dinput_pad.h, issue 401). One place in the game reads each
// DirectInput pad once a frame, after it polled XInput, on the same thread (sigdb feature ui.pad_input.dinput). Kiln's
// hook there runs right after IDirectInputDevice8::GetDeviceState, before the game looks at the result: Kiln takes the
// state as one more controller and changes what the game may see of it. On a build where the place is not found nothing is
// hooked, and only this source is missing.
// The DualShock 4, the DualSense Edge and Bluetooth are left as they are.
#define DIRECTINPUT_VERSION 0x0800
#include <windows.h>
#include <dinput.h>

#include <atomic>
#include <cstring>
#include <string>
#include <utility>

#include "dinput_pad.h"
#include "dualsense.h"
#include "kiln_hook.hpp"
#include "services/kiln_caps.h"
#include "ui.h"

namespace kui {
namespace {

namespace di = kiln::ui::dinput;
static_assert(offsetof(DIJOYSTATE2, rgdwPOV) == offsetof(di::State, pov) &&
              offsetof(DIJOYSTATE2, rgbButtons) == offsetof(di::State, buttons) && sizeof(DIJOYSTATE2) >= sizeof(di::State));

// Before the hooks of mods at the same place (their priority is 0 unless they say otherwise): Kiln reads the pad as it
// is, and a mod what the game reads, as with XInput.
constexpr int32_t kPriority = 1000;
constexpr DWORD kDualSense = MAKELONG(ds::kSony, ds::kDualSense);  // DIPROP_VIDPID

struct Slots {
    int reader;
    int* said;  // the controller kiln.log named last
    bool has(int slot, uint32_t turn) { return input_reader_has(reader, slot, turn); }
    uint32_t take(int slot) {
        const uint32_t turn = input_reader_take(reader, slot);
        if (turn && std::exchange(*said, slot) != slot)
            logf(KILN_LOG_INFO, "ui: gamepad: the game's DualSense is controller %d", slot);
        return turn;
    }
    void lost(int slot, uint32_t turn) { input_reader_lost(reader, slot, turn); }
    di::Fed poll(int slot, uint32_t turn, const kiln::ui::PadState& pad, uint32_t packet) {
        return input_reader_poll(reader, slot, turn, pad, packet);
    }
    bool captured() { return input_captured(); }
    void filter(di::State* state) {
        if (const auto e = share_effective(); e.pad) di::filter(e, state);
    }
};

// One of the game's DirectInput pads. The game's input thread only.
struct Pad {
    uintptr_t reader = 0;
    void* device = nullptr;  // what `dualsense` and `path` were asked of
    bool dualsense = false;
    std::string path;  // its device interface, lower case, as dualsense.cpp lists them
    di::Seat seat;
    int said = -1;
};
Pad g_pads[4];
int64_t g_device_at = 0, g_state_at = 0;  // where the game keeps them (sigdb): from its reader, from rbp
std::atomic<bool> g_done{false};
constexpr const char* kFeature = "ui.pad_input.dinput";

void identify(Pad& pad, IDirectInputDevice8W* device) {
    pad.device = device;
    pad.path.clear();
    DIPROPDWORD id{};
    id.diph = {sizeof id, sizeof id.diph, 0, DIPH_DEVICE};
    pad.dualsense = SUCCEEDED(device->GetProperty(DIPROP_VIDPID, &id.diph)) && id.dwData == kDualSense;
    if (!pad.dualsense) return;
    DIPROPGUIDANDPATH at{};
    at.diph = {sizeof at, sizeof at.diph, 0, DIPH_DEVICE};
    if (const HRESULT r = device->GetProperty(DIPROP_GUIDANDPATH, &at.diph); FAILED(r)) {
        logf(KILN_LOG_WARN, "ui: gamepad: the game's DualSense does not say which device it is (0x%08lx): Kiln may not see it",
             static_cast<unsigned long>(r));
        return;
    }
    for (const wchar_t* c = at.wszPath; *c && c < at.wszPath + MAX_PATH; ++c)
        pad.path += static_cast<char>(*c >= L'A' && *c <= L'Z' ? *c + 32 : *c < 128 ? *c : L'?');
}

Pad* pad_of(uintptr_t reader) {
    for (Pad& p : g_pads)
        if (p.reader == reader || !p.reader) {
            p.reader = reader;
            return &p;
        }
    return nullptr;
}

// The results after which the game takes the pad for disconnected; after any other error it keeps it as it was.
bool lost(HRESULT r) {
    return r == DIERR_INPUTLOST || r == DIERR_NOTACQUIRED || r == DIERR_NOTINITIALIZED || r == DIERR_INVALIDPARAM;
}

void KILN_CALL on_read(KilnRegisters* regs, void*) {
    dinput_pad_read(regs->rbx, *reinterpret_cast<void**>(regs->rbx + g_device_at), static_cast<long>(regs->rax),
                    reinterpret_cast<void*>(regs->rbp + g_state_at));
}

KilnStr str(const char* s) { return {s, std::strlen(s)}; }

// Why the hook is not there; empty: it is. `again`: another try can succeed.
std::string install(bool* again) {
    if (!g_api->feature(str(kFeature))) return "this game build lacks feature ui.pad_input.dinput";
    uintptr_t site = 0;
    int64_t state = 0;
    if (g_api->symbol(str("dinput/PadStateRead"), &site) != KILN_OK || !site ||
        g_api->constant(str("dinput/reader.device"), &g_device_at) != KILN_OK ||
        g_api->constant(str("dinput/read.state"), &state) != KILN_OK)
        return "ui.pad_input.dinput's names did not resolve";
    g_state_at = static_cast<int8_t>(state);  // sigdb gives the byte as it is; the game's is below rbp
    const KilnHooksApi* hooks = kiln::hooks_v2(g_api);
    if (!hooks || hooks->header.size < offsetof(KilnHooksApi, mid2_checked) + sizeof(void*) || !hooks->mid2_checked)
        return "kiln.hooks has no checked mid installation";
    KilnHookOrder order{};
    order.size = sizeof order;
    order.priority = kPriority;
    order.label = str("kiln.ui/DirectInput pads");
    KilnHandle handle = 0;
    uint32_t unchecked = 0;
    const KilnResult r = hooks->mid2_checked(g_owner, site, &order, &on_read, nullptr, &handle, &unchecked);
    *again = r == KILN_HOOKS_ERR_UNCHECKED;
    return r == KILN_OK ? "" : "the hook failed (" + std::to_string(r) + ")";
}

// The game's build has the place, but the hook is not there: the feature's capability row says so.
void report_failed(const std::string& why) {
    if (!g_api->service || !g_api->feature(str(kFeature))) return;
    const auto* caps = static_cast<const KilnCapsApi*>(g_api->service(str(KILN_CAPS_SERVICE), 1));
    if (!caps || caps->header.size < offsetof(KilnCapsApi, report) + sizeof(void*) || !caps->report) return;
    caps->report(g_owner, str(kFeature), KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_FAULTED, str(why.c_str()));
}

}  // namespace

// Called again with every new swapchain and screen of the game's until it is decided.
void dinput_pad_install() {
    static std::atomic_flag busy;
    static bool said_later = false;  // under `busy`
    if (!g_api || g_done.load(std::memory_order_acquire) || busy.test_and_set()) return;
    bool again = false;
    const std::string why = install(&again);
    if (why.empty()) {
        input_reader_hooked();
        logf(KILN_LOG_INFO, "ui: gamepad: Kiln sees a wired DualSense as the game reads it");
    } else if (!again) {
        logf(KILN_LOG_WARN, "ui: gamepad: a DualSense does not reach Kiln's screens and mods: %s", why.c_str());
        report_failed(why);
    } else if (!std::exchange(said_later, true)) {
        logf(KILN_LOG_INFO, "ui: gamepad: a DualSense does not reach Kiln's screens and mods yet: %s", why.c_str());
    }
    g_done.store(!again, std::memory_order_release);
    busy.clear();
}

void dinput_pad_read(uintptr_t reader, void* device, long result, void* state) {
    Pad* pad = pad_of(reader);
    if (!pad || !device || !state) return;
    Slots slots{static_cast<int>(pad - g_pads), &pad->said};
    if (result != DI_OK) {
        if (!lost(result)) return;
        pad->seat.lost(slots);
        pad->device = nullptr;  // asked again when it is back: another pad can come at the same address
        return;
    }
    if (pad->device != device) {
        pad->seat.lost(slots);
        identify(*pad, static_cast<IDirectInputDevice8W*>(device));
    }
    if (!pad->dualsense) return;
    const int place = dualsense_place(pad->path, pad->seat.slot(), input_reader_slots(slots.reader));
    if (place == ds::Manager::kNotServed) return pad->seat.lost(slots);
    pad->seat.read(slots, place, static_cast<di::State*>(state));
}

}  // namespace kui
