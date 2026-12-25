// SPDX-License-Identifier: MIT
// What kiln.boot itself answers from a made boot snapshot: its own reader (native/core/src/services/boot_gamedata.h),
// asked every question of a file of boot_files_answers.py, writes the answers in the same form. That script tells the
// same rules in Python; this is the code that runs in the game. Run by hand, for the comparison of kiln-eml's reader
// of the game's own files with a real game's snapshot (docs/kiln/modding/boot-gamedata.md):
//   c++ -std=c++20 -O2 -I native/core/abi -I native/third_party -I native/core/src/services -o boot_reader_answers \
//       tools/bootsnap/tests/boot_reader_answers.cpp
//   boot_reader_answers <game>/kiln/data/boot-gamedata <SHA-256 of the exe> <game>/<stem>.kfc answers.jsonl out.jsonl
#include <cstdio>
#include <fstream>
#include <string>

#include "boot_gamedata.h"
#include "services/kiln_boot.h"

int main(int argc, char** argv) {
    if (argc != 6) return std::fprintf(stderr, "usage: %s <boot-gamedata> <exe sha256> <game.kfc> <in.jsonl> <out.jsonl>\n", argv[0]), 2;
    kiln::boot_gd::Reader reader;
    std::string why, line;
    if (!reader.open(argv[1], argv[2], argv[3], &why)) return std::fprintf(stderr, "no snapshot: %s\n", why.c_str()), 1;
    std::ifstream in(argv[4], std::ios::binary);
    std::ofstream out(argv[5], std::ios::binary);
    size_t asked = 0, answered = 0;
    while (std::getline(in, line)) {
        const std::string query = nlohmann::json::parse(line).at("q").get<std::string>();
        std::string json;
        size_t required = 0, value = 0;
        const KilnResult rc = reader.read(query, KILN_BOOT_RESULT_MAX, KILN_BOOT_RESULT_MAX, UINT64_MAX, &json, &required, &value, &why);
        const char* expect = rc == KILN_OK ? "ok" : rc == KILN_ERR_NOT_FOUND ? "not_found" : rc == KILN_ERR_INVALID_ARGUMENT ? "invalid" : "unavailable";
        out << "{\"q\":" << nlohmann::json(query).dump() << ",\"expect\":\"" << expect << '"';
        if (rc == KILN_OK) out << ',' << std::string_view(json).substr(1) << '\n';
        else out << "}\n";
        ++asked;
        answered += rc == KILN_OK;
    }
    std::printf("%zu questions, %zu answered by the snapshot %s\n", asked, answered, reader.key().c_str());
    return out.good() && asked ? 0 : 1;
}
