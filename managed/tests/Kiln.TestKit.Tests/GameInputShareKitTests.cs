// SPDX-License-Identifier: MIT
// GameInput.Share and GameInput.Shares (since 1.0) on the kit's kiln.ui.input: what a share sends and who decides, every end
// of a share (the mod's, its window's, each the game has, the mod's unload, an Update that throws), and the refusals. The
// game's side (what the game reads under a share) is the native tests' (native/services/ui/tests/input_share_test.cpp and
// window_input).
using System.Numerics;
using Xunit;

namespace Kiln.TestKit.Tests;

[Collection("UiInputFake")]
public sealed unsafe class GameInputShareKitTests
{
    private sealed class ShareMod : Mod;

    private static GameInputShare Take(KilnHarness kiln, ModHandle mod, GameInputChannels take, List<GameInputShareEnd>? ends = null,
        UiWindow? window = null, Func<GameInputFilter, GameInputFilter>? update = null) =>
        kiln.As(mod, () => GameInput.Share(new()
        {
            Take = take, Window = window, Update = update, OnEnd = ends == null ? null : ends.Add, DisplayName = take.ToString(),
        }));

    private static (KilnHarness, ModHandle) Start()
    {
        var kiln = new KilnHarness(new KilnHarnessOptions { Side = HarnessSide.HostingClient });
        var mod = kiln.Load<ShareMod>(new ModManifest("share-kit"));
        kiln.Step();
        return (kiln, mod);
    }

    [Fact]
    public void AShareIsListedWithItsValuesAndGivenBack()
    {
        var (kiln, mod) = Start();
        using var _ = kiln;
        var ends = new List<GameInputShareEnd>();
        var filter = new GameInputFilter { MouseLook = 0.5f, Movement = new Vector2(0, 1) };
        var share = kiln.As(mod, () => GameInput.Share(new()
        {
            Take = GameInputChannels.MouseLook | GameInputChannels.Movement, Filter = filter, DisplayName = "Casting",
            OnEnd = ends.Add,
        }));
        Assert.True(share.Ok && share.Active && share.Reason == null);
        Assert.Equal(("Casting", GameInputShareEnd.None), (share.DisplayName, share.Ended));
        var info = Assert.Single(kiln.Run(() => GameInput.Shares));
        Assert.Equal(("share-kit", "Casting", share.Take, share.Take, false), (info.ModId, info.DisplayName, info.Take, info.Deciding, info.Suspended));
        Assert.Equal(filter, info.Filter);

        var next = filter with { Movement = new Vector2(-1, 0) };
        Assert.True(kiln.As(mod, () => share.Set(next)));
        Assert.Equal(next, Assert.Single(kiln.Run(() => GameInput.Shares)).Filter);
        Assert.Throws<ArgumentException>(() => share.Set(next with { MouseLook = 5 }));

        kiln.As(mod, share.Dispose);
        kiln.As(mod, share.Dispose);
        Assert.Equal([GameInputShareEnd.Closed], ends);
        Assert.False(share.Active);
        Assert.False(share.Set(next));
        Assert.Empty(kiln.Run(() => GameInput.Shares));
    }

    [Fact]
    public void TheNewestShareOfAChannelDecidesAndAWholePadIsAboveSticks()
    {
        var (kiln, mod) = Start();
        using var _ = kiln;
        var other = kiln.Load<ShareMod>(new ModManifest("share-kit-two"));
        var first = Take(kiln, mod, GameInputChannels.LeftStick | GameInputChannels.MouseLook);
        var second = Take(kiln, other, GameInputChannels.MouseLook);
        var list = kiln.Run(() => GameInput.Shares);
        Assert.Equal(["share-kit", "share-kit-two"], list.Select(s => s.ModId!));
        Assert.Equal((GameInputChannels.LeftStick, GameInputChannels.MouseLook), (list[0].Deciding, list[1].Deciding));

        var pad = Take(kiln, mod, GameInputChannels.Controller);
        list = kiln.Run(() => GameInput.Shares);
        Assert.Equal((GameInputChannels.None, GameInputChannels.Controller), (list[0].Deciding, list[2].Deciding));

        kiln.As(mod, pad.Dispose);
        kiln.As(other, second.Dispose);
        Assert.Equal(first.Take, Assert.Single(kiln.Run(() => GameInput.Shares)).Deciding);
    }

    [Theory]
    [InlineData(GameInputShareEnd.FocusLost)]
    [InlineData(GameInputShareEnd.WorldChanged)]
    [InlineData(GameInputShareEnd.ScreenChanged)]
    [InlineData(GameInputShareEnd.Death)]
    [InlineData(GameInputShareEnd.Escape)]
    [InlineData(GameInputShareEnd.MenuHeld)]
    public void EveryEndOfTheGameGivesBackAndTellsTheModOnce(GameInputShareEnd why)
    {
        var (kiln, mod) = Start();
        using var _ = kiln;
        var ends = new List<GameInputShareEnd>();
        var share = Take(kiln, mod, why switch
        {
            GameInputShareEnd.Escape or GameInputShareEnd.ScreenChanged => GameInputChannels.Mouse,
            GameInputShareEnd.MenuHeld => GameInputChannels.Controller,
            _ => GameInputChannels.Movement | GameInputChannels.RightStick,
        }, ends);
        switch (why)
        {
            case GameInputShareEnd.FocusLost: kiln.Input.FocusLost(); break;
            case GameInputShareEnd.WorldChanged: kiln.Input.WorldChange(); break;
            default: kiln.Input.EndShares(why); break;
        }
        kiln.Input.FocusLost();
        Assert.Equal([why], ends);
        Assert.Equal((false, why), (share.Active, share.Ended));
        Assert.Empty(kiln.Run(() => GameInput.Shares));
    }

    [Fact]
    public void TheModsUnloadGivesBackWithoutACall()
    {
        var (kiln, mod) = Start();
        using var _ = kiln;
        var ends = new List<GameInputShareEnd>();
        var share = Take(kiln, mod, GameInputChannels.Controller | GameInputChannels.Mouse, ends);
        kiln.Unload(mod, checkCollected: false);
        Assert.Equal((false, GameInputShareEnd.Unloaded), (share.Active, share.Ended));
        Assert.Empty(ends);
        Assert.Empty(kiln.Run(() => GameInput.Shares));
    }

    [Fact]
    public void AnUpdateIsAskedEachStepAndOneThatThrowsGivesBack()
    {
        var (kiln, mod) = Start();
        using var _ = kiln;
        var ends = new List<GameInputShareEnd>();
        var turn = 0.25f;
        var fail = false;
        var share = Take(kiln, mod, GameInputChannels.Movement, ends, update: f =>
        {
            if (fail) throw new InvalidOperationException("steering broke");
            return f with { Movement = new Vector2(turn, 0) };
        });
        kiln.Step();
        Assert.Equal(new Vector2(0.25f, 0), Assert.Single(kiln.Run(() => GameInput.Shares)).Filter.Movement);
        turn = -0.5f;
        kiln.Step();
        Assert.Equal(new Vector2(-0.5f, 0), share.Filter.Movement);
        fail = true;
        kiln.Step();
        Assert.Equal((false, GameInputShareEnd.Failed), (share.Active, share.Ended));
        Assert.Equal([GameInputShareEnd.Failed], ends);
        Assert.Empty(kiln.Run(() => GameInput.Shares));
    }

    [Fact]
    public void AnUpdateOutOfRangeGivesBack()
    {
        var (kiln, mod) = Start();
        using var _ = kiln;
        var share = Take(kiln, mod, GameInputChannels.LeftStick, update: f => f with { LeftStick = new Vector2(float.NaN, 0) });
        kiln.Step();
        Assert.Equal(GameInputShareEnd.Failed, share.Ended);
        Assert.Empty(kiln.Run(() => GameInput.Shares));
    }

    [Fact]
    public void AShareOfAWindowEndsWithItAndClosesItWhenThePlayerLeaves()
    {
        var (kiln, mod) = Start();
        using var _ = kiln;
        var ends = new List<GameInputShareEnd>();
        var window = kiln.As(mod, () => Ui.Window("Search", _ => { }, new UiWindowOptions { Interactive = false }));
        var share = Take(kiln, mod, GameInputChannels.Mouse, ends, window);
        Assert.True(share.Ok, share.Reason);
        Assert.True(window.InputShare is { Panel: true });
        window.Open = false;
        Assert.Equal([GameInputShareEnd.Closed], ends);
        Assert.Empty(kiln.Run(() => GameInput.Shares));

        // a closed window takes nothing
        Assert.False(Take(kiln, mod, GameInputChannels.Mouse, window: window).Ok);

        ends.Clear();
        window.Open = true;
        Take(kiln, mod, GameInputChannels.Mouse, ends, window);
        kiln.Input.EndShares(GameInputShareEnd.Escape);
        Assert.Equal([GameInputShareEnd.Escape], ends);
        Assert.False(window.Open);

        // the mod's own end leaves the window as it is
        window.Open = true;
        var mine = Take(kiln, mod, GameInputChannels.Controller, window: window);
        kiln.As(mod, mine.Dispose);
        Assert.True(window.Open);

        // one share a window: a second one ends the first; removing the window ends it
        var one = Take(kiln, mod, GameInputChannels.Mouse, window: window);
        var two = Take(kiln, mod, GameInputChannels.Mouse, window: window);
        Assert.Equal((false, true), (one.Active, two.Active));
        window.Dispose();
        Assert.False(two.Active);
        Assert.Empty(kiln.Run(() => GameInput.Shares));
    }

    [Fact]
    public void AServerTakesNothing()
    {
        using var kiln = new KilnHarness();
        var mod = kiln.Load<ShareMod>(new ModManifest("share-kit"));
        kiln.Step();
        var share = Take(kiln, mod, GameInputChannels.Movement);
        Assert.False(share.Ok);
        Assert.Contains("game client", share.Reason);
        Assert.Empty(kiln.Run(() => GameInput.Shares));
    }

    [Fact]
    public void BadRequestsAndAnOlderKilnTakeNothing()
    {
        var (kiln, mod) = Start();
        using var _ = kiln;
        Assert.Throws<ArgumentException>(() => Take(kiln, mod, GameInputChannels.None));
        Assert.Throws<ArgumentException>(() => Take(kiln, mod, (GameInputChannels)256));
        Assert.Throws<ArgumentException>(() => kiln.As(mod, () => GameInput.Share(new()
        {
            Take = GameInputChannels.LeftTrigger, Filter = new() { LeftTrigger = 2 },
        })));
        var header = (uint*)KitBackend.Instance.Service("kiln.ui.input", 1);
        var size = *header;
        try
        {
            *header = 112;  // 0.2.0-dev.33.3's table
            var share = Take(kiln, mod, GameInputChannels.Mouse);
            Assert.False(share.Ok);
            Assert.Contains("before 1.0", share.Reason);
            Assert.Empty(kiln.Run(() => GameInput.Shares));
        }
        finally
        {
            *header = size;
        }
    }
}
