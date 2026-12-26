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

    [Fact]
    public void A_later_look_keeps_the_snapshot_only_while_the_whole_file_is_the_same()
    {
        var path = Path.Combine(Root, "large.kiln");
        void Make(byte last)
        {
            File.Delete(path);
            var content = new byte[2 * ModPackage.Block + 4096];  // three blocks, not all of them full
            content[^1] = last;
            using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
            using (var writer = new StreamWriter(zip.CreateEntry(Manifest.FileName).Open()))
                writer.Write("""{"id":"large","version":"1.0.0","apiVersion":"0.2"}""");
            using var entry = zip.CreateEntry("big.bin", CompressionLevel.NoCompression).Open();
            entry.Write(content);
        }
        Make(1);
        var first = ModPackage.Read(path);
        Assert.Same(first, ModPackage.Read(path, first));
        using (var copy = new MemoryStream(File.ReadAllBytes(path)))
            Assert.Same(first, ModPackage.Read(copy, first));
        var length = new FileInfo(path).Length;
        Make(2);
        Assert.Equal(length, new FileInfo(path).Length);
        var second = ModPackage.Read(path, first);
        Assert.NotSame(first, second);
        Assert.NotEqual(first.Hash, second.Hash);
        Assert.Equal(2, second.ReadBytes("big.bin")[^1]);
    }

    [Fact]
    public void Of_two_damaged_entries_the_first_in_the_archive_is_named()
    {
        var path = Path.Combine(Root, "damaged.kiln");
        using (var zip = ZipFile.Open(path, ZipArchiveMode.Create))
        {
            void Add(string name, byte[] content)
            {
                using var entry = zip.CreateEntry(name, CompressionLevel.NoCompression).Open();
                entry.Write(content);
            }
            Add(Manifest.FileName, """{"id":"damaged","version":"1.0.0","apiVersion":"0.2"}"""u8.ToArray());
            // the later one is the larger: it is checked first when the checks run beside each other
            Add("a.bin", [.. "first-damaged"u8, .. new byte[1000]]);
            Add("b.bin", [.. "later-damaged"u8, .. new byte[3_000_000]]);
            for (var i = 0; i < 40; i++) Add($"fine-{i}.bin", new byte[2000 + i]);
        }
        var bytes = File.ReadAllBytes(path);
        bytes[bytes.AsSpan().IndexOf("first-damaged"u8)] ^= 1;
        bytes[bytes.AsSpan().IndexOf("later-damaged"u8)] ^= 1;
        File.WriteAllBytes(path, bytes);
        for (var run = 0; run < 20; run++)
            Assert.Equal("invalid .kiln zip: CRC mismatch: a.bin",
                Assert.Throws<InvalidDataException>(() => ModPackage.Read(path)).Message);
    }

    [Fact]
    public void The_crc_eight_bytes_a_round_is_the_crc_a_byte_at_a_time()
    {
        static uint Slow(uint crc, ReadOnlySpan<byte> data)
        {
            foreach (var b in data)
            {
                crc ^= b;
                for (var bit = 0; bit < 8; bit++) crc = (crc & 1) != 0 ? 0xedb88320 ^ (crc >> 1) : crc >> 1;
            }
            return crc;
        }
        var random = new Random(7);
        var data = new byte[4096];
        random.NextBytes(data);
        for (var length = 0; length < 40; length++)
            Assert.Equal(Slow(uint.MaxValue, data.AsSpan(3, length)), ModPackage.Crc32(uint.MaxValue, data.AsSpan(3, length)));
        Assert.Equal(Slow(123u, data), ModPackage.Crc32(123u, data));
        Assert.Equal(0xCBF43926u, ~ModPackage.Crc32(uint.MaxValue, "123456789"u8));
    }

    [Fact]
    public void Many_files_are_unpacked_and_one_damaged_among_them_is_still_found()
    {
        var path = Path.Combine(Root, "many.kiln");
        using (var zip = ZipFile.Open(path, ZipArchiveMode.Create))
        {
            using (var writer = new StreamWriter(zip.CreateEntry(Manifest.FileName).Open()))
                writer.Write("""{"id":"many","version":"1.0.0","apiVersion":"0.2"}""");
            for (var i = 0; i < 200; i++)
            {
                using var entry = new StreamWriter(zip.CreateEntry($"data/{i % 7}/file-{i}.txt").Open());
                entry.Write(new string((char)('a' + i % 26), 100 + i * 37));
            }
        }
        var package = ModPackage.Read(path);
        var root = Path.Combine(DataDir, ModPackageCache.Folder, package.Hash);
        using (ModPackageCache.Materialize(package, root)) { }
        for (var i = 0; i < 200; i += 51)
        {
            var file = Path.Combine(root, "data", $"{i % 7}", $"file-{i}.txt");
            var held = File.ReadAllText(file);
            File.SetAttributes(file, FileAttributes.Normal);
            File.WriteAllText(file, held.ToUpperInvariant());  // the same size
            File.SetAttributes(file, FileAttributes.ReadOnly);
            using (ModPackageCache.Materialize(package, root)) { }
            Assert.Equal(held, File.ReadAllText(file));
        }
    }

    [Fact]
    public void A_mods_inputs_hashed_on_several_cores_are_the_same_inputs()
    {
        var folder = WriteManifest("inputs", """{"id":"inputs","version":"1.0.0","apiVersion":"0.2"}""");
        var expected = new SortedDictionary<string, string>(StringComparer.Ordinal);
        for (var i = 0; i < 300; i++)
        {
            var name = $"data/{i % 5}/file-{i}.bin";
            var content = new byte[10 + i * 101 % 7000];
            new Random(i).NextBytes(content);
            Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(folder, name))!);
            File.WriteAllBytes(Path.Combine(folder, name), content);
            expected[name] = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(content));
        }
        BootInputs.ForgetDigests();
        var read = BootInputs.Read(folder);
        Assert.Null(read.Error);
        Assert.Equal(301, read.Cost.Hashed);  // and the manifest
        foreach (var (name, digest) in expected) Assert.Equal(digest, read.Files[name]);
        Assert.Equal(read.Hash, BootInputs.Read(folder).Hash);
    }

    [Fact]
    public void A_part_of_the_start_says_how_long_it_took_only_when_it_took_long()
    {
        var lines = new List<string>();
        using (StartTimes.Measure((_, line) => lines.Add(line), "a quick part")) { }
        Assert.Empty(lines);
        var slow = StartTimes.Slow;
        try
        {
            StartTimes.Slow = TimeSpan.Zero;
            var part = StartTimes.Measure((_, line) => lines.Add(line), "a slow part");
            Thread.Sleep(20);
            part.Dispose();
            part.Dispose();
        }
        finally { StartTimes.Slow = slow; }
        Assert.StartsWith("start: a slow part took 0.", Assert.Single(lines));
    }
}
