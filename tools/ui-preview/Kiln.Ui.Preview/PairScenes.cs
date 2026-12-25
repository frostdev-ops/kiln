// SPDX-License-Identifier: MIT
// Shell scenes (preview.sh --shell-scene mods-pair...) of the Mods page with a mod whose author ships a gameplay part for
// another engine and a Kiln part holding its settings ("settingsFor" in kiln.mod.json): one row, its detail naming both, the
// row of a pair whose Kiln part failed or whose both parts did, and a settings part whose gameplay mod is off. The scene's own small profile and
// engine report, read by the real ModCatalog. Output: $KILN_OUT/preview/shell/<scene>.png.
using System.Text.Json;

namespace Kiln.UiPreview;

internal static unsafe class PairScenes
{
    internal enum Show { Pair, Failed, BothFailed, GameOff }

    private sealed record Part(string Engine, string Id, string Name, string Version, string About);

    private static readonly Part[] Mods =
    [
        new("greeneye", "waystones", "Waystones", "2.1.0", "Stones you can travel between."),
        new("kiln", "waystones-settings", "Waystones", "1.0.0", "The settings of Waystones."),
        new("greeneye", "night-lights", "Night Lights", "1.4.2", "Lanterns that light themselves at dusk."),
        new("kiln", "tidy-chests", "Tidy Chests", "0.9.0", "Sorts a chest with one button."),
        new("kiln", "trail-marks", "Trail Marks", "3.0.1", "Marks the way you came."),
    ];

    internal static void Scene(PlateRun r, Show show)
    {
        Catalog(r, show);
        if (KilnShell.Provided(ShellSection.Mods) is not PageMods page)
        {
            r.Notes.Add("the Mods page (PageMods) is not in this tree");
            r.Settle();
            return;
        }
        page.HasSettings = id => id is "waystones-settings" or "tidy-chests";
        page.Invalidate();
        r.Owned.Add(new Undo(() =>
        {
            page.HasSettings = new PageMods().HasSettings;
            page.Invalidate();
        }));
        PlatesShell.Open(r, ShellSection.Mods, "mod:" + (show == Show.GameOff ? "waystones-settings" : "waystones"));
        PageMods.About.WaitForReads();  // the authors and descriptions, read on a worker
        for (var i = 0; i < 4; i++) r.Frame();
        Plates.Mouse(-1000, -1000, 0);
        r.Settle(2);
        r.Notes.Add("rows: " + string.Join(", ", page.Library.Rows.Select(x => $"{x.Title} [{x.Badge}] {x.Subtitle}")));
    }

    private static void Catalog(PlateRun r, Show show)
    {
        var root = Path.Combine(r.Work, "session");
        var kiln = Directory.CreateDirectory(Path.Combine(root, "kiln")).FullName;
        var state = Directory.CreateDirectory(Path.Combine(kiln, "state")).FullName;
        string FolderOf(Part p) => Path.Combine(root, "library", p.Engine, p.Id, p.Version);
        bool Off(Part p) => show == Show.GameOff && p is { Engine: "greeneye", Id: "waystones" };

        var kilnMods = new List<KilnModInput>();
        foreach (var p in Mods)
        {
            var folder = Directory.CreateDirectory(FolderOf(p)).FullName;
            File.WriteAllText(Path.Combine(folder, p.Engine == "kiln" ? "kiln.mod.json" : "mod.json"), JsonSerializer.Serialize(new
            {
                id = p.Id, name = p.Name, version = p.Version, authors = new[] { "Lantern Works" }, description = p.About,
            }));
            if (p.Engine != "kiln") continue;
            var failed = (show is Show.Failed or Show.BothFailed) && p.Id == "waystones-settings";
            kilnMods.Add(new KilnModInput(p.Id, p.Name, p.Version, folder, ModSide.Client, failed ? ModState.Failed : ModState.Loaded,
                failed ? "Needs Workshop Library 1.0 or newer, which is not installed." : null, [], failed ? -1 : kilnMods.Count)
            {
                SettingsFor = p.Id == "waystones-settings" ? ("greeneye", "waystones") : null,
            });
        }

        var profile = Mods.GroupBy(p => p.Engine).ToDictionary(g => g.Key,
            g => g.Select(p => new { id = p.Id, version = p.Version, path = FolderOf(p), enabled = !Off(p) }).ToArray());
        var profileFile = Path.Combine(kiln, "profile.json");
        File.WriteAllText(profileFile, JsonSerializer.Serialize(new
        {
            format = 1, id = "springlands", name = "Springlands", generation = 1, dropins = false, mods = profile,
        }));
        File.WriteAllText(Path.Combine(state, "boot.json"), JsonSerializer.Serialize(new
        {
            format = 1, pid = Environment.ProcessId, side = "client", kiln = "0.2.0-dev",
            profile = new { mode = "active", id = "springlands", name = "Springlands", file = profileFile, missing = Array.Empty<object>() },
            chain = Array.Empty<object>(), plugins = Array.Empty<object>(),
        }));
        File.WriteAllText(Path.Combine(state, "native.json"), JsonSerializer.Serialize(new
        {
            format = 1, pid = Environment.ProcessId, phase = "boot", mods = Array.Empty<object>(),
        }));
        File.WriteAllText(Path.Combine(state, "greeneye.json"), JsonSerializer.Serialize(new
        {
            format = 1, pid = Environment.ProcessId, status = "running",
            mods = Mods.Where(p => p.Engine == "greeneye" && !Off(p)).Select(p => (Part: p, Bad: show == Show.BothFailed && p.Id == "waystones")).Select(x => new
            {
                id = x.Part.Id, name = x.Part.Name, version = x.Part.Version, state = x.Bad ? "failed" : "loaded",
                reason = x.Bad ? "it was made for another version of the game" : null, folder = FolderOf(x.Part), side = "client",
            }).ToArray(),
        }));

        ModCatalog.Sources = () => new CatalogSources
        {
            KilnRoot = kiln, KilnMods = () => kilnMods, Side = "client", ProcessStartUtc = DateTime.UtcNow.AddMinutes(-5),
        };
        ModCatalog.SetForTests(null);
        ModCatalog.WaitForSnapshot();
    }

    private sealed class Undo(Action undo) : IDisposable
    {
        public void Dispose() => undo();
    }
}
