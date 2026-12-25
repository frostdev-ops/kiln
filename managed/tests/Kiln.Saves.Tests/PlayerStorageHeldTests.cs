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
}
