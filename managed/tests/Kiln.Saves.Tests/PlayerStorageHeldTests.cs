// SPDX-License-Identifier: MIT
// Held storage at the edges: another copy of the character than the one this server knows, more held items than one list
// takes, a mod that stops, and what the player and the admin read about it.
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Xunit;

namespace Kiln;

public sealed partial class PlayerStorageStoreTests
{
    private static JsonObject HeldBag(params Stack[] stacks)
    {
        var bag = (JsonObject)Stored("mod:bag", stacks)["mod:bag"]!.DeepClone();
        (bag["parkReason"], bag["nativeParkReason"]) = (PlayerStorageDocument.StaleReason, 17);
        return bag;
    }

    /// <summary>The character is at home in "b" and its storage there went on; "a" kept <paramref name="only"/> for itself,
    /// and holds that now.</summary>
    private static Traveller HeldIn(Stack[] storage, Stack[] only)
    {
        var p = new Traveller();
        p.Enter("a");
        p.Put("mod:bag", storage);
        p.Backpack = "one";
        p.Save();
        p.Put("mod:bag", only);
        p.Backpack = "two";
        p.Save(arrives: false);
        p.Leave();
        p.Backpack = "one";
        p.Enter("b");
        p.Backpack = "b";
        p.Save();
        p.Leave();
        p.Enter("a");
        Assert.Equal(storage, StacksOf(p.Live));
        return p;
    }

    // ---- another copy of the character ----

    [Fact]
    public void What_came_with_another_copy_is_not_held_here_but_said()
    {
        var here = Noted(Line((12, "c", [1, 2, 3]), (10, "a", [1, 2]), (8, "b", [2])), 10, 1, 2);
        Assert.Equal([3], OnlyHere(here, Line((20, "away", [5]), (10, "a", [1, 2]))));              // the copy that brought it
        Assert.Equal([3], OnlyHere(here, Line((20, "other", [5])), known: false));                  // it never had it
        Assert.Equal([3], OnlyHere(here, Sent(Line((20, "other", [5])), 8, 2), known: false));      // it got an earlier update from here
        Assert.Equal([3], OnlyHere(here, Travelled(7), known: false));                              // it may have dropped it since
    }

    [Fact]
    public void With_a_second_computers_storage_each_world_holds_what_is_from_there_and_nothing_twice()
    {
        using var p = new Traveller();
        var backend = Backend.Current;
        var tap = new Tap();
        p.Enter("b");
        p.Put("mod:bag", 1);
        p.Backpack = "b";
        p.Save();
        p.Leave();
        p.Enter("a");
        p.Put("mod:bag", 1, 2);
        p.Backpack = "a";
        p.Save();
        p.Leave();
        p.File = null;  // the other computer
        p.Enter("c");
        p.Play(4);
        p.Leave();
        try
        {
            Backend.Current = tap;
            p.Enter("a");
        }
        finally { Backend.Current = backend; }
        Assert.Equal([1003], StacksOf(p.Live));
        Assert.Equal([2], p.Held);
        Assert.Contains("1 stack(s) of this server's", Assert.Single(tap.With("is not known")).Text);
        p.Backpack = "a again";
        p.Save();
        p.Leave();
        p.Enter("b");  // this is where 1 is from
        Assert.Equal([1003], StacksOf(p.Live));
        Assert.Equal([1, 2], p.Held.OrderBy(s => s.Item));
    }

    [Fact]
    public void What_nobody_can_tell_about_is_said_although_other_items_are_held()
    {
        using var v = new LateVisit(Noted(Line((50, "z", [1, 3, 4]))), Copy("home", 1, item: 0), theirRevision: 20, serverRevision: 3);
        v.Leave();
        var theirs = Line((60, "away", [2]), (10, "a", [1, 2]));
        theirs.Data["seen"] = new JsonObject { [SavesRuntime.WorldId!.ToLowerInvariant()] = new JsonObject { ["revision"] = 10, ["held"] = Contents(1, 2) } };
        CharacterSidecar.Apply(v.Key.Id, 90, new() { ["kiln-items"] = new() { ["storage"] = System.Text.Json.JsonDocument.Parse(theirs.Write(8)).RootElement } }, null);
        var backend = Backend.Current;
        var tap = new Tap();
        try
        {
            Backend.Current = tap;
            v.Rejoin(inTime: "away");
        }
        finally { Backend.Current = backend; }
        Assert.Equal([3, 4], ItemsOf(v.Native.Parked));
        Assert.Single(tap.With("went separate ways"));
        Assert.Contains("1 stack(s) of this server's", Assert.Single(tap.With("is not known")).Text);
    }

    [Fact]
    public void The_players_copy_is_the_same_whatever_this_servers_history_holds()
    {
        var here = Noted(Line((10, "a", [1, 2])), 10, 1, 2);
        for (var i = 0; i < 20; i++)
        {
            here.Capture(i % 5 == 0 ? $"again {i}" : $"save {i}", 4, Bag(1, 2, 100 + i / 5 * 5), []);
            here.SavedHere();
        }
        here.KeepAsHistory(Line((5, "home", [7])));
        var whole = PlayerStorageDocument.Read(here.Write(32), PlayerStorageDocumentTests.Character);
        foreach (var own in new[] { "shared", "by", "arrived" }) whole.Data.Remove(own);
        Sent(whole, here.Revision, ItemsOf(here.Data["current"]!["storages"]));
        Assert.Equal(whole.Write(8), here.WriteCarried(Here, out _));
    }

    // ---- more than one list takes ----

    [Fact]
    public void Held_items_beyond_one_list_go_to_further_ones_that_can_be_released()
    {
        var document = Line((14, "d", [2]));
        for (var i = 1; i < 4; i++) document.Hold([("mod:bag", HeldBag(Many(100 * i)))], 1);
        document.Hold([("mod:bag", HeldBag(7))], 1);
        Assert.Empty(document.Data["quarantine"]!.AsArray());
        var parked = document.Data["current"]!["parked"]!.AsObject();
        Assert.Equal(["mod:bag", "mod:bag.held2", "mod:bag.held3", "mod:bag.held4"], parked.Select(b => b.Key));
        Assert.Equal([64, 64, 64, 1], parked.Select(b => b.Value!["records"]!.AsArray().Count));
        Assert.Equal(193, StacksOf(parked).Distinct().Count());
        Assert.All(parked, b => Assert.Equal(17, PlayerStorageDocument.ParkReason(b.Value!.AsObject())));
        // what comes back from the written form is the same
        var read = PlayerStorageDocument.Read(document.Write(32), PlayerStorageDocumentTests.Character);
        Assert.Empty(read.Data["quarantine"]!.AsArray());
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(parked.ToJsonString()), JsonNode.Parse(read.Data["current"]!["parked"]!.ToJsonString())));
    }

    [Fact]
    public void Without_a_name_left_for_a_further_list_the_bytes_are_kept()
    {
        var document = Line((14, "d", [2]));
        var storages = document.Data["current"]!["storages"]!.AsObject();
        for (var i = 1; i < StorageNative.MaxStorages; i++) storages[$"mod:bag{i}"] = Bag(2)["mod:bag"]!.DeepClone();
        document.Hold([("mod:bag", HeldBag(Many(100)))], 1);
        var kept = document.Hold([("mod:bag", HeldBag(7, 8))], 1);
        Assert.Empty(kept);
        Assert.Equal(["mod:bag"], document.Data["current"]!["parked"]!.AsObject().Select(b => b.Key));
        Assert.Equal(2, document.Data["quarantine"]!.AsArray().Count);
    }

    [Theory]
    [InlineData("mod:bag", "mod:bag.held2")]
    [InlineData("mod:bag.held2", "mod:bag.held3")]
    [InlineData("mod:bag.held99", "mod:bag.held100")]
    [InlineData("mod:bag.held", "mod:bag.held.held2")]
    [InlineData("mod:a2345678901234567890123456789012", "mod:a2345678901234567890123456.held2")]
    [InlineData("mod:a2345678901234567890123456.held9", "mod:a234567890123456789012345.held10")]
    [InlineData("mod:_e1.a2345678901234567890123456789012", "mod:_e1.a2345678901234567890123456.held2")]
    public void A_further_list_has_a_name_the_game_side_takes(string key, string further)
    {
        Assert.Equal(further, PlayerStorageDocument.FurtherKey(key));
        Assert.Matches(new Regex(@"^[a-z0-9][a-z0-9._-]{0,63}:(_e1\.)?[a-z0-9][a-z0-9._-]{0,31}$"), further);  // storage_logic.h, key_ok
    }

    [Fact]
    public void The_players_own_items_keep_their_place_when_the_mod_is_gone_and_a_full_list_is_held()
    {
        using var p = HeldIn(Many(100), Many(200));
        Assert.Equal(Many(200), p.Held);
        p.Save();
        p.Leave();
        p.Native.Definitions.Remove("mod:bag");
        p.Enter("a");
        Assert.Equal(Many(100).Concat(Many(200)), p.Held.OrderBy(s => s.Item));
        Assert.Contains(Traveller.Store.Listing(new EntityId(1))!, l => l.Contains("mod:bag.held2: 64 stack(s) parked") && l.EndsWith(" mod:bag.held2"));
        Assert.True(Traveller.Store.IsParked(new EntityId(1), "mod:bag.held2"));
        p.Save();
        p.Leave();
        p.Enter("a");  // nothing moves on by itself
        Assert.Equal(["mod:bag", "mod:bag.held2"], p.Parked.Select(b => b.Key).Order());
        p.Leave();
        p.Native.Definitions["mod:bag"] = 64;
        p.Enter("a");
        Assert.Equal(Many(100), StacksOf(p.Live).OrderBy(s => s.Item));
        Assert.Equal(Many(200), p.Held.OrderBy(s => s.Item));
    }

    // ---- a mod that stops while the player is there ----

    [Fact]
    public void A_mod_that_stops_on_a_running_server_does_not_leave_the_players_items_held()
    {
        using var p = HeldIn([1, 2], [1, 2, 9]);
        Assert.Equal([9], p.Held);
        // The game's side puts what lay in the storage into the one list of that name, on free places.
        var list = p.Parked["mod:bag"]!["records"]!.AsArray();
        var at = list[0]!["s"]!.GetValue<int>();
        list.Add(new Stack(1).Row(at + 1));
        list.Add(new Stack(2).Row(at + 2));
        p.Parked["mod:bag"]!["slots"] = 64;
        p.Live = [];
        p.Backpack = "stopped";
        p.Save();
        Assert.Contains(Traveller.Store.Listing(new EntityId(1))!, l => l.Contains("3 stack(s) parked (changed elsewhere since this server's copy; 2 of them only wait for their mod)"));
        p.Leave();
        p.Enter("a");
        Assert.Equal([1, 2], StacksOf(p.Live));
        Assert.Equal([9], p.Held);
    }

    // ---- what is said ----

    [Fact]
    public void A_host_reads_what_to_do_and_with_one_storage_the_whole_command()
    {
        using var p = HeldIn([1], [1, 9]);
        var notice = InstanceHarness.Store.Storage.Notice(p.Key)!;
        Assert.Contains("(1 stack(s)) is held: you can look at it with /playerstorage list ", notice);
        Assert.EndsWith(" mod:bag.", notice);
        Assert.DoesNotContain("an admin", notice);
    }

    [Fact]
    public void Nobody_is_promised_a_release_of_items_that_have_no_room_beside_the_storage()
    {
        var theirs = Line((14, "away", [5]));
        var storages = new JsonObject();
        for (var i = 0; i < StorageNative.MaxStorages; i++) storages[$"mod:other{i}"] = Bag(5)["mod:bag"]!.DeepClone();
        theirs.Data["current"]!["storages"] = storages;
        using var v = new LateVisit(Line((12, "late", [7, 8])), theirs, theirRevision: 20, serverRevision: 3);
        v.Leave();
        var backend = Backend.Current;
        var tap = new Tap();
        try
        {
            Backend.Current = tap;
            v.Rejoin(inTime: "away");
        }
        finally { Backend.Current = backend; }
        var notice = InstanceHarness.Store.Storage.Notice(v.Key)!;
        Assert.DoesNotContain("release", notice);
        Assert.Contains("2 stack(s)", notice);
        Assert.Empty(tap.With("admin release"));
        Assert.Contains("2 stack(s)", Assert.Single(tap.With("bytes are in quarantine")).Text);
        Assert.Contains(InstanceHarness.Store.Storage.Listing(new EntityId(1))!, l => l.Contains("2 quarantined record(s)"));
    }
}
