// SPDX-License-Identifier: MIT
// Host-test stand-in for ui.h: only what activity.cpp uses of the rest of kiln.ui (activity_test.cpp defines them).
#pragma once
#include <atomic>

#include "kiln_api.h"
#include "services/kiln_ui.h"
#include "services/kiln_ui_activity.h"

namespace kui {

extern const KilnApi* g_api;
extern KilnOwner g_owner;
extern std::atomic<bool> g_menu_open, g_text_input;
extern bool g_capturing;
inline bool capturing() { return g_capturing; }
void logf(int level, const char* fmt, ...);
KilnResult game_screen(KilnUiScreen* out);
const KilnUiActivityApi* activity_table();

}  // namespace kui
