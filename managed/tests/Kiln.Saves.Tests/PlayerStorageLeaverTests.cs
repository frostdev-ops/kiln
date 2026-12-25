// SPDX-License-Identifier: MIT
// kiln#436, second half: a leaver's storage that reaches the disk after its world write.
using Xunit;

namespace Kiln;

public sealed partial class PlayerStorageStoreTests
{
    // ---- a leaver's storage that reaches the disk after the world write ----

    [Theory]
    [InlineData(false)]
    [InlineData(true)]  // the character joined again: the old pair must not come back
    public void A_leavers_storage_that_reaches_the_disk_after_the_world_write_is_still_sent(bool rejoined)
    {
        using var h = new InstanceHarness();
        using var native = new FakeSavesTable();
        using var reached = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        using var hosted = new HostedSession();
        var leaving = (System.Collections.IList)typeof(CharacterSync).GetField("Leaving", Hidden)!.GetValue(null)!;
        leaving.Clear();
        var store = InstanceHarness.Store.Storage;
        var persist = new Persist();
        store.Native = persist;
        var oldHook = WorldStore.IoHook;
        try
        {
            store.Join(hosted.Character, new EntityId(1), "join", PlayerStorageDocumentTests.Doc("join", 1).Write(8), true);
            SaveInTime(h, 1);
            CharacterSync.OnWorldSaving(SaveReason.Request);
            Assert.True(SaveWriter.Shared.Drain("test"));
            HoldTheWriter(reached, release);
            persist.Frozen = new("leave", PlayerStorageDocumentTests.Storages(2));
            h.StageOnly(2);
            Assert.True(reached.Wait(TimeSpan.FromSeconds(10)));
            typeof(CharacterSync).GetMethod("Close", Hidden)!.Invoke(null, [hosted.Session]);
            HostedSession.Sessions.Clear();
            InstanceHarness.Store.Commit(2, 1002, SaveReason.PlayerLeft);  // the world write did not wait any longer
            CharacterSync.OnWorldSaving(SaveReason.PlayerLeft);
            if (rejoined) leaving.Clear();  // as Tick does when it sees the character again
            release.Set();
            InstanceHarness.Written();
            store.PollWrites();
            Assert.True(SaveWriter.Shared.Drain("test"));
            Assert.Equal(rejoined ? "saved" : "leave", hosted.SidecarWitness());
        }
        finally
        {
            release.Set();
            WorldStore.IoHook = oldHook;
            InstanceHarness.Written();
            leaving.Clear();
            store.Native = null;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]  // that pair is from the character's visit before this one: it must not come back
    public void A_pair_that_reaches_the_disk_before_the_leave_is_noticed_goes_with_the_end_of_the_visit(bool rejoined)
    {
        using var h = new InstanceHarness();
        using var native = new FakeSavesTable();
        using var reached = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        using var hosted = new HostedSession();
        var store = InstanceHarness.Store.Storage;
        var persist = new Persist();
        store.Native = persist;
        var oldHook = WorldStore.IoHook;
        try
        {
            store.Join(hosted.Character, new EntityId(1), "join", PlayerStorageDocumentTests.Doc("join", 1).Write(8), true);
            SaveInTime(h, 1);
            CharacterSync.OnWorldSaving(SaveReason.Request);
            HoldTheWriter(reached, release);
            persist.Frozen = new("leave", PlayerStorageDocumentTests.Storages(2));
            h.StageOnly(2);
            Assert.True(reached.Wait(TimeSpan.FromSeconds(10)));
            InstanceHarness.Store.Commit(2, 1002, SaveReason.PlayerLeft);  // the world write did not wait any longer
            CharacterSync.OnWorldSaving(SaveReason.PlayerLeft);
            release.Set();
            InstanceHarness.Written();
            if (rejoined) store.Join(hosted.Character, new EntityId(1), "leave", null, true);
            store.PollWrites();                                             // it lands while the session still counts as here
            Close(hosted.Session);
            HostedSession.Sessions.Clear();
            Assert.True(SaveWriter.Shared.Drain("test"));
            Assert.Equal(rejoined ? "saved" : "leave", hosted.SidecarWitness());
        }
        finally
        {
            release.Set();
            WorldStore.IoHook = oldHook;
            InstanceHarness.Written();
            ((System.Collections.IList)typeof(CharacterSync).GetField("Leaving", Hidden)!.GetValue(null)!).Clear();
            store.Native = null;
        }
    }
}
