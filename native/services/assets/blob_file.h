// SPDX-License-Identifier: MIT
// kiln.assets: a cooked file a blob is read from, in place of a copy kept in memory: a package mod's unpacked files, which
// nothing writes while the game runs. blob_file_win.cpp makes the Windows one; host tests make their own.
#pragma once
#include <algorithm>
#include <cstddef>
#include <cstdint>
#include <cstring>
#include <memory>
#include <string>
#include <vector>

namespace ka {

// Open for as long as a registration or a running read names it (std::shared_ptr).
struct BlobFile {
    explicit BlobFile(std::string what) : name(std::move(what)) {}
    virtual ~BlobFile() = default;
    // Exactly `n` bytes at `off` into `dst`, or false and *why: never bytes written after the file was opened, never a part
    // as if it were the whole. Any thread, beside other reads.
    virtual bool read(uint64_t off, uint8_t* dst, size_t n, std::string* why) const = 0;
    const std::string name;  // for kiln.log: the mod and the file in it
};

// Whether `file` holds these bytes (read in pieces). Asked before Kiln keeps no copy of them.
inline bool holds(const BlobFile& file, const uint8_t* data, size_t n, std::string* why) {
    std::vector<uint8_t> piece(std::min<size_t>(n, 1u << 20));
    for (size_t at = 0; at < n; at += piece.size()) {
        const size_t take = std::min(piece.size(), n - at);
        if (!file.read(at, piece.data(), take, why)) return false;
        if (std::memcmp(piece.data(), data + at, take) != 0) return *why = "it does not hold the bytes that were loaded", false;
    }
    return true;
}

// kiln.log: a read of `file` failed; once per file and reason (store.cpp). Any thread.
void report_unreadable(const BlobFile& file, const std::string& why);

// Windows (blob_file_win.cpp): the file at `path`, held open. Others may read, rename and delete it meanwhile, but not
// write it. Null and *why when it cannot be opened.
std::shared_ptr<const BlobFile> open_blob_file(const std::wstring& path, std::string name, std::string* why);

}  // namespace ka
