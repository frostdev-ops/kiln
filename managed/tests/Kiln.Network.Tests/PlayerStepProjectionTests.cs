// SPDX-License-Identifier: MIT
using Xunit;
using Projection = Kiln.PlayerStepProjection;

namespace Kiln;

// What a server holds inside the game's step, sent to that player's game (kiln:player-step).
public sealed class PlayerStepProjectionTests
{
    private static float[] Values(int field, float low, float high)
    {
        var values = new float[Projection.Slots * 2];
        values[2 * field] = low;
        values[2 * field + 1] = high;
        return values;
    }

    private static Projection.Snapshot Decode(byte[] bytes)
    {
        var reader = new NetReader(bytes);
        return Projection.Snapshot.Decode(ref reader);
    }

    [Fact]
    public void A_message_has_a_fixed_wire_shape_and_keeps_open_ends()
    {
        var sent = new Projection.Snapshot(3, 1, 7, Values(0, 5, float.PositiveInfinity));
        var writer = new NetWriter();
        sent.Encode(writer);

        Assert.Equal(Projection.SnapshotBytes, writer.Length);
        Assert.Equal(0, writer.Length % 4);
        var read = Decode(writer.ToArray());
        Assert.Equal((3u, 1u, 7ul), (read.Entity, read.Mask, read.Revision));
        Assert.Equal(sent.LoHi, read.LoHi);
    }

    [Theory]
    [InlineData(0u, 1u, 7ul, 0f, false)]
    [InlineData(65u, 1u, 7ul, 0f, false)]
    [InlineData(1u, 0x10000u, 7ul, 0f, false)]
    [InlineData(1u, 1u, 0ul, 0f, false)]
    [InlineData(1u, 1u, 7ul, float.NaN, false)]
    [InlineData(1u, 1u, 7ul, 0f, true)]
    public void A_bad_message_is_refused(uint entity, uint mask, ulong revision, float low, bool extra)
    {
        var writer = new NetWriter();
        new Projection.Snapshot(entity, mask, revision, Values(0, low, 1)).Encode(writer);
        if (extra) writer.UInt32(0);

        Assert.Throws<NetFormatException>(() => Decode(writer.ToArray()));
    }

    [Fact]
    public void A_state_is_sent_when_it_changes_and_repeated_while_held()
    {
        var peer = new Projection.PeerState();
        ulong revisions = 0;
        var five = Values(0, 5, 5);

        var first = peer.Next(1, 1, five, 100, ref revisions);
        Assert.NotNull(first);
        peer.Sent(100, out var done);
        Assert.False(done);
        Assert.Null(peer.Next(1, 1, five, 100 + Projection.ResendMs - 1, ref revisions));

        var again = peer.Next(1, 1, five, 100 + Projection.ResendMs, ref revisions);
        Assert.Equal(first.Value.Revision, again!.Value.Revision);
        peer.Sent(100 + Projection.ResendMs, out _);

        var changed = peer.Next(1, 1, Values(0, 6, 6), 101 + Projection.ResendMs, ref revisions);
        Assert.True(changed!.Value.Revision > first.Value.Revision);
        Assert.Equal(6, changed.Value.LoHi[0]);
        Assert.Equal(5, first.Value.LoHi[0]);  // a message keeps what it said
    }

    [Fact]
    public void Nothing_held_is_said_a_few_times_and_then_forgotten()
    {
        var peer = new Projection.PeerState();
        ulong revisions = 0;
        peer.Next(1, 1, Values(0, 5, 5), 0, ref revisions);
        peer.Sent(0, out _);

        var nothing = new float[Projection.Slots * 2];
        var sent = 0;
        var done = false;
        for (var now = 1L; !done && sent < 10; now += Projection.ResendMs, sent++)
        {
            var message = peer.Next(1, 0, nothing, now, ref revisions);
            Assert.Equal(0u, message!.Value.Mask);
            peer.Sent(now, out done);
        }

        Assert.True(done);
        Assert.Equal(Projection.Clears, sent);
    }
}
