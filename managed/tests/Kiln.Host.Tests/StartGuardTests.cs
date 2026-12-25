// SPDX-License-Identifier: MIT
// The crash guard around .NET mods' starts (StartGuard.cs). The core's half (marks, the next start, a changed file) is
// native/core/tests/start_guard_test.cpp.
using Kiln.Host;
using Xunit;

namespace Kiln.Host.Tests;

public sealed class StartGuardTests : ModsFixture
{
    private sealed class FakeGuard : IStartGuard
    {
        public readonly HashSet<string> Skip = [];
        public string Why = StartGuardReasons.Crashed;
        public readonly List<string> Steps = [];
        public readonly Dictionary<string, IReadOnlyList<string>> NeededBy = [];
        public readonly Dictionary<string, IReadOnlyList<string>> Files = [];
        public uint? Crashed;
        private readonly Dictionary<ulong, string> _open = [];
        private ulong _next;

        public int Open => _open.Count;

        public string? Begin(string id, string name, IReadOnlyList<string> files, string fingerprint, IReadOnlyList<string> neededBy, out ulong ticket)
        {
            ticket = 0;
            NeededBy[id] = neededBy;
            Files[id] = files;
            if (Skip.Contains(id)) { Steps.Add("skip " + id); return Why; }
            // a folder mod is watched by its DLL and manifest, which are there
            Assert.True(files.Count == 2 || fingerprint.Length > 0);
            Assert.All(files, f => Assert.True(File.Exists(f), f));
            ticket = ++_next;
            _open[ticket] = id;
            Steps.Add("begin " + id);
            return null;
        }

        public void End(ulong ticket)
        {
            if (_open.Remove(ticket, out var id)) Steps.Add("end " + id);
        }

        public void Crashing(uint code) => Crashed = code;

        public IReadOnlyList<SkippedStart> Skipped() => [.. Skip.Select(id => new SkippedStart("kiln", id, id, null, Why == StartGuardReasons.Crashed))];
        public bool Clear(string kind, string id) => kind == "kiln" && Skip.Remove(id);
    }

    private ModManager Manager(FakeHost host, FakeGuard guard) => NewManager(host, new ModManagerOptions
    {
        KilnVersion = host.Version, HasFeature = host.HasFeature, StartGuard = guard,
    });

    [Fact]
    public void A_start_is_written_down_around_OnLoad()
    {
        InstallHello();
        var host = new FakeHost();
        var guard = new FakeGuard();
        var openDuringOnLoad = -1;
        host.OnLine = line => { if (line.Contains("hello from C#", StringComparison.Ordinal)) openDuringOnLoad = guard.Open; };
        using var mods = Manager(host, guard);
        mods.LoadAll();
        Assert.Equal(["begin hello", "end hello"], guard.Steps);
        Assert.Equal(1, openDuringOnLoad);
        Assert.Empty(Mods.SkippedStarts);
    }

    [Fact]
    public void A_skipped_mod_and_its_dependents_wait_and_the_others_load()
    {
        InstallHello();
        InstallLibSet();
        var host = new FakeHost();
        var guard = new FakeGuard();
        guard.Skip.Add("sample-lib");
        using var mods = Manager(host, guard);
        mods.LoadAll();

        Assert.True(Mods.IsLoaded("hello"));
        var lib = Mods.Get("sample-lib")!;
        Assert.Equal(ModState.Skipped, lib.State);
        Assert.Equal("skipped, the game crashed while it was starting", lib.Error);
        var consumer = Mods.Get("sample-consumer")!;
        Assert.Equal(ModState.Skipped, consumer.State);  // it did nothing: skipped, never "failed"
        Assert.Equal("its dependency sample-lib is skipped, the game crashed while it was starting", consumer.Error);
        Assert.DoesNotContain("begin sample-lib", guard.Steps);
        // what a world would lose of the mods behind it counts as its own, so the guard is told of them
        Assert.Contains("sample-consumer", guard.NeededBy["sample-lib"]);
        Assert.DoesNotContain("hello", guard.NeededBy["sample-lib"]);
        Assert.Empty(guard.NeededBy["hello"]);
        Assert.Equal(0, guard.Open);

        var listed = Assert.Single(Mods.SkippedStarts);
        Assert.Equal(("kiln", "sample-lib", ModLoader.Kiln, true), (listed.Kind, listed.Id, listed.Loader, listed.CrashSeen));
    }

    [Fact]
    public void A_start_that_was_cut_off_twice_says_so()
    {
        InstallLibSet();
        var host = new FakeHost();
        var guard = new FakeGuard { Why = StartGuardReasons.CutOff };
        guard.Skip.Add("sample-lib");
        using var mods = Manager(host, guard);
        mods.LoadAll();
        Assert.Equal("skipped, its start was cut off twice (the game crashed, was closed or was ended)", Mods.Get("sample-lib")!.Error);
        Assert.Equal("its dependency sample-lib is " + StartGuardReasons.CutOff, Mods.Get("sample-consumer")!.Error);
        Assert.False(Assert.Single(Mods.SkippedStarts).CrashSeen);
    }

    [Fact]
    public void Try_again_brings_back_the_mods_behind_it_too()
    {
        InstallLibSet();
        var host = new FakeHost();
        var guard = new FakeGuard();
        guard.Skip.Add("sample-lib");
        using var mods = Manager(host, guard);
        mods.LoadAll();
        Assert.False(Mods.IsLoaded("sample-consumer"));

        Assert.True(Mods.TryAgain("kiln", "sample-lib"));
        Assert.True(mods.Reload("sample-lib", out var error), error);
        Assert.True(Mods.IsLoaded("sample-lib"));
        Assert.True(Mods.IsLoaded("sample-consumer"));
        Assert.Equal(0, guard.Open);
    }

    [Fact]
    public void A_server_mod_skipped_in_a_hosted_world_is_asked_about_again_in_the_next_one()
    {
        InstallHello();
        var host = new FakeHost();
        var guard = new FakeGuard();
        guard.Skip.Add("hello");
        using var mods = NewManager(host, new ModManagerOptions
        {
            KilnVersion = host.Version, HasFeature = host.HasFeature, StartGuard = guard, Side = ManifestSide.Client,
        });
        mods.LoadAll();
        Assert.Empty(mods.StartHosting());
        Assert.Equal(StartGuardReasons.Crashed, Mods.Get("hello")!.Error);
        mods.StopHosting("test");
        Assert.Equal(StartGuardReasons.Crashed, Mods.Get("hello")!.Error);  // the menu still says why

        Assert.True(Mods.TryAgain("kiln", "hello"));
        Assert.Equal(["hello"], mods.StartHosting());
        mods.StopHosting("test");
    }

    [Fact]
    public void An_exception_that_ends_the_process_is_told_to_the_guard()
    {
        var host = new FakeHost();
        var guard = new FakeGuard();
        using var mods = Manager(host, guard);
        mods.Crashing(0x80131509);
        Assert.Equal(0x80131509, guard.Crashed);
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("disabled in profile", false)]
    [InlineData("side 'server': loads while this client hosts a world", false)]
    [InlineData(StartGuardReasons.Crashed, true)]
    [InlineData("its dependency lib is " + StartGuardReasons.CutOff, true)]
    public void The_guards_reasons_are_told_apart_from_every_other(string? error, bool its) =>
        Assert.Equal(its, StartGuardReasons.In(error) is not null);

    [Fact]
    public void Try_again_then_a_reload_starts_the_mod()
    {
        InstallHello();
        var host = new FakeHost();
        var guard = new FakeGuard();
        guard.Skip.Add("hello");
        using var mods = Manager(host, guard);
        mods.LoadAll();
        Assert.False(Mods.IsLoaded("hello"));
        Assert.False(host.Has("hello from C#"));

        // a reload alone does not run it
        Assert.False(mods.Reload("hello", out _));
        Assert.False(host.Has("hello from C#"));

        Assert.True(Mods.TryAgain("kiln", "hello"));
        Assert.False(Mods.TryAgain("kiln", "hello"));
        Assert.True(mods.Reload("hello", out var error), error);
        Assert.True(Mods.IsLoaded("hello"));
        Assert.True(host.Has("hello from C#"));
        Assert.Equal(0, guard.Open);
    }
}
