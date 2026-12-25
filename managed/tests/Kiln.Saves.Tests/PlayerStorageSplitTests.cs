// SPDX-License-Identifier: MIT
// A player's storage that went separate ways on a server and in their own copy: the copy that counts, and what becomes of
// the items only the other one had.
using System.Text.Json.Nodes;
using Xunit;

namespace Kiln;

public sealed partial class PlayerStorageStoreTests
{
    /// <summary>A storage document: the pairs newest first, each with its number, its inventory and the items in the bag.</summary>
    private static PlayerStorageDocument Line(params (long Revision, string Witness, int[] Items)[] pairs)
    {
        static JsonObject Pair((long Revision, string Witness, int[] Items) p, bool old)
        {
            var pair = new JsonObject { ["witness"] = p.Witness, ["worldRev"] = 3, ["storages"] = Bag(p.Items), ["parked"] = new JsonObject() };
            if (old) pair["revision"] = p.Revision;
            return pair;
        }
        return PlayerStorageDocument.Read(new JsonObject
        {
            ["v"] = 1, ["character"] = PlayerStorageDocumentTests.Character.ToString(), ["revision"] = pairs[0].Revision,
            ["current"] = Pair(pairs[0], false),
            ["history"] = new JsonArray(pairs.Skip(1).Select(p => (JsonNode)Pair(p, true)).ToArray()), ["quarantine"] = new JsonArray(),
        }.ToJsonString(), PlayerStorageDocumentTests.Character);
    }

    private static JsonObject Bag(params int[] items) => new()
    {
        ["mod:bag"] = new JsonObject
        {
            ["slots"] = 8, ["refs"] = new JsonObject(),
            ["records"] = new JsonArray(items.Select((item, slot) => (JsonNode)new JsonObject
            {
                ["s"] = slot, ["b64"] = Convert.ToBase64String([(byte)slot, (byte)item, 0, 0, 0, 1, 0, 0]), ["item"] = item, ["n"] = 1,
            }).ToArray()),
        },
    };

    /// <summary>A copy that was saved so often elsewhere that its nine newest pairs are all it has.</summary>
    private static PlayerStorageDocument Travelled(params int[] items) =>
        Line(Enumerable.Range(0, 9).Select(i => (40L - i, $"elsewhere {i}", i == 0 ? items : [100 + i])).ToArray());

    private static int[] ItemsOf(JsonNode? bags) => bags?["mod:bag"]?["records"] is JsonArray records
        ? JsonNode.Parse(records.ToJsonString())!.AsArray().Select(r => r!["item"]!.GetValue<int>()).ToArray() : [];

    private const string Here = "0a0b0c0d-0000-4000-8000-000000000001";

    private static int[] OnlyHere(PlayerStorageDocument here, PlayerStorageDocument theirs, bool known = true, bool apart = false)
    {
        var bags = here.OnlyHere(theirs, Here, apart, out var sure);
        Assert.Equal(known, sure);
        return bags.SelectMany(b => b.Bag["records"]!.AsArray()).Select(r => (int)Convert.FromBase64String(r!["b64"]!.GetValue<string>())[1]).ToArray();
    }

    private static string Contents(params int[] items) => PlayerStorageDocument.HeldId(new JsonObject { ["storages"] = Bag(items), ["parked"] = new JsonObject() });

    /// <summary>This world noted what it loaded from the player's copy last (no items: it never had one).</summary>
    private static PlayerStorageDocument Noted(PlayerStorageDocument here, long revision = 0, params int[] items)
    {
        here.Share(revision, Contents(items));
        here.SavedHere();
        return here;
    }

    /// <summary>The player's copy says what this world put into it last.</summary>
    private static PlayerStorageDocument Sent(PlayerStorageDocument theirs, long revision, params int[] items)
    {
        theirs.Data["seen"] = new JsonObject { [Here] = new JsonObject { ["revision"] = revision, ["held"] = Contents(items) } };
        return theirs;
    }

    // ---- what only this server had ----

    [Fact]
    public void Nothing_is_only_here_while_the_players_copy_went_on_from_this_servers()
    {
        var here = Line((10, "a", [1, 2]), (9, "b", [1]));
        Assert.Empty(OnlyHere(here, Line((12, "c", [2]), (10, "a", [1, 2]))));        // the same pair
        Assert.Empty(OnlyHere(here, Line((12, "c", [2]), (11, "d", [2, 1]))));        // the same items under another number
        Assert.Empty(OnlyHere(here, Travelled(7), known: false));                     // a world of an older Kiln: not known, so not doubted
        Assert.Empty(OnlyHere(Noted(here), Sent(Travelled(7), 10, 1, 2)));            // too long ago for the pair, but their copy names it
        Assert.Empty(OnlyHere(Noted(here, 10, 1, 2), Travelled(7), known: false));    // it came from a copy, maybe not from this one
        Assert.Empty(OnlyHere(Noted(Line((10, "a", []))), Travelled(7)));             // nothing to lose
        Assert.Empty(OnlyHere(Noted(here), Sent(Travelled(7), 11, 3), known: false)); // this world was put back to an older save
    }

    [Fact]
    public void Only_what_came_in_after_the_last_pair_both_have_is_only_here()
    {
        var here = Line((12, "c", [1, 3, 4]), (11, "b", [1, 3]), (10, "a", [1, 2]));
        Assert.Equal([3, 4], OnlyHere(here, Line((14, "d", [2]), (10, "a", [1, 2]))));  // the item both had stays theirs
        Assert.Equal([3, 4], OnlyHere(Noted(here), Sent(Travelled(7), 10, 1, 2)));     // the last pair that arrived
        Assert.Equal([4], OnlyHere(Noted(here), Sent(Travelled(7), 11, 1, 3)));
        // the pair that arrived is not in this server's own history any more, but in the player's copy
        Assert.Equal([3, 4], OnlyHere(Noted(Line((50, "z", [1, 3, 4]))), Sent(Line((14, "d", [2]), (10, "a", [1, 2])), 10, 1, 2), known: false));
        Assert.Equal([1], OnlyHere(Line((12, "c", [1, 1]), (10, "a", [1])), Line((14, "d", [2]), (10, "a", [1]))));  // two alike, one of them new
        // another world saved the same inventory under the same number, with another storage
        Assert.Equal([9], OnlyHere(Noted(Line((11, "b", [1, 9]), (10, "a", [1]))), Sent(Line((11, "b", [1]), (10, "a", [1])), 10, 1)));
    }

    [Fact]
    public void Without_a_pair_both_have_everything_is_only_here()
    {
        var here = Line((10, "a", [1, 2]));
        Assert.Equal([1, 2], OnlyHere(here, Line((9955, "home", [1]))));                    // their copy is complete and never had it
        Assert.Equal([1, 2], OnlyHere(here, Travelled(7), known: false, apart: true));      // their copy was left as it came
        Assert.Equal([1, 2], OnlyHere(Noted(here), Travelled(7)));                          // no update ever got there
        // a pair that only came along with a late offer is not one this server's own line went through
        var offered = Line((10, "a", [1, 2]));
        offered.KeepAsHistory(Line((5, "home", [1])));
        Assert.Equal([1, 2], OnlyHere(offered, Line((9, "home again", [3]), (5, "home", [1]))));
    }

    [Fact]
    public void An_older_Kiln_that_saves_in_between_makes_the_notes_worth_nothing()
    {
        var here = Noted(Line((10, "a", [1, 2])));
        here.Capture("older Kiln", 4, Bag(1, 2, 3), []);
        Assert.Empty(OnlyHere(here, Travelled(7), known: false));
        here.SavedHere();
        Assert.Equal([1, 2, 3], OnlyHere(here, Travelled(7)));
    }

    [Fact]
    public void The_storage_the_players_copy_had_last_stays_in_the_history_however_many_saves_follow()
    {
        var here = Noted(Line((10, "a", [1, 2])), 10, 1, 2);
        for (var i = 0; i < 100; i++)
        {
            here.Capture($"save {i}", 4, Bag(1, 2, 100 + i), []);
            here.SavedHere();
            here = PlayerStorageDocument.Read(here.Write(32), PlayerStorageDocumentTests.Character);
        }
        Assert.Equal(33, here.Data["history"]!.AsArray().Count);
        Assert.Equal([199], OnlyHere(here, Travelled(7), known: false));  // (or theirs is another copy, which never had 1 and 2)
        Assert.Null(JsonNode.Parse(here.WriteCarried(Here, out _))!["shared"]);  // its own notes stay here
    }

    [Fact]
    public void Held_items_lie_beside_the_storage_under_a_number_of_their_own()
    {
        var document = Line((14, "d", [2]));
        document.Hold(Line((12, "c", [1, 3])).OnlyHere(Line((14, "d", [2])), Here, false, out _), 1);
        Assert.Equal((15L, "d"), (document.Revision, document.Data["current"]!["witness"]!.GetValue<string>()));
        Assert.Equal([2], ItemsOf(document.Data["current"]!["storages"]));
        Assert.Equal([1, 3], ItemsOf(document.Data["current"]!["parked"]));
        var before = document.Data["history"]![0]!;
        Assert.Equal((14L, 0), (before["revision"]!.GetValue<long>(), ItemsOf(before["parked"]).Length));
        // held once more: the one bag of the storage takes them, and nothing is written over
        document.Hold(Line((20, "e", [4, 5])).OnlyHere(Line((14, "d", [2])), Here, false, out _), 1);
        Assert.Equal([1, 3, 4, 5], ItemsOf(document.Data["current"]!["parked"]).Order());
        Assert.Equal(16, document.Revision);
        // what comes back from the written form is the same
        var read = PlayerStorageDocument.Read(document.Write(32), PlayerStorageDocumentTests.Character);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(document.Data["current"]!["parked"]!.ToJsonString()), JsonNode.Parse(read.Data["current"]!["parked"]!.ToJsonString())));
    }

    [Fact]
    public void Held_items_of_one_storage_too_many_keep_their_bytes()
    {
        var document = Line((14, "d", [2]));
        var storages = document.Data["current"]!["storages"]!.AsObject();
        for (var i = 1; i < StorageNative.MaxStorages; i++) storages[$"mod:bag{i}"] = Bag(2)["mod:bag"]!.DeepClone();
        var bag = Line((12, "c", [9])).OnlyHere(Line((14, "d", [2])), Here, false, out _)[0].Bag;
        document.Hold([("mod:more", bag)], 1);
        Assert.Empty(document.Data["current"]!["parked"]!.AsObject());
        var kept = Assert.Single(document.Data["quarantine"]!.AsArray())!;
        Assert.Equal(("mod:more", bag["records"]![0]!["b64"]!.GetValue<string>()), (kept["storage"]!.GetValue<string>(), kept["record"]!.GetValue<string>()));
    }

    // ---- at a join ----

    [Fact]
    public void What_only_this_server_had_is_held_for_an_admin_when_the_players_copy_counts_again()
    {
        // Their storage was left with them, and this server gave them one of its own meanwhile.
        using var v = new LateVisit(null, Copy("home", 9955, item: 9), theirRevision: 20, serverRevision: 3);
        v.Offers();
        v.Save("played", item: 6);
        v.Leave();
        CharacterSidecar.Apply(v.Key.Id, 90, new()
        {
            ["kiln-items"] = new() { ["storage"] = System.Text.Json.JsonDocument.Parse(Copy("from home", 9960, item: 4).Write(8)).RootElement },
        }, null);
        var backend = Backend.Current;
        var tap = new Tap();
        try
        {
            Backend.Current = tap;
            v.Rejoin(inTime: "from home");
            Assert.Equal(4, v.LiveItem);
            Assert.Equal([6], ItemsOf(v.Native.Parked));
            Assert.Equal(17L, PlayerStorageDocument.ParkReason(v.Native.Parked!["mod:bag"]!.AsObject()));
            Assert.Contains("What only this server had for you (1 stack(s)) is held", InstanceHarness.Store.Storage.Notice(v.Key));
            Assert.Contains("look at what the player carries", Assert.Single(tap.With("went separate ways")).Text);
            Assert.Contains("mod:bag: 1 stacks held (changed elsewhere since this server's copy); admin release: /playerstorage release", Assert.Single(tap.With("stacks held")).Text);
            Assert.Contains(InstanceHarness.Store.Storage.Listing(new EntityId(1))!, l => l.Contains("1 stack(s) parked (changed elsewhere since this server's copy)"));
        }
        finally { Backend.Current = backend; }
        // It stays until an admin decides, here and in their copy, and is not held a second time.
        v.Save("end", item: 3);
        Assert.Equal(3, v.FileItem);
        Assert.Equal([6], ItemsOf(JsonNode.Parse(v.File.Mods["kiln-items"]["storage"])!["current"]!["parked"]));
        v.Leave();
        v.Rejoin(inTime: "end");
        Assert.Equal(3, v.LiveItem);
        Assert.Equal([6], ItemsOf(v.Native.Parked));
    }

    [Fact]
    public void A_join_that_no_save_follows_holds_the_same_items_again()
    {
        using var v = new LateVisit(null, Copy("home", 9955, item: 9), theirRevision: 20, serverRevision: 3);
        v.Offers();
        v.Save("played", item: 6);
        v.Leave();
        for (var i = 0; i < 2; i++)
        {
            v.Rejoin(inTime: "home");
            Assert.Equal(9, v.LiveItem);
            Assert.Equal([6], ItemsOf(v.Native.Parked));
            v.Leave();
        }
    }

    [Fact]
    public void Travelling_with_one_storage_holds_nothing_however_long_they_were_away()
    {
        using var v = new LateVisit(null, Copy("home", 10, item: 0), theirRevision: 20, serverRevision: 3);
        v.Offers();
        v.Save("here", item: 7);
        Assert.Equal(7, v.FileItem);  // this went to their copy
        v.Leave();
        var away = PlayerStorageDocument.Read(v.File.Mods["kiln-items"]["storage"], v.Key.Id);
        for (var i = 0; i < 12; i++) away.Capture($"away {i}", 4, Holds(20 + i), new());
        CharacterSidecar.Apply(v.Key.Id, 90, new() { ["kiln-items"] = new() { ["storage"] = System.Text.Json.JsonDocument.Parse(away.Write(8)).RootElement } }, null);
        v.Rejoin(inTime: "away 11");
        Assert.Equal(31, v.LiveItem);
        Assert.Empty(ItemsOf(v.Native.Parked));
        Assert.Null(InstanceHarness.Store.Storage.Notice(v.Key));
    }

    [Fact]
    public void An_update_that_never_got_there_is_held_too()
    {
        // Two world saves after the player was gone: their copy has the first storage only.
        var here = Line((12, "late", [7, 8]), (11, "server", [7]));
        using var v = new LateVisit(here, Line((14, "away", [5]), (11, "server", [7])), theirRevision: 20, serverRevision: 3);
        v.Leave();
        v.Rejoin(inTime: "away");
        Assert.Equal(5, v.LiveItem);
        Assert.Equal([8], ItemsOf(v.Native.Parked));
    }

    [Fact]
    public void What_this_server_could_not_read_stays_with_the_storage_that_replaces_its_own()
    {
        var here = Copy("server", 10, item: 7);
        here.Quarantine("mod:bag", new JsonObject { ["s"] = 3, ["b64"] = "AAAA" }, "invalid game item record");
        using var v = new LateVisit(here, Line((14, "away", [5]), (10, "server", [7])), theirRevision: 20, serverRevision: 3);
        v.Leave();
        v.Rejoin(inTime: "away");
        v.Save("end", item: 5);
        Assert.Contains("AAAA", v.File.Mods["kiln-items"]["storage"]);
        Assert.Empty(ItemsOf(v.Native.Parked));
    }
}
