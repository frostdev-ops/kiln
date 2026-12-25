// SPDX-License-Identifier: MIT
// The base view over the game's own files (boot_archive_view.h): kiln.boot's source when a start has no boot snapshot
// of its game build, as on a rented server, where nobody can run `kiln boot-snapshot`. The reader is kiln-eml's
// (gpl/kiln-eml/kiln-eml/src/boot_files.rs, export kiln_eml_boot_files_service; this C table is its MIT side): it
// decodes what a query asks for from the executable's reflection and the archive as the game shipped it, with the
// snapshot's answers, and writes nothing. It is opened at the first query and closed with the boot generation.
//
// Its limits are the snapshot reader's (boot_gd::Reader::read): the whole result within result_max, the value within
// the author's budget, BUFFER_TOO_SMALL with the size needed. An answer whose caller's buffer was too small is kept for
// the second call, so a record is decoded once.
//
// Header-only like the other views: boot_service.cpp and its host test compile it as it is.
#pragma once
#include <chrono>
#include <map>
#include <mutex>
#include <set>
#include <string>
#include <string_view>

#include "boot_archive_view.h"

extern "C" {
/// kiln-eml's table (boot_files/table.rs KilnEmlBootFilesV1). A handle's calls come one at a time.
typedef struct KilnEmlBootFilesV1 {
    uint32_t struct_size;
    uint32_t version;
    /// The files of the game in `game` whose executable is `<stem>.exe` (UTF-8). Null when they cannot be read.
    /// `message` receives which files are read, or why there are none.
    void* (*open)(const char* game, const char* stem, char* message, size_t capacity);
    /// 0 ok (*reply the result, *value_bytes its value's length), 1 not found, 2 unavailable, 3 outside the grammar;
    /// else *reply says why. The reply is the handle's and lives until its next call.
    int32_t (*query)(void* handle, const char* query, size_t query_bytes, const char** reply, size_t* reply_bytes,
                     size_t* value_bytes);
    uint64_t (*held_bytes)(void* handle);
    void (*close)(void* handle);
} KilnEmlBootFilesV1;
typedef const KilnEmlBootFilesV1* (*KilnEmlBootFilesServiceFn)(uint32_t min_version);
}

#define KILN_EML_BOOT_FILES_SERVICE_EXPORT "kiln_eml_boot_files_service"
#define KILN_EML_BOOT_FILES_VERSION 1u

namespace kiln::boot_view {

class FilesView final : public BaseView {
   public:
    /// The table of a kiln-eml that is loaded already; null without one.
    using Getter = const KilnEmlBootFilesV1* (*)();
    /// kiln.boot's log: what the open said, once per opening.
    using Said = void (*)(bool opened, const std::string& message, long long ms);

    /// The game to read and who reads it. Closes what an earlier call opened.
    void set(Getter get, Said said, std::string game, std::string stem) {
        std::lock_guard lk(mutex_);
        close_locked();
        get_ = get;
        said_ = said;
        game_ = std::move(game);
        stem_ = std::move(stem);
        which_.clear();
        failed_.clear();
        served_.clear();
    }

    /// True: a reader is there (nothing is opened by asking). False: *why says why not.
    bool offered(std::string* why) {
        std::lock_guard lk(mutex_);
        return table_locked(why) != nullptr;
    }

    const char* source() const override { return "files"; }

    bool ready(std::string* why) override { return offered(why); }

    /// SHA-256 of kDigestHead, "files\n", then "<query> <SHA-256 hex of the answer>\n" for every answer given, sorted:
    /// like the live view's, it names what was read.
    std::string digest() override {
        std::string why;
        std::lock_guard lk(mutex_);
        if (!table_locked(&why) || !failed_.empty()) return {};
        boot_gd::Sha256 h;
        h.update(kDigestHead).update("files\n");
        for (const auto& [query, sha] : served_) h.update(query).update(" ").update(sha).update("\n");
        return boot_gd::hex_of(h.final());
    }

    KilnResult tree(std::string_view query, size_t capacity, size_t result_max, uint64_t budget_left, std::string* json,
                    size_t* required, size_t* value_bytes, std::string* why) override {
        std::lock_guard lk(mutex_);
        if (kept_query_ != query) {
            if (!open_locked(why)) return KILN_ERR_UNAVAILABLE;
            const char* reply = nullptr;
            size_t reply_bytes = 0, value = 0;
            const int32_t code = table_->query(handle_, query.data(), query.size(), &reply, &reply_bytes, &value);
            const std::string said = reply ? std::string(reply, reply_bytes) : std::string();
            if (code == 1) return *why = said, KILN_ERR_NOT_FOUND;
            if (code == 2) return *why = said, KILN_ERR_UNAVAILABLE;
            if (code != 0) return KILN_ERR_INVALID_ARGUMENT;
            kept_query_ = query;
            kept_ = said;
            kept_value_ = value;
        }
        const bool names = query.substr(0, 6) == "names:", resources = query.substr(0, 16) == "names:resources/";
        if (kept_value_ > result_max || kept_.size() + 1 > result_max) {
            forget_locked();
            *why = resources ? "the list of resources is larger than one result may be"
                   : names   ? "the list of names is larger than one result may be"
                             : "the record is larger than one result may be";
            return KILN_ERR_UNAVAILABLE;
        }
        if (kept_value_ > budget_left) return forget_locked(), *why = "the mod's game-data budget is spent", KILN_ERR_UNAVAILABLE;
        if (capacity < kept_.size() + 1) return *required = kept_.size() + 1, KILN_ERR_BUFFER_TOO_SMALL;
        served_[std::string(query)] = boot_gd::hex_of(boot_gd::sha256(kept_));
        *value_bytes = kept_value_;
        *json = std::move(kept_);
        forget_locked();
        return KILN_OK;
    }

    KilnResult bytes(const KilnAssetKey&, size_t, std::string*, std::string* why) override {
        *why = "the reader of the game's files gives decoded values, not the game's bytes";
        return KILN_ERR_UNAVAILABLE;
    }

    /// The reader is closed and its memory let go; a later read opens it again.
    void release() override {
        std::lock_guard lk(mutex_);
        close_locked();
    }

    /// Which of the game's files were read; empty before the first opening.
    std::string which() {
        std::lock_guard lk(mutex_);
        return which_;
    }
    /// The files could not be read: said once, when it happened.
    bool failed() {
        std::lock_guard lk(mutex_);
        return !failed_.empty();
    }
    /// Bytes of the game's resources the open reader holds.
    uint64_t held_bytes() {
        std::lock_guard lk(mutex_);
        return handle_ ? table_->held_bytes(handle_) : 0;
    }

   private:
    const KilnEmlBootFilesV1* table_locked(std::string* why) {
        if (table_) return table_;
        const KilnEmlBootFilesV1* t = get_ ? get_() : nullptr;
        if (!t) return *why = "kiln-eml.dll is not loaded or is older than this Kiln", nullptr;
        if (t->version < KILN_EML_BOOT_FILES_VERSION || t->struct_size < sizeof(KilnEmlBootFilesV1) || !t->open || !t->query || !t->held_bytes ||
            !t->close)
            return *why = "kiln-eml.dll's reader of the game's files does not fit this Kiln", nullptr;
        return table_ = t;
    }

    bool open_locked(std::string* why) {
        if (handle_) return true;
        if (!failed_.empty()) return *why = failed_, false;  // not tried again: the files are what they are
        if (!table_locked(why)) return false;
        char message[512] = {};
        const auto before = std::chrono::steady_clock::now();
        handle_ = table_->open(game_.c_str(), stem_.c_str(), message, sizeof message);
        const long long ms = std::chrono::duration_cast<std::chrono::milliseconds>(std::chrono::steady_clock::now() - before).count();
        message[sizeof message - 1] = '\0';
        if (handle_) which_ = message;
        else failed_ = *message ? message : "the game's files could not be read";
        if (said_) said_(handle_ != nullptr, handle_ ? which_ : failed_, ms);
        if (!handle_) *why = failed_;
        return handle_ != nullptr;
    }

    void forget_locked() {
        kept_query_.clear();
        kept_.clear();
        kept_.shrink_to_fit();
        kept_value_ = 0;
    }

    void close_locked() {
        forget_locked();
        if (handle_) table_->close(handle_);
        handle_ = nullptr;
        table_ = nullptr;
    }

    std::mutex mutex_;
    Getter get_ = nullptr;
    Said said_ = nullptr;
    const KilnEmlBootFilesV1* table_ = nullptr;
    void* handle_ = nullptr;
    std::string game_, stem_, which_, failed_;
    std::string kept_query_, kept_;  // an answer its caller's buffer was too small for
    size_t kept_value_ = 0;
    std::map<std::string, std::string> served_;  // query -> SHA-256 of its answer
};

}  // namespace kiln::boot_view

namespace kiln::boot_svc {
/// boot_archive_eml.cpp hands kiln-eml's getter when kiln-core.dll loads (the host tests their own).
void use_files_reader(boot_view::FilesView::Getter get);
}  // namespace kiln::boot_svc
