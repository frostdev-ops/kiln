// SPDX-License-Identifier: MIT
// kiln.chat's hidden lines, the pure part (docs/kiln/services/chat.md "Hidden lines"): the wire form, splitting, putting
// the parts back together, pacing and the limits. Portable: tests/hidden_lines_test.cpp drives it on the host.
//
// The wire form is that of GreeneyeDS's mods (their shared hidden_chat.h; MIT, Copyright (c) 2026 Greeneye0): a chat line
// of type 255, which the game's chat window never draws and every server passes on. Their lines start with a short name
// of their own ("RAD1 ...", "DSH1 Q", "/mt1 ..."): Kiln calls that the channel and the rest of the line the message, so a
// line written here is read by the original mod and the other way round. Only what one line cannot hold (more than
// kPlainLine bytes, or bytes that are no text) is Kiln's own: "<channel> ~1 <id> <part>/<count> <base64>", in lines of at
// most kFrameLine bytes.
//
// Everything parsed here comes from a stranger's machine: lengths, part numbers and channel names are checked before
// anything is kept, and what is kept is bounded per sender and in all.
#pragma once
#include <algorithm>
#include <cstddef>
#include <cstdint>
#include <cstdio>
#include <deque>
#include <string>
#include <string_view>
#include <utility>
#include <vector>

namespace kiln::hidden {

inline constexpr uint8_t kLineType = 255;    // a chat line type the game never draws (it uses 0 to 5)
inline constexpr size_t kPlainLine = 1024;   // the game's chat length: the longest line written or read
inline constexpr size_t kFrameLine = 240;    // the longest frame Kiln writes (Greeneye's Town Portals sends this much)
inline constexpr size_t kMaxChannel = 32;
inline constexpr size_t kMaxMessage = 4096;  // bytes of one message
inline constexpr uint32_t kMaxParts = 128;

// Putting parts back together: what one sender, and everyone together, may hold half received.
inline constexpr size_t kOpenPerSender = 4;
inline constexpr size_t kBytesPerSender = 2 * kMaxMessage;
inline constexpr size_t kOpenInAll = 16 * kOpenPerSender;  // a full server's players
inline constexpr uint64_t kIdleMs = 30000;   // a half message nobody added to for this long is dropped

// Arriving lines, per sender: more than this is a flood and is dropped before it is kept. A server's answers reach a
// client under one sender (the client's own handle, with its echoes), so this is at least what a server sends one player.
inline constexpr uint32_t kInBurst = 192, kInPerSecond = 64;
inline constexpr size_t kSendersKept = 64;
inline constexpr size_t kInKept = 16 * kInBurst;  // lines waiting for the world's next step, a full server's players

// Leaving lines. A game client sends at most 8 a second (after 4 at once), shared between the mods that are sending: the
// game's own limit on chat is not known, and players type beside it. A server writes to its players directly.
inline constexpr uint32_t kClientBurst = 4, kClientPerSecond = 8;
inline constexpr uint32_t kServerBurst = 64, kServerPerSecond = 64;
inline constexpr size_t kClientWaiting = kMaxParts;  // lines one mod may have waiting
inline constexpr size_t kServerWaiting = 2048;       // ... on a server: the longest message to 64 players fits

inline constexpr uint64_t kEchoMs = 60000;   // how long a sent line is remembered, to know it when it comes back
inline constexpr size_t kEchoKept = 512;

// A channel: 1 to 32 bytes of printable ASCII, no space.
inline bool valid_channel(std::string_view c) {
    if (c.empty() || c.size() > kMaxChannel) return false;
    return std::all_of(c.begin(), c.end(), [](char x) { return x >= 0x21 && x <= 0x7e; });
}

// Well-formed UTF-8 without control characters: what can stand in a chat line as it is.
inline bool printable_utf8(std::string_view s) {
    for (size_t i = 0; i < s.size();) {
        const auto b = static_cast<unsigned char>(s[i]);
        if (b < 0x80) {
            if (b < 0x20 || b == 0x7f) return false;
            ++i;
            continue;
        }
        const size_t n = (b & 0xe0) == 0xc0 ? 2 : (b & 0xf0) == 0xe0 ? 3 : (b & 0xf8) == 0xf0 ? 4 : 0;
        if (!n || i + n > s.size()) return false;
        uint32_t v = b & (0x7fu >> n);
        for (size_t k = 1; k < n; ++k) {
            const auto c = static_cast<unsigned char>(s[i + k]);
            if ((c & 0xc0) != 0x80) return false;
            v = (v << 6) | (c & 0x3f);
        }
        if ((n == 2 && v < 0x80) || (n == 3 && (v < 0x800 || (v >= 0xd800 && v <= 0xdfff))) ||
            (n == 4 && (v < 0x10000 || v > 0x10ffff)))
            return false;
        i += n;
    }
    return true;
}

// Whether a line's text after the channel is one of Kiln's frames: "~<digits> ...".
inline bool looks_framed(std::string_view rest) {
    if (rest.size() < 2 || rest[0] != '~') return false;
    size_t i = 1;
    while (i < rest.size() && rest[i] >= '0' && rest[i] <= '9') ++i;
    return i > 1 && i < rest.size() && rest[i] == ' ';
}

inline constexpr char kBase64[] = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/";

inline void base64(std::string_view in, std::string* out) {
    for (size_t i = 0; i < in.size(); i += 3) {
        const size_t n = std::min<size_t>(3, in.size() - i);
        uint32_t v = 0;
        for (size_t k = 0; k < 3; ++k) v = (v << 8) | (k < n ? static_cast<unsigned char>(in[i + k]) : 0u);
        out->push_back(kBase64[(v >> 18) & 63]);
        out->push_back(kBase64[(v >> 12) & 63]);
        out->push_back(n > 1 ? kBase64[(v >> 6) & 63] : '=');
        out->push_back(n > 2 ? kBase64[v & 63] : '=');
    }
}

inline bool unbase64(std::string_view in, std::string* out) {
    out->clear();
    if (in.empty() || in.size() % 4) return false;
    auto value = [](char c) -> int {
        if (c >= 'A' && c <= 'Z') return c - 'A';
        if (c >= 'a' && c <= 'z') return c - 'a' + 26;
        if (c >= '0' && c <= '9') return c - '0' + 52;
        return c == '+' ? 62 : c == '/' ? 63 : -1;
    };
    for (size_t i = 0; i < in.size(); i += 4) {
        const bool last = i + 4 == in.size();
        const size_t pad = last && in[i + 3] == '=' ? (in[i + 2] == '=' ? 2 : 1) : 0;
        uint32_t v = 0;
        for (size_t k = 0; k < 4; ++k) {
            const int d = k >= 4 - pad ? 0 : value(in[i + k]);
            if (d < 0) return false;
            v = (v << 6) | static_cast<uint32_t>(d);
        }
        for (size_t k = 0; k < 3 - pad; ++k) out->push_back(static_cast<char>((v >> (16 - 8 * k)) & 0xff));
    }
    return true;
}

// The lines that carry `data` on `channel`; none when the channel or the size is wrong. `id` tells the parts of one
// message from another's: the sender counts it up.
inline std::vector<std::string> encode(std::string_view channel, std::string_view data, uint32_t id) {
    std::vector<std::string> lines;
    if (!valid_channel(channel) || data.size() > kMaxMessage) return lines;
    const size_t plain = channel.size() + (data.empty() ? 0 : 1 + data.size());
    if (plain <= kPlainLine && printable_utf8(data) && !looks_framed(data)) {
        std::string line(channel);
        if (!data.empty()) line.append(1, ' ').append(data);
        lines.push_back(std::move(line));
        return lines;
    }
    char head[64];
    std::snprintf(head, sizeof head, " ~1 %x ", static_cast<unsigned>(id));
    const std::string front = std::string(channel) + head;
    const size_t room = kFrameLine - front.size() - 8;  // 8: "128/128 "
    const size_t step = room / 4 * 3;
    const size_t count = (data.size() + step - 1) / step;
    if (!count || count > kMaxParts) return lines;
    for (size_t i = 0; i < count; ++i) {
        std::snprintf(head, sizeof head, "%u/%u ", static_cast<unsigned>(i + 1), static_cast<unsigned>(count));
        std::string line = front + head;
        base64(data.substr(i * step, step), &line);
        lines.push_back(std::move(line));
    }
    return lines;
}

struct Line {
    std::string_view channel;
    std::string_view text;  // a plain line: the message
    bool framed = false;
    uint32_t id = 0, part = 0, count = 0;
    std::string bytes;      // a frame: this part's bytes
};

// False: not a line to keep (no channel, a broken frame, a frame of a later Kiln).
inline bool parse(std::string_view line, Line* out) {
    if (line.empty() || line.size() > kPlainLine) return false;
    const size_t space = line.find(' ');
    out->channel = line.substr(0, space);
    out->text = space == std::string_view::npos ? std::string_view() : line.substr(space + 1);
    out->framed = false;
    out->id = out->part = out->count = 0;
    out->bytes.clear();
    if (!valid_channel(out->channel)) return false;
    if (!looks_framed(out->text)) return true;
    std::string_view r = out->text;
    if (r.substr(0, 3) != "~1 ") return false;
    r.remove_prefix(3);
    auto number = [&](uint32_t base, size_t digits, char end, uint32_t* v) {
        uint64_t n = 0;
        size_t i = 0;
        for (; i < r.size() && i < digits; ++i) {
            const char c = r[i];
            const int d = c >= '0' && c <= '9' ? c - '0' : base == 16 && c >= 'a' && c <= 'f' ? c - 'a' + 10 : -1;
            if (d < 0) break;
            n = n * base + static_cast<uint32_t>(d);
        }
        if (!i || i >= r.size() || r[i] != end) return false;
        r.remove_prefix(i + 1);
        *v = static_cast<uint32_t>(n);
        return true;
    };
    if (!number(16, 8, ' ', &out->id) || !number(10, 3, '/', &out->part) || !number(10, 3, ' ', &out->count)) return false;
    if (!out->count || out->count > kMaxParts || !out->part || out->part > out->count) return false;
    if (!unbase64(r, &out->bytes)) return false;
    out->framed = true;
    out->text = {};
    return true;
}

// Frames back into messages. `sender` is whatever tells one sender's parts from another's.
class Reassembler {
public:
    // One frame. True: the message is whole and `out` holds it.
    bool add(uint64_t sender, const Line& line, uint64_t now, std::string* out) {
        expire(now);
        if (!line.framed || line.bytes.empty()) return false;
        size_t at = find(sender, line.channel, line.id);
        if (at != partial_.size() && partial_[at].count != line.count) {
            erase(at);  // the same number with another size: neither can be trusted
            return false;
        }
        if (at == partial_.size()) {
            if (count_of(sender) >= kOpenPerSender) erase(oldest(sender));
            if (partial_.size() >= kOpenInAll) erase(crowded());
            Partial p;
            p.sender = sender;
            p.channel = std::string(line.channel);
            p.id = line.id;
            p.count = line.count;
            p.parts.resize(line.count);
            partial_.push_back(std::move(p));
            at = partial_.size() - 1;
        }
        if (!partial_[at].parts[line.part - 1].empty()) {
            if (partial_[at].parts[line.part - 1] != line.bytes) erase(at);
            return false;
        }
        if (partial_[at].size + line.bytes.size() > kMaxMessage) {
            erase(at);
            return false;
        }
        // Over the sender's share: its oldest other half message goes, so stale halves never block a new one. One message
        // alone always fits.
        while (bytes_of(sender) + line.bytes.size() > kBytesPerSender) {
            size_t old = partial_.size();
            for (size_t i = 0; i < partial_.size(); ++i)
                if (i != at && partial_[i].sender == sender &&
                    (old == partial_.size() || partial_[i].touched < partial_[old].touched))
                    old = i;
            if (old == partial_.size()) break;
            erase(old);
            if (old < at) --at;
        }
        Partial& p = partial_[at];
        p.parts[line.part - 1] = line.bytes;
        p.size += line.bytes.size();
        p.touched = now;
        if (++p.have < p.count) return false;
        out->clear();
        out->reserve(p.size);
        for (const std::string& s : p.parts) out->append(s);
        partial_.erase(partial_.begin() + static_cast<std::ptrdiff_t>(at));
        return true;
    }
    // Drops the half messages of every sender `gone` says has left.
    template <class Gone>
    void forget(Gone gone) {
        for (size_t i = partial_.size(); i-- > 0;)
            if (gone(partial_[i].sender)) erase(i);
    }
    void expire(uint64_t now) {
        for (size_t i = partial_.size(); i-- > 0;)
            if (now > partial_[i].touched && now - partial_[i].touched > kIdleMs) erase(i);
    }
    void clear() { partial_.clear(); }
    size_t open() const { return partial_.size(); }
    size_t bytes_of(uint64_t sender) const {
        size_t n = 0;
        for (const Partial& p : partial_)
            if (p.sender == sender) n += p.size;
        return n;
    }
    uint64_t dropped() const { return dropped_; }

private:
    struct Partial {
        uint64_t sender = 0, touched = 0;
        std::string channel;
        uint32_t id = 0, count = 0, have = 0;
        size_t size = 0;
        std::vector<std::string> parts;
    };
    size_t find(uint64_t sender, std::string_view channel, uint32_t id) const {
        for (size_t i = 0; i < partial_.size(); ++i)
            if (partial_[i].sender == sender && partial_[i].id == id && partial_[i].channel == channel) return i;
        return partial_.size();
    }
    size_t count_of(uint64_t sender) const {
        return static_cast<size_t>(
            std::count_if(partial_.begin(), partial_.end(), [&](const Partial& p) { return p.sender == sender; }));
    }
    size_t oldest(uint64_t sender) const {
        size_t at = partial_.size();
        for (size_t i = 0; i < partial_.size(); ++i)
            if (partial_[i].sender == sender && (at == partial_.size() || partial_[i].touched < partial_[at].touched)) at = i;
        return at;
    }
    // The oldest half message of whoever holds the most: many open ones never push out another sender's only one.
    size_t crowded() const {
        size_t at = partial_.size(), most = 0;
        for (size_t i = 0; i < partial_.size(); ++i) {
            const size_t n = count_of(partial_[i].sender);
            if (n > most || (n == most && partial_[i].touched < partial_[at].touched)) most = n, at = i;
        }
        return at;
    }
    void erase(size_t i) {
        if (i >= partial_.size()) return;
        partial_.erase(partial_.begin() + static_cast<std::ptrdiff_t>(i));
        ++dropped_;
    }
    std::vector<Partial> partial_;
    uint64_t dropped_ = 0;
};

// Which senders of half messages have left, for a side that knows players only by the world's list of them. A sender that
// list never had has not left (it may know them under another account): their halves go by the idle limit.
class Present {
public:
    void heard(uint32_t connection, uint64_t account) {
        for (Sender& s : senders_) {
            if (s.connection != connection) continue;
            if (s.account != account) s = Sender{connection, account, false};
            return;
        }
        senders_.push_back(Sender{connection, account, false});
    }
    // here(account): the world's list has them now. The connections that list had before and has no more.
    template <class Here>
    std::vector<uint32_t> left(Here here) {
        std::vector<uint32_t> gone;
        for (size_t i = senders_.size(); i-- > 0;) {
            if (here(senders_[i].account)) {
                senders_[i].seen = true;
            } else if (senders_[i].seen) {
                gone.push_back(senders_[i].connection);
                senders_.erase(senders_.begin() + static_cast<std::ptrdiff_t>(i));
            }
        }
        return gone;
    }
    void clear() { senders_.clear(); }

private:
    struct Sender {
        uint32_t connection;
        uint64_t account;
        bool seen;
    };
    std::vector<Sender> senders_;
};

// A token bucket in thousandths, so a millisecond clock is enough.
struct Bucket {
    uint64_t tokens = 0, at = 0;
    bool fresh = true;
    bool take(uint64_t now, uint32_t burst, uint32_t per_second) {
        const uint64_t full = uint64_t{burst} * 1000;
        if (fresh) tokens = full, fresh = false;
        else if (now > at) tokens = std::min(full, tokens + std::min<uint64_t>(now - at, 3600000) * per_second);
        at = std::max(at, now);
        if (tokens < 1000) return false;
        tokens -= 1000;
        return true;
    }
};

// The flood check for arriving lines, one bucket per sender.
class Flood {
public:
    bool take(uint64_t sender, uint64_t now) {
        for (auto& s : senders_)
            if (s.first == sender) return s.second.take(now, kInBurst, kInPerSecond);
        if (senders_.size() >= kSendersKept) {
            auto idle = std::min_element(senders_.begin(), senders_.end(),
                                         [](const auto& a, const auto& b) { return a.second.at < b.second.at; });
            senders_.erase(idle);
        }
        senders_.emplace_back(sender, Bucket{});
        return senders_.back().second.take(now, kInBurst, kInPerSecond);
    }
    void clear() { senders_.clear(); }

private:
    std::vector<std::pair<uint64_t, Bucket>> senders_;
};

// Lines that arrived, waiting for the world's next step. A world can stand still for seconds while lines keep coming: one
// sender holds at most a burst of them, so a flood never takes the others' room.
struct In {
    uint32_t connection = 0;
    uint64_t account = 0;
    std::string text;
};
class Inbox {
public:
    // False: dropped, no room for this sender.
    bool push(In in) {
        const auto held = std::count_if(lines_.begin(), lines_.end(), [&](const In& i) { return i.connection == in.connection; });
        if (lines_.size() >= kInKept || static_cast<size_t>(held) >= kInBurst) return false;
        lines_.push_back(std::move(in));
        return true;
    }
    std::vector<In> take() { return std::exchange(lines_, {}); }
    void clear() { lines_.clear(); }
    size_t size() const { return lines_.size(); }

private:
    std::vector<In> lines_;
};

// Lines waiting to leave: each owner has its own lane, the lanes take turns, and the whole queue keeps one pace.
template <class Item>
class SendQueue {
public:
    SendQueue(uint32_t burst, uint32_t per_second, size_t per_owner)
        : burst_(burst), per_second_(per_second), per_owner_(per_owner) {}

    // All of a message's lines or none of them. False: the owner has too much waiting.
    bool push(uint64_t owner, std::vector<Item> items) {
        Lane* lane = nullptr;
        for (Lane& l : lanes_)
            if (l.owner == owner) lane = &l;
        const size_t waiting = lane ? lane->items.size() : 0;
        if (items.empty() || waiting + items.size() > per_owner_) return false;
        if (!lane) {
            lanes_.push_back(Lane{owner, {}});
            lane = &lanes_.back();
        }
        for (Item& i : items) lane->items.push_back(std::move(i));
        size_ += items.size();
        return true;
    }
    bool pop(uint64_t now, Item* out) {
        if (!size_ || !pace_.take(now, burst_, per_second_)) return false;
        for (size_t step = 0; step < lanes_.size(); ++step) {
            Lane& l = lanes_[(next_ + step) % lanes_.size()];
            if (l.items.empty()) continue;
            *out = std::move(l.items.front());
            l.items.pop_front();
            --size_;
            next_ = (next_ + step + 1) % lanes_.size();
            return true;
        }
        return false;
    }
    void drop(uint64_t owner) {
        for (size_t i = lanes_.size(); i-- > 0;) {
            if (lanes_[i].owner != owner) continue;
            size_ -= lanes_[i].items.size();
            lanes_.erase(lanes_.begin() + static_cast<std::ptrdiff_t>(i));
        }
        next_ = 0;
    }
    void clear() {
        lanes_.clear();
        size_ = next_ = 0;
    }
    size_t size() const { return size_; }

private:
    struct Lane {
        uint64_t owner;
        std::deque<Item> items;
    };
    std::vector<Lane> lanes_;
    size_t size_ = 0, next_ = 0;
    uint32_t burst_, per_second_;
    size_t per_owner_;
    Bucket pace_;
};

// The lines this game sent lately: a line stamped with this player's own handle is its echo when it is one of them, and
// the server's answer when it is not (Greeneye's mods answer a line in the asker's own name).
class Sent {
public:
    void add(std::string_view line, uint64_t now) {
        if (lines_.size() >= kEchoKept) lines_.pop_front();
        lines_.emplace_back(std::string(line), now);
    }
    // True once per add().
    bool take(std::string_view line, uint64_t now) {
        while (!lines_.empty() && now > lines_.front().second && now - lines_.front().second > kEchoMs) lines_.pop_front();
        for (auto it = lines_.begin(); it != lines_.end(); ++it) {
            if (it->first != line) continue;
            lines_.erase(it);
            return true;
        }
        return false;
    }
    void clear() { lines_.clear(); }

private:
    std::deque<std::pair<std::string, uint64_t>> lines_;
};

enum class From : uint32_t { Player = 0, Echo = 1, Server = 2 };

// Who a line arriving at a game client is from. `own` = this player's connection handle (0: not known); `ours` is asked
// only for a line that could be this game's.
template <class Ours>
From from_of(uint32_t sender, uint32_t own, Ours ours) {
    if (own && sender != own) return From::Player;
    if (ours()) return From::Echo;
    return own ? From::Server : From::Player;
}

}  // namespace kiln::hidden
