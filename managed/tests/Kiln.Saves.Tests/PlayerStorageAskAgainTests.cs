// SPDX-License-Identifier: MIT
// kiln#436, second half (0.2.0-dev.33.31): the offer is asked for after the window too, and what a late offer may change.
using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;

namespace Kiln;

public sealed partial class PlayerStorageStoreTests
{
    // ---- asking on ----

    [Fact]
    public void After_the_window_the_offer_is_asked_for_every_thirty_seconds_ten_times_at_most()
    {
        Assert.Equal<double>([0, 3, 6, 9, 12, 42, 72, 102, 132, 162, 192, 222, 252, 282, 312], Hellos(seconds: 400));
        Assert.Equal<double>([0, 3, 6, 9, 12, 42, 72], Hellos(seconds: 400, meanwhile: (hosted, at) =>
        {
            if (at == 100) hosted.Session.GetType().GetField("Offered")!.SetValue(hosted.Session, true);
        }));
        // a peer that is ready only after the window gets the same ten
        Assert.Equal<double>([20, 50, 80, 110, 140, 170, 200, 230, 260, 290], Hellos(seconds: 400, readyFrom: 20));
        Assert.Equal<double>([20, 50, 80, 110, 140, 170, 200, 230, 260, 290], Hellos(seconds: 400, readyFrom: 20, delivers: _ => false));
        // nothing is asked of a client that gets no offer back, nor for a character the server owns
        Assert.Equal<double>([0], Hellos(seconds: 400, imports: false));
        Assert.Equal<double>([0, 3, 6, 9, 12], Hellos(seconds: 400, serverOwned: true));
    }

    // ---- a late offer ----

    /// <summary>A bag with one item (0: empty).</summary>
    private static JsonObject Holds(int item) => new()
    {
        ["mod:bag"] = new JsonObject
        {
            ["slots"] = 8, ["refs"] = new JsonObject(),
            ["records"] = item == 0 ? new JsonArray() : new JsonArray(new JsonObject { ["s"] = 0, ["b64"] = Convert.ToBase64String([0, (byte)item, 0, 0, 0, 1, 0, 0]), ["item"] = item, ["n"] = 1 }),
        },
    };

    private static PlayerStorageDocument Copy(string witness, long revision, int item) => PlayerStorageDocument.Read(new JsonObject
    {
        ["v"] = 1, ["character"] = PlayerStorageDocumentTests.Character.ToString(), ["revision"] = revision,
        ["current"] = new JsonObject { ["witness"] = witness, ["worldRev"] = 3, ["storages"] = Holds(item), ["parked"] = new JsonObject() },
        ["history"] = new JsonArray(), ["quarantine"] = new JsonArray(),
    }.ToJsonString(), PlayerStorageDocumentTests.Character);

    /// <summary>A server that knows a character and a session whose offer window ran out. The player's file is this
    /// session's sidecar (a session of the hosting player writes it directly, so a test reads what was sent).</summary>
    private sealed class LateVisit : IDisposable
    {
        private readonly InstanceHarness _h = new();
        internal readonly HostedSession Player = new();
        internal readonly Persist Native = new() { JoinWitness = "server", Frozen = null };
        private uint _save;

        /// <param name="server">The server's stored copy (null: a first visit).</param>
        /// <param name="theirs">The storage the player's file holds.</param>
        /// <param name="noChannel">The window closed at once: the client's Kiln had not opened the channel yet.</param>
        internal LateVisit(PlayerStorageDocument? server, PlayerStorageDocument theirs, long theirRevision, long serverRevision, bool restored = true,
            bool noChannel = false)
        {
            var store = InstanceHarness.Store.Storage;
            store.Native = Native;
            if (server is not null)
                InstanceHarness.Store.GetBundleRaw(PlayerStorageStore.Prefix + Key.Text, "kiln-items").Keys["storage"] =
                    new WorldStore.Slot { Json = server.Write(32) };
            CharacterSidecar.Apply(Key.Id, theirRevision, new()
            {
                ["sword-mod"] = new() { ["kills"] = JsonSerializer.SerializeToElement(1) },
                ["kiln-items"] = new() { ["storage"] = JsonDocument.Parse(theirs.Write(8)).RootElement },
            }, null);
            CharacterStore.Merge(Key, new Dictionary<string, Dictionary<string, string>> { ["sword-mod"] = new() { ["kills"] = "5" } });
            CharacterStore.SetRevision(Key, serverRevision);
            if (noChannel) WindowOf(Player).Poll(CharacterSync.Clock(), true);
            Arrive(restored);
        }

        internal CharacterKey Key => Player.Character;

        /// <summary>The character is in game, and the fifteen seconds pass without an offer.</summary>
        internal void Arrive(bool restored = true)
        {
            Player.Session.GetType().GetField("Speaks")!.SetValue(Player.Session, false);
            if (!restored) Native.JoinWitness = null!;  // the character's inventory is not read yet
            TimeOut(WindowOf(Player));
            Restore();
        }

        internal void Restore() => typeof(CharacterSync).GetMethod("RestoreStorage", Hidden)!.Invoke(null, [Player.Session]);

        /// <summary>A new session of the same character, as after leaving and joining again.</summary>
        /// <param name="inTime">Their bag, when the offer comes in time (null: the window runs out again).</param>
        internal void Rejoin(string? inTime = null)
        {
            CharacterSync.Returned(Key);
            var type = Player.Session.GetType();
            var next = Activator.CreateInstance(type, Hidden, null, [Key, new EntityId(1), "hosted player"], null)!;
            type.GetField("Local")!.SetValue(next, true);
            HostedSession.Sessions[1u] = next;
            typeof(HostedSession).GetField("Session", Hidden)!.SetValue(Player, next);
            if (inTime is null)
            {
                Arrive();
                return;
            }
            Native.JoinWitness = inTime;
            Offers();
        }

        /// <summary>The character leaves; the last save was its leave save.</summary>
        internal void Leave()
        {
            Close(Player.Session);
            HostedSession.Sessions.Clear();
        }

        internal void Offers() => Offer(Player);

        internal void Save(string witness, int item)
        {
            Native.Frozen = new(witness, Holds(item));
            _h.Save(++_save);
            CharacterSync.OnWorldSaving(SaveReason.Request);
            SaveWriter.Shared.Drain("test");
        }

        internal CharacterSidecar.Contents File => CharacterSidecar.Load(Key.Id);

        internal int FileItem => ItemOf(JsonNode.Parse(File.Mods["kiln-items"]["storage"])!["current"]!["storages"]!);

        /// <summary>What the last join put into the player's live storage.</summary>
        internal int LiveItem => ItemOf(Native.Restored!);

        private static int ItemOf(JsonNode bags) =>  // (parsed again: a node made in memory keeps the number type it was made with)
            JsonNode.Parse(bags.ToJsonString())!["mod:bag"]?["records"]?.AsArray() is { Count: > 0 } records ? records[0]!["item"]!.GetValue<int>() : 0;

        internal string Kills => CharacterStore.Snapshot(Key)["sword-mod"]["kills"];

        public void Dispose()
        {
            ((System.Collections.IList)typeof(CharacterSync).GetField("Leaving", Hidden)!.GetValue(null)!).Clear();
            Player.Dispose();
            InstanceHarness.Store.Storage.Native = null;
            _h.Dispose();
        }
    }

    [Fact]
    public void A_late_offer_newer_than_the_servers_copy_changes_no_progress_and_the_players_file_keeps_its_number()
    {
        var mine = Copy("server", 10, item: 7);  // what this server sent last time
        using var v = new LateVisit(mine, mine, theirRevision: 20, serverRevision: 3);
        v.Save("played", item: 8);               // the storage changes before the offer is here
        Assert.Equal(7, v.FileItem);
        v.Offers();
        Assert.Equal("5", v.Kills);              // what was earned here stays
        Assert.Equal(3, CharacterStore.RevisionOf(v.Key));
        v.Save("played", item: 8);
        Assert.Equal(8, v.FileItem);             // the storage goes home
        Assert.Equal(20, v.File.Revision);
        Assert.Equal("1", v.File.Mods["sword-mod"]["kills"]);
        v.Save("more", item: 6);
        Assert.Equal(6, v.FileItem);
        Assert.Equal(20, v.File.Revision);
        Assert.Equal(3, CharacterStore.RevisionOf(v.Key));
    }

    [Fact]
    public void A_late_offer_older_than_the_servers_copy_is_answered_at_the_next_world_save()
    {
        var mine = Copy("server", 10, item: 7);
        using var v = new LateVisit(mine, mine, theirRevision: 2, serverRevision: 3);
        v.Save("played", item: 8);
        v.Offers();
        Assert.Equal(2, v.File.Revision);        // nothing between the saves: a number must not travel ahead of its bag
        Assert.Equal(7, v.FileItem);
        v.Save("played", item: 8);
        Assert.Equal(8, v.FileItem);
        Assert.True(v.File.Revision > 3);
        Assert.Equal("5", v.File.Mods["sword-mod"]["kills"]);
    }

    [Fact]
    public void A_late_offer_keeps_the_numbers_of_gives_made_in_between()
    {
        var mine = Copy("server", 10, item: 7);
        using var v = new LateVisit(mine, mine, theirRevision: 20, serverRevision: 3);
        var (brought, made) = (Guid.NewGuid(), Guid.NewGuid());
        CharacterSidecar.Apply(v.Key.Id, 20, new() { ["kiln-gives"] = new() { ["given"] = JsonSerializer.SerializeToElement(new[] { $"{brought:N}:3" }) } }, null);
        GiveNumbers.Write(HolderOf(v.Key), made, 2);  // after the window a give is no longer held back
        v.Offers();
        Assert.Equal(3, GiveNumbers.Read(HolderOf(v.Key), brought));
        Assert.Equal(2, GiveNumbers.Read(HolderOf(v.Key), made));
        v.Save("played", item: 8);
        var file = v.File.Mods["kiln-gives"]["given"];
        Assert.Contains($"{brought:N}:3", file);
        Assert.Contains($"{made:N}:2", file);
        Assert.Equal(20, v.File.Revision);
    }
}
