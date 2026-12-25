// SPDX-License-Identifier: MIT
// gate: exempt process plumbing (a mod's own cooked files: CreateFileW, ReadFile and GetFileInformationByHandle through Kiln's own imports; no game memory or game function)
// kiln.assets: the Windows half of blob_file.h. One handle per blob, kept open while the blob is registered:
//   CreateFileW(GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_DELETE, OPEN_EXISTING)
// Held, not opened per read: what the game was told about stays readable when the mod's folder is removed or replaced
// while the game runs (Linux keeps an open file; Windows lets it be renamed or deleted and keeps its bytes until the last
// handle closes), no open costs the read path, and no write sharing means Windows refuses to change the file meanwhile.
// On Linux (Wine, Proton) nothing refuses a write, so each read checks the size and the write time it opened with.
#include <windows.h>

#include "blob_file.h"

namespace ka {
namespace {

class WinBlobFile final : public BlobFile {
    HANDLE h_;
    BY_HANDLE_FILE_INFORMATION opened_;

public:
    WinBlobFile(HANDLE h, const BY_HANDLE_FILE_INFORMATION& info, std::string what) : BlobFile(std::move(what)), h_(h), opened_(info) {}
    ~WinBlobFile() override { CloseHandle(h_); }

    bool read(uint64_t off, uint8_t* dst, size_t n, std::string* why) const override {
        while (n) {  // positional on a synchronous handle: no file pointer is relied on
            OVERLAPPED at{};
            at.Offset = static_cast<DWORD>(off);
            at.OffsetHigh = static_cast<DWORD>(off >> 32);
            const DWORD want = n > (1u << 24) ? (1u << 24) : static_cast<DWORD>(n);
            DWORD got = 0;
            if (!ReadFile(h_, dst, want, &got, &at)) {
                const DWORD err = GetLastError();
                if (err != ERROR_HANDLE_EOF) return *why = "reading it failed (error " + std::to_string(err) + ")", false;
                got = 0;
            }
            if (!got) return *why = "it is shorter than when the mod loaded", false;
            off += got, dst += got, n -= got;
        }
        BY_HANDLE_FILE_INFORMATION now{};
        if (!GetFileInformationByHandle(h_, &now)) return *why = "it cannot be checked (error " + std::to_string(GetLastError()) + ")", false;
        if (now.nFileSizeLow != opened_.nFileSizeLow || now.nFileSizeHigh != opened_.nFileSizeHigh ||
            now.ftLastWriteTime.dwLowDateTime != opened_.ftLastWriteTime.dwLowDateTime ||
            now.ftLastWriteTime.dwHighDateTime != opened_.ftLastWriteTime.dwHighDateTime)
            return *why = "it was written again while the game runs", false;
        return true;
    }
};

}  // namespace

std::shared_ptr<const BlobFile> open_blob_file(const std::wstring& path, std::string name, std::string* why) {
    HANDLE h = CreateFileW(path.c_str(), GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_DELETE, nullptr, OPEN_EXISTING,
                           FILE_ATTRIBUTE_NORMAL, nullptr);
    if (h == INVALID_HANDLE_VALUE) {
        *why = "it cannot be opened (error " + std::to_string(GetLastError()) + ")";
        return nullptr;
    }
    BY_HANDLE_FILE_INFORMATION info{};
    if (!GetFileInformationByHandle(h, &info)) {
        *why = "it cannot be checked (error " + std::to_string(GetLastError()) + ")";
        CloseHandle(h);
        return nullptr;
    }
    try {
        return std::make_shared<WinBlobFile>(h, info, std::move(name));
    } catch (...) {
        CloseHandle(h);
        *why = "out of memory";
        return nullptr;
    }
}

}  // namespace ka
