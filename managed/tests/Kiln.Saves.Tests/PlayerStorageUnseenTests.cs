// SPDX-License-Identifier: MIT
// kiln#436, second half: a late offer whose storage this server never had keeps the player's own copy.
using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;

namespace Kiln;

public sealed partial class PlayerStorageStoreTests
{
    // ---- storage the server has not seen ----

    [Theory]
    [InlineData(false)]  // a first visit: this server's copy is empty
    [InlineData(true)]   // this server's copy is older than what the player made elsewhere
    public void A_late_offer_with_storage_this_server_has_not_seen_keeps_the_players_storage(bool visitedBefore)
    {
        var home = Copy("home", 9955, item: 9);
        using var v = new LateVisit(visitedBefore ? Copy("server", 10, item: 7) : null, home, theirRevision: 20, serverRevision: 3);
        v.Offers();
        v.Save("played", item: 8);
        v.Save("more", item: 6);
        Assert.Equal(9, v.FileItem);
        // Not even as history: the server's number would go above the player's, and win where both copies match.
        var ours = InstanceHarness.Store.Storage.Read(v.Key)!;
        Assert.DoesNotContain(ours.Data["history"]!.AsArray().OfType<JsonObject>(), p => p["witness"]!.GetValue<string>() == "home");
        Assert.InRange(ours.Revision, 1, 20);
        // the next visit misses the window too
        v.Rejoin();
        v.Offers();
        v.Save("again", item: 8);
        Assert.Equal(9, v.FileItem);
        // and the leave save's copy stays here too
        typeof(CharacterSync).GetMethod("Close", Hidden)!.Invoke(null, [v.Player.Session]);
        HostedSession.Sessions.Clear();
        v.Save("leave", item: 5);
        Assert.Equal(9, v.FileItem);
    }

    [Fact]
    public void A_late_offer_before_the_storage_is_restored_is_judged_at_the_restore()
    {
        var mine = Copy("server", 10, item: 7);
        using var v = new LateVisit(mine, mine, theirRevision: 20, serverRevision: 3, restored: false);
        v.Offers();
        v.Native.JoinWitness = "server";
        v.Restore();
        v.Save("played", item: 8);
        Assert.Equal(8, v.FileItem);
        Assert.Equal("5", v.Kills);
        Assert.Equal(20, v.File.Revision);
    }

    [Fact]
    public void A_late_offer_before_the_restore_with_unseen_storage_keeps_the_players_storage()
    {
        using var v = new LateVisit(Copy("server", 10, item: 7), Copy("home", 9955, item: 9), theirRevision: 20, serverRevision: 3, restored: false);
        v.Offers();
        v.Native.JoinWitness = "server";
        v.Restore();
        v.Save("played", item: 8);
        Assert.Equal(9, v.FileItem);
    }
}
