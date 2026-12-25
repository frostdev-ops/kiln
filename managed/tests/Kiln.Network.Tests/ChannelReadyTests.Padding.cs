// SPDX-License-Identifier: MIT
// kiln#448: the game's transport pads every frame to a multiple of 4 bytes, and the engine cuts that only from a fragmented
// message, so a message of one frame and of exactly a size limit arrives up to 3 zero bytes over the limit. It was dropped.
using Xunit;

namespace Kiln.Network.Tests;

public sealed partial class ChannelReadyTests
{
    private NetChannel OpenRaw(string name, int limit, List<byte[]> got)
    {
        var ch = NetEngine.Open(name, "1", required: false, maxMessageBytes: limit).OnRaw((_, _, body) => got.Add(body.ToArray()));
        _opened.Add(ch);
        return ch;
    }

    [Theory]
    [InlineData(0, 57)]    // the channel's limit
    [InlineData(1027, 0)]  // network.json's maxMessageBytes
    public void A_padded_message_of_exactly_a_limit_is_taken_and_cut_to_it(int configLimit, int channelLimit)
    {
        if (configLimit != 0) NetEngine.UseConfigForTests(new NetworkConfig { MaxMessageBytes = configLimit });
        _loop.Pad = true;
        Hosting(false, 0x81);
        var got = new List<byte[]>();
        var ch = OpenRaw("test:limit", channelLimit, got);
        var p = Join();
        var exact = Enumerable.Repeat((byte)7, channelLimit != 0 ? channelLimit : configLimit).ToArray();
        Assert.True(ch.SendRaw(NetEngine.ServerLink!, 1, exact));
        Assert.True(ch.SendRaw(p, 1, exact));
        _loop.Pump();
        Assert.Equal(2, got.Count);
        Assert.All(got, body => Assert.Equal(exact, body));
    }

    [Fact]
    public void Anything_but_the_padding_over_a_channels_limit_is_still_refused()
    {
        _loop.Pad = true;
        Hosting(false, 0x81);
        var got = new List<byte[]>();
        var odd = OpenRaw("test:odd", 57, got);
        var even = OpenRaw("test:even", 56, got);
        var p = Join();
        Assert.True(odd.SendRaw(NetEngine.ServerLink!, 1, [.. new byte[57], 1]));  // a byte of content over
        Assert.True(odd.SendRaw(p, 1, [.. new byte[57], 1]));
        Assert.True(even.SendRaw(NetEngine.ServerLink!, 1, new byte[60]));         // 4 zero bytes over
        Assert.True(even.SendRaw(p, 1, new byte[60]));
        _loop.Pump();
        Assert.Empty(got);
    }
}
