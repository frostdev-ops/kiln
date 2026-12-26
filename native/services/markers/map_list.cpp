// SPDX-License-Identifier: MIT
#include "map_list.h"

#include <array>
#include <cmath>
#include <cstring>
#include <vector>

#include "services/kiln_caps.h"
#include "services/kiln_markers.h"

namespace kmk {

namespace {
constexpr uint64_t kHeaderBytes = 0x28;  // data pointer, count, capacity, growth callback, allocator word

int64_t fixed(double v) { return static_cast<int64_t>(std::llround(v * 4294967296.0)); }

// [a, a + an) and [b, b + bn) do not overlap
bool apart(uint32_t a, uint32_t an, uint32_t b, uint32_t bn) { return a + an <= b || b + bn <= a; }

bool same_rows(const uint8_t* data, const MapLayout& l, uint64_t base, uint64_t n, const std::vector<uint8_t>& written) {
    if (written.size() != n * l.entry_size) return false;
    return std::memcmp(data + base * l.entry_size, written.data(), written.size()) == 0;
}

// The bytes of the rows we wrote last (to recognise them); one copy, replaced by each append.
std::vector<uint8_t> g_written;
}  // namespace

bool MapLayout::valid() const {
    return header > 0 && capacity > 0 && capacity <= 0x4000 && entry_size >= 0x38 && entry_size <= 0x400 && position + 16 <= entry_size &&
           z + 8 <= entry_size && type + 4 <= entry_size && visibility < entry_size && (!label || has_label()) &&
           (!color || has_color());
}

bool MapLayout::has_color() const {
    if (!color || color >= entry_size) return false;
    const uint32_t fields[][2] = {{position, 16}, {z, 8}, {type, 4}, {visibility, 1}};
    for (const auto& f : fields)
        if (!apart(color, 1, f[0], f[1])) return false;
    return !label || (apart(color, 1, label, 16) && apart(color, 1, label_hash, 8));
}

bool MapLayout::has_label() const {
    if (!label || label + 16 > entry_size || label_hash + 8 > entry_size || label % 8 || label_hash % 8) return false;
    if (!apart(label, 16, label_hash, 8)) return false;
    const uint32_t fields[][2] = {{position, 16}, {z, 8}, {type, 4}, {visibility, 1}};
    for (const auto& f : fields)
        if (!apart(label, 16, f[0], f[1]) || !apart(label_hash, 8, f[0], f[1])) return false;
    return true;
}

int64_t map_fixed(double v) { return fixed(v); }

bool row_matches(const uint8_t* e, const MapLayout& l, const MapRow& row) {
    const auto at = [e](uint32_t off, const void* want, size_t n) { return std::memcmp(e + off, want, n) == 0; };
    const int64_t x = fixed(row.x), y = fixed(row.y), z = fixed(row.z);
    if (!at(l.position, &x, 8) || !at(l.position + 8, &y, 8) || !at(l.z, &z, 8) || !at(l.type, &row.type, 4)) return false;
    if (l.has_label()) {
        const uint64_t p = row.text && row.text_len ? reinterpret_cast<uintptr_t>(row.text) : 0;
        if (!at(l.label, &p, 8)) return false;
    }
    if (l.has_color() && e[l.color] != row.color) return false;
    const uint32_t none = 0;
    if (l.entity >= 0 && !at(static_cast<uint32_t>(l.entity), &none, 4)) return false;
    return l.name_loca < 0 || at(static_cast<uint32_t>(l.name_loca), &none, 4);
}

ListState read_list(const uint8_t* ui, const MapLayout& l, uint64_t* count, uint64_t* room) {
    *count = 0;
    *room = 0;
    if (!l.valid()) return ListState::BadHeader;
    const uint8_t* h = ui + l.header;
    uint64_t data = 0, cnt = 0, cap = 0;
    std::memcpy(&data, h, 8);
    std::memcpy(&cnt, h + 8, 8);
    std::memcpy(&cap, h + 16, 8);
    if (data != reinterpret_cast<uintptr_t>(h) + kHeaderBytes || cap != l.capacity || cnt > cap) return ListState::BadHeader;
    *count = cnt;
    *room = cap - cnt;
    return ListState::Ok;
}

void encode_entry(uint8_t* e, const MapLayout& l, const MapRow& row) {
    std::memset(e, 0, l.entry_size);
    const int64_t x = fixed(row.x), y = fixed(row.y), z = fixed(row.z);
    std::memcpy(e + l.position, &x, 8);
    std::memcpy(e + l.position + 8, &y, 8);
    std::memcpy(e + l.z, &z, 8);
    std::memcpy(e + l.type, &row.type, 4);
    e[l.visibility] = 2;
    if (row.text && row.text_len && l.has_label()) {  // issue 160: the text view the game's name resolver takes first
        const uint64_t p = reinterpret_cast<uintptr_t>(row.text);
        std::memcpy(e + l.label, &p, 8);
        std::memcpy(e + l.label + 8, &row.text_len, 8);
        std::memcpy(e + l.label_hash, &row.text_hash, 8);
    }
    if (row.color && l.has_color()) e[l.color] = row.color;  // issue 162: the pin colour's scheme byte
}

ListState read_append_room(const uint8_t* ui, const MapLayout& l, const Appended& last, uint64_t* count, uint64_t* room) {
    const ListState state = read_list(ui, l, count, room);
    // A refill can have the same count but entirely different (game-owned) rows. Reclaim room only when append_rows
    // will replace that exact tail, not merely when the count happens to match.
    if (state == ListState::Ok && last.step && last.n && last.n <= *count && last.base == *count - last.n &&
        same_rows(ui + l.header + kHeaderBytes, l, last.base, last.n, g_written))
        *room += last.n;
    return state;
}

bool tail_is_ours(const uint8_t* ui, const MapLayout& l, const Appended& last, uint64_t count) {
    return last.step && last.n && count == last.base + last.n &&
           same_rows(ui + l.header + kHeaderBytes, l, last.base, last.n, g_written);
}

uint32_t append_rows(uint8_t* ui, const MapLayout& l, const MapRow* rows, uint32_t n, Appended* last, ListState* state) {
    uint64_t count = 0, room = 0;
    *state = read_list(ui, l, &count, &room);
    if (*state != ListState::Ok) return 0;
    uint8_t* h = ui + l.header;
    uint8_t* data = h + kHeaderBytes;
    // the game did not clear its list since our last append: the tail is still ours, write over it
    if (last->step && last->n && count == last->base + last->n && same_rows(data, l, last->base, last->n, g_written)) {
        count = last->base;
        room = l.capacity - count;
    }
    const uint32_t take = static_cast<uint32_t>(n < room ? n : room);
    g_written.assign(static_cast<size_t>(take) * l.entry_size, 0);
    for (uint32_t i = 0; i < take; ++i) encode_entry(g_written.data() + static_cast<size_t>(i) * l.entry_size, l, rows[i]);
    if (take) std::memcpy(data + count * l.entry_size, g_written.data(), g_written.size());
    const uint64_t next = count + take;
    std::memcpy(h + 8, &next, 8);
    last->base = count;
    last->n = take;
    last->step += 1;
    return take;
}

void MapKeep::set(uint64_t e, const MapRow* r, uint32_t n) {
    if (!e || !n) return clear();
    epoch = e;
    rows.assign(r, r + n);
}

void MapKeep::clear() {
    epoch = 0;
    rows.clear();
}

void MapKeep::begin_post() {
    clear();
    posted = true;
}

bool MapKeep::end_step(bool ticked) {
    const bool post = posted;
    posted = false;
    if (ticked && !post) clear();
    return !rows.empty();
}

bool MapKeep::erase(uint32_t i) {
    if (i >= rows.size()) return false;
    rows.erase(rows.begin() + i);
    if (rows.empty()) epoch = 0;
    return true;
}

int64_t appended_row_of(const uint8_t* ui, const MapLayout& l, const Appended& last, uint64_t count, const uint8_t* entry) {
    if (!ui || !entry || !l.entry_size || !tail_is_ours(ui, l, last, count)) return -1;
    const uint8_t* first = ui + l.header + kHeaderBytes + last.base * l.entry_size;
    if (entry < first) return -1;
    const uint64_t off = static_cast<uint64_t>(entry - first);
    if (off % l.entry_size) return -1;
    const uint64_t i = off / l.entry_size;
    return i < last.n ? static_cast<int64_t>(i) : -1;
}

uint32_t rewrite_kept(uint8_t* ui, const MapLayout& l, const MapKeep& keep, uint64_t epoch, Appended* last, ListState* state) {
    *state = ListState::Ok;
    if (!epoch || keep.epoch != epoch || keep.rows.empty()) return 0;
    return append_rows(ui, l, keep.rows.data(), static_cast<uint32_t>(keep.rows.size()), last, state);
}

uint64_t label_hash(const char* p, size_t n) {
    uint64_t h = 0xcbf29ce484222325ull;
    for (size_t i = 0; i < n; ++i) {
        h ^= static_cast<uint64_t>(static_cast<int64_t>(static_cast<signed char>(p[i])));
        h *= 0x100000001b3ull;
    }
    return h;
}

MapRow map_row(double x, double y, double z, uint32_t icon, uint32_t label_mode, std::string_view text, bool text_on,
               uint32_t rgba, bool color_on) {
    MapRow r{x, y, z, icon};
    if (color_on) r.color = nearest_pin_color(rgba);
    if (label_mode == KILN_MARKER_LABEL_NATIVE_TOOLTIP && text_on && !text.empty()) {
        r.text = text.data();
        r.text_len = text.size();
        r.text_hash = label_hash(text.data(), text.size());
    }
    return r;
}

TextRow map_text_row(bool map_on, bool text_guards, uint32_t guard_reason, const char* guard_text) {
    if (!text_guards) return TextRow{KILN_CAP_UNAVAILABLE, guard_reason, guard_text};
    if (!map_on)
        return TextRow{KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_SERVICE_MISSING,
                       "needs markers.map: the text goes into the tooltip of the marker's native map icon"};
    return TextRow{KILN_CAP_AVAILABLE, KILN_CAP_REASON_NONE, ""};
}

TextRow map_delete_row(bool map_on, bool guards, uint32_t guard_reason, const char* guard_text) {
    if (!guards) return TextRow{KILN_CAP_UNAVAILABLE, guard_reason, guard_text};
    if (!map_on)
        return TextRow{KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_SERVICE_MISSING,
                       "needs markers.map: the game's Remove is seen on Kiln's native map icons"};
    return TextRow{KILN_CAP_AVAILABLE, KILN_CAP_REASON_NONE, ""};
}

// ---- the pin colour (GitHub issue 162) --------------------------------------------------------------------------------

// keen::Color is 0xAABBGGRR (red in the low byte); the bundle's values: White 0xffe7e7e7 / 0xff444444, Green 0xff7faf8e /
// 0xff244b2f, Red 0xffc4c4f2 / 0xff282853, Blue 0xfff5cac6 / 0xff432522, Yellow 0xff2b739a / 0xffc8e1f7, Purple 0xff864b6e /
// 0xffe2c7dc, Turquoise 0xff83864b / 0xffeff2bd, Black 0xff5b5757 / 0xffcac3c3.
const PinColor kPinColors[kPinColorCount] = {
    {0, 0xe7, 0xe7, 0xe7, 0x44, 0x44, 0x44, "white"},    {2, 0x8e, 0xaf, 0x7f, 0x2f, 0x4b, 0x24, "green"},
    {1, 0xf2, 0xc4, 0xc4, 0x53, 0x28, 0x28, "pink"},     {3, 0xc6, 0xca, 0xf5, 0x22, 0x25, 0x43, "lavender"},
    {4, 0x9a, 0x73, 0x2b, 0xf7, 0xe1, 0xc8, "gold"},     {5, 0x6e, 0x4b, 0x86, 0xdc, 0xc7, 0xe2, "purple"},
    {6, 0x4b, 0x86, 0x83, 0xbd, 0xf2, 0xef, "teal"},     {7, 0x57, 0x57, 0x5b, 0xc3, 0xc3, 0xca, "grey"},
};

namespace {
struct Lab {
    double l, a, b;
};

double linear(uint8_t c) {  // sRGB to linear light
    const double v = c / 255.0;
    return v <= 0.04045 ? v / 12.92 : std::pow((v + 0.055) / 1.055, 2.4);
}

double lab_f(double t) { return t > 216.0 / 24389.0 ? std::cbrt(t) : (24389.0 / 27.0 * t + 16.0) / 116.0; }

Lab to_lab(uint8_t r8, uint8_t g8, uint8_t b8) {
    const double r = linear(r8), g = linear(g8), b = linear(b8);
    // sRGB (D65) to XYZ, relative to the D65 white
    const double x = (0.4124564 * r + 0.3575761 * g + 0.1804375 * b) / 0.95047;
    const double y = 0.2126729 * r + 0.7151522 * g + 0.0721750 * b;
    const double z = (0.0193339 * r + 0.1191920 * g + 0.9503041 * b) / 1.08883;
    const double fx = lab_f(x), fy = lab_f(y), fz = lab_f(z);
    return Lab{116.0 * fy - 16.0, 500.0 * (fx - fy), 200.0 * (fy - fz)};
}
}  // namespace

uint8_t nearest_pin_color(uint32_t rgba) {
    static const auto palette = [] {
        std::array<Lab, kPinColorCount> p{};
        for (uint32_t i = 0; i < kPinColorCount; ++i) p[i] = to_lab(kPinColors[i].r, kPinColors[i].g, kPinColors[i].b);
        return p;
    }();
    const Lab c = to_lab(static_cast<uint8_t>(rgba >> 24), static_cast<uint8_t>(rgba >> 16), static_cast<uint8_t>(rgba >> 8));
    uint32_t best = 0;
    double best_d = 0;
    for (uint32_t i = 0; i < kPinColorCount; ++i) {
        const double dl = c.l - palette[i].l, da = c.a - palette[i].a, db = c.b - palette[i].b;
        const double d = dl * dl + da * da + db * db;
        if (i == 0 || d < best_d) best = i, best_d = d;
    }
    return kPinColors[best].scheme;
}

TextRow map_color_row(bool map_on, bool color_guards, uint32_t guard_reason, const char* guard_text) {
    if (!color_guards) return TextRow{KILN_CAP_UNAVAILABLE, guard_reason, guard_text};
    if (!map_on)
        return TextRow{KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_SERVICE_MISSING,
                       "needs markers.map: the colour is the one of the marker's native map icon"};
    return TextRow{KILN_CAP_AVAILABLE, KILN_CAP_REASON_NONE, ""};
}

}  // namespace kmk
