// SPDX-License-Identifier: MIT
// DefinedNames finds Kiln.Content's ContentNames members by reflection at the first ask. It marked a look-up as done before the
// member was found, so a thread asking meanwhile read no member and answered null: Items.DisplayName of a mod's item came back
// null once for the first threads asking at the same time (seen as an intermittent Windows failure of a threaded name test, kiln#387).
// The listing is kiln.content's definitions() JSON (invented GUIDs).
using Xunit;

namespace Kiln;

[Collection("game names")]
public sealed class DefinedNamesFirstUseTests : IDisposable
{
    private static readonly Guid Shard = Guid.Parse("7c1d0a52-48e3-5b1f-a6c4-2f9e81b0d3a7");
    private static readonly Guid FireBall = Guid.Parse("6a1e44f0-1b5c-4f0e-9d5a-0c9b8f3e2d11");  // the game item it copies

    private const string Listing =
        "[{\"kind\":\"item\",\"guid\":\"7c1d0a52-48e3-5b1f-a6c4-2f9e81b0d3a7\",\"state\":\"registered\",\"mod\":\"first-use-test\"," +
        "\"name\":\"frost-shard\",\"baseGuid\":\"6a1e44f0-1b5c-4f0e-9d5a-0c9b8f3e2d11\",\"definition\":{\"registryKind\":\"items\"," +
        "\"registryId\":\"first-use-test:frost_shard\",\"displayName\":\"Frost Shard\",\"description\":\"A shard of ice.\"}}]";

    public DefinedNamesFirstUseTests()
    {
        Reset();
        GameTextStore.UseSource(new ScriptedTexts { Why = GameTextStore.ServerReason });
        GameLanguageSource.Override = () => "en-us";
    }

    public void Dispose()
    {
        Reset();
        GameLanguageSource.ResetForTests();
    }

    private static void Reset()
    {
        GameTextStore.ResetForTests();
        GameItemTexts.ResetForTests();
        GameNames.ResetForTests();
        DefinedNames.ResetForTests();
        DisplayNames.ResetForTests();
        ItemRegistryNames.ResetForTests();
        ContentNames.ResetForTests();
    }

    [Fact]
    public void Threads_asking_at_the_first_use_all_get_the_answer()
    {
        ContentNames.Clock = () => 100;
        ContentNames.ListingOverride = () => Listing;
        ContentNames.Read();
        var id = NewContent.IdOf(Shard);
        const int threads = 8, rounds = 300;
        var wrong = 0;
        string? first = null;
        for (var round = 0; round < rounds; round++)
        {
            DefinedNames.ResetForTests();  // each round is a first use: no look-up made yet
            using var start = new Barrier(threads);
            var asking = Enumerable.Range(0, threads).Select(_ => new Thread(() =>
            {
                start.SignalAndWait();
                var why = DefinedNames.Of(id, "en-us") != "Frost Shard" ? "Of"
                    : DefinedNames.DescriptionOf(id, "en-us") != "A shard of ice." ? "DescriptionOf"
                    : DefinedNames.GuidOf(id) != Shard ? "GuidOf"
                    : DefinedNames.RootBaseOf(id) != NewContent.IdOf(FireBall) ? "RootBaseOf"
                    : DefinedNames.ItemOfRegistryId("first-use-test:frost_shard") != id ? "ItemOfRegistryId"
                    : null;
                if (why is null) return;
                Interlocked.Increment(ref wrong);
                Interlocked.CompareExchange(ref first, why, null);
            })).ToArray();
            foreach (var t in asking) t.Start();
            foreach (var t in asking) t.Join();
        }
        Assert.True(wrong == 0, $"{wrong} of {threads * rounds} first asks answered wrong (the first: {first})");
    }
}
