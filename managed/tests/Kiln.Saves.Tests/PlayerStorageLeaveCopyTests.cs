// SPDX-License-Identifier: MIT
// kiln#456: a server sends the leave save's storage to a game that is closing, so it may not arrive. What the next join makes
// of the player's copy then: nothing they did elsewhere is dropped, and no item is lost or doubled without a word.
using Xunit;

namespace Kiln;

public sealed partial class PlayerStorageStoreTests
{
    /// <summary>kiln.log for the length of a test.</summary>
    private sealed class Heard : IDisposable
    {
        private readonly IKilnBackend _backend = Backend.Current;
        internal readonly Tap Log = new();

        internal Heard() => Backend.Current = Log;

        /// <summary>The lines about a join whose offered revision this server has something to say about.</summary>
        internal List<string> Offers => Log.With("this server last sent").Select(l => l.Text).ToList();

        public void Dispose() => Backend.Current = _backend;
    }

    private static void Learn(Traveller p, string spells) => CharacterStore.Merge(p.Key,
        new Dictionary<string, Dictionary<string, string>> { ["grimoire"] = new() { ["spells"] = spells } });

    private static string Learned(Traveller p) => CharacterStore.Snapshot(p.Key)["grimoire"]["spells"];

    /// <summary>Every stack this world has for the character, in use and held, in the order of the items.</summary>
    private static Stack[] All(Traveller p) => [.. StacksOf(p.Live).Concat(p.Held).OrderBy(s => s.Item)];

    private static Stack[] InFile(Traveller p) =>
        StacksOf(System.Text.Json.Nodes.JsonNode.Parse(p.File!)!["current"]!["storages"]!.AsObject());

    /// <summary>A server A visit: a save that arrives, then <paramref name="last"/> moved into storage just before leaving,
    /// which only the leave save's copy carries.</summary>
    private static void VisitA(Traveller p, bool arrives, params Stack[] last)
    {
        p.Enter("A", server: true);
        Learn(p, "1");
        p.Backpack = "a1";
        p.Put("mod:bag", 1);
        p.Save();
        p.Backpack = "a2";
        p.Put("mod:bag", [1, .. last]);
        p.LeaveServer(arrives);
    }

    [Fact]
    public void A_leave_copy_that_never_arrived_is_said_at_the_next_join_and_nothing_is_lost()
    {
        using var heard = new Heard();
        using var p = new Traveller();
        VisitA(p, arrives: false, last: 3);
        Assert.Equal<Stack>([1], InFile(p));  // what went home is the save before
        p.Enter("home");
        p.Backpack = "h1";
        p.Put("mod:belt", 4);
        p.Save();
        p.Backpack = "h2";
        p.Save();
        p.Leave();
        p.Enter("home");  // the hosted world's own player again
        p.Leave();
        Assert.DoesNotContain(heard.Offers, l => l.Contains("does not show that one"));  // nothing of a hosted world's goes astray

        p.Enter("A", server: true);
        Assert.Single(heard.Offers, l => l.Contains("its copy does not show that one"));
        Assert.Equal<Stack>([1, 3, 4], All(p));
        Assert.Equal<Stack>([3], p.Held);  // what only this server had is held, as the join's notice says
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void One_update_on_another_server_counts_as_newer_whether_or_not_the_leave_copy_arrived(bool arrives)
    {
        using var heard = new Heard();
        using var p = new Traveller();
        VisitA(p, arrives, last: 3);

        p.Enter("B", server: true);
        Learn(p, "2");
        p.Backpack = "b1";
        p.Put("mod:bag", [.. StacksOf(p.Live), 9]);  // whatever came along, and one more
        p.Save();
        p.LeaveServer(arrives: false);  // B's leave copy is lost too: one update of B's is all their file has

        p.Enter("A", server: true);
        Assert.Equal("2", Learned(p));  // not dropped on a tie with a copy they never got
        Assert.Equal(arrives ? 0 : 1, heard.Offers.Count(l => l.Contains("does not show that one")));
        Assert.Equal<Stack>([1, 3, 9], All(p));
    }

    [Fact]
    public void Two_lost_leave_copies_in_a_row_still_let_one_update_elsewhere_count()
    {
        using var heard = new Heard();
        using var p = new Traveller();
        VisitA(p, arrives: false, last: 3);
        p.Enter("A", server: true);  // back at once, and gone again before any world save
        p.Put("mod:bag", 1, 3, 5);
        p.Backpack = "a3";
        p.LeaveServer(arrives: false);

        p.Enter("B", server: true);
        Learn(p, "2");
        p.Backpack = "b1";
        p.Put("mod:bag", 1, 9);
        p.Save();
        p.LeaveServer(arrives: false);

        p.Enter("A", server: true);
        Assert.Equal("2", Learned(p));
        Assert.Equal<Stack>([1, 3, 5, 9], All(p));
    }

    [Fact]
    public void Back_on_the_same_server_a_lost_leave_copy_is_made_up_with_every_item_once()
    {
        using var heard = new Heard();
        using var p = new Traveller();
        VisitA(p, arrives: false, last: 3);
        p.Enter("A", server: true);
        Assert.Contains("it did not get that one", Assert.Single(heard.Offers));
        Assert.Equal<Stack>([1, 3], All(p));
        Assert.Empty(p.Held);
        p.Save();
        Assert.Equal<Stack>([1, 3], InFile(p));
    }

    // (no test acknowledges anything: this is also the copy whose acknowledgement got lost)
    [Fact]
    public void A_leave_copy_that_arrived_counts_at_the_next_join_and_nothing_is_said_or_taken()
    {
        using var heard = new Heard();
        using var p = new Traveller();
        VisitA(p, arrives: true, last: 3);
        Assert.Equal<Stack>([1, 3], InFile(p));
        var sent = CharacterStore.SentOf(p.Key);
        p.Enter("A", server: true);
        Assert.Empty(heard.Offers);
        Assert.Empty(heard.Log.With("took its carried data"));
        Assert.Equal(sent, CharacterStore.RevisionOf(p.Key));
        Assert.Equal<Stack>([1, 3], All(p));
    }

    [Fact]
    public void A_lost_leave_copy_with_the_same_storage_gets_no_line()
    {
        using var heard = new Heard();
        using var p = new Traveller();
        VisitA(p, arrives: false);  // nothing moved after the last save: the two hold the same
        p.Enter("B", server: true);
        Learn(p, "2");
        p.Backpack = "b1";
        p.Save();
        p.LeaveServer(arrives: false);

        p.Enter("A", server: true);
        Assert.Empty(heard.Offers);
        Assert.Equal("2", Learned(p));
        Assert.Equal<Stack>([1], All(p));
    }
}
