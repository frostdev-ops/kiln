// SPDX-License-Identifier: MIT
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Kiln.Host;
using Xunit;

namespace Kiln.Host.Tests;

public sealed class KnownModsTests
{
    private sealed class FakeHost : IHostServices
    {
        private ulong _next = 1;
        public ulong OwnerCreate(string id) => _next++;
        public void OwnerRevoke(ulong owner) { }
        public void Log(LogLevel level, string text) { }
    }

    [Fact]
    public void ParseJson_reads_all_fields_and_falls_back_display_name()
    {
        const string json = """
            [
              {"id":"skilltree-expanded","loader":"shroudforge","name":"SkillTree Expanded","version":"2.1.0","installed":true,"enabled":true,"aliases":["SkillTreeExpanded"]},
              {"id":"eml-tweaks","loader":"eml","name":"","version":"","installed":true,"enabled":false}
            ]
            """;
        var mods = ModLoaderNames.ParseJson(json);
        Assert.Equal(2, mods.Count);
        Assert.Equal("skilltree-expanded", mods[0].Id);
        Assert.Equal(ModLoader.ShroudForge, mods[0].Loader);
        Assert.Equal("shroudforge", mods[0].LoaderName);
        Assert.Equal("SkillTree Expanded", mods[0].DisplayName);
        Assert.Equal("2.1.0", mods[0].Version);
        Assert.True(mods[0].IsInstalled);
        Assert.True(mods[0].IsEnabled);
        Assert.Contains("SkillTreeExpanded", mods[0].Aliases);

        Assert.Equal("eml-tweaks", mods[1].DisplayName);  // never null or empty
        Assert.Equal(ModLoader.Eml, mods[1].Loader);
        Assert.True(mods[1].IsInstalled);
        Assert.False(mods[1].IsEnabled);
    }

    [Fact]
    public void Mods_queries_cross_loader_entries_with_prefix_and_aliases()
    {
        var prev = ModsBackend.Current;
        var tmp = Path.Combine(Path.GetTempPath(), "kiln-known-mods-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmp);
        try
        {
            var profile = new HostProfile
            {
                KnownMods =
                [
                    new KnownModInfo
                    {
                        Id = "skilltree-expanded",
                        Loader = ModLoader.ShroudForge,
                        LoaderName = "shroudforge",
                        DisplayName = "SkillTree Expanded",
                        Version = "2.1.0",
                        IsInstalled = true,
                        IsEnabled = true,
                        Aliases = ["SkillTreeExpanded"],
                    },
                    new KnownModInfo
                    {
                        Id = "skilltree-expanded",
                        Loader = ModLoader.Eml,
                        LoaderName = "eml",
                        DisplayName = "Old EML Copy",
                        Version = "1.0.0",
                        IsInstalled = true,
                        IsEnabled = false,
                    },
                    new KnownModInfo
                    {
                        Id = "disabled-sf",
                        Loader = ModLoader.ShroudForge,
                        LoaderName = "shroudforge",
                        DisplayName = "Disabled SF",
                        Version = "0.8.0",
                        IsInstalled = true,
                        IsEnabled = false,
                    },
                ],
            };
            using var mgr = new ModManager(new FakeHost(), Path.Combine(tmp, "mods"), Path.Combine(tmp, "data"),
                new ModManagerOptions { Profile = profile });
            ModsBackend.Current = mgr;

            Assert.Equal(3, Mods.Known.Count);
            Assert.True(Mods.IsInstalled("skilltree-expanded"));
            Assert.True(Mods.IsEnabled("skilltree-expanded"));
            Assert.Equal("2.1.0", Mods.VersionOf("skilltree-expanded"));  // prefers enabled entry

            Assert.True(Mods.IsEnabled("SkillTreeExpanded", ModLoader.ShroudForge));  // alias
            Assert.True(Mods.IsEnabled("shroudforge:skilltree-expanded"));  // prefix syntax
            Assert.True(Mods.IsInstalled("eml:skilltree-expanded"));
            Assert.False(Mods.IsEnabled("eml:skilltree-expanded"));
            Assert.Equal("1.0.0", Mods.VersionOf("skilltree-expanded", ModLoader.Eml));

            Assert.True(Mods.IsInstalled("disabled-sf", ModLoader.ShroudForge));
            Assert.False(Mods.IsEnabled("disabled-sf", ModLoader.ShroudForge));
            Assert.False(Mods.IsInstalled("missing-mod"));
            Assert.Null(Mods.VersionOf("missing-mod"));
        }
        finally
        {
            ModsBackend.Current = prev;
            try { Directory.Delete(tmp, true); } catch { }
        }
    }

    private static readonly byte[] ProfileIdBytes = PinUtf8("p1");
    private static readonly byte[] KnownModsBytes = PinUtf8(
        """[{"id":"flameborn","loader":"shroudforge","name":"Flameborn","version":"1.2.0","installed":true,"enabled":true}]""");
    private static nint _activeProfileTable;
    private static int _knownModsCalls;

    private static byte[] PinUtf8(string s)
    {
        var raw = Encoding.UTF8.GetBytes(s);
        var pinned = GC.AllocateArray<byte>(raw.Length, pinned: true);
        raw.CopyTo(pinned, 0);
        return pinned;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe void* FakeService(KilnStr name, uint minVersion) =>
        name.ToString() == KilnProfileApi.Name_ && minVersion <= 1 ? (void*)_activeProfileTable : null;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint FakeMode() => KilnProfileApi.ModeActive;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe KilnStr FakeId() =>
        new() { Ptr = (byte*)Unsafe.AsPointer(ref MemoryMarshal.GetArrayDataReference(ProfileIdBytes)), Len = (nuint)ProfileIdBytes.Length };

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe KilnStr FakeEmptyStr() => default;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static ulong FakeGen() => 7;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint FakeCount(uint kind) => 0;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe int FakeGet(uint kind, uint index, KilnProfileMod* mod) => KilnAbi.ErrNotFound;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint FakeDropins() => 0;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe KilnStr FakeKnownMods()
    {
        _knownModsCalls++;
        return new() { Ptr = (byte*)Unsafe.AsPointer(ref MemoryMarshal.GetArrayDataReference(KnownModsBytes)), Len = (nuint)KnownModsBytes.Length };
    }

    [Fact]
    public unsafe void HostProfile_Read_checks_KilnProfileApi_size_both_ways()
    {
        Assert.Equal(88u, KilnProfileApi.SizeV1);
        Assert.Equal(96, sizeof(KilnProfileApi));

        var api = new KilnApi { Service = &FakeService };

        // 1. Pre-1.0 88-byte v1 table: accepted for v1 fields, must NOT call offset-88 KnownMods.
        var table = new KilnProfileApi
        {
            Size = KilnProfileApi.SizeV1,
            Version = KilnProfileApi.Version1,
            Mode = &FakeMode,
            Id = &FakeId,
            Name = &FakeId,
            Generation = &FakeGen,
            Count = &FakeCount,
            Get = &FakeGet,
            Dropins = &FakeDropins,
            ConfigDir = &FakeEmptyStr,
            DataDir = &FakeEmptyStr,
            Json = &FakeEmptyStr,
            KnownMods = &FakeKnownMods,
        };
        _knownModsCalls = 0;
        _activeProfileTable = (nint)(&table);
        var v1 = HostProfile.Read(&api);
        Assert.Equal(ProfileMode.Active, v1.Mode);
        Assert.Equal("p1", v1.Id);
        Assert.Equal(7ul, v1.Generation);
        Assert.Empty(v1.KnownMods);
        Assert.Equal(0, _knownModsCalls);

        // 2. 1.0 96-byte table: reads KnownMods cleanly.
        table.Size = (uint)sizeof(KilnProfileApi);
        var v10 = HostProfile.Read(&api);
        Assert.Equal(ProfileMode.Active, v10.Mode);
        var mod = Assert.Single(v10.KnownMods);
        Assert.Equal("flameborn", mod.Id);
        Assert.Equal(ModLoader.ShroudForge, mod.Loader);
        Assert.True(mod.IsEnabled);
        Assert.Equal(1, _knownModsCalls);

        // 3. Truncated table (< 88 bytes): safely rejected as Legacy without dereferencing v1 pointers.
        table.Size = KilnProfileApi.SizeV1 - 8;
        var bad = HostProfile.Read(&api);
        Assert.Equal(ProfileMode.Legacy, bad.Mode);
    }
}
