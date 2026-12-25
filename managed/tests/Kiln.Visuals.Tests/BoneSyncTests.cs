// SPDX-License-Identifier: MIT
// kiln:bones (0.2.0-dev.33.34): the frames round trip, a bad one changes nothing, a late joiner is in step, and without
// kiln.net nothing is sent.
using System.Buffers.Binary;
using Kiln;
using Xunit;

namespace VisualsTests;

[Collection("VisualsRuntime")]
public sealed class BoneSyncTests : IDisposable
{
    private readonly FakeBoneHost _host = new();
    private readonly RecordingSink _own = new(), _player = new();
    private static readonly EntityId P = new(10);

    public BoneSyncTests()
    {
        BoneCatalog.Reset();
        BoneRuntime.Reset(_host);
        (BoneSinks.Own, BoneSinks.Player) = (_own, _player);
    }

    public void Dispose()
    {
        (BoneSinks.Own, BoneSinks.Player) = (null, null);
        BoneCatalog.Reset();
        BoneRuntime.Reset();
        BoneSync.Reset();
    }

    private static readonly BoneWireEntity[] Two =
    [
        new(10, [new BoneWireClip(7, 1500, 0, 0.5f, 1, float.NaN, 0.2f), new BoneWireClip(8, 20, 5, 1, 0, 0.25f, 0)]),
        new(11, [new BoneWireClip(7, 0, 0, 1, 2, float.NaN, 1)]),
    ];

    // kiln.net hands a frame over in whole words
    private static byte[] Padded(byte[] b) => [.. b, .. new byte[(4 - b.Length % 4) % 4]];

    [Fact]
    public void Snapshot_set_and_clear_round_trip()
    {
        foreach (var (frames, snapshot) in new[]
                 {
                     (BoneWire.EncodeSnapshot(Two, BoneWire.MaxMessageBytes), true),
                     (BoneWire.EncodeSet(Two, BoneWire.MaxMessageBytes), false),
                 })
        {
            var frame = Assert.Single(frames);
            Assert.Equal(BoneWire.HeaderBytes + 2 * BoneWire.EntityBytes + 3 * BoneWire.ClipBytes, frame.Length);
            Assert.True(BoneWire.TryDecodeLists(Padded(frame), snapshot, out var reset, out var entities));
            Assert.Equal(snapshot, reset);
            Assert.Equal(Two.Select(e => e.Entity), entities.Select(e => e.Entity));
            Assert.Equal(Two.SelectMany(e => e.Clips), entities.SelectMany(e => e.Clips));
        }
        var clear = Assert.Single(BoneWire.EncodeClear([10, 11], BoneWire.MaxMessageBytes));
        Assert.True(BoneWire.TryDecodeClear(Padded(clear), out var gone));
        Assert.Equal([10u, 11u], gone);
    }

    [Fact]
    public void A_character_is_never_split_over_two_frames()
    {
        var one = BoneWire.HeaderBytes + BoneWire.EntityBytes + 2 * BoneWire.ClipBytes;
        var frames = BoneWire.EncodeSnapshot(Two, one);
        Assert.Equal(2, frames.Count);
        Assert.True(BoneWire.TryDecodeLists(frames[0], true, out var first, out var a));
        Assert.True(BoneWire.TryDecodeLists(frames[1], true, out var second, out var b));
        Assert.True(first);
        Assert.False(second);                       // only the first frame of a snapshot drops what the client held
        Assert.Equal(2, Assert.Single(a).Clips.Count);
        Assert.Single(Assert.Single(b).Clips);
    }

    private byte[] ServerFrame()
    {
        var walk = BoneEntries.Clip("m", "walk");
        Assert.True(BoneRuntime.StartClip(P, walk, null));
        return _host.Broadcasts.Last(x => x.Message == BoneWire.MsgSet).Body;
    }

    private void Join()
    {
        (_host.IsServer, _host.ServerWorldSession) = (false, 0);
        BoneRuntime.Reset(_host);
        _player.Clip.Clear();
        _host.Raised.Clear();                       // what the server raised is not the joined PC's
    }

    [Fact]
    public void Bad_frames_change_nothing()
    {
        var good = ServerFrame();
        Join();
        Assert.True(BoneRuntime.OnFrame(true, BoneWire.MsgSet, good));
        var held = Assert.Single(_player.Clip[10]);
        var calls = _player.Calls;

        byte[] Changed(int at, byte value)
        {
            var b = (byte[])good.Clone();
            b[at] = value;
            return b;
        }
        byte[] Number(int at, float value)
        {
            var b = (byte[])good.Clone();
            BinaryPrimitives.WriteSingleLittleEndian(b.AsSpan(at), value);
            return b;
        }
        const int clip = BoneWire.HeaderBytes + BoneWire.EntityBytes;
        var bad = new List<byte[]>
        {
            good[..^4], (byte[])[.. good, 0, 0, 0, 0],   // cut off, and more than the padding
            Changed(0, 2),                           // another format
            Changed(BoneWire.HeaderBytes, 0),        // character 0
            Number(clip + 12, float.NaN),            // weight
            Number(clip + 16, -1),                   // speed
            Number(clip + 20, 2),                    // place
            Number(clip + 24, -1),                   // fade
        };
        foreach (var frame in bad) Assert.False(BoneRuntime.OnFrame(true, BoneWire.MsgSet, frame));
        Assert.False(BoneRuntime.OnFrame(true, 9, good));
        Assert.False(BoneRuntime.OnFrame(false, BoneWire.MsgSet, good));     // never from a client
        Assert.False(BoneRuntime.OnFrame(true, BoneWire.MsgClear, good));

        Assert.Equal(calls, _player.Calls);
        Assert.Equal(held, Assert.Single(_player.Clip[10]));
        Assert.Equal("m:walk", Assert.Single(CharacterBones.Playing(P)).Clip);
    }

    [Fact]
    public void A_host_takes_no_frame()
    {
        var good = ServerFrame();
        var calls = _player.Calls;
        Assert.False(BoneRuntime.OnFrame(true, BoneWire.MsgSet, good));
        Assert.Equal(calls, _player.Calls);
    }

    [Fact]
    public void A_late_joiner_is_in_step()
    {
        var walk = BoneEntries.Clip("m", "walk");
        var wave = BoneEntries.Clip("m", "wave", order: 1);
        Assert.True(BoneRuntime.StartClip(P, walk, null));
        _host.NowMs += 3000;
        Assert.True(BoneRuntime.StartClip(P, wave, new BonePlayOptions { Place = 0.5f }));
        _host.NowMs += 1000;
        Assert.True(BoneRuntime.StopClip(P, wave, 2));
        _host.NowMs += 500;
        var peer = new object();
        BoneRuntime.SendSnapshot(peer);
        var frame = Assert.Single(_host.Sent);
        Assert.Same(peer, frame.Peer);
        Assert.Equal(BoneWire.MsgSnapshot, frame.Message);

        Join();
        _host.NowMs = 900_000;                      // the joined PC's own clock
        Assert.True(BoneRuntime.OnFrame(true, BoneWire.MsgSnapshot, frame.Body));
        var rows = _player.Clip[10];
        Assert.Equal(2, rows.Count);
        Assert.Equal((walk.Number, 900_000L - 4500, 0L), (rows[0].Clip, rows[0].StartMs, rows[0].EndMs));
        Assert.Equal((wave.Number, 900_000L - 1500, 900_000L - 500), (rows[1].Clip, rows[1].StartMs, rows[1].EndMs));
        Assert.Equal((0.5f, 2f), (rows[1].Place, rows[1].FadeOut));
        Assert.Equal("m:walk", Assert.Single(CharacterBones.Playing(P)).Clip);   // an ending clip isn't listed

        // the same list again a moment later, a little off by the trip: the clip doesn't jump
        _host.NowMs += 100;
        Assert.True(BoneRuntime.OnFrame(true, BoneWire.MsgSet, BoneWire.EncodeSet(
            [new BoneWireEntity(10, [new BoneWireClip(walk.Number, 4650, 0, 1, 1, float.NaN, 0.2f)])], BoneWire.MaxMessageBytes)[0]));
        Assert.Equal(900_000L - 4500, Assert.Single(_player.Clip[10]).StartMs);
        BoneRuntime.ClientTick();
        Assert.Equal(["started m:walk"], _host.Events());
    }

    [Fact]
    public void A_clear_and_a_disconnect_empty_the_sinks()
    {
        var good = ServerFrame();
        Join();
        Assert.True(BoneRuntime.OnFrame(true, BoneWire.MsgSet, good));
        Assert.True(BoneRuntime.OnFrame(true, BoneWire.MsgClear, BoneWire.EncodeClear([10], BoneWire.MaxMessageBytes)[0]));
        Assert.Empty(_player.Clip[10]);
        BoneRuntime.ClientTick();
        Assert.Equal(["started m:walk", "ended m:walk"], _host.Events());

        Assert.True(BoneRuntime.OnFrame(true, BoneWire.MsgSet, good));
        BoneRuntime.Disconnected();
        Assert.Empty(_player.Clip[10]);
        Assert.Empty(CharacterBones.Playing(P));
    }

    [Fact]
    public void A_dedicated_server_sends_lists_and_draws_nothing()
    {
        _host.IsClient = false;
        ServerFrame();
        Assert.Equal(0, _own.Calls + _player.Calls);
    }

    [Fact]
    public void Without_kiln_net_the_live_channel_sends_nothing_and_throws_nothing()
    {
        BoneRuntime.Reset();                        // the live game: here with no service at all
        BoneSync.EnsureStarted();
        BoneSync.LiveHost.Instance.Broadcast(BoneWire.MsgSet, [1, 0, 0, 0]);
        BoneSync.LiveHost.Instance.Send(new object(), BoneWire.MsgSet, [1, 0, 0, 0]);
    }
}
