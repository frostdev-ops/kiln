// SPDX-License-Identifier: MIT
// Host test of kiln.chat's hidden lines, the pure part (hidden_lines.h): the wire form beside the lines of Greeneye's
// mods, long messages, wrong and missing parts, two channels, a flood, one sender beside the others, a sender who leaves
// half way, echoes, pacing.
//   native/services/chat/tests/hidden_lines_test.sh
#include <algorithm>
#include <cstdio>
#include <cstdlib>
#include <string>
#include <vector>

#include "../hidden_lines.h"

namespace hl = kiln::hidden;

namespace {
int g_fail = 0, g_checks = 0;
void check(bool ok, const char* what) {
    ++g_checks;
    if (!ok) ++g_fail, std::printf("FAIL %s\n", what);
}

// Parses `line` and gives it to the reassembler; true with the whole message in `out`.
bool feed(hl::Reassembler& r, uint64_t sender, const std::string& line, uint64_t now, std::string* out) {
    hl::Line l;
    if (!hl::parse(line, &l)) return false;
    if (!l.framed) {
        out->assign(l.text);
        return true;
    }
    return r.add(sender, l, now, out);
}

std::string bytes(size_t n, int seed) {
    std::string s(n, '\0');
    for (size_t i = 0; i < n; ++i) s[i] = static_cast<char>((i * 31 + static_cast<size_t>(seed)) & 0xff);
    return s;
}

void greeneye_lines() {
    // the mods' own lines, as their sources write them: channel = the first word, message = the rest, byte for byte
    struct Case {
        const char* channel;
        const char* text;
    };
    const Case cases[] = {
        {"RAD1", "S 17 100.50 20.00 -3.25 1 255 128 0 1.50 12.00 0"},
        {"RAD1", "H 17"},
        {"DSH1", "Q"},
        {"DSH1", "A 3"},
        {"/mt1", "81723 1 4294967296 0 -4294967296"},
        {"/tpi1", ""},
        {"/qdh1", ""},
        {"/ummp1", "7 A 12 34 M\xc3\xbcller's pin"},
    };
    for (const Case& c : cases) {
        const std::string line = *c.text ? std::string(c.channel) + " " + c.text : std::string(c.channel);
        const auto lines = hl::encode(c.channel, c.text, 5);
        check(lines.size() == 1 && lines[0] == line, "a text message is written as Greeneye's mods write it");
        hl::Line l;
        check(hl::parse(line, &l) && !l.framed && l.channel == c.channel && l.text == c.text,
              "a Greeneye mod's line is read with its channel and message");
    }
    // their answers reach 160, 240 and 1024 bytes: all read whole
    for (size_t n : {size_t{160}, size_t{240}, size_t{1024}}) {
        const std::string line = "tpi2 " + std::string(n - 5, 'x');
        hl::Line l;
        check(hl::parse(line, &l) && !l.framed && l.text.size() == n - 5, "a long line of a mod is read whole");
    }
    hl::Line l;
    check(!hl::parse(std::string(1025, 'a'), &l), "a line longer than the game's chat is not read");
    check(!hl::parse("", &l) && !hl::parse(" leading space", &l), "a line without a channel is not read");
    check(!hl::parse(std::string(33, 'c') + " x", &l), "a channel over 32 bytes is not read");
}

void channels() {
    check(hl::valid_channel("a") && hl::valid_channel("/mt1") && hl::valid_channel("my-mod:sync") &&
              hl::valid_channel(std::string(32, 'z')),
          "ordinary channel names are good");
    check(!hl::valid_channel("") && !hl::valid_channel("a b") && !hl::valid_channel("a\n") &&
              !hl::valid_channel("caf\xc3\xa9") && !hl::valid_channel(std::string(33, 'z')),
          "empty, spaced, unprintable and long names are not");
    check(hl::encode("a b", "x", 1).empty() && hl::encode("", "x", 1).empty(), "nothing is written on a bad channel");
    check(hl::encode("c", std::string(hl::kMaxMessage + 1, 'x'), 1).empty(), "nothing is written over the message size");
}

void long_messages() {
    for (size_t n : {size_t{1}, size_t{137}, size_t{138}, size_t{139}, size_t{1500}, hl::kMaxMessage}) {
        const std::string data = bytes(n, static_cast<int>(n));
        const auto lines = hl::encode("mymod:sync", data, 0xfffffffeu);
        check(!lines.empty() && lines.size() <= hl::kMaxParts, "binary data is split into frames");
        bool fits = true;
        for (const auto& line : lines) fits = fits && line.size() <= hl::kFrameLine && hl::printable_utf8(line);
        check(fits, "every frame is printable and at most 240 bytes");
        hl::Reassembler r;
        std::string out;
        bool done = false;
        for (size_t i = 0; i < lines.size(); ++i) {
            const bool whole = feed(r, 1, lines[i], 1000 + i, &out);
            check(whole == (i + 1 == lines.size()), "whole exactly with the last part");
            done = whole;
        }
        check(done && out == data && r.open() == 0, "the bytes come back as sent");
    }
    // text over one chat line
    const std::string text(2000, 'q');
    const auto lines = hl::encode("c", text, 2);
    hl::Reassembler r;
    std::string out;
    bool done = false;
    for (const auto& line : lines) done = feed(r, 1, line, 5, &out);
    check(lines.size() > 1 && done && out == text, "text over one chat line is split too");
    // text that looks like a frame is framed, so it arrives as it was
    const auto framed = hl::encode("c", "~1 not a frame", 3);
    check(framed.size() == 1 && framed[0] != "c ~1 not a frame", "text that looks like a frame is wrapped");
    hl::Reassembler r2;
    check(feed(r2, 1, framed[0], 5, &out) && out == "~1 not a frame", "and arrives as written");
    check(hl::encode("c", "~ 5 is about five", 4)[0] == "c ~ 5 is about five", "a tilde in text stays plain");
    // any order
    const std::string data = bytes(600, 9);
    auto parts = hl::encode("c", data, 8);
    hl::Reassembler r3;
    done = false;
    for (size_t i = parts.size(); i-- > 0;) done = feed(r3, 1, parts[i], 5, &out);
    check(done && out == data, "parts in any order");
}

void wrong_and_missing_parts() {
    const std::string data = bytes(600, 3);
    const auto parts = hl::encode("c", data, 7);
    check(parts.size() > 3, "the test message has several parts");
    std::string out;
    {
        hl::Reassembler r;
        for (size_t i = 0; i < parts.size(); ++i)
            if (i != 2) check(!feed(r, 1, parts[i], 100, &out), "a missing part: nothing is delivered");
        check(r.open() == 1 && r.bytes_of(1) < data.size(), "the rest waits");
        r.expire(100 + hl::kIdleMs + 1);
        check(r.open() == 0 && r.dropped() == 1, "and is dropped after half a minute");
    }
    {
        hl::Reassembler r;
        feed(r, 1, parts[0], 100, &out);
        check(!feed(r, 1, parts[0], 101, &out) && r.open() == 1, "the same part twice counts once");
        feed(r, 1, "c ~1 7 1/4 AAAA", 102, &out);
        check(r.open() == 0, "another content for a part drops the message");
        feed(r, 1, parts[0], 103, &out);
        feed(r, 1, "c ~1 7 2/9 AAAA", 104, &out);
        check(r.open() == 0, "another part count drops the message");
    }
    hl::Line l;
    for (const char* bad : {"c ~1 7 0/3 AAAA", "c ~1 7 4/3 AAAA", "c ~1 7 1/129 AAAA", "c ~1 7 1/0 AAAA",
                            "c ~1 7 1/2 AAA", "c ~1 7 1/2 AA=A", "c ~1 7 1/2 A===", "c ~1 7 1/2 ", "c ~1 7 1/2",
                            "c ~1 123456789 1/2 AAAA", "c ~1 g 1/2 AAAA", "c ~1 7 1/2 AAAA ", "c ~2 7 1/2 AAAA",
                            "c ~1 7 1/1000 AAAA"})
        check(!hl::parse(bad, &l), bad);
}

void two_channels_and_two_senders() {
    const std::string a = bytes(500, 1), b = bytes(500, 2), c = bytes(500, 3);
    const auto pa = hl::encode("one", a, 1), pb = hl::encode("two", b, 1), pc = hl::encode("one", c, 1);
    hl::Reassembler r;
    std::string out;
    int done = 0;
    for (size_t i = 0; i < pa.size(); ++i) {
        if (feed(r, 1, pa[i], 10, &out)) ++done, check(out == a, "channel one of sender 1");
        if (feed(r, 1, pb[i], 10, &out)) ++done, check(out == b, "channel two of sender 1, the same number");
        if (feed(r, 2, pc[i], 10, &out)) ++done, check(out == c, "channel one of sender 2, the same number");
    }
    check(done == 3, "interleaved messages all arrive");
}

void memory_caps_and_leaving() {
    const std::string data = bytes(hl::kMaxMessage, 4);
    std::string out;
    hl::Reassembler r;
    // one sender starting message after message: at most four stay, never more than two messages' bytes
    for (uint32_t id = 0; id < 20; ++id) {
        const auto parts = hl::encode("c", data, id);
        for (size_t i = 0; i + 1 < parts.size(); ++i) feed(r, 1, parts[i], 10 + id, &out);
        check(r.open() <= hl::kOpenPerSender && r.bytes_of(1) <= hl::kBytesPerSender, "one sender stays under its caps");
    }
    for (uint64_t sender = 2; sender < 100; ++sender) feed(r, sender, hl::encode("c", data, 1)[0], 100, &out);
    check(r.open() == hl::kOpenInAll, "all senders together stay under the cap");
    r.clear();
    check(r.open() == 0, "a new world starts empty");
    // a sender who leaves half way takes its parts along; another's stay, and its own late parts start nothing whole
    const auto parts = hl::encode("c", data, 2);
    feed(r, 5, parts[0], 200, &out);
    feed(r, 6, parts[0], 200, &out);
    r.forget([](uint64_t sender) { return sender == 5; });
    check(r.open() == 1 && r.bytes_of(5) == 0 && r.bytes_of(6) > 0, "a sender who leaves takes its half messages along");
    bool whole = false;
    for (size_t i = 1; i < parts.size(); ++i) whole = whole || feed(r, 5, parts[i], 201, &out);
    check(!whole, "the rest of a message whose start is gone is never delivered");
}

void room_beside_others() {
    // senders who each hold all they may push out their own halves, never the one an earlier sender waits to complete
    const std::string data = bytes(300, 6);
    const auto parts = hl::encode("c", data, 1);
    std::string out;
    hl::Reassembler r;
    feed(r, 1, parts[0], 10, &out);
    for (uint32_t id = 0; id < hl::kOpenPerSender; ++id)
        for (uint64_t sender = 2; sender < 40; ++sender) feed(r, sender, hl::encode("c", data, id)[0], 20 + id, &out);
    check(r.open() == hl::kOpenInAll, "the crowd fills the room");
    bool whole = false;
    for (size_t i = 1; i < parts.size(); ++i) whole = feed(r, 1, parts[i], 50, &out);
    check(whole && out == data, "a quiet sender's half message survives the crowd");

    // the world stands still: one sender's lines take no one else's room
    hl::Inbox in;
    size_t kept = 0;
    for (int i = 0; i < 5000; ++i) kept += in.push({1, 11, "c x"});
    check(kept == hl::kInBurst, "one sender holds at most a burst of waiting lines");
    for (uint32_t c = 2; c <= 16; ++c)
        for (size_t i = 0; i < hl::kInBurst; ++i) kept += in.push({c, 12, "c y"});
    check(kept == hl::kInKept && !in.push({17, 13, "c z"}), "a full server's players all have their own; more is dropped");
    check(in.take().size() == hl::kInKept && in.size() == 0 && in.push({1, 11, "c x"}), "the next step takes them all");
}

void who_left() {
    hl::Present p;
    p.heard(5, 500);
    p.heard(6, 600);
    auto here = [](std::vector<uint64_t> accounts) {
        return [accounts](uint64_t a) { return std::find(accounts.begin(), accounts.end(), a) != accounts.end(); };
    };
    check(p.left(here({500})).empty(), "a sender the list never had has not left");
    p.heard(5, 500);
    check(p.left(here({500})).empty() && p.left(here({})) == std::vector<uint32_t>{5}, "one it had, and has no more, has");
    check(p.left(here({})).empty(), "once");
    p.heard(5, 500);
    check(p.left(here({})).empty(), "who comes back starts anew");
}

void flood() {
    hl::Flood f;
    uint32_t took = 0;
    for (int i = 0; i < 10000; ++i) took += f.take(1, 1000);
    check(took == hl::kInBurst, "a burst is cut at 192 lines");
    check(f.take(2, 1000), "another sender is not held back by it");
    static_assert(hl::kInPerSecond >= hl::kServerPerSecond && hl::kInBurst >= hl::kServerBurst + hl::kClientBurst,
                  "what a Kiln server sends one player, beside its echoes, is no flood");
    took = 0;
    for (uint64_t t = 1001; t <= 2000; ++t) took += f.take(1, t);
    check(took >= hl::kInPerSecond - 1 && took <= hl::kInPerSecond, "then 64 a second");
    for (uint64_t sender = 10; sender < 500; ++sender) f.take(sender, 3000);
    check(f.take(1, 3000), "many senders: the table stays bounded and works");
}

void pacing() {
    const auto longest = hl::encode(std::string(hl::kMaxChannel, 'c'), bytes(hl::kMaxMessage, 1), 0xffffffffu);
    check(longest.size() <= hl::kClientWaiting && 64 * longest.size() <= hl::kServerWaiting,
          "the longest message fits one mod's room, on a server one to each of 64 players");
    hl::SendQueue<int> q(hl::kClientBurst, hl::kClientPerSecond, hl::kClientWaiting);
    check(q.push(1, std::vector<int>(100, 1)), "a mod queues 100 lines");
    check(!q.push(1, std::vector<int>(hl::kClientWaiting - 99, 1)) && q.size() == 100, "a message that does not fit is refused whole");
    check(q.push(2, std::vector<int>(4, 2)), "another mod has its own room");
    int v = 0, ones = 0, twos = 0;
    std::vector<int> order;
    while (q.pop(1000, &v)) order.push_back(v);
    check(order.size() == hl::kClientBurst, "four lines at once");
    check(order.size() >= 2 && order[0] == 1 && order[1] == 2, "mods take turns");
    for (uint64_t t = 1001; t <= 2000; ++t)
        while (q.pop(t, &v)) (v == 1 ? ones : twos) += 1;
    check(ones + twos >= static_cast<int>(hl::kClientPerSecond) - 1 && ones + twos <= static_cast<int>(hl::kClientPerSecond),
          "then eight a second");
    check(q.push(2, std::vector<int>(3, 2)), "the other mod queues three more");
    q.drop(1);
    check(q.size() == 3, "a mod that goes takes its lines along");
    int left = 0;
    while (q.pop(100000, &v)) check(v == 2, "only the other mod's lines are left"), ++left;
    check(left == 3 && q.size() == 0, "and they all leave");
    check(!q.push(3, {}), "nothing to send is refused");
}

void echoes() {
    hl::Sent sent;
    sent.add("DSH1 Q", 100);
    auto ours = [&](const char* line, uint64_t now) { return [&sent, line, now] { return sent.take(line, now); }; };
    check(hl::from_of(9, 7, ours("DSH1 Q", 200)) == hl::From::Player, "another player's line, even one like ours");
    check(hl::from_of(7, 7, ours("DSH1 A 3", 200)) == hl::From::Server, "our stamp on a line we did not send: the server answered");
    check(hl::from_of(7, 7, ours("DSH1 Q", 200)) == hl::From::Echo, "our own line coming back");
    check(hl::from_of(7, 7, ours("DSH1 Q", 201)) == hl::From::Server, "only once");
    sent.add("x y", 100);
    check(sent.take("x y", 90), "a clock read a moment before the line was kept forgets nothing");
    sent.add("x y", 100);
    check(hl::from_of(7, 7, ours("x y", 100 + hl::kEchoMs + 1)) == hl::From::Server, "a line is forgotten after a minute");
    check(hl::from_of(7, 0, ours("never sent", 5)) == hl::From::Player, "own handle unknown: not guessed");
    for (size_t i = 0; i < hl::kEchoKept + 10; ++i) sent.add("l" + std::to_string(i), 5);
    check(!sent.take("l0", 6) && sent.take("l" + std::to_string(hl::kEchoKept + 9), 6), "the memory is bounded");
}
}  // namespace

int main() {
    greeneye_lines();
    channels();
    long_messages();
    wrong_and_missing_parts();
    two_channels_and_two_senders();
    memory_caps_and_leaving();
    room_beside_others();
    who_left();
    flood();
    pacing();
    echoes();
    std::printf("hidden_lines_test: %d checks, %d failed\n", g_checks, g_fail);
    return g_fail ? 1 : 0;
}
