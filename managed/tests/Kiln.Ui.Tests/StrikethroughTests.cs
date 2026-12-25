// SPDX-License-Identifier: MIT
// Struck-through text (1.0): UiDraw.Strikethrough and RenderDraw.Strikethrough against a fake text_strike slot, what a HUD
// handler leaves open, and the table tail the slot is read from. The bars themselves are native (text_strike_test.cpp).
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Xunit;

namespace Kiln.UiStrikeTests;

[Collection(FakeUi.UiSerial.Name)]
public sealed unsafe class StrikethroughTests : IDisposable
{
    private static readonly List<byte> Calls = [];

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void Strike(byte on) => Calls.Add(on);

    public StrikethroughTests()
    {
        Calls.Clear();
        UiNative.TextStrikeOverride = &Strike;
    }

    public void Dispose() => UiNative.TextStrikeOverride = null;

    [Fact]
    public void A_scope_begins_and_ends_and_scopes_nest()
    {
        var ui = new UiDraw();
        using (ui.Strikethrough())
        {
            using (ui.Strikethrough()) Assert.Equal([1, 1], Calls);
            Assert.Equal([1, 1, 0], Calls);
        }
        Assert.Equal([1, 1, 0, 0], Calls);
        using (default(UiDraw.PopScope)) { }  // what chat uses for a run that is not struck
        Assert.Equal(4, Calls.Count);
    }

    [Fact]
    public void A_HUD_handlers_open_scope_ends_with_the_handler()
    {
        var draw = new RenderDraw();
        using (draw.Strikethrough()) { }  // outside a handler: nothing
        Assert.Empty(Calls);

        draw.Begin();
        _ = draw.Strikethrough();  // left open
        using (draw.Strikethrough()) { }
        draw.End();
        // two begun, one ended by the handler; then one end per begun (an end with none open does nothing in kiln.ui)
        Assert.Equal([1, 1, 0, 0, 0], Calls);

        Calls.Clear();
        draw.Begin();
        draw.End();
        Assert.Empty(Calls);
    }

    [Fact]
    public void The_slot_is_read_only_from_a_table_that_has_it()
    {
        Assert.Equal(1176, sizeof(UiNative.TableTextStrike));  // text_strike at 1168
        UiNative.TextStrikeOverride = null;
        var table = (UiNative.TableTextStrike*)NativeMemory.AllocZeroed((nuint)sizeof(UiNative.TableTextStrike));
        var was = UiWheelTests.FakeKilnUi.Table;
        var backend = Backend.Current;
        try
        {
            table->TextStrike = &Strike;
            UiWheelTests.FakeKilnUi.Table = (UiNative.Table2*)table;
            UiWheelTests.FakeKilnUi.Table->Base.Header.Version = 7;
            Backend.Current = new UiWheelTests.FakeKilnUi.Backend();
            foreach (var (size, there) in new[] { (1168u, false), (1175u, false), (1176u, true), (1184u, true) })
            {
                UiWheelTests.FakeKilnUi.Table->Base.Header.Size = size;
                UiNative.ResetForTests();
                Assert.Equal(there, UiNative.TextStrikeSlot != null);
                Calls.Clear();
                using (new UiDraw().Strikethrough()) { }
                Assert.Equal(there ? new byte[] { 1, 0 } : [], Calls);  // an older kiln-ui: plain text, no call
            }
        }
        finally
        {
            UiWheelTests.FakeKilnUi.Table = was;
            Backend.Current = backend;
            UiNative.ResetForTests();
            NativeMemory.Free(table);
        }
    }
}
