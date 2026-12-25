// SPDX-License-Identifier: MIT
// The crash guard on Windows, with the core's own code (src/start_guard.cpp, src/common.cpp) and only the log stood in: a
// process that dies while a mod is starting, then other processes that skip the mod, see its file change, and try again.
// core/tests/test-start-guard-wine.sh runs it under Wine (no game). The state and the stand-in mod file lie beside the exe.
//   start-guard-check.exe crash | after | changed | again
#include <cstdarg>
#include <cstdio>
#include <cstring>
#include <fstream>
#include <string>

#include "common.h"
#include "log.h"
#include "services/kiln_start_guard.h"
#include "start_guard.h"

namespace kiln::log {
void writef(int, const char*, const char* fmt, ...) {
    va_list ap;
    va_start(ap, fmt);
    std::vprintf(fmt, ap);
    va_end(ap);
    std::printf("\n");
}
}  // namespace kiln::log

int main(int argc, char** argv) {
    if (argc < 2) return 2;
    const std::string mode = argv[1];
    kiln::init_paths();
    const std::filesystem::path file = kiln::paths().game / L"crasher.dll";
    if (mode == "crash") std::ofstream(file, std::ios::binary) << "one";
    if (mode == "changed") std::ofstream(file, std::ios::binary) << "the second version";

    kiln::start_guard::init(false);
    kiln::start_guard::Subject mod;
    mod.kind = "native";
    mod.id = "crasher";
    mod.name = "Crasher";
    mod.files = {file};

    const kiln::start_guard::Start start(mod);
    if (mode == "crash") {
        std::printf("RESULT started %d\n", start.skip() ? 0 : 1);
        std::fflush(stdout);
        TerminateProcess(GetCurrentProcess(), 3);  // the start never returns
    }
    std::printf("RESULT skipped %d listed %u\n", start.skip() ? 1 : 0,
                static_cast<unsigned>(kiln::start_guard::skipped().size()));
    if (mode == "again") {
        // Try again, through the service a mod or the Mods page uses
        const auto* api = static_cast<const KilnStartGuardApi*>(kiln::start_guard::table());
        const bool cleared = api->clear(kiln::kstr("native"), kiln::kstr("crasher")) == KILN_OK;
        const kiln::start_guard::Start retry(mod);
        std::printf("RESULT cleared %d retried %d listed %u\n", cleared ? 1 : 0, retry.skip() ? 0 : 1,
                    static_cast<unsigned>(kiln::start_guard::skipped().size()));
    }
    return 0;
}
