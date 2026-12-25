// SPDX-License-Identifier: MIT
using System.Text;
using Xunit;

namespace Kiln.Api.Tests;

public sealed class CommandIndexProtocolTests
{
    internal static readonly CommandIndexArgument Argument = new("amount", "whole number 1..1000", "Amount", 3, "10", ["one", "two"]);
    internal static readonly CommandIndexEntry Entry = new("zone", ["z"], "Manage café zones", "zone.mod", "Zone Mod", ["zone create <amount>"], [Argument]);
    private static CommandIndexReply Reply(CommandIndexEntry? entry = null) => new(42, true, "/", [entry ?? Entry]);
    private static byte[] Encode(CommandIndexReply reply)
    {
        var w = new NetWriter(); CommandIndexReply.Encode(reply, w); return w.ToArray();
    }
    private static CommandIndexReply Decode(byte[] data) { var r = new NetReader(data); return CommandIndexReply.Decode(ref r); }
    private static byte[] Unchecked(CommandIndexReply reply)
    {
        var w = new NetWriter().UInt32(reply.Id).Byte(reply.Truncated ? (byte)1 : (byte)0).String(reply.Prefix).UInt16((ushort)reply.Commands.Length);
        foreach (var c in reply.Commands) CommandIndexProtocol.Write(c, w);
        return w.ToArray();
    }
    [Fact]
    public void Round_trip_preserves_every_field_and_request()
    {
        var original = Encode(Reply());
        Assert.Equal(original, Encode(Decode(original)));
        Assert.Equal(CommandIndexProtocol.Size(Reply()), original.Length);
        var w = new NetWriter(); CommandIndexRequest.Encode(new(123), w);
        Assert.Equal(new byte[] { 123, 0, 0, 0 }, w.ToArray());
        var r = new NetReader(w.WrittenSpan); Assert.Equal(123u, CommandIndexRequest.Decode(ref r).Id);
    }
    public static IEnumerable<object[]> TextCaps()
    {
        yield return ["prefix", 8]; yield return ["name", 48]; yield return ["alias", 48];
        yield return ["description", 256]; yield return ["modId", 64]; yield return ["modName", 64];
        yield return ["usage", 256]; yield return ["argName", 48]; yield return ["kind", 128];
        yield return ["argDescription", 256]; yield return ["default", 64]; yield return ["option", 48];
    }
    private static CommandIndexReply WithText(string field, string text)
    {
        var c = Entry;
        var a = Argument;
        c = field switch { "name" => c with { Name = text }, "alias" => c with { Aliases = [text] },
            "description" => c with { Description = text }, "modId" => c with { ModId = text },
            "modName" => c with { ModName = text }, "usage" => c with { Usage = [text] }, _ => c };
        a = field switch { "argName" => a with { Name = text }, "kind" => a with { Kind = text },
            "argDescription" => a with { Description = text }, "default" => a with { Default = text },
            "option" => a with { Options = [text] }, _ => a };
        c = c with { Arguments = [a] };
        return Reply(c) with { Prefix = field == "prefix" ? text : "/" };
    }
    [Theory, MemberData(nameof(TextCaps))]
    public void Every_text_cap_is_enforced_in_bytes_on_both_sides(string field, int cap)
    {
        var at = WithText(field, new string('é', cap / 2));
        Assert.Equal(Encode(at), Encode(Decode(Encode(at))));
        var over = WithText(field, new string('é', cap / 2) + "x");
        Assert.Throws<NetFormatException>(() => Encode(over));
        Assert.Throws<NetFormatException>(() => Decode(Unchecked(over)));
        foreach (var bad in new[] { "x\ny", "x\ty", "x\0y", "x\u0085y", "bad" + (char)0xD800 })
            Assert.Throws<NetFormatException>(() => Encode(WithText(field, bad)));
        foreach (var bad in new[] { "x\ny", "x\ty", "x\0y", "x\u0085y" })
            Assert.Throws<NetFormatException>(() => Decode(Unchecked(WithText(field, bad))));
    }
    [Theory]
    [InlineData("commands", 512)] [InlineData("aliases", 8)] [InlineData("usage", 12)]
    [InlineData("arguments", 16)] [InlineData("options", 32)]
    public void Every_count_cap_is_enforced(string field, int cap)
    {
        CommandIndexReply Make(int count)
        {
            var c = Entry with { Aliases = [], Arguments = [], Usage = [], Description = "" };
            if (field == "commands") return Reply() with { Commands = Enumerable.Repeat(c, count).ToArray() };
            c = field switch {
                "aliases" => c with { Aliases = Enumerable.Repeat("a", count).ToArray() },
                "usage" => c with { Usage = Enumerable.Repeat("a", count).ToArray() },
                "arguments" => c with { Arguments = Enumerable.Repeat(Argument, count).ToArray() },
                _ => c with { Arguments = [Argument with { Options = Enumerable.Repeat("a", count).ToArray() }] },
            };
            return Reply(c);
        }
        Assert.Equal(Encode(Make(cap)), Encode(Decode(Encode(Make(cap)))));
        Assert.Throws<NetFormatException>(() => Encode(Make(cap + 1)));
        Assert.Throws<NetFormatException>(() => Decode(Unchecked(Make(cap + 1))));
    }
    [Theory]
    [InlineData(new byte[] { 0xC0, 0xAF })] [InlineData(new byte[] { 0xED, 0xA0, 0x80 })]
    [InlineData(new byte[] { 0x80 })] [InlineData(new byte[] { 0xF4, 0x90, 0x80, 0x80 })]
    public void Malformed_utf8_is_rejected(byte[] invalid)
    {
        var w = new NetWriter().UInt32(1).Byte(0).Bytes(invalid).UInt16(0);
        Assert.Throws<NetFormatException>(() => Decode(w.ToArray()));
    }
    [Theory]
    [InlineData(new byte[] { 0x80, 0 })]
    [InlineData(new byte[] { 0x80, 0x80, 0 })]
    [InlineData(new byte[] { 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 2 })]
    public void Overlong_and_overflowing_string_lengths_are_refused(byte[] length)
    {
        var w = new NetWriter().UInt32(1).Byte(0).Raw(length).UInt16(0);
        Assert.Throws<NetFormatException>(() => Decode(w.ToArray()));
    }

    [Fact]
    public void Whole_message_bounds_flags_and_trailing_data_are_rejected()
    {
        var big = Reply() with { Commands = Enumerable.Repeat(Entry with { Description = new string('x', 256) }, 512).ToArray() };
        var writer = new NetWriter();
        Assert.Throws<NetFormatException>(() => CommandIndexReply.Encode(big, writer));
        Assert.Equal(0, writer.Length);
        Assert.Throws<NetFormatException>(() => Decode(Unchecked(big)));
        var encoded = Encode(Reply());
        for (var i = 0; i < encoded.Length; i++) Assert.Throws<NetFormatException>(() => Decode(encoded[..i]));
        // up to 3 zero bytes are the transport's padding (kiln#448); anything else after the list is refused
        for (var zeros = 1; zeros <= 3; zeros++) Assert.Equal(encoded, Encode(Decode([.. encoded, .. new byte[zeros]])));
        Assert.Throws<NetFormatException>(() => Decode([.. encoded, 1]));
        Assert.Throws<NetFormatException>(() => Decode([.. encoded, 0, 0, 0, 0]));
        encoded[4] = 2;
        Assert.Throws<NetFormatException>(() => Decode(encoded));
        Assert.Throws<NetFormatException>(() => Encode(Reply(Entry with { Arguments = [Argument with { Flags = 4 }] })));
        Assert.Throws<NetFormatException>(() => Decode(Unchecked(Reply(Entry with { Arguments = [Argument with { Flags = 4 }] }))));
    }
    [Fact]
    public void Exactly_64_KiB_round_trips_but_one_more_byte_is_refused()
    {
        var entries = Enumerable.Repeat(new CommandIndexEntry("x", [], "", "", "", [], []), 512).ToArray();
        var reply = new CommandIndexReply(1, false, "/", entries);
        var remaining = 65536 - CommandIndexProtocol.Size(reply);
        var i = 0;
        while (remaining > 0)
        {
            var length = Math.Min(256, remaining >= 129 ? remaining - 1 : Math.Min(127, remaining));
            entries[i] = entries[i] with { Description = new string('x', length) };
            remaining -= length + (length >= 128 ? 1 : 0); i++;
        }
        var bytes = Encode(reply);
        Assert.Equal(65536, bytes.Length); Assert.Equal(bytes, Encode(Decode(bytes)));
        entries[i] = entries[i] with { Description = "x" };
        Assert.Equal(65537, CommandIndexProtocol.Size(reply));
        Assert.Throws<NetFormatException>(() => Encode(reply));
        Assert.Throws<NetFormatException>(() => Decode(Unchecked(reply)));
    }

    [Fact]
    public void Shortening_preserves_scalar_boundaries_and_reports_changes()
    {
        var cut = false;
        Assert.Equal("é😀", CommandIndexProtocol.Shorten("é😀z", 6, ref cut)); Assert.True(cut);
        cut = false; Assert.Equal("é", CommandIndexProtocol.Shorten("é😀", 5, ref cut)); Assert.True(cut);
        cut = false; Assert.Equal("a b", CommandIndexProtocol.Shorten("a\nb", 8, ref cut)); Assert.True(cut);
        cut = false; Assert.Equal("é😀", CommandIndexProtocol.Shorten("é😀", 6, ref cut)); Assert.False(cut);
    }
}
