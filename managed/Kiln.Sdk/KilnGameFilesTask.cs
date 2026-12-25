// SPDX-License-Identifier: MIT
// KilnPack: a package never holds what a cook made from the game's own models.
using System.Text.Json;
using Microsoft.Build.Framework;

namespace Kiln.Sdk;

/// <summary>
/// The last look at the files KilnPack staged. Since 0.2.0-dev.33.34 a cook writes files that hold parts of the game's own models:
/// <c>*.region</c> (a patch cut from a model of the player's body) and the <c>&lt;set&gt;.skeleton</c> beside a <c>&lt;set&gt;.kbones</c> (the player's
/// skeleton with the mod's bones after it). They are made on each player's machine and lie in <c>assets/cooked</c>, which KilnPack leaves out
/// unless the project has a KilnPackExclude of its own without it: then the pack stops here (KILN047). A glTF of the mod that still holds
/// <c>reference_body</c>, the body <c>kiln skeleton player</c> puts in to model around, is a warning (KILN048): mods built before this check have them.
/// </summary>
public sealed class KilnGameFiles : Microsoft.Build.Utilities.Task
{
    private const long MaxGltf = 256L << 20;

    /// <summary>The folder KilnPack staged the package's files in.</summary>
    [Required] public string Root { get; set; } = "";

    /// <inheritdoc/>
    public override bool Execute()
    {
        var files = Directory.EnumerateFiles(Root, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal).ToList();
        var made = files.Where(OfTheGame).Select(Relative).ToList();
        if (made.Count > 0)
            Log.LogError(null, "KILN047", null, null, 0, 0, 0, 0,
                $"{made[0]}{(made.Count > 1 ? $" and {made.Count - 1} more" : "")} {(made.Count > 1 ? "are" : "is")} made from the game's own models, so no package may hold " +
                $"{(made.Count > 1 ? "them" : "it")}: each player's cook makes its own. Put assets/cooked/** into the project's KilnPackExclude (it is the default, which a list of your own replaces)");
        foreach (var file in files.Where(HoldsTheBody))
            Log.LogWarning(null, "KILN048", null, null, 0, 0, 0, 0,
                $"{Relative(file)} still holds reference_body, the game's own body that kiln skeleton player puts in to model around: delete it from the file before you give the mod to anybody");
        return made.Count == 0;
    }

    private string Relative(string file) => Path.GetRelativePath(Root, file).Replace('\\', '/');

    private static bool OfTheGame(string file)
    {
        if (file.EndsWith(".skeleton", StringComparison.OrdinalIgnoreCase)) return File.Exists(Path.ChangeExtension(file, ".kbones"));
        if (!file.EndsWith(".region", StringComparison.OrdinalIgnoreCase)) return false;
        var head = new byte[4];
        using var stream = File.OpenRead(file);
        return stream.ReadAtLeast(head, 4, throwOnEndOfStream: false) == 4 && head.AsSpan().SequenceEqual("KRGN"u8);
    }

    /// <summary>Whether a glTF file has a mesh on a node named reference_body (an editor may add .001). A file that does not read is the cook's to name.</summary>
    private static bool HoldsTheBody(string file)
    {
        var binary = file.EndsWith(".glb", StringComparison.OrdinalIgnoreCase);
        if (!binary && !file.EndsWith(".gltf", StringComparison.OrdinalIgnoreCase)) return false;
        try
        {
            using var stream = File.OpenRead(file);
            var length = stream.Length;
            if (binary)
            {
                var head = new byte[20];  // glTF, version, length; the JSON chunk's length, JSON
                if (stream.ReadAtLeast(head, head.Length, throwOnEndOfStream: false) < head.Length) return false;
                length = Math.Min(BitConverter.ToUInt32(head, 12), length - head.Length);
            }
            if (length > MaxGltf) return false;
            var text = new byte[length];
            stream.ReadExactly(text);
            if (text.AsSpan().IndexOf("reference_body"u8) < 0) return false;
            using var doc = JsonDocument.Parse(text.AsMemory(text.AsSpan().StartsWith("\uFEFF"u8) ? 3 : 0));
            return doc.RootElement.TryGetProperty("nodes", out var nodes) && nodes.EnumerateArray().Any(n => n.TryGetProperty("mesh", out _)
                && n.TryGetProperty("name", out var name) && name.GetString()?.StartsWith("reference_body", StringComparison.Ordinal) == true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException) { return false; }
    }
}
