// SPDX-License-Identifier: MIT
using Kiln.FakeUi;
using Xunit;

namespace Kiln.EquipmentPresentationTests;

public sealed partial class PresentationTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void IdenticalProviderLabelsKeepDistinctInspectorsWithoutGameArtwork(bool pad) => WithUi(ui =>
    {
        var view = new EquipmentView
        {
            Name = _ => "Signet",
            Description = id => id.Value == 1 ? "Soapstone" : "Jade",
            Bonuses = id => id.Value == 1 ? "+2 Focus" : ""
        };
        var sheet = new EquipmentSheet(2, 4,
            [new("a:worn", "Ring", "Trinkets", new(11), new(1), 1, 0),
             new("b:worn", "Ring", "Trinkets", new(12), new(2), 1, 0)],
            [.. Enumerable.Range(1, 7).Select(i => new EquipmentChoice(new((uint)(i + 2)), 1, 0, 1))],
            ItemsStatus.Done);
        var layout = EquipmentPageLayout.Create(1920, 1080, 80, 1, 19, 2, 2, sheet.Pack.Length);
        view.Bind(sheet);
        void Inspect(bool first)
        {
            FakeUiTable.Texts.Clear();
            view.Paint(ui, layout, 19, pad, true, "");
            var text = FakeUiTable.Texts;
            Assert.Contains("Signet", text);
            Assert.Contains("EQUIPPED", text);
            Assert.Contains(first ? "Soapstone" : "Jade", text);
            Assert.DoesNotContain(first ? "Jade" : "Soapstone", text);
            Assert.Equal(first, text.Contains("+2 Focus"));
            Assert.Equal(first ? 7 : 0, view.Matching);
            Assert.Equal(!first, text.Contains("No compatible items in your backpack."));
            Assert.DoesNotContain(text, t => t.Contains(":worn"));
        }
        Inspect(true);
        view.Move(1, 0, layout);
        Inspect(false);
        view.Move(-1, 0, layout);
        Inspect(true);
    }, previewIcon: false);
}
