// SPDX-License-Identifier: MIT
using Kiln.FakeUi;
using Xunit;

namespace Kiln.EquipmentPresentationTests;

[Collection(UiSerial.Name)]
public sealed partial class PresentationTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("fixture-light:lantern")]
    [InlineData("mod.light_group")]
    [InlineData("storage.light")]
    [InlineData("my-mod/ring")]
    [InlineData("0x917fdcc0")]
    [InlineData("4294967295")]
    [InlineData("8a0bd452-a198-4f85-931e-288814178a6d")]
    [InlineData("  ")]
    public void RawKeysNeverBecomeDisplayLabels(string? key) =>
        Assert.Equal("Equipment Slot", EquipmentView.PlayerLabel(key, "Equipment Slot"));

    [Theory]
    [InlineData("Ring/Amulet")]
    [InlineData("戒指/护符")]
    [InlineData("Off-hand")]
    [InlineData("Lantern: left")]
    public void NamesWithSignsStayNames(string name) =>
        Assert.Equal(name, EquipmentView.PlayerLabel(name, "Equipment Slot"));

    [Theory]
    [InlineData("Provisions Bag", "Provisions Bag", 0, "")]
    [InlineData(" Guardian Lantern ", "Lantern", 0, "Lantern")]
    [InlineData("Arcanist's Lantern", "Lantern", 4, "Level 4   ·   Lantern")]
    [InlineData("  SAC\tÀ\u00A0 DOS  ", "Sac à dos", 6, "Level 6")]
    [InlineData("山の　 鞄", "山の 鞄", 0, "")]
    [InlineData("ЛУННЫЙ КАМЕНЬ", "Лунный камень", 0, "")]
    [InlineData("A B", "AB", 0, "AB")]
    [InlineData("Amuleto", "1 · Amuleto", 0, "1 · Amuleto")]
    [InlineData("Anneau", "Anneau II", 0, "Anneau II")]
    [InlineData("Sac a dos", "Sac à dos", 0, "Sac à dos")]
    [InlineData(null, "Signet", 0, "Signet")]
    [InlineData("Cloak", null, 3, "Level 3")]
    [InlineData("", " \t", 0, "")]
    public void InspectorRetainsOnlyDistinctInformation(string? title, string? slot, int level, string expected) =>
        Assert.Equal(expected, EquipmentView.InspectorSubtitle(title, slot, level));

    [Theory]
    [InlineData(1280, 720, false)]
    [InlineData(3840, 2160, true)]
    public void InspectorOmitsRepeatedSlotWithoutHidingTheGridLabelOrLevel(int width, int height, bool pad) => WithUi(ui =>
    {
        var view = new EquipmentView { Name = _ => "Travel Bag", Description = _ => "", Bonuses = _ => "" };
        var plan = EquipmentPageLayout.Create(width, height, 80, 1, 18, 2, 2, 0);
        foreach (var level in new[] { 0, 8 })
        {
            var sheet = new EquipmentSheet(1, (uint)(level + 1),
                [new("one:bag", "Travel Bag", "Gear", new(9), new(3), 1, level),
                 new("two:cap", "Cap", "Gear", new(11), default, 0, 0)], [], ItemsStatus.Done);
            view.Bind(sheet);
            FakeUiTable.Texts.Clear();
            view.Paint(ui, plan, 18, pad, true, "");
            var text = FakeUiTable.Texts;
            Assert.Equal(2, text.Count(t => t == "Travel Bag"));
            Assert.Contains("EQUIPPED", text);
            Assert.Contains("Unequip", text);
            Assert.Equal(level > 0, text.Contains("Level 8"));
            Assert.DoesNotContain(text, t => t.StartsWith("Level 8   ·"));
        }
    });

    [Fact]
    public void IndependentModsWithTheSameVisibleNameRetainTheirOrderedIdentity()
    {
        ExtraEquipmentSlotView[] slots = [
            new("first:ring", "Ring", "Accessories", new(10), default, 0, 0),
            new("second:amulet", "Amulette", "Accessories", new(11), default, 0, 0),
            new("third:ring", "Ring", "Accessories", new(10), default, 0, 0),
            new("fourth:ring", "Ring", "Tools", new(10), default, 0, 0)
        ];
        Assert.Equal(new[] { "1 · Ring", "Amulette", "2 · Ring", "3 · Ring" }, EquipmentView.SlotNames(slots));
        Assert.Equal(new[] { "first:ring", "second:amulet", "third:ring", "fourth:ring" }, slots.Select(s => s.FullId));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void InspectorUsesAuthoredTextAndOnlyShowsEvidenceAvailableToThisSelection(bool pad) => WithUi(ui =>
    {
        const string description = "Tier II. Blue glass filters the light.";
        var view = new EquipmentView
        {
            Name = _ => "Cobalt Lantern",
            Description = _ => description,
            Bonuses = _ => ""
        };
        var sheet = new EquipmentSheet(2, 4,
            [new("fixture-light:lantern", "Lantern", "Accessories", new(9), default, 0, 0)],
            [new(new(3), 1, 0, 1)], ItemsStatus.Done);
        void Inspect(string state, string action)
        {
            FakeUiTable.Texts.Clear();
            var plan = EquipmentPageLayout.Create(1920, 1080, 80, 1, 19, 1, 1, sheet.Pack.Length);
            view.Paint(ui, plan, 19, pad, true, "");
            var text = FakeUiTable.Texts;
            Assert.Contains("Compatible Equipment", text);
            Assert.Contains(state, text);
            Assert.Contains(action, text);
            Assert.Single(text, t => t == "Accessories");
            Assert.DoesNotContain(text, t => t.Contains("fixture-light") || t.Contains("DESTINATION") ||
                t.Contains("Matching backpack items") || t.Contains("Return to backpack") || t.Contains("Choose item"));
            Assert.Contains(pad ? "A" : "Enter", text);
        }
        view.Bind(sheet);
        Inspect("EMPTY SLOT", "Select Item");
        Assert.DoesNotContain(description, FakeUiTable.Texts);
        view.FocusPack(true);
        Inspect("COMPATIBLE", "Equip");
        Assert.Contains(description, FakeUiTable.Texts);
        Assert.DoesNotContain("ITEM TYPE BONUSES", FakeUiTable.Texts);
        Assert.DoesNotContain(FakeUiTable.Texts, t => t.StartsWith("Level "));

        view.Bonuses = _ => "+2 test attribute";
        sheet = sheet with
        {
            Seq = 5, Slots = [new("fixture-light:lantern", "Lantern", "Accessories", new(9), new(3), 1, 7)], Pack = []
        };
        view.Bind(sheet);
        Inspect("EQUIPPED", "Unequip");
        Assert.Contains(description, FakeUiTable.Texts);
        Assert.Contains("ITEM TYPE BONUSES", FakeUiTable.Texts);
        Assert.Contains("+2 test attribute", FakeUiTable.Texts);
        Assert.Contains("Level 7   ·   Lantern", FakeUiTable.Texts);
        Assert.Contains("No compatible items in your backpack.", FakeUiTable.Texts);
    });

    [Fact]
    public void EverySlotCanBeInspectedAfterPagingAndChangingCategoryWithoutExposingKeys() => WithUi(ui =>
    {
        var sheet = new EquipmentSheet(2, 4,
            [.. Enumerable.Range(0, EquipmentSheet.MaxSlots).Select(i =>
                new ExtraEquipmentSlotView($"provider{i}:ring", "Ring", i < 24 ? "first:internal" : "second:internal",
                    new(9), default, 0, 0))], [], ItemsStatus.Done);
        var view = new EquipmentView();
        view.Bind(sheet);
        var visited = new List<int>();
        for (int group = 0; group < 2; group++)
        {
            var l = EquipmentPageLayout.Create(1280, 720, 120, 1, 20, view.GroupSize, sheet.Slots.Length, 0);
            for (int i = 0; i < view.GroupSize; i++)
            {
                if (i > 0)
                {
                    // Return to column zero before stepping to the next row.
                    if (i % l.SlotColumns == 0) { view.Move(-l.SlotColumns, 0, l); view.Move(0, 1, l); }
                    else view.Move(1, 0, l);
                }
                FakeUiTable.Texts.Clear();
                view.Paint(ui, l, 20, true, true, "");
                visited.Add(view.Slot);
                Assert.Contains($"{view.Slot + 1} · Ring", FakeUiTable.Texts);
                Assert.Contains("LT / RT", FakeUiTable.Texts);
                Assert.DoesNotContain(FakeUiTable.Texts, t => t.Contains(':') || t.Contains("provider"));
            }
            view.ChangeGroup(1);
        }
        Assert.Equal(Enumerable.Range(0, EquipmentSheet.MaxSlots), visited);
        Assert.Equal(0, view.Slot);
    });

    private static void WithUi(Action<UiDraw> run, bool previewIcon = true)
    {
        var previous = Backend.Current;
        var icon = EquipmentArt.PreviewIcon;
        try
        {
            FakeUiTable.Install();
            Backend.Current = new FakeUiTable.Backend();
            UiNative.ResetForTests();
            ThemeNative.ResetForTests();
            EquipmentArt.PreviewIcon = previewIcon ? static (_, _, _) => { } : null;
            run(new UiDraw { Frame = new UiNative.Frame { Width = 1920, Height = 1080, DpiScale = 1, Capturing = 1 } });
        }
        finally
        {
            EquipmentArt.PreviewIcon = icon;
            Backend.Current = previous;
            UiNative.ResetForTests();
            ThemeNative.ResetForTests();
            FakeUiTable.Free();
        }
    }
}
