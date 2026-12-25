// SPDX-License-Identifier: MIT
// The names of the player character's bones, as `kiln skeleton player` writes them, and the groups a mod can name instead of
// single bones. The cook's side is tools/modelcook/cook/bodybones.py: the same table, and a test compares the two.
using System.Globalization;

namespace Kiln;

internal static class BodyBoneNames
{
    public const int Joints = 102;

    public static readonly IReadOnlyDictionary<int, string> Words = new Dictionary<int, string>
    {
        [1] = "Pelvis",
        [3] = "KneeL",
        [5] = "FootL",
        [7] = "KneeR",
        [9] = "FootR",
        [15] = "Chest",
        [17] = "Head",
        [44] = "HandPalmL",
        [64] = "HandL",
        [66] = "Block",
        [67] = "ArmL",
        [74] = "HandPalmR",
        [94] = "HandR",
    };

    /// <summary>The joints of each group. 0 (it carries the character's place), 100 and 101 are in none.</summary>
    public static readonly IReadOnlyDictionary<string, int[]> Groups = new Dictionary<string, int[]>
    {
        ["Hips"] = [1],
        ["Spine"] = [10, 11, 12, 13, 14, 15, 98, 99],
        ["Shoulders"] = [39, 69],
        ["Neck"] = [16],
        ["Head"] = [17, 18, 19, 20, 21, 22, 23, 24, 25, 26, 27, 28, 29, 30, 31, 32, 33, 34, 35, 36, 37, 38],
        ["ArmL"] = [40, 41, 42, 43, 67, 68],
        ["ArmR"] = [70, 71, 72, 73, 96, 97],
        ["HandL"] = [44, 45, 46, 47, 48, 49, 50, 51, 52, 53, 54, 55, 56, 57, 58, 59, 60, 61, 62, 63, 64, 65, 66],
        ["HandR"] = [74, 75, 76, 77, 78, 79, 80, 81, 82, 83, 84, 85, 86, 87, 88, 89, 90, 91, 92, 93, 94, 95],
        ["LegL"] = [2, 3, 4],
        ["LegR"] = [6, 7, 8],
        ["FootL"] = [5],
        ["FootR"] = [9],
        ["Arms"] = [40, 41, 42, 43, 67, 68, 70, 71, 72, 73, 96, 97],
        ["Hands"] = [44, 45, 46, 47, 48, 49, 50, 51, 52, 53, 54, 55, 56, 57, 58, 59, 60, 61, 62, 63, 64, 65, 66, 74, 75, 76, 77, 78, 79, 80, 81, 82, 83, 84, 85, 86, 87, 88, 89, 90, 91, 92, 93, 94, 95],
        ["Legs"] = [2, 3, 4, 6, 7, 8],
        ["Feet"] = [5, 9],
        ["Body"] = [1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16, 17, 18, 19, 20, 21, 22, 23, 24, 25, 26, 27, 28, 29, 30, 31, 32, 33, 34, 35, 36, 37, 38, 39, 40, 41, 42, 43, 44, 45, 46, 47, 48, 49, 50, 51, 52, 53, 54, 55, 56, 57, 58, 59, 60, 61, 62, 63, 64, 65, 66, 67, 68, 69, 70, 71, 72, 73, 74, 75, 76, 77, 78, 79, 80, 81, 82, 83, 84, 85, 86, 87, 88, 89, 90, 91, 92, 93, 94, 95, 96, 97, 98, 99],
    };

    /// <summary>17: "j17_Head".</summary>
    public static string Name(int joint) => Words.TryGetValue(joint, out var word) ? $"j{joint}_{word}" : $"j{joint}";

    /// <summary>The joints a name stands for: one bone ("j17", "j17_Head") or a group ("Head", "Legs", "Body"). Null: no such name.</summary>
    public static IReadOnlyList<int>? Of(string name)
    {
        if (Groups.TryGetValue(name, out var group)) return group;
        if (name.Length < 2 || name[0] != 'j') return null;
        var cut = name.IndexOf('_');
        var digits = cut < 0 ? name[1..] : name[1..cut];
        if (digits.Length > 1 && digits[0] == '0') return null;
        if (!int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var joint) || joint >= Joints) return null;
        return cut < 0 || (Words.TryGetValue(joint, out var word) && word == name[(cut + 1)..]) ? [joint] : null;
    }
}
