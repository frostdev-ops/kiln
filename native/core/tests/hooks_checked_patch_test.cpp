#include "../src/services/hooks_patch_policy.h"
#include <cstdio>
#include "services/kiln_hooks.h"
int main() {
    using kiln::hooks::chain::checked_install_result;
    using kiln::hooks::chain::checked_patch_allowed;
    int pass = 0, fail = 0;
    auto check = [&](bool ok, const char* what) {
        std::printf("%s %s\n", ok ? "PASS" : "FAIL", what);
        ok ? ++pass : ++fail;
    };
    check(checked_patch_allowed(0, 0), "every thread checked, none in the bytes: the patch is written");
    check(!checked_patch_allowed(1, 0), "a thread that could not be checked refuses the patch");
    check(!checked_patch_allowed(0, 1), "a thread inside the bytes refuses the patch");
    // detour_typed_checked (since 0.2.0-dev.29): the same policy, its own refusal code for a later attempt
    check(checked_install_result(KILN_ERR_UNAVAILABLE, 1) == KILN_HOOKS_ERR_UNCHECKED,
          "typed: a refusal for unchecked threads is KILN_HOOKS_ERR_UNCHECKED");
    check(checked_install_result(KILN_ERR_UNAVAILABLE, 3) == KILN_HOOKS_ERR_UNCHECKED,
          "typed: ...for any number of them");
    check(checked_install_result(KILN_ERR_UNAVAILABLE, 0) == KILN_ERR_UNAVAILABLE,
          "typed: a refusal with every thread checked keeps its own code (target cap, a detour that cannot be prepared)");
    check(checked_install_result(KILN_HOOKS_ERR_SIG_MISMATCH, 0) == KILN_HOOKS_ERR_SIG_MISMATCH &&
              checked_install_result(KILN_HOOKS_ERR_SIG_UNKNOWN, 0) == KILN_HOOKS_ERR_SIG_UNKNOWN &&
              checked_install_result(KILN_ERR_INVALID_ARGUMENT, 0) == KILN_ERR_INVALID_ARGUMENT,
          "typed: the descriptor's refusals pass through unchanged");
    check(checked_install_result(KILN_OK, 0) == KILN_OK, "typed: an installation stays KILN_OK");
    // A refusal for a thread is tried again within a few milliseconds (a thread that is just ending, 33.32 on Windows)
    using kiln::hooks::chain::checked_install;
    using kiln::hooks::chain::checked_retry_waits;
    struct Run { bool ok; uint32_t attempts, waited, calls; };
    auto run = [](uint32_t refused, uint32_t threads, uint32_t waits = 5) {  // the first `refused` attempts fail, for `threads` threads
        Run r{false, 0, 0, 0};
        r.ok = checked_install(waits, [&] { return ++r.calls > refused; }, [&] { return threads; },
                               [&](uint32_t ms) { r.waited += ms; }, r.attempts);
        return r;
    };
    Run r = run(0, 0);
    check(r.ok && r.calls == 1 && r.attempts == 1 && r.waited == 0, "written at once: one attempt, no wait");
    r = run(1, 1);
    check(r.ok && r.calls == 2 && r.attempts == 2 && r.waited == 1, "one thread just ending: written at the second attempt, 1 ms later");
    r = run(5, 2);
    check(r.ok && r.calls == 6 && r.attempts == 6 && r.waited == 31, "...and at the last one");
    r = run(1000, 1);
    check(!r.ok && r.calls == 6 && r.attempts == 6 && r.waited == 31, "a thread that stays: refused after 6 attempts and 31 ms");
    r = run(1000, 0);
    check(!r.ok && r.calls == 1 && r.waited == 0, "a refusal that is not about threads is not tried again");
    r = run(1000, 1, checked_retry_waits(/*no_world=*/true, false));
    check(!r.ok && r.attempts == 9 && r.waited == 255, "no world runs: 9 attempts and 255 ms");
    r = run(1000, 1, checked_retry_waits(true, /*in_vain=*/true));
    check(!r.ok && r.calls == 1 && r.waited == 0, "after an installation that waited in vain: one attempt, no wait");
    check(checked_retry_waits(false, false) == 5 && checked_retry_waits(false, true) == 0, "...and five waits while a world runs");
    std::printf("checked_patch_test: %d PASS, %d FAIL\n", pass, fail);
    return fail ? 1 : 0;
}
