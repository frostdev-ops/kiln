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
}
