// SPDX-License-Identifier: MIT
using System.Text.Json.Nodes;
using Xunit;

namespace Kiln.PlayerTests;

public sealed class SkillsFileConditionsTests
{
    private static readonly KnownModInfo[] SampleMods =
    [
        new()
        {
            Id = "skilltree-expanded",
            Loader = ModLoader.ShroudForge,
            LoaderName = "shroudforge",
            DisplayName = "SkillTree Expanded",
            Version = "2.1.0",
            IsInstalled = true,
            IsEnabled = true,
            Aliases = ["SkillTreeExpanded"],
        },
        new()
        {
            Id = "disabled-sf",
            Loader = ModLoader.ShroudForge,
            LoaderName = "shroudforge",
            DisplayName = "Disabled SF",
            Version = "1.0.0",
            IsInstalled = true,
            IsEnabled = false,
        },
        new()
        {
            Id = "companion",
            Loader = ModLoader.Kiln,
            LoaderName = "kiln",
            DisplayName = "Companion",
            Version = "1.4.2",
            IsInstalled = true,
            IsEnabled = true,
        },
    ];

    [Fact]
    public void Evaluates_when_unless_shorthands_versions_and_side()
    {
        var r1 = SkillsFileConditions.Evaluate(
            JsonNode.Parse("""{"when":{"shroudforgeMod":"skilltree-expanded","version":"^2.0.0"}}""")!.AsObject(),
            SampleMods, ModSide.Server);
        Assert.True(r1.Valid && r1.Matched && r1.HadConditions);

        var r2 = SkillsFileConditions.Evaluate(
            JsonNode.Parse("""{"when":{"mod":"shroudforge:skilltree-expanded","version":">=3.0"}}""")!.AsObject(),
            SampleMods, ModSide.Server);
        Assert.True(r2.Valid && !r2.Matched);

        var r3 = SkillsFileConditions.Evaluate(
            JsonNode.Parse("""{"when":{"shroudforgeMod":"disabled-sf"}}""")!.AsObject(),
            SampleMods, ModSide.Server);
        Assert.True(r3.Valid && !r3.Matched);

        var r4 = SkillsFileConditions.Evaluate(
            JsonNode.Parse("""{"when":{"shroudforgeMod":"disabled-sf","installed":true}}""")!.AsObject(),
            SampleMods, ModSide.Server);
        Assert.True(r4.Valid && r4.Matched);

        var r5 = SkillsFileConditions.Evaluate(
            JsonNode.Parse("""{"unless":{"shroudforgeMod":"skilltree-expanded"}}""")!.AsObject(),
            SampleMods, ModSide.Server);
        Assert.True(r5.Valid && !r5.Matched);

        var r6 = SkillsFileConditions.Evaluate(
            JsonNode.Parse("""{"when":[{"mod":"companion"},{"side":"client"}]}""")!.AsObject(),
            SampleMods, ModSide.Client);
        Assert.True(r6.Valid && r6.Matched);

        var r7 = SkillsFileConditions.Evaluate(
            JsonNode.Parse("""{"when":{"unknownKey":true}}""")!.AsObject(),
            SampleMods, ModSide.Server);
        Assert.False(r7.Valid);
        Assert.False(r7.Matched);
    }

    [Theory]
    // Exact mirror of native/services/skills/tests/test_file_conditions.cpp parity matrix
    [InlineData("""{"when":{"shroudforgeMod":"flameborn-skills","version":"2.0.0"}}""", ModSide.Server, true, true)]
    [InlineData("""{"when":{"shroudforgeMod":"flameborn-skills","version":"=2.0.0"}}""", ModSide.Server, true, false)]
    [InlineData("""{"when":{"shroudforgeMod":"flameborn-skills","version":">= 2.0 < 3.0"}}""", ModSide.Server, true, true)]
    [InlineData("""{"when":{"shroudforgeMod":"flameborn-skills","version":"1.5.0 - 2.5.0"}}""", ModSide.Server, true, true)]
    [InlineData("""{"when":{"shroudforgeMod":"flameborn-skills","version":"1.0.0 - 2.0.9"}}""", ModSide.Server, true, false)]
    [InlineData("""{"when":{"shroudforgeMod":"flameborn-skills","version":"[2.0.0,3.0.0)"}}""", ModSide.Server, true, true)]
    [InlineData("""{"when":{"shroudforgeMod":"flameborn-skills","version":"[2.1.0]"}}""", ModSide.Server, true, true)]
    [InlineData("""{"when":{"shroudforgeMod":"flameborn-skills","version":"~>2.1"}}""", ModSide.Server, true, true)]
    [InlineData("""{"when":{"kilnMod":"pre-mod","version":"^1.0.0"}}""", ModSide.Server, true, false)]
    [InlineData("""{"when":{"kilnMod":"pre-mod","version":"<2.0.0"}}""", ModSide.Server, true, false)]
    [InlineData("""{"when":{"kilnMod":"zero-mod","version":"^0"}}""", ModSide.Server, true, true)]
    [InlineData("""{"when":{"kilnMod":"zero-mod","version":"^0.2"}}""", ModSide.Server, true, true)]
    [InlineData("""{"when":{"kilnMod":"zero-mod","version":"^0.1"}}""", ModSide.Server, true, false)]
    [InlineData("""{"when":{"shroudforgeMod":"flameborn-skills","version":"<=2.1"}}""", ModSide.Server, true, true)]
    [InlineData("""{"when":{"shroudforgeMod":"flameborn-skills","version":">2.1"}}""", ModSide.Server, true, false)]
    [InlineData("""{"when":{"shroudforgeMod":"unversioned","version":"*"}}""", ModSide.Server, true, true)]
    [InlineData("""{"when":{"shroudforgeMod":"unversioned","version":">=1.0"}}""", ModSide.Server, true, false)]
    [InlineData("""{"when":{"shroudforgeMod":"flameborn-skills","version":"02.1.0"}}""", ModSide.Server, false, false)]
    [InlineData("""{"when":{"mod":"multi-mod","installed":true,"version":"^2.0"}}""", ModSide.Server, true, true)]
    [InlineData("""{"when":{"mod":"multi-mod","installed":true,"version":"^1.0"}}""", ModSide.Server, true, true)]
    [InlineData("""{"when":{"mod":"multi-mod","installed":true,"version":"^3.0"}}""", ModSide.Server, true, false)]
    [InlineData("""{"unless":null}""", ModSide.Client, false, false)]
    [InlineData("""{"when":{"side":"server","installed":false}}""", ModSide.Server, false, false)]
    public void Matches_native_file_conditions_parity_matrix(string json, ModSide side, bool expectValid, bool expectMatched)
    {
        KnownModInfo[] parityMods =
        [
            new() { Id = "flameborn-skills", Loader = ModLoader.ShroudForge, LoaderName = "shroudforge", Version = "2.1.0", IsInstalled = true, IsEnabled = true },
            new() { Id = "pre-mod", Loader = ModLoader.Kiln, LoaderName = "kiln", Version = "2.0.0-alpha.1", IsInstalled = true, IsEnabled = true },
            new() { Id = "zero-mod", Loader = ModLoader.Kiln, LoaderName = "kiln", Version = "0.2.5", IsInstalled = true, IsEnabled = true },
            new() { Id = "unversioned", Loader = ModLoader.ShroudForge, LoaderName = "shroudforge", Version = "", IsInstalled = true, IsEnabled = true },
            new() { Id = "multi-mod", Loader = ModLoader.Eml, LoaderName = "eml", Version = "1.0.0", IsInstalled = true, IsEnabled = false },
            new() { Id = "multi-mod", Loader = ModLoader.ShroudForge, LoaderName = "shroudforge", Version = "2.5.0", IsInstalled = true, IsEnabled = false },
        ];
        var r = SkillsFileConditions.Evaluate(JsonNode.Parse(json)!.AsObject(), parityMods, side);
        Assert.Equal(expectValid, r.Valid);
        Assert.Equal(expectMatched, r.Matched);
    }
}
