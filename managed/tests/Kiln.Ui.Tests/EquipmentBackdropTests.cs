// SPDX-License-Identifier: MIT
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Kiln.FakeUi;
using Xunit;

namespace Kiln.EquipmentBackdropTests;

[Collection(UiSerial.Name)]
public sealed unsafe class EquipmentBackdropTests
{
    private static int _asks;
    private static UiBackdrop.Request _last;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Ask(ulong owner, UiBackdrop.Request* r)
    {
        _asks++;
        _last = r == null ? default : *r;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Status(UiBackdrop.Status* s)
    {
        s->Available = s->Blur = 1;
        return 0;
    }

    [Fact]
    public void SameOwnerAndModeReissueOnlyOnLookChangeAndRespectPlayerSettings()
    {
        var previous = Backend.Current;
        var table = new UiBackdrop.Table { Backdrop = &Ask, BackdropStatus = &Status };
        try
        {
            FakeUiTable.Install();
            Backend.Current = new FakeUiTable.Backend();
            UiNative.ResetForTests();
            UiBackdrop.ResetForTests();
            UiBackdrop.TableOverride = &table;
            UiBackdrop.SettingOverride = BlurBehindMenus.On;
            _asks = 0;
            UiBackdrop.Frame(true, false);
            Assert.Equal(.72f, _last.Saturation);
            UiBackdrop.Frame(true, true);
            UiBackdrop.Frame(true, true);
            Assert.Equal(2, _asks);
            Assert.Equal(UiBackdrop.Blur, _last.Mode);
            Assert.Equal(.94f, _last.Saturation);
            Assert.False(UiBackdrop.FlatDim);
            UiBackdrop.Frame(true, false);
            Assert.Equal(3, _asks);
            Assert.Equal(.72f, _last.Saturation);
            UiBackdrop.Frame(true, true);
            UiBackdrop.SettingOverride = BlurBehindMenus.DimOnly;
            UiBackdrop.Frame(true, true);
            Assert.Equal(UiBackdrop.None, _last.Mode);
            Assert.True(UiBackdrop.FlatDim);
            UiBackdrop.SettingOverride = BlurBehindMenus.Off;
            UiBackdrop.Frame(true, true);
            Assert.False(UiBackdrop.FlatDim);
            Assert.False(UiBackdrop.Holding);
            Assert.Equal(5, _asks);
        }
        finally
        {
            UiBackdrop.TableOverride = null;
            UiBackdrop.SettingOverride = null;
            UiBackdrop.ResetForTests();
            Backend.Current = previous;
            UiNative.ResetForTests();
            FakeUiTable.Free();
        }
    }

    private static double Decode(double s) => s <= .04045 ? s / 12.92 : Math.Pow((s + .055) / 1.055, 2.4);
    private static double Encode(double l) => l < .0031308 ? 12.92 * l : 1.055 * Math.Pow(l, 1 / 2.4) - .055;
    private static double Luma(double r, double g, double b) => r * .2126 + g * .7152 + b * .0722;

    // Uniform SDR swatches, settled exposure, at screen centre. Blur preserves a constant.
    // Reference: native/services/screen/{backdrop.cpp,exposure.h,shaders/backdrop.hlsl}.
    [Theory]
    [InlineData(159, 181, 138)] // daylight
    [InlineData(128, 94, 65)]   // indoors
    [InlineData(35, 40, 45)]    // cave
    [InlineData(22, 31, 50)]    // night
    [InlineData(242, 248, 255)] // snow
    [InlineData(33, 56, 69)]    // Shroud
    public void UniformScenesRetainColourAndContrast(int red, int green, int blue)
    {
        var old = UiBackdrop.Defaults(UiBackdrop.Blur);
        var look = UiBackdrop.EquipmentLook(UiBackdrop.Blur);
        Assert.Equal(old.Strength, look.Strength);
        Assert.Equal(old.FadeIn, look.FadeIn);
        Assert.Equal(old.FadeOut, look.FadeOut);
        Assert.True(look.Vignette[3] < old.Vignette[3]);
        Assert.Equal(look.Vignette[0], look.Vignette[2]);
        var r = Decode(red / 255d);
        var g = Decode(green / 255d);
        var b = Decode(blue / 255d);
        var m = Math.Max(r, Math.Max(g, b));
        var clip = m <= .6 ? 1 : (.6 + .4 * (m - .6) / (.4 + m - .6)) / m;
        var y = Luma(r, g, b) * clip;
        var exposure = Math.Clamp(Math.Pow(.12 / y, .75), .6, 1.6);
        static double Gain(UiBackdrop.Request req, int channel) =>
            (1 + (Decode(req.Tint[channel]) - 1) * req.Tint[3]) *
            (1 + (Decode(req.Darken[channel]) - 1) * req.Darken[3]);
        double Apply(UiBackdrop.Request req, double c, int i) =>
            (y + (c * clip - y) * req.Saturation) * exposure * Gain(req, i);

        var panel = EquipmentStyle.PanelBlue;
        var sheen = EquipmentStyle.Silver;
        var quiet = EquipmentStyle.Quiet;
        double Panel(UiBackdrop.Request previous, UiBackdrop.Request current, double c, int i, byte ground, byte top)
        {
            var result = Apply(current, c, i);
            Assert.InRange(result, Apply(previous, c, i), 1d);
            Assert.InRange(Gain(current, i), .89, .91);
            double body = Encode(result) * (1 - panel.A / 255d) + ground / 255d * (panel.A / 255d);
            return Decode(body * (1 - 21 / 255d) + top / 255d * (21 / 255d));
        }
        var background = Luma(Panel(old, look, r, 0, panel.R, sheen.R), Panel(old, look, g, 1, panel.G, sheen.G),
            Panel(old, look, b, 2, panel.B, sheen.B));
        var text = Luma(Decode(quiet.R / 255d), Decode(quiet.G / 255d), Decode(quiet.B / 255d));
        Assert.True((text + .05) / (background + .05) > 4.5);
    }
}
