// SPDX-License-Identifier: MIT
using System.IO.Compression;
using System.Text.Json.Nodes;
using Kiln.Host;
using Xunit;

namespace Kiln.Host.Tests;

/// <summary>A start lists the mods many times over. Each step of it looks at a package's file once, and a package replaced
/// between two steps is still the one that loads.</summary>
public sealed class PackageStartReadsTests : ModsFixture
{
    private string Path_ => Path.Combine(ModsDir, "hello.kiln");

    /// <summary>Hello as a package, every entry stored: two versions of one length.</summary>
    private void Pack(string value, string version = "1.0.0")
    {
        var folder = Install("Hello", "_staging");
        var manifest = Path.Combine(folder, Manifest.FileName);
        var json = JsonNode.Parse(File.ReadAllText(manifest))!;
        json["version"] = version;
        File.WriteAllText(manifest, json.ToJsonString());
        Directory.CreateDirectory(Path.Combine(folder, "data"));
        File.WriteAllText(Path.Combine(folder, "data", "value.txt"), value);
        var staged = Path.Combine(Root, "staged.kiln");
        using (var zip = ZipFile.Open(staged, ZipArchiveMode.Create))
            foreach (var file in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
                zip.CreateEntryFromFile(file, Path.GetRelativePath(folder, file).Replace('\\', '/'), CompressionLevel.NoCompression);
        Directory.Delete(folder, true);
        File.Move(staged, Path_, true);
    }

    private static void DrainPrepared()
    {
        if (PackageContentBootstrap.TakePrepared() is not { } prepared) return;
        foreach (var lease in prepared.Leases.Values) lease.Dispose();
    }

    private void Preflight() => PackageContentBootstrap.Prepare(new FakeHost(), ModsDir, DataDir, HostProfile.Legacy, pin: true);

    /// <summary>What Entry runs between the preflight and the first load.</summary>
    private static void BootSection(ModManager mods)
    {
        mods.PrepareGameplayHooks();
        mods.RegistryCandidates();
        mods.BootCandidates();
        mods.RegistryOrder();
    }

    private string Loaded(ModManager mods) => Assert.Single(mods.Mods).ModContext.Files.ReadText("data/value.txt");

    [Fact]
    public void A_start_looks_at_a_package_once_a_step()
    {
        Pack("one");
        var looks = 0;
        var path = Path_;
        ModPackage.Looked = p => { if (p == path) looks++; };
        try
        {
            Preflight();
            Assert.Equal(1, looks);
            using var mods = NewManager(new FakeHost());
            using (mods.ReadPackagesOnce()) BootSection(mods);
            Assert.Equal(2, looks);
            mods.LoadAll();
            Assert.Equal(4, looks);  // the lists before the load: one look; after the mods' code ran: one
            Assert.Equal("one", Loaded(mods));
        }
        finally { ModPackage.Looked = null; DrainPrepared(); }
    }

    [Theory]
    [InlineData("preflight")]
    [InlineData("boot")]
    public void A_package_replaced_by_one_of_the_same_length_between_two_steps_is_the_one_that_loads(string after)
    {
        Pack("one");
        var length = new FileInfo(Path_).Length;
        try
        {
            Preflight();
            void Replace() { Pack("two", "1.0.1"); Assert.Equal(length, new FileInfo(Path_).Length); }
            if (after == "preflight") Replace();
            using var mods = NewManager(new FakeHost());
            using (mods.ReadPackagesOnce()) BootSection(mods);
            if (after == "boot") Replace();
            mods.LoadAll();
            Assert.Equal("1.0.1", Assert.Single(mods.Mods).Manifest.Version);
            Assert.Equal("two", Loaded(mods));
        }
        finally { DrainPrepared(); }
    }

    [Fact]
    public void After_a_mods_code_ran_a_step_looks_at_the_file_again()
    {
        Pack("one");
        using var mods = NewManager(new FakeHost());
        using var step = mods.ReadPackagesOnce();
        Assert.Equal("1.0.0", Assert.Single(mods.RegistryOrder()).Version);
        Pack("two", "1.0.1");
        Assert.Equal("1.0.0", Assert.Single(mods.RegistryOrder()).Version);  // the same step, nobody's code between
        mods.ModCodeRan();
        Assert.Equal("1.0.1", Assert.Single(mods.RegistryOrder()).Version);
    }
}
