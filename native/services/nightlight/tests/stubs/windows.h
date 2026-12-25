// SPDX-License-Identifier: MIT
// Host builds of the whole kiln.nightlight service (test_service.cpp): it takes nothing else from <windows.h> than this. The
// SEH keywords and __declspec are mapped on the command line (run.sh), and the test owns the clock.
#pragma once
#include <cstdint>
#define EXCEPTION_EXECUTE_HANDLER 1
uint64_t GetTickCount64();
