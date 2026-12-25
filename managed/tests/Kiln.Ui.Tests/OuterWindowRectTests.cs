// SPDX-License-Identifier: MIT
// UiDraw.OuterWindowRect (1.0): the outer_window_rect slot when kiln.ui has it, the current window's rect on one that
// does not, zeros without the game's UI. The rect itself is native (window_state_test.cpp).
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Xunit;

namespace Kiln.UiOuterRectTests;

[Collection(FakeUi.UiSerial.Name)]
public sealed unsafe class OuterWindowRectTests
{
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void Region(float* x, float* y, float* w, float* h) => (*x, *y, *w, *h) = (1, 2, 3, 4);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void Outer(float* x, float* y, float* w, float* h) => (*x, *y, *w, *h) = (10, 20, 30, 40);

    [Fact]
    public void The_outer_rect_comes_from_its_slot_and_from_the_window_rect_without_it()
    {
        var table = (UiNative.TableOuterRect*)NativeMemory.AllocZeroed((nuint)sizeof(UiNative.TableOuterRect));
        var was = UiWheelTests.FakeKilnUi.Table;
        var backend = Backend.Current;
        try
        {
            Assert.Equal(1184, sizeof(UiNative.TableOuterRect));  // outer_window_rect at 1176
            ((UiNative.Table*)table)->WindowRect = &Region;
            table->OuterWindowRect = &Outer;
            UiWheelTests.FakeKilnUi.Table = (UiNative.Table2*)table;
            UiWheelTests.FakeKilnUi.Table->Base.Header.Version = 7;
            Backend.Current = new UiWheelTests.FakeKilnUi.Backend();
            foreach (var (size, there) in new[] { (1176u, false), (1183u, false), (1184u, true), (1192u, true) })
            {
                UiWheelTests.FakeKilnUi.Table->Base.Header.Size = size;
                UiNative.ResetForTests();
                Assert.Equal(there ? (10f, 20f, 30f, 40f) : (1f, 2f, 3f, 4f), new UiDraw().OuterWindowRect);
                Assert.Equal((1f, 2f, 3f, 4f), new UiDraw().WindowRect);
            }
            UiWheelTests.FakeKilnUi.Table->Base.Header.Size = 0;  // no game UI
            UiNative.ResetForTests();
            Assert.Equal((0f, 0f, 0f, 0f), new UiDraw().OuterWindowRect);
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
