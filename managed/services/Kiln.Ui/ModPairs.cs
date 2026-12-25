// SPDX-License-Identifier: MIT
// A mod and its Kiln settings part ("settingsFor" in kiln.mod.json) are one row of the Mods page. The rule is the launcher's
// Mods list's (launcher/src/shell/mods.ts attachPairs and attachFoundPairs): change them together, both read the cases of
// schema/fixtures/mod-pairs.json. Only a declared pair counts, never a name, and only when it is clear: one settings mod
// for one mod.
namespace Kiln;

internal static class ModPairs
{
    /// <summary>What the profile says of a row: its switch there (null: not listed, a mod of the game folder) and the
    /// "engine/id" names the launcher may know the mod by, for an engine that reports it under another one.</summary>
    internal readonly record struct Listing(bool? On, IReadOnlyList<string> Names);

    /// <summary>Folds each pair of <paramref name="mods"/> into the gameplay mod's row and gives settings whose mod is not
    /// there a note. <paramref name="listing"/> is what the profile says of a row.</summary>
    internal static List<CatalogMod> Fold(List<CatalogMod> mods, Func<CatalogMod, Listing> listing)
    {
        if (!mods.Exists(IsSettings)) return mods;
        // a second copy the page names under another row (DuplicateInstalls) is no part of its own
        var copies = DuplicateInstalls.Group(mods);
        var rows = mods.Where(m => !(copies.TryGetValue(m, out var under) && under.Count == 0)).ToList();
        var said = new Dictionary<CatalogMod, Listing>(ReferenceEqualityComparer.Instance);
        Listing Says(CatalogMod m) => said.TryGetValue(m, out var l) ? l : said[m] = listing(m);
        bool Listed(CatalogMod m) => Says(m).On is not null;
        bool On(CatalogMod m) => Says(m).On ?? m.State != ModRunState.Disabled;

        // what settings can be for: no settings mod itself, and a mod that runs (Ember mods do not yet)
        var able = rows.Where(m => m.SettingsFor is null && m.Engine != "ember").ToList();
        var byId = able.ToLookup(m => Key(m.Engine, m.Id), StringComparer.Ordinal);
        var byName = able.SelectMany(m => Says(m).Names.Select(name => (name, m))).ToLookup(x => x.name, x => x.m, StringComparer.Ordinal);
        CatalogMod[] Games(string key) => byId.Contains(key) ? byId[key].ToArray() : byName[key].ToArray();
        var settings = rows.Where(IsSettings).ToLookup(TargetOf, StringComparer.Ordinal);
        var targeted = rows.Where(m => IsSettings(m) && Listed(m)).Select(TargetOf).ToHashSet(StringComparer.Ordinal);

        var pairs = new Dictionary<CatalogMod, CatalogMod>(ReferenceEqualityComparer.Instance);  // the mod's row -> its settings
        var folded = new HashSet<CatalogMod>(ReferenceEqualityComparer.Instance);
        foreach (var claim in settings)
        {
            var games = Games(claim.Key);
            // the profile's own pair; settings that are on for a mod that is off or gone stay a row and say so
            if (claim.Where(m => Listed(m) && !targeted.Contains(Key(m.Engine, m.Id))).ToArray() is [var part] &&
                games.Where(Listed).ToArray() is [var game] && !game.Missing && (On(game) || !On(part)))
                Pair(game, part);
            // settings in the game folder, which no switch turns off: with the one mod they can be for
            else if (claim.ToArray() is [var loose] && !Listed(loose) && games is [var only])
                Pair(only, loose);
        }
        void Pair(CatalogMod game, CatalogMod part)
        {
            pairs[game] = part;
            folded.Add(part);
        }

        var result = new List<CatalogMod>(mods.Count);
        foreach (var m in mods)
        {
            if (folded.Contains(m)) continue;
            if (pairs.TryGetValue(m, out var part)) result.Add(Join(m, part, On(m), On(part)));
            else if (IsSettings(m) && On(m) && !m.NeedsAttention && !Games(TargetOf(m)).Any(g => On(g) && !g.Missing))
                result.Add(SettingsOnly(m, hasCopies: copies.ContainsKey(m)));
            else result.Add(m);
        }
        return result;
    }

    private static bool IsSettings(CatalogMod m) => m.Engine == "kiln" && m.SettingsFor is { Engine.Length: > 0 };

    internal static string Key(string engine, string id) => engine + "/" + id.ToLowerInvariant();

    private static string TargetOf(CatalogMod m) => Key(m.SettingsFor!.Value.Engine, m.SettingsFor.Value.Id);

    // the Mods list's "Settings only": switched on, and the mod they are for is not there or is switched off
    private static CatalogMod SettingsOnly(CatalogMod m, bool hasCopies)
    {
        var (engine, id) = m.SettingsFor!.Value;
        return m with
        {
            Reason = m.Reason ?? KilnText.T("modspage.detail.settings_only", ("id", engine + ":" + id)),
            // the attention colour; not on a row with other copies, which DuplicateInstalls names under it only while it is plain
            Warn = m.Warn || (!hasCopies && m.State == ModRunState.Loaded),
        };
    }

    // how bad a part's state is for the pair's row; a part that is switched off counts for nothing
    private static int Severity(CatalogMod m) => m.NeedsAttention ? 3
        : m.State == ModRunState.NotLoaded && !ModsRules.OwnLoaderRuns(m) ? 2
        : m.State == ModRunState.Waiting ? 1 : 0;

    /// <summary>What the page calls one part of a pair where it says something of that part alone ("Kiln: Failed"): its
    /// engine; for the settings of a mod of the same engine "Settings", and null for that mod.</summary>
    internal static string? PartName(IReadOnlyList<CatalogMod> pair, CatalogMod part) =>
        pair[0].Engine != pair[1].Engine ? ModsRules.EngineLabel(part.Engine)
        : ReferenceEquals(part, pair[1]) ? KilnText.T("modspage.detail.settings") : null;

    // The pair's row: the mod's name, version, folder and key, and the worse of the two states. What either part says
    // stays, the worse part's words first, each under its part's name.
    private static CatalogMod Join(CatalogMod game, CatalogMod settings, bool gameOn, bool settingsOn)
    {
        // settings that are off are only off, also while the crash guard has them on its list
        if (!settingsOn && settings.CrashSkipped)
            settings = settings with { SkippedStartId = null, State = ModRunState.Disabled, Word = "", Reason = null, Help = null };
        CatalogMod[] pair = [game, settings];
        var settingsWorse = (settingsOn ? Severity(settings) : 0) > (gameOn ? Severity(game) : 0);
        var (worse, other) = settingsWorse ? (settings, game) : (game, settings);
        var gameSays = game.Reason ?? (game.NeedsAttention ? game.Chip : null);
        var settingsOff = !settingsOn || settings.State == ModRunState.Disabled;
        var settingsSays = settingsOff && game.State == ModRunState.Disabled ? null  // both are off: the mod says so
            : settings.Reason ?? (settingsWorse ? settings.Chip : settingsOff ? KilnText.T("catalog.profile.off") : null);
        // the mod's own words need no name while nothing is wrong with it and its settings say nothing
        var plain = settingsSays is null && !game.NeedsAttention;
        string? Named(CatalogMod part, string? says) =>
            says is null ? null : !plain && PartName(pair, part) is { } name ? name + ": " + says : says;
        string?[] lines = [Named(game, gameSays), Named(settings, settingsSays)];
        if (settingsWorse) Array.Reverse(lines);
        var reason = string.Join("\n", lines.Where(line => line is not null));
        return game with
        {
            Pair = pair,
            State = worse.State, Missing = worse.Missing, Word = worse.Word, Help = worse.Help ?? other.Help,
            SkippedStartId = worse.SkippedStartId,  // (Try again goes through the parts)
            Reason = reason.Length > 0 ? reason : null, Warn = game.Warn || settings.Warn,
            SearchText = game.SearchText + " " + settings.SearchText,
        };
    }
}
