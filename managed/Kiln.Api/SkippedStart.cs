// SPDX-License-Identifier: MIT
namespace Kiln;

/// <summary>A mod Kiln does not start because the game crashed in its last start, or because its start was cut off twice in a
/// row (<see cref="CrashSeen"/> says which). It is tried again when its file changes, or after <see cref="Mods.TryAgain"/>.
/// Listed by <see cref="Mods.SkippedStarts"/>. Since 1.0.</summary>
public sealed class SkippedStart
{
    internal SkippedStart(string kind, string id, string name, DateTimeOffset? since, bool crashSeen)
    {
        Kind = kind;
        Id = id;
        Name = name;
        Since = since;
        CrashSeen = crashSeen;
    }

    /// <summary>Whose mod it is, as Kiln wrote it down: <c>"kiln"</c>, <c>"native"</c>, <c>"dllmod"</c>,
    /// <c>"greeneye"</c>, <c>"emf"</c>, <c>"set"</c>, <c>"flame"</c>, <c>"shroudtopia"</c>, <c>"shroudlink"</c>, or a
    /// native host's own word.</summary>
    public string Kind { get; }

    /// <summary>The loader, or <see cref="ModLoader.Unknown"/> for a kind of a native host's own.</summary>
    public ModLoader Loader => ModLoaderNames.Parse(Kind);

    /// <summary>The mod's id within its kind.</summary>
    public string Id { get; }

    /// <summary>The mod's display name; may be empty.</summary>
    public string Name { get; }

    /// <summary>When the start that did not return began (UTC), when known.</summary>
    public DateTimeOffset? Since { get; }

    /// <summary>True: Kiln saw the game crash in that start. False: Kiln saw no crash; the start was cut off twice in a row
    /// (the game was closed or ended, or it crashed in a way Kiln could not see).</summary>
    public bool CrashSeen { get; }

    /// <summary>The kind, id, reason and time, for logs.</summary>
    public override string ToString() =>
        $"{Kind}:{Id} {(CrashSeen ? StartGuardReasons.Crashed : StartGuardReasons.CutOff)}, since {Since:u}";
}
