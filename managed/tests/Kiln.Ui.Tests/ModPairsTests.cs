// SPDX-License-Identifier: MIT
// A mod and its Kiln settings part ("settingsFor" in kiln.mod.json) are one row of the in-game Mods page, as in the
// launcher's Mods list (launcher/src/shell/mods.ts attachPairs): only a declared pair counts, never the same name.
using System.Text.Json;
using Xunit;

#pragma warning disable KILNX033 // the redesign's experimental surface

namespace Kiln.ModPairsTests;

public sealed class ModPairsTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "kiln-pairs-" + Guid.NewGuid().ToString("N"));
    private string KilnRoot => Path.Combine(_root, "kiln");
    private string State => Path.Combine(KilnRoot, "state");
    private const int Pid = 4242;
    private static readonly DateTime Start = DateTime.UtcNow.AddMinutes(-30);  // files written now are of this start
    private static long ReportMs => new DateTimeOffset(Start).ToUnixTimeMilliseconds() + 60_000;

    public ModPairsTests() => Directory.CreateDirectory(State);

    public void Dispose()
    {
        try { Directory.Delete(_root, true); }
        catch (IOException) { }
    }

    private void Write(string file, object o) => File.WriteAllText(Path.Combine(State, file), JsonSerializer.Serialize(o));

    private string Dir(params string[] parts)
    {
        var p = Path.Combine([_root, .. parts]);
        Directory.CreateDirectory(p);
        return p;
    }

    // The profile and what the GreenEye engine reports for it: the gameplay part "radiance" 2.1.0, its settings part beside it.
    private void Profile(bool gameplayOn = true, bool settingsOn = true, string gameplayState = "loaded", string reason = "")
    {
        var game = Dir("library", "greeneye", "radiance");
        var settings = Dir("library", "kiln", "radiance-controls");
        var file = Path.Combine(KilnRoot, "profile.json");
        File.WriteAllText(file, JsonSerializer.Serialize(new
        {
            format = 1, id = "p", name = "Test", generation = 1, dropins = false,
            mods = new
            {
                kiln = new[] { new { id = "radiance-controls", version = "1.0.0", path = settings, enabled = settingsOn } },
                greeneye = new[] { new { id = "radiance", version = "2.1.0", path = game, enabled = gameplayOn } },
            },
        }));
        Write("boot.json", new { format = 1, pid = Pid, side = "client", profile = new { mode = "active", id = "p", name = "Test", file, missing = Array.Empty<object>() }, plugins = Array.Empty<object>(), chain = Array.Empty<object>() });
        var reported = gameplayOn
            ? new object[] { new { id = "radiance", name = "Radiance", version = "2.1.0", status = gameplayState, reason, folder = game } }
            : [];
        Write("greeneye.json", new { format = 1, updatedUnixMs = ReportMs, mods = reported });
    }

    // Kiln's report of a settings mod; by default the one that declares greeneye:radiance.
    private KilnModInput Settings(ModState state = ModState.Loaded, string? error = null, string id = "radiance-controls",
        string name = "Radiance", (string, string)? target = null) =>
        new(id, name, "1.0.0", Path.Combine(_root, "library", "kiln", id), ModSide.Client, state, error, [], 0)
        {
            SettingsFor = target ?? ("greeneye", "radiance"),
        };

    private CatalogSnapshot Read(params KilnModInput[] kiln) => ModCatalog.Read(new CatalogSources
    {
        KilnRoot = KilnRoot, Pid = Pid, ProcessStartUtc = Start, KilnMods = () => kiln, Side = "client",
    });

    private static ModsLibrary Library(CatalogSnapshot s, string search = "", ModsEngine engine = ModsEngine.All)
    {
        var lib = new ModsLibrary();
        lib.SetFilters(search, engine, ModsStateTab.All);
        lib.Update(s, new PageModsTests.FakeFacts());
        return lib;
    }

    private static CatalogMod Row(CatalogSnapshot s, string id) => Assert.Single(s.Mods, m => m.Id == id);

    [Fact]
    public void A_mod_and_its_kiln_settings_are_one_row_that_either_engine_finds()
    {
        Profile();
        var s = Read(Settings());
        var m = Assert.Single(s.Mods);
        Assert.Equal(("greeneye", "radiance", "Radiance", "2.1.0", ModRunState.Loaded), (m.Engine, m.Id, m.Name, m.Version, m.State));
        Assert.Equal(1, MainMenuFooter.Loaded(s));
        foreach (var engine in new[] { "greeneye", "kiln" })
        {
            Assert.Equal(1, s.Engines.Single(e => e.Kind == engine).Count);
            Assert.Equal("radiance", Assert.Single(ModManagerLogic.Rows(s, new EngineFilter(engine), "")).Mod.Id);
        }
        foreach (var search in new[] { "kiln", "greeneye", "radiance-controls" })
        {
            Assert.Single(ModManagerLogic.Rows(s, EngineFilter.All, search));
            Assert.Single(Library(s, search).Rows);
        }
        Assert.Single(Library(s, engine: ModsEngine.Kiln).Rows);
        Assert.Single(Library(s, engine: ModsEngine.Other).Rows);
        Assert.Equal(1, Library(s).Total);
    }

    [Fact]
    public void The_detail_names_both_engines_and_settings_opens_the_kiln_parts_form()
    {
        Profile();
        var s = Read(Settings());
        var row = Assert.Single(Library(s).Rows);
        var page = new PageMods { HasSettings = id => id == "radiance-controls" };
        Assert.Equal("radiance-controls", page.SettingsOf(row));

        var d = ModDetail.For(row, null, new ModDetailFacts("client", s, [], true, null, false));
        Assert.Equal("Greeneye + Kiln mod", d.Caption);
        Assert.Contains("2.1.0", d.Byline);
        Assert.Contains(d.Pairs, p => p.Key == "Settings" && p.Value.StartsWith("Kiln", StringComparison.Ordinal) && p.Value.Contains("1.0.0"));
        Assert.Contains(d.Raw, p => p.Value == "radiance");
        Assert.Contains(d.Raw, p => p.Value == "radiance-controls");
    }

    [Fact]
    public void A_failed_half_fails_the_row_and_the_row_says_which()
    {
        Profile();
        var s = Read(Settings(ModState.Failed, "boom"));
        var m = Assert.Single(s.Mods);
        Assert.Equal((ModRunState.Failed, "greeneye", "2.1.0", "Kiln: Boom"), (m.State, m.Engine, m.Version, m.Reason));
        Assert.Equal(1, s.Problems);
        Assert.Equal(1, s.Engines.Single(e => e.Kind == "kiln").Problems);
        var row = Assert.Single(Library(s).Rows);
        Assert.Equal(ModPackageState.Error, row.State);
        Assert.Contains("Kiln: Failed", row.Subtitle);
        Assert.Single(ModManagerLogic.Rows(s, EngineFilter.Attention, ""));

        Profile(gameplayState: "rejected", reason: "needs a newer game");
        s = Read(Settings());
        m = Assert.Single(s.Mods);
        Assert.Equal((ModRunState.Failed, "Greeneye: Needs a newer game"), (m.State, m.Reason));
        Assert.Contains("Greeneye: Failed", Assert.Single(Library(s).Rows).Subtitle);
    }

    [Fact]
    public void A_settings_part_switched_off_leaves_the_mod_on()
    {
        Profile(settingsOn: false);
        var s = Read(Settings(ModState.Skipped, "disabled in profile"));
        var m = Assert.Single(s.Mods);
        Assert.Equal(("greeneye", ModRunState.Loaded, "Kiln: Disabled in profile"), (m.Engine, m.State, m.Reason));
        Assert.Equal(ModPackageState.On, Assert.Single(Library(s).Rows).State);
    }

    [Fact]
    public void Settings_whose_mod_is_switched_off_or_not_there_stay_their_own_row_and_say_so()
    {
        Profile(gameplayOn: false);
        var s = Read(Settings());
        Assert.Equal(2, s.Mods.Count);
        Assert.Equal("Settings only. Import or enable greeneye:radiance for gameplay.", Row(s, "radiance-controls").Reason);

        Profile();
        s = Read(Settings(target: ("greeneye", "lamp")));
        Assert.Equal(2, s.Mods.Count);
        Assert.Equal("Settings only. Import or enable greeneye:lamp for gameplay.", Row(s, "radiance-controls").Reason);
        Assert.Null(Row(s, "radiance").Reason);
    }

    [Fact]
    public void Only_a_declared_pair_counts_never_the_same_name()
    {
        Profile();
        Assert.Equal(2, Read(Settings() with { SettingsFor = null }).Mods.Count);
        // a declaration Kiln cannot read
        Assert.Equal(2, Read(Settings() with { SettingsFor = ("", "") }).Mods.Count);
        // two settings mods for one mod: which one is not Kiln's to pick
        Assert.Equal(3, Read(Settings(), Settings(id: "radiance-more")).Mods.Count);
    }

    [Fact]
    public void A_kiln_mod_and_its_settings_mod_are_one_row_too()
    {
        var game = new KilnModInput("glide", "Glide", "3.0.0", Dir("library", "kiln", "glide"), ModSide.Both, ModState.Loaded, null, [], 0);
        var s = Read(game, Settings(id: "glide-controls", name: "Glide", target: ("kiln", "glide")) with { LoadIndex = 1 });
        var m = Assert.Single(s.Mods);
        Assert.Equal(("glide", "3.0.0", 0), (m.Id, m.Version, m.LoadIndex));
        Assert.Equal(1, s.Engines.Single(e => e.Kind == "kiln").Count);
        var page = new PageMods { HasSettings = id => id == "glide-controls" };
        Assert.Equal("glide-controls", page.SettingsOf(Assert.Single(Library(s).Rows)));
    }

    [Fact]
    public void A_dependency_on_the_settings_part_is_not_missing()
    {
        Profile();
        var hud = new KilnModInput("hud", "HUD", "1.0.0", Dir("library", "kiln", "hud"), ModSide.Client, ModState.Loaded, null,
            [new("radiance-controls", "*", false)], 1);
        var s = Read(Settings(), hud);
        var row = Library(s).Rows.Single(r => r.Mod.Id == "hud");
        var d = ModDetail.For(row, null, new ModDetailFacts("client", s, [], false, null, false));
        Assert.Single(d.Needs);
        Assert.DoesNotContain(d.Needs, n => n.Tone == UiTone.Bad);
    }

    [Fact]
    public void A_skipped_copy_of_the_settings_part_is_no_row_of_its_own()
    {
        Profile();
        var copy = Dir("kiln", "mods", "radiance-controls");
        // the host's own words for a kiln/mods copy the profile wins over (DropinReasons.ProfileWins)
        var skipped = Settings(ModState.Skipped, "the profile lists radiance-controls too (the profile wins over kiln/mods)")
            with { Directory = copy };
        var lib = Library(Read(Settings(), skipped));
        var row = Assert.Single(lib.Rows);
        Assert.Equal(("radiance", copy), (row.Mod.Id, Assert.Single(row.Duplicates).Folder));
        Assert.Equal(1, lib.Total);
    }
}
