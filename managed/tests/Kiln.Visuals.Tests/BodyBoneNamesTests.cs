// SPDX-License-Identifier: MIT
// The names of the player's bones are one table twice: Bones/BodyBoneNames.cs for code and blocks, and
// tools/modelcook/cook/bodybones.py for the cook. Here the two are compared, group by group.
using System.Reflection;
using System.Text.RegularExpressions;
using Kiln;
using Xunit;

namespace VisualsTests;

public sealed class BodyBoneNamesTests
{
    private static string Cook()
    {
        var repo = typeof(BodyBoneNamesTests).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().Single(a => a.Key == "KilnRepository").Value!;
        return File.ReadAllText(Path.Combine(repo, "tools", "modelcook", "cook", "bodybones.py")).ReplaceLineEndings("\n");
    }

    private static string Table(string py, string name) =>
        Regex.Match(py, $@"^{name} = \{{(.*?)\}}$", RegexOptions.Multiline | RegexOptions.Singleline).Groups[1].Value;

    [Fact]
    public void The_cooks_table_is_the_same()
    {
        var py = Cook();
        Assert.Equal(BodyBoneNames.Joints, int.Parse(Regex.Match(py, @"^JOINTS = (\d+)$", RegexOptions.Multiline).Groups[1].Value));

        var words = Regex.Matches(Table(py, "WORDS"), "(\\d+): \"(\\w+)\"").ToDictionary(m => int.Parse(m.Groups[1].Value), m => m.Groups[2].Value);
        Assert.NotEmpty(words);
        Assert.Equal(words.OrderBy(w => w.Key), BodyBoneNames.Words.OrderBy(w => w.Key));

        var groups = Regex.Matches(Table(py, "GROUPS"), "\"(\\w+)\": \\(([0-9, ]+)\\)").ToDictionary(m => m.Groups[1].Value,
            m => m.Groups[2].Value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(int.Parse).ToArray());
        Assert.NotEmpty(groups);
        var all = groups.Values.SelectMany(j => j).Order().ToArray();
        var sides = Regex.Matches(Table(py, "BOTH_SIDES"), "\"(\\w+)\": \\(\"(\\w+)\", \"(\\w+)\"\\)");
        Assert.NotEmpty(sides);
        foreach (Match both in sides)
            groups[both.Groups[1].Value] = [.. groups[both.Groups[2].Value].Concat(groups[both.Groups[3].Value]).Order()];
        groups["Body"] = all;

        Assert.Equal(groups.Keys.Order(StringComparer.Ordinal), BodyBoneNames.Groups.Keys.Order(StringComparer.Ordinal));
        foreach (var (name, joints) in groups) Assert.True(joints.SequenceEqual(BodyBoneNames.Groups[name]), $"group {name} differs");
    }

    [Fact]
    public void Every_joint_has_a_name_that_reads_back()
    {
        for (var j = 0; j < BodyBoneNames.Joints; j++)
        {
            Assert.Equal([j], BodyBoneNames.Of(BodyBoneNames.Name(j))!);
            Assert.Equal([j], BodyBoneNames.Of($"j{j}")!);
        }
        foreach (var name in new[] { "j102", "j017", "j17_Chest", "j", "head", "" }) Assert.Null(BodyBoneNames.Of(name));
    }
}
