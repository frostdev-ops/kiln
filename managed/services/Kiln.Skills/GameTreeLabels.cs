// SPDX-License-Identifier: MIT
// Typed label edits and additions for the SKILLS page (1.0, kiln#389 / kiln#283).
using System.Text.Json.Nodes;

namespace Kiln;

/// <summary>An edit of one of the game's SKILLS page spec labels, or a new label for a mod section (kiln#283, kiln#389).
/// Matches the <c>"gameTree": {"labels": [...]}</c> format of <c>skills/*.json</c>. Since 1.0.</summary>
public sealed class GameTreeLabelEdit
{
    /// <summary>An empty label edit; set <see cref="Label"/> (to edit a game label) or <see cref="Text"/> and
    /// <see cref="Position"/> / <see cref="Direction"/> (to add a new label).</summary>
    public GameTreeLabelEdit() { }

    /// <summary>Creates an edit targeting one of the game's own spec labels by its 32-bit loca tag id.</summary>
    public static GameTreeLabelEdit ForGameLabel(uint tagId) => new() { Label = $"0x{tagId:x8}" };

    /// <summary>Creates an edit targeting one of the game's own spec labels by its LocaTagReference GUID.</summary>
    public static GameTreeLabelEdit ForGameLabel(Guid labelGuid) => new() { Label = labelGuid.ToString() };

    /// <summary>Creates a new spec label for a mod section at <paramref name="position"/> (canvas units).</summary>
    public static GameTreeLabelEdit NewLabel(string name, string text, (float X, float Y) position) =>
        new() { Name = name, Text = text, Position = position };

    /// <summary>The game label to edit (<c>"0x&lt;tag id&gt;"</c> or its GUID); null for a new label.</summary>
    public string? Label { get; set; }

    /// <summary>Key of a new label in its mod (1..96 characters; default: <see cref="Text"/>). Leave null when editing a game label.</summary>
    public string? Name { get; set; }

    /// <summary>Text shown for all languages (mutually exclusive with <see cref="LocalizedText"/>).</summary>
    public string? Text { get; set; }

    /// <summary>Per-language texts (<c>"*"</c>, <c>"en"</c>, <c>"de"</c>, ...).</summary>
    public IReadOnlyDictionary<string, string>? LocalizedText { get; set; }

    /// <summary>Canvas position <c>(x, y)</c> in the game's tree units (mutually exclusive with <see cref="Direction"/>/<see cref="Distance"/>).</summary>
    public (float X, float Y)? Position { get; set; }

    /// <summary>Whole degrees around the tree's centre (<c>0..359</c>).</summary>
    public int? Direction { get; set; }

    /// <summary>Distance from the tree's centre ring (canvas units).</summary>
    public float? Distance { get; set; }

    /// <summary><c>"Warrior"</c>, <c>"Mage"</c>, <c>"Ranger"</c>, or <c>"Neutral"</c> (copies that class's label colour).</summary>
    public string? Class { get; set; }

    /// <summary>Label colour override (<c>#rrggbb</c> or <c>#rrggbbaa</c>).</summary>
    public Color? Color { get; set; }

    /// <summary>Label colour intensity (the game's labels use 0.7 and 1).</summary>
    public float? Intensity { get; set; }

    /// <summary>Whether the label uses the page's primary fade timer.</summary>
    public bool? Primary { get; set; }

    /// <summary>True to hide a game label; false to show it again.</summary>
    public bool? Hidden { get; set; }

    internal JsonObject ToJson()
    {
        var j = new JsonObject();
        if (!string.IsNullOrEmpty(Label)) j["label"] = Label;
        if (!string.IsNullOrEmpty(Name)) j["name"] = Name;
        if (LocalizedText is { Count: > 0 })
        {
            var t = new JsonObject();
            foreach (var (k, v) in LocalizedText) t[k] = v;
            j["text"] = t;
        }
        else if (!string.IsNullOrEmpty(Text))
        {
            j["text"] = Text;
        }
        if (Position is { } p) j["position"] = new JsonArray(p.X, p.Y);
        if (Direction is { } d) j["direction"] = d;
        if (Distance is { } dist) j["distance"] = dist;
        if (!string.IsNullOrEmpty(Class)) j["class"] = Class;
        if (Color is { } c) j["color"] = GameNodeDefinition.ColorJson(c);
        if (Intensity is { } inten) j["intensity"] = inten;
        if (Primary is { } pri) j["primary"] = pri;
        if (Hidden is { } hid) j["hidden"] = hid;
        return j;
    }
}
