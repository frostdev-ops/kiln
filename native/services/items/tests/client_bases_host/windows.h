// SPDX-License-Identifier: MIT
// Host-only stand-in for what client_bases.cpp takes from <windows.h> (client_bases_test.cpp): no SEH on Linux.
#pragma once
#define EXCEPTION_EXECUTE_HANDLER 1
#define __try try
#define __except(x) catch (...)
