// SPDX-License-Identifier: MIT
// The crash guard on Windows, with the core's own code (src/start_guard.cpp, src/common.cpp) and only the log stood in: a
// process that crashes or is ended while a mod is starting, then other processes that skip the mod or start it once more,
// see its file change, and try again.
// core/tests/test-start-guard-wine.sh runs it under Wine (no game). The state and the stand-in mod file lie beside the exe.
//   start-guard-check.exe crash | thread | managed | kill | after | changed | again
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
    const bool dies = mode == "crash" || mode == "thread" || mode == "managed" || mode == "kill";
    if (dies) std::ofstream(file, std::ios::binary) << "one";
    if (mode == "changed") std::ofstream(file, std::ios::binary) << "the second version";

    SetErrorMode(SEM_FAILCRITICALERRORS | SEM_NOGPFAULTERRORBOX);  // no window for the crash
    kiln::start_guard::init(false, {});
    kiln::start_guard::Subject mod;
    mod.kind = "native";
    mod.id = "crasher";
    mod.name = "Crasher";
    mod.files = {file};

    const kiln::start_guard::Start start(mod);
    if (dies) {  // the start never returns
        std::printf("RESULT started %d\n", start.skip() ? 0 : 1);
        std::fflush(stdout);
        if (mode == "crash") RaiseException(0xC0000005u, EXCEPTION_NONCONTINUABLE, 0, nullptr);
        if (mode == "thread") {  // on a thread the mod made, while its start waits for it
            HANDLE t = CreateThread(nullptr, 0, [](void*) -> DWORD {
                RaiseException(0xC0000005u, EXCEPTION_NONCONTINUABLE, 0, nullptr);
                return 0;
            }, nullptr, 0, nullptr);
            WaitForSingleObject(t, INFINITE);
        }
        if (mode == "managed")  // what the .NET host says of an unhandled exception before the runtime ends the process
            static_cast<const KilnStartGuardApi*>(kiln::start_guard::table())->crashing(0xE0434352u);
        TerminateProcess(GetCurrentProcess(), 3);
    }
    std::printf("RESULT skipped %d listed %u: %s\n", start.skip() ? 1 : 0,
                static_cast<unsigned>(kiln::start_guard::skipped().size()), start.skip() ? start.reason() : "");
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
