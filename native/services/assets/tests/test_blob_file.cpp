// SPDX-License-Identifier: MIT
// kiln.assets' cooked-file reader (blob_file_win.cpp) on the real Windows file API: what others may do to a file it holds
// (read, rename, delete; never write), reads from several threads at once, and, with "outside", a file changed from outside
// Windows while held (test-blob-file-wine.sh does that from the Linux side; Windows itself refuses such a write).
// Usage: test_blob_file <empty directory> [outside]
#include <windows.h>

#include <atomic>
#include <cstdio>
#include <string>
#include <thread>
#include <vector>

#include "../blob_file.h"

static int failures = 0;
static void check(bool ok, const std::string& what) {
    std::printf("%s %s\n", ok ? "PASS" : "FAIL", what.c_str());
    std::fflush(stdout);
    if (!ok) ++failures;
}

static std::vector<uint8_t> pattern(size_t n, uint8_t seed) {
    std::vector<uint8_t> v(n);
    for (size_t i = 0; i < n; ++i) v[i] = static_cast<uint8_t>(seed + i * 13 + (i >> 9));
    return v;
}
static bool write_file(const std::wstring& path, const std::vector<uint8_t>& data) {
    HANDLE h = CreateFileW(path.c_str(), GENERIC_WRITE, 0, nullptr, CREATE_ALWAYS, FILE_ATTRIBUTE_NORMAL, nullptr);
    if (h == INVALID_HANDLE_VALUE) return false;
    DWORD done = 0;
    const bool ok = WriteFile(h, data.data(), static_cast<DWORD>(data.size()), &done, nullptr) && done == data.size();
    CloseHandle(h);
    return ok;
}
static bool reads(const ka::BlobFile& f, const std::vector<uint8_t>& want, size_t from, size_t n) {
    std::vector<uint8_t> got(n);
    std::string why;
    return f.read(from, got.data(), n, &why) && std::memcmp(got.data(), want.data() + from, n) == 0;
}
static void touch(const std::wstring& path) {
    HANDLE h = CreateFileW(path.c_str(), GENERIC_WRITE, 0, nullptr, CREATE_ALWAYS, FILE_ATTRIBUTE_NORMAL, nullptr);
    if (h != INVALID_HANDLE_VALUE) CloseHandle(h);
}

int wmain(int argc, wchar_t** argv) {
    if (argc < 2) return 2;
    const std::wstring dir = argv[1];
    const auto at = [&](const wchar_t* name) { return dir + L"\\" + name; };
    const std::vector<uint8_t> data = pattern(3 * 1024 * 1024 + 123, 5);
    std::string why;

    check(write_file(at(L"a.bin"), data), "setup: a file");
    auto a = ka::open_blob_file(at(L"a.bin"), "mod: a", &why);
    check(a && reads(*a, data, 0, data.size()) && reads(*a, data, 4096, 1000) && reads(*a, data, data.size() - 7, 7),
          "open: the file's bytes, whole and in parts " + why);
    check(a && ka::holds(*a, data.data(), data.size(), &why) && !ka::holds(*a, pattern(data.size(), 6).data(), data.size(), &why),
          "holds: the same bytes yes, other bytes no");
    check(a && !ka::holds(*a, pattern(data.size() + 1, 5).data(), data.size() + 1, &why), "holds: a file shorter than the bytes no");
    {
        std::atomic<int> wrong{0};
        std::vector<std::thread> threads;
        for (int t = 0; t < 8; ++t)
            threads.emplace_back([&, t] {
                for (int i = 0; i < 100; ++i)
                    if (!reads(*a, data, static_cast<size_t>(t * 100003 + i * 7001) % (data.size() - 5000), 5000)) ++wrong;
            });
        for (auto& t : threads) t.join();
        check(wrong == 0, "parallel: 8 threads reading one handle each get their own bytes");
    }
    {
        HANDLE w = CreateFileW(at(L"a.bin").c_str(), GENERIC_WRITE, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, nullptr,
                               OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, nullptr);
        const DWORD err = GetLastError();
        check(w == INVALID_HANDLE_VALUE && err == ERROR_SHARING_VIOLATION, "share: nothing can open a held file for writing");
        if (w != INVALID_HANDLE_VALUE) CloseHandle(w);
    }
    check(MoveFileW(at(L"a.bin").c_str(), at(L"a-moved.bin").c_str()) && a && reads(*a, data, 10, 100000),
          "share: a held file can be renamed, and still reads");
    check(DeleteFileW(at(L"a-moved.bin").c_str()) && a && reads(*a, data, 0, data.size()),
          "share: a held file can be deleted (a mod removed while the game runs), and still reads");
    a.reset();
    check(GetFileAttributesW(at(L"a-moved.bin").c_str()) == INVALID_FILE_ATTRIBUTES, "share: once closed, the deleted file is gone");

    check(write_file(at(L"busy.bin"), data), "setup: a file open for writing");
    {
        HANDLE w = CreateFileW(at(L"busy.bin").c_str(), GENERIC_WRITE, FILE_SHARE_READ, nullptr, OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, nullptr);
        auto busy = ka::open_blob_file(at(L"busy.bin"), "mod: busy", &why);
        check(!busy && why.find("cannot be opened") != std::string::npos, "open: a file something is writing is not taken (" + why + ")");
        CloseHandle(w);
    }
    check(!ka::open_blob_file(at(L"missing.bin"), "mod: missing", &why), "open: a file that is not there is not taken");

    // Changed from outside Windows while held, as a Linux program can under Wine: the script does it between the markers.
    if (argc < 3) {
        std::printf("SKIP outside: nothing changes the files here (test-blob-file-wine.sh)\n");
        std::printf("%d failure(s)\n", failures);
        return failures ? 1 : 0;
    }
    const std::vector<uint8_t> small = pattern(100000, 9);
    check(write_file(at(L"cut.bin"), small) && write_file(at(L"rewritten.bin"), small), "setup: two files to change from outside");
    auto cut = ka::open_blob_file(at(L"cut.bin"), "mod: cut", &why);
    auto rewritten = ka::open_blob_file(at(L"rewritten.bin"), "mod: rewritten", &why);
    check(cut && rewritten && reads(*cut, small, 0, small.size()) && reads(*rewritten, small, 0, small.size()), "open: both read");
    touch(at(L"opened.flag"));
    for (int i = 0; i < 600 && GetFileAttributesW(at(L"changed.flag").c_str()) == INVALID_FILE_ATTRIBUTES; ++i) Sleep(100);
    {
        std::vector<uint8_t> got(small.size());
        const bool failed = cut && !cut->read(0, got.data(), got.size(), &why);
        check(failed && why.find("shorter") != std::string::npos, "outside: a file cut short is refused (" + why + ")");
    }
    {
        std::vector<uint8_t> got(small.size());
        const bool failed = rewritten && !rewritten->read(0, got.data(), got.size(), &why);
        check(failed && why.find("written again") != std::string::npos, "outside: a file written again is refused (" + why + ")");
    }
    std::printf("%d failure(s)\n", failures);
    return failures ? 1 : 0;
}
