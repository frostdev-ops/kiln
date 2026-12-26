// SPDX-License-Identifier: MIT
// Host-test stand-in for the generated game_functions/ui.g.h: the one hook activity.cpp takes, counted.
#pragma once
#include "kiln_api.h"

namespace kiln::gate::functions::ui::commandLoop {

struct BeforeEvent {
    void* application;
};

struct Subscription {
    bool in = false;
    explicit operator bool() const { return in; }
    int detach() { return 0; }
};

inline int hooks = 0;
inline void (*callback)(const BeforeEvent&) = nullptr;

inline Subscription before(KilnOwner, void (*fn)(const BeforeEvent&), int) {
    ++hooks;
    callback = fn;
    return {true};
}

}  // namespace kiln::gate::functions::ui::commandLoop
