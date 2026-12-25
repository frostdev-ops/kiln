// SPDX-License-Identifier: MIT
// kiln#436, second half: which late copies this server's storage may replace, and what becomes of one it leaves alone.
using Xunit;

namespace Kiln;

public sealed partial class PlayerStorageStoreTests
{
    // ---- a copy that was left with the player ----

    [Fact]
    public void A_copy_left_with_the_player_is_used_again_when_they_rejoin_with_the_same_bag()
    {
        // A first visit with a filled storage, too late. The server's own empty copy must not outrank the player's.
        using var v = new LateVisit(null, Copy("home", 9955, item: 9), theirRevision: 20, serverRevision: 3);
        v.Offers();
        v.Save("home", item: 0);
        v.Leave();
        v.Rejoin(inTime: "home");
        Assert.Equal(9, v.LiveItem);
        v.Save("played", item: 8);
        Assert.Equal(8, v.FileItem);  // and it goes home again
    }

    [Fact]
    public void A_copy_left_with_the_player_is_not_replaced_when_they_rejoin_with_another_bag()
    {
        using var v = new LateVisit(null, Copy("home", 9955, item: 9), theirRevision: 20, serverRevision: 3);
        v.Offers();
        v.Save("played", item: 0);
        v.Leave();
        v.Rejoin(inTime: "played");
        Assert.Equal(0, v.LiveItem);  // the copy that matches the character counts, as always
        v.Save("more", item: 5);
        Assert.Equal(9, v.FileItem);
        v.Leave();
        v.Rejoin(inTime: "more");     // however often
        Assert.Equal(5, v.LiveItem);
        v.Save("again", item: 6);
        Assert.Equal(9, v.FileItem);
        v.Leave();
        v.Rejoin();                   // late again
        v.Offers();
        v.Save("late", item: 6);
        v.Leave();
        v.Rejoin(inTime: "late");
        v.Save("in time", item: 6);
        Assert.Equal(9, v.FileItem);
        // They play at home with it: that copy matches the character now, so it counts here and the updates go home again.
        v.Leave();
        CharacterSidecar.Apply(v.Key.Id, 90, new()
        {
            ["kiln-items"] = new() { ["storage"] = System.Text.Json.JsonDocument.Parse(Copy("from home", 9956, item: 4).Write(8)).RootElement },
        }, null);
        v.Rejoin(inTime: "from home");
        Assert.Equal(4, v.LiveItem);
        v.Save("end", item: 3);
        Assert.Equal(3, v.FileItem);
    }

    [Fact]
    public void A_copy_that_may_be_an_old_one_of_this_servers_is_left_alone_for_one_visit_only()
    {
        // Its number is below this server's: it can be a copy sent from here long ago (a visit of a hundred saves without an offer).
        using var v = new LateVisit(Copy("server", 10071, item: 7), Copy("long ago", 9955, item: 9), theirRevision: 20, serverRevision: 3);
        v.Offers();
        v.Save("played", item: 8);
        Assert.Equal(9, v.FileItem);
        v.Leave();
        v.Rejoin(inTime: "played");
        Assert.Equal(8, v.LiveItem);
        v.Save("more", item: 6);
        Assert.Equal(6, v.FileItem);
    }

    [Fact]
    public void The_player_and_the_log_are_told_that_their_storage_stays_as_they_brought_it()
    {
        using var v = new LateVisit(null, Copy("home", 9955, item: 9), theirRevision: 20, serverRevision: 3);
        var backend = Backend.Current;
        var tap = new Tap();
        try
        {
            Backend.Current = tap;
            v.Offers();
            v.Save("played", item: 0);
            Assert.Single(tap.With("player-storage: player 1: The extra storage you brought is not loaded here"));
            Assert.Contains("the player keeps it", Assert.Single(tap.With("came after the join was decided")).Text);
            v.Leave();
            Assert.Contains("its own extra storage was left as it came", Assert.Single(tap.With(" left;")).Text);
            v.Rejoin(inTime: "played");
            Assert.Equal(2, tap.With("player-storage: player 1: The extra storage you brought is not loaded here").Count);
        }
        finally { Backend.Current = backend; }
    }

    [Theory]
    [InlineData("local", false, true)]   // made in a world they hosted, never through a server: nothing here has seen it
    [InlineData("server", false, false)] // may be an old copy of this server's, or of a character save rolled back: replaced as ever
    [InlineData("local", true, false)]   // the hosting player's own file in their own game
    public void A_copy_offered_in_time_stays_only_when_it_is_surely_from_elsewhere(string source, bool local, bool stays)
    {
        // Visits without any offer gave this server its own storage for the character; the bag matches that one.
        using var h = new InstanceHarness();
        var store = InstanceHarness.Store.Storage;
        var character = new CharacterKey(1, PlayerStorageDocumentTests.Character);
        InstanceHarness.Store.GetBundleRaw(PlayerStorageStore.Prefix + character.Text, "kiln-items").Keys["storage"] =
            new WorldStore.Slot { Json = Copy("server", 500, item: 7).Write(32) };
        var home = Copy("home", 300, item: 9);
        home.Data["current"]!["source"] = source;
        store.Native = new Persist();
        try
        {
            Assert.Equal("server", store.Join(character, new EntityId(1), "server", home.Write(8), true, local)!.Source);
            Assert.Equal(stays, store.Apart(character));
            Assert.Equal(stays ? PlayerStorageStore.ApartNotice : null, store.Notice(character));
            // with the bag they had at home, theirs is loaded, as ever
            Assert.Equal("client", store.Join(character, new EntityId(1), "home", home.Write(8), true, local)!.Source);
            Assert.False(store.Apart(character));
            Assert.Equal(0, CharacterStore.KeptOf(character));
        }
        finally { store.Native = null; }
    }

    // ---- what may be replaced ----

    [Fact]
    public void The_copy_this_server_sent_last_is_updated_however_many_saves_ago_that_was()
    {
        using var v = new LateVisit(Copy("server", 10, item: 7), Copy("server", 10, item: 7), theirRevision: 2, serverRevision: 3);
        v.Offers();
        v.Save("first", item: 8);
        Assert.Equal(8, v.FileItem);
        v.Leave();
        v.Rejoin();                    // a visit whose game never answers
        for (var i = 0; i < 40; i++) v.Save($"silent {i}", item: 20 + i);
        v.Leave();
        Assert.Equal(8, v.FileItem);   // the server's 32 pairs do not reach back to it any more
        v.Rejoin();
        v.Offers();
        v.Save("answered", item: 6);
        Assert.Equal(6, v.FileItem);
    }

    [Fact]
    public void A_late_copy_with_what_the_server_restored_at_the_join_is_updated()
    {
        // The player changed only their bag elsewhere. What became of these items since happened here.
        using var v = new LateVisit(Copy("server", 10, item: 7), Copy("home", 12, item: 7), theirRevision: 20, serverRevision: 3);
        v.Save("played", item: 8);
        v.Offers();
        v.Save("more", item: 6);
        Assert.Equal(6, v.FileItem);
    }

    [Fact]
    public void A_late_copy_this_server_saved_again_under_a_later_number_is_updated()
    {
        // Two world saves with nothing changed in between keep one entry, under the later number; the player has the first.
        var mine = Copy("same", 9, item: 6);
        mine.Capture("same", 4, Holds(6), new());
        mine.Capture("server", 5, Holds(7), new());
        using var v = new LateVisit(mine, Copy("same", 9, item: 6), theirRevision: 20, serverRevision: 3);
        v.Offers();
        v.Save("played", item: 8);
        Assert.Equal(8, v.FileItem);
    }

    [Theory]
    [InlineData(true)]   // emptied elsewhere: what this server still had would come back beside what they took out
    [InlineData(false)]  // a first visit with an empty storage: what they store here goes home
    public void An_empty_late_copy_is_replaced_only_where_this_server_had_nothing_either(bool visitedBefore)
    {
        using var v = new LateVisit(visitedBefore ? Copy("server", 10, item: 7) : null, Copy("home", 12, item: 0), theirRevision: 20, serverRevision: 3);
        v.Offers();
        v.Save("played", item: 7);
        Assert.Equal(visitedBefore ? 0 : 7, v.FileItem);
    }

    [Fact]
    public void An_offer_after_a_window_that_closed_at_once_is_late_too()
    {
        // The client's Kiln was ready before it had opened the channel: the server decided without waiting.
        using var v = new LateVisit(Copy("server", 10, item: 7), Copy("home", 9955, item: 9), theirRevision: 2, serverRevision: 3, noChannel: true);
        v.Offers();
        v.Save("played", item: 8);
        Assert.Equal(9, v.FileItem);
    }
}
