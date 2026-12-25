// SPDX-License-Identifier: MIT
// Host execution of the creative hooks. C++ exceptions stand in for SEH; the Windows build checks the SEH path.
#pragma once
#include <cstdint>
#define __fastcall
#define __try try
#define __except(...) catch (...)
#define EXCEPTION_EXECUTE_HANDLER 1
using HMODULE = void*;
// A test may say which named module exports what (creative_hook_test: kiln-items.dll's bridge); null: no module is loaded.
inline void* (*test_module_export)(const wchar_t* module, const char* name) = nullptr;
inline HMODULE GetModuleHandleW(const wchar_t* module) {
    return module && test_module_export ? const_cast<wchar_t*>(module) : nullptr;
}
inline void* GetProcAddress(HMODULE module, const char* name) {
    return module && test_module_export ? test_module_export(static_cast<const wchar_t*>(module), name) : nullptr;
}
// kiln.items' pide.cpp (built here by pide_test) seeds its per-thread roll from these
inline uint32_t GetCurrentThreadId() { return 1; }
inline uint64_t fake_tick_count = 0;  // a test that needs time to pass sets it
inline uint64_t GetTickCount64() { return fake_tick_count; }
inline thread_local uintptr_t test_return_address = 0;
#define _ReturnAddress() reinterpret_cast<void*>(test_return_address)
