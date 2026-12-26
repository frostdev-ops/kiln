// SPDX-License-Identifier: MIT
// Mod.OnGameTree(GameTreeContext) host driver tests (1.0, kiln#389):
// - 0.x / non-overriding mods are skipped at PE metadata scan without loading their assembly.
// - Throwing OnGameTree rolls back partial kiln.skills edits via undefine_owner(owner), revokes the owner,
//   closes the context, marks the transient ModContext gone, and never blocks later mods.
// - Working OnGameTree receives per-mod DataDirectory and persistent Owner, works from both folder and .kiln
//   packages, and expires its GameTreeContext and ModContext on return.
using System.IO.Compression;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Kiln.Host;
using Xunit;

namespace Kiln.Host.Tests;

// Test Mod subclasses compiled into this test assembly; loaded via ModLoadContext by GameTreePrepareHost.
public sealed class ThrowingGameTreeTestMod : Mod
{
    public override void OnGameTree(GameTreeContext context)
    {
        Log.Info($"throwing-mod running owner={context.Owner} dataDir={Context.DataDirectory} open={context.Open}");
        throw new InvalidOperationException("simulated OnGameTree failure");
    }
}

public sealed class GoodGameTreeTestMod : Mod
{
    public override void OnGameTree(GameTreeContext context)
    {
        Log.Info($"good-mod running owner={context.Owner} dataDir={Context.DataDirectory} open={context.Open}");
        if (!context.Open) throw new InvalidOperationException("context should be open");
        if (Context.Owner != context.Owner) throw new InvalidOperationException("ModContext.Owner mismatch");
    }
}

public sealed unsafe class GameTreePrepareHostTests : ModsFixture
{
    private static readonly List<ulong> UndefinedOwners = [];
    private static delegate* unmanaged[Cdecl]<void*, void> _registeredPrepareCb;
    private static void* _registeredPrepareUser;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint FakeUndefineOwner(ulong owner)
    {
        UndefinedOwners.Add(owner);
        return 1;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeSetPrepareCallback(ulong owner, delegate* unmanaged[Cdecl]<void*, void> cb, void* user)
    {
        _registeredPrepareCb = cb;
        _registeredPrepareUser = user;
        return KilnAbi.Ok;
    }

    private static byte[] MakeFakeSkillsTable(uint tableSize)
    {
        var buf = GC.AllocateArray<byte>((int)Math.Max(tableSize, 272u), pinned: true);
        fixed (byte* p = buf)
        {
            *(uint*)p = tableSize;
            *(uint*)(p + 4) = 1u;
            if (tableSize >= 32)
                *(delegate* unmanaged[Cdecl]<ulong, uint>*)(p + 24) = &FakeUndefineOwner;
            if (tableSize >= 272)
                *(delegate* unmanaged[Cdecl]<ulong, delegate* unmanaged[Cdecl]<void*, void>, void*, int>*)(p + 264) = &FakeSetPrepareCallback;
        }
        return buf;
    }

    public override void Dispose()
    {
        GameTreePrepareHost.ResetForTests();
        UndefinedOwners.Clear();
        _registeredPrepareCb = null;
        _registeredPrepareUser = null;
        base.Dispose();
    }

    [Fact]
    public void SkipsNonOverridingZeroXModAndRollsBackThrowingModWithoutBlockingNextMod()
    {
        var host = new FakeHost();
        var skillsTable = MakeFakeSkillsTable(272u);
        host.Services["kiln.skills"] = (nint)Unsafe.AsPointer(ref MemoryMarshal.GetArrayDataReference(skillsTable));

        // 1. Hello does not reference GameTreeContext (0.x-style mod): PE pre-check must return false.
        var helloDir = InstallHello();
        Assert.False(GameTreePrepareHost.MightOverrideOnGameTree(Path.Combine(helloDir, "Hello.dll")));

        // 2. Copy this test assembly into two mod folders: a-throwing (throws) and z-good (succeeds).
        var selfDll = typeof(GameTreePrepareHostTests).Assembly.Location;
        var selfName = Path.GetFileName(selfDll);

        var throwingDir = WriteManifest("a-throwing", $$"""
            {
              "id": "a-throwing",
              "name": "A Throwing",
              "version": "1.0.0",
              "apiVersion": ">=0.1.0",
              "side": "both",
              "entryAssembly": "{{selfName}}",
              "entryType": "{{typeof(ThrowingGameTreeTestMod).FullName}}"
            }
            """);
        File.Copy(selfDll, Path.Combine(throwingDir, selfName), overwrite: true);

        var goodDir = WriteManifest("z-good", $$"""
            {
              "id": "z-good",
              "name": "Z Good",
              "version": "1.0.0",
              "apiVersion": ">=0.1.0",
              "side": "both",
              "entryAssembly": "{{selfName}}",
              "entryType": "{{typeof(GoodGameTreeTestMod).FullName}}"
            }
            """);
        File.Copy(selfDll, Path.Combine(goodDir, selfName), overwrite: true);

        var manager = NewManager(host);
        GameTreePrepareHost.Register(host.Service, host.OwnerCreate("host"), manager, host.Log);
        Assert.True(_registeredPrepareCb != null);

        // Invoke through the native callback seam (same path kiln.skills takes before first tree build).
        _registeredPrepareCb(_registeredPrepareUser);

        // Throwing mod's owner was both undefined in kiln.skills AND revoked in core.
        var throwingOwner = host.OwnerIds.Single(kv => kv.Value == "gametree:a-throwing").Key;
        Assert.Contains(throwingOwner, UndefinedOwners);
        Assert.Contains(throwingOwner, host.Revoked);
        Assert.True(host.Has("a-throwing.OnGameTree failed"), host.Dump());

        // Good mod still ran after the throwing mod, with its per-mod DataDirectory (not mod install folder),
        // and its persistent owner stays active (not undefined and not revoked).
        var goodOwner = host.OwnerIds.Single(kv => kv.Value == "gametree:z-good").Key;
        Assert.DoesNotContain(goodOwner, UndefinedOwners);
        Assert.DoesNotContain(goodOwner, host.Revoked);
        var expectedGoodData = Path.Combine(DataDir, "z-good");
        Assert.True(host.Has($"good-mod running owner={goodOwner} dataDir={expectedGoodData} open=True"), host.Dump());
        Assert.True(host.Has("ran Mod.OnGameTree for 1 mod(s)"), host.Dump());
        GC.KeepAlive(skillsTable);
    }

    [Fact]
    public void RunsOnGameTreeFromKilnPackageArchive()
    {
        var host = new FakeHost();
        var skillsTable = MakeFakeSkillsTable(272u);
        host.Services["kiln.skills"] = (nint)Unsafe.AsPointer(ref MemoryMarshal.GetArrayDataReference(skillsTable));

        var selfDll = typeof(GameTreePrepareHostTests).Assembly.Location;
        var selfName = Path.GetFileName(selfDll);
        var pkgPath = Path.Combine(ModsDir, "pkg-good.kiln");
        using (var zip = ZipFile.Open(pkgPath, ZipArchiveMode.Create))
        {
            var mEntry = zip.CreateEntry("kiln.mod.json");
            using (var w = new StreamWriter(mEntry.Open()))
            {
                w.Write($$"""
                    {
                      "id": "pkg-good",
                      "name": "Pkg Good",
                      "version": "1.0.0",
                      "apiVersion": ">=0.1.0",
                      "side": "both",
                      "entryAssembly": "{{selfName}}",
                      "entryType": "{{typeof(GoodGameTreeTestMod).FullName}}"
                    }
                    """);
            }
            zip.CreateEntryFromFile(selfDll, selfName);
        }

        var manager = NewManager(host);
        GameTreePrepareHost.RunAll(manager, host.Log);

        var pkgOwner = host.OwnerIds.Single(kv => kv.Value == "gametree:pkg-good").Key;
        Assert.DoesNotContain(pkgOwner, UndefinedOwners);
        Assert.DoesNotContain(pkgOwner, host.Revoked);
        Assert.True(host.Has($"good-mod running owner={pkgOwner}"), host.Dump());
        GC.KeepAlive(skillsTable);
    }
}
