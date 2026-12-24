// SPDX-License-Identifier: MIT
using Kiln.FakeUi;
using Xunit;
using Box = Kiln.EquipmentLauncher.Box;
using Placement = Kiln.EquipmentLauncher.Placement;

namespace Kiln.EquipmentOverlayTests;

[Collection(UiSerial.Name)]
public sealed class EquipmentOverlayArtTests : IDisposable
{
    private readonly IKilnBackend _previous = Backend.Current;
    private readonly float _content = UiWindowChrome.ContentScale;

    public EquipmentOverlayArtTests()
    {
        FakeUiTable.Install();
        Backend.Current = new HudReflectionBackend(new FakeUiTable.Backend(), FakeHudTypes.Default);
        UiNative.ResetForTests();
        UiWindowChrome.ContentScale = 1;
    }

    public void Dispose()
    {
        UiNative.ResetForTests();
        UiWindowChrome.ContentScale = _content;
        Backend.Current = _previous;
        FakeUiTable.Free();
    }

    private static UiDraw Frame(int w, int h, float dpi) =>
        new() { Frame = new UiNative.Frame { Width = w, Height = h, DpiScale = dpi } };

    [Theory]
    [InlineData(1920, 1080)]
    [InlineData(1920, 1200)]
    [InlineData(3440, 1440)]
    [InlineData(2520, 1080)]
    public void LargeGameCanvasClearsCharacterPanelAndReferenceNextTab(int w, int h)
    {
        foreach (float enlargement in new[] { 1f, 1.25f })
        {
            float pixel = Math.Min(w / 1920f, h / 1080f) * enlargement;
            var game = new UiScaleInfo(pixel * 1.25f, pixel, enlargement, 1.25f, 1, w / pixel, h / pixel, true);
            var panel = EquipmentPanel.Place(w, h, pixel * 1.25f, game, 3);
            var ui = Frame(w, h, pixel * 1.25f);
            foreach (bool pad in new[] { true, false })
            {
                var plan = Assert.IsType<Placement>(EquipmentOverlayArt.Layout(ui, "EQUIPMENT",
                    pad ? "LS+Y" : "Shift+F8", pad, game));
                Assert.True(plan.Bounds.X > panel.X + panel.W);
                Assert.True(plan.Bounds.X > w / 2f + 585 * pixel);
                Assert.True(plan.Bounds.Right <= w && plan.Bounds.Bottom < 80 * pixel);
            }
        }
    }

    [Theory]
    [InlineData(1280, 720)]
    [InlineData(1920, 1080)]
    [InlineData(1920, 1200)]
    [InlineData(2560, 1440)]
    [InlineData(3440, 1440)]
    [InlineData(3840, 2160)]
    [InlineData(5120, 1440)]
    public void MeasuredLauncherFitsTheReferenceLaneWithoutAReservation(int w, int h)
    {
        foreach (float dpi in new[] { 1f, 1.5f, 2f })
        foreach (bool pad in new[] { false, true })
        foreach (bool longer in new[] { false, true })
        foreach (bool bound in new[] { false, true })
        {
            var ui = Frame(w, h, dpi);
            string label = longer ? new string('M', 120) : "EQUIPMENT";
            string prompt = !bound ? "" : pad ? "RS+X" : "Shift+F8";
            Placement? Resolve() => EquipmentOverlayArt.Layout(ui, label, prompt, pad);
            var plan = Assert.IsType<Placement>(Resolve());
            Assert.Equal(plan, Resolve()!.Value);
            Assert.Equal(longer, plan.Overlay.Compact);
            var b = plan.Bounds;
            Assert.True(b.X > .82f * w && b.Right < w && b.Y > 0 && b.Bottom < .071f * h);
            Assert.False(b.Contains(b.Right, b.Y));
            Assert.False(b.Contains(b.X, b.Bottom));
            void Inside(Box part) => Assert.True(part.X > b.X && part.Y > b.Y &&
                part.Right < b.Right && part.Bottom < b.Bottom);
            Inside(plan.Caption);
            if (bound)
            {
                Inside(plan.Key);
                Assert.True(plan.Stacked && plan.Key.Bottom < plan.Caption.Y);
            }
            else Assert.Equal(default(Box), plan.Key);
        }
    }

    [Fact]
    public void TheButtonStaysAboveTheDividerAndIsLeftOutWithoutRoom()
    {
        var ui = Frame(3840, 2160, 2);
        var p = Assert.IsType<Placement>(EquipmentOverlayArt.Layout(ui, "EQUIPMENT", "Shift+F8", false));
        Assert.InRange(p.Caption.Y + p.Caption.H / 2, 110f, 112f);
        Assert.InRange(p.Key.Y + p.Key.H / 2, 55f, 57f);
        Assert.True(p.Bounds.X >= 3840 * .84f && p.Bounds.Right < 3840 && p.Bounds.Bottom < 153);
        Assert.Null(EquipmentOverlayArt.Layout(ui, " ", "", false));
        Assert.Null(EquipmentOverlayArt.Layout(Frame(200, 80, 1), "EQUIPMENT", "", false));
    }

    [Fact]
    public void PainterUsesOnlyTheActiveBindingAndAnIconForATooLongLabel()
    {
        var ui = Frame(1920, 1080, 1);
        var tooLong = new string('M', 40);
        Placement Paint(string prompt, bool pad, bool compact, bool hot)
        {
            var label = compact ? tooLong : "EQUIPMENT";
            FakeUiTable.Texts.Clear();
            var p = Assert.IsType<Placement>(
                EquipmentOverlayArt.Layout(ui, label, prompt, pad));
            EquipmentOverlayArt.Draw(ui, p, label, prompt, pad, hot);
            return p;
        }
        var keyboard = Paint("Shift+F8", false, false, false);
        Assert.Contains("Shift+F8", FakeUiTable.Texts);
        Assert.Contains("EQUIPMENT", FakeUiTable.Texts);
        var pad = Paint("LS+Y", true, false, true);
        Assert.Contains("LS+Y", FakeUiTable.Texts); // fake theme has no glyphs
        Assert.DoesNotContain("Shift+F8", FakeUiTable.Texts);
        Assert.NotEqual(pad, Paint("RS+Y", true, false, true));
        Paint("", true, false, false);
        Assert.Contains("EQUIPMENT", FakeUiTable.Texts);
        Assert.All(FakeUiTable.Texts, text => Assert.Equal("EQUIPMENT", text));
        var compact = Paint("Shift+F8", false, true, false);
        Assert.True(compact.Overlay.Compact && compact.Caption.W < keyboard.Caption.W);
        Assert.DoesNotContain(tooLong, FakeUiTable.Texts);
        Assert.Contains("Shift+F8", FakeUiTable.Texts);
        Assert.Equal(compact, Paint("Shift+F8", false, true, true));
    }
}
