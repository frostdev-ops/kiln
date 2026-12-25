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
        public readonly List<string> Steps = [];
        private readonly Dictionary<ulong, string> _open = [];
        private ulong _next;

        public int Open => _open.Count;

        public bool Begin(string id, string name, IReadOnlyList<string> files, string fingerprint, out ulong ticket)
        {
            ticket = 0;
            if (Skip.Contains(id)) { Steps.Add("skip " + id); return false; }
            // a folder mod is watched by its DLL and manifest, which are there
            Assert.True(files.Count == 2 || fingerprint.Length > 0);
            Assert.All(files, f => Assert.True(File.Exists(f), f));
            ticket = ++_next;
            _open[ticket] = id;
            Steps.Add("begin " + id);
            return true;
        }

        public void End(ulong ticket)
        {
            if (_open.Remove(ticket, out var id)) Steps.Add("end " + id);
        }

        public IReadOnlyList<SkippedStart> Skipped() => [.. Skip.Select(id => new SkippedStart("kiln", id, id, null))];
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
        Assert.Equal("skipped, the game may have crashed while it was starting", lib.Error);
        var consumer = Mods.Get("sample-consumer")!;
        Assert.Equal(ModState.Skipped, consumer.State);  // it did nothing: skipped, never "failed"
        Assert.EndsWith("skipped, the game may have crashed while it was starting", consumer.Error);
        Assert.DoesNotContain("begin sample-lib", guard.Steps);
        Assert.Equal(0, guard.Open);

        var listed = Assert.Single(Mods.SkippedStarts);
        Assert.Equal(("kiln", "sample-lib", ModLoader.Kiln), (listed.Kind, listed.Id, listed.Loader));
    }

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
