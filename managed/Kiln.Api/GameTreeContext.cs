// SPDX-License-Identifier: MIT
// Pre-world game-tree layout context (1.0, kiln#389): passed to Mod.OnGameTree(GameTreeContext) right after the game's
// SkillTreeResource (as ShroudForge, EML, or other loaders left it) is readable and before Kiln builds the first world's
// skill tree, on both dedicated servers and clients across every start mode.
namespace Kiln;

/// <summary>Context for <see cref="Mod.OnGameTree(GameTreeContext)"/>: runs once per process right after the game's
/// base <c>SkillTreeResource</c> (including any changes from ShroudForge, EML, or other loaders) is readable and before
/// Kiln builds the first world's tree. Use <c>GameTree.For(context)</c> in <c>Kiln.Skills</c> to inspect the tree and
/// set node positions and SKILLS page labels from code for nodes the mod's own <c>skills/*.json</c> does not edit.
/// Expires when <see cref="Mod.OnGameTree"/> returns. Since 1.0.</summary>
public sealed class GameTreeContext
{
    private volatile bool _open = true;

    internal GameTreeContext(string modId, ModSide side, ulong owner, string directory,
        Func<string>? baseTreeReader = null, Func<string, string>? defineWriter = null)
    {
        ModId = modId;
        Side = side;
        Owner = owner;
        Directory = directory;
        BaseTreeReader = baseTreeReader;
        DefineWriter = defineWriter;
    }

    /// <summary>The mod's id.</summary>
    public string ModId { get; }

    /// <summary>The side this process runs as (server or client).</summary>
    public ModSide Side { get; }

    /// <summary>True while <see cref="Mod.OnGameTree"/> is running; false once it has returned.</summary>
    public bool Open => _open;

    internal ulong Owner { get; }
    internal string Directory { get; }
    internal Func<string>? BaseTreeReader { get; }
    internal Func<string, string>? DefineWriter { get; }

    internal void Close() => _open = false;
}
