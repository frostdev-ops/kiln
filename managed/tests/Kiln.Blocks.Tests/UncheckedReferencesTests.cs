// SPDX-License-Identifier: MIT
// References whose target Kiln could not confirm, in the content sync: the server sends them apart from its state, where a client with an older Kiln (which
// refuses one, and with it the whole state) does not look, and this Kiln's client puts them back in their place. Over a made-up export.
using System.Text.Json.Nodes;
using Xunit;

namespace Kiln.BlockTests;

public sealed class UncheckedReferencesTests
{
    private const string Station = "5b3f8a54-93d6-4c0c-9a53-3f7b0d1f2c11", Model = "11111111-2222-3333-4444-555555555555";

    // kiln.content gd_export: the values in their place, and "@unchecked" listing which
    private const string Export = $$$$"""
        {"format":1,"@fields":7,
         "templates":{"add":[{"guid":"{{{{Station}}}}","name":"m.station"}],
                      "{{{{Station}}}}":{"@name":"m.station","Crafting.workshop":"{{{{Station}}}}","Crafting.workshopId.value":5,"ModelResource.model":"{{{{Model}}}}"},
                      "0x1f2e3d4c":{"@name":"Enemy","ModelResource.model":"{{{{Model}}}}"}},
         "itemdata":{"0x77aa11bb":{"@name":"m.sword","@refs":true,"equipment.visualEntity":"{{{{Model}}}}"}},
         "balance":{"0x01":{"@name":"b","ref":"{{{{Model}}}}"}},
         "@unchecked":{"templates":{"{{{{Station}}}}":["Crafting.workshop","ModelResource.model","gone.since"],"0x1f2e3d4c":["ModelResource.model"],"0x00000001":["x"]},
                       "itemdata":{"0x77aa11bb":["equipment.visualEntity"]},"balance":{"0x01":["ref"]}}}
        """;

    private static JsonObject Doc(string json) => JsonNode.Parse(json)!.AsObject();

    [Fact]
    public void A_state_with_none_is_sent_byte_for_byte() =>
        Assert.Same(SyncDocumentGoldenTests.ServerExport, UncheckedReferences.Apart(SyncDocumentGoldenTests.ServerExport));

    [Fact]
    public void An_older_client_finds_nothing_it_would_refuse()
    {
        var sent = Doc(UncheckedReferences.Apart(Export));
        var station = sent["templates"]![Station]!.AsObject();
        Assert.Equal(["@name", "Crafting.workshopId.value"], station.Select(x => x.Key));  // the id goes as the number it is
        Assert.Null(sent["templates"]!["0x1f2e3d4c"]);  // an entry left with nothing
        Assert.NotNull(sent["templates"]!["add"]);
        Assert.False(sent.ContainsKey("itemdata"));
        Assert.Equal(Model, (string)sent["balance"]!["0x01"]!["ref"]!);  // a peer without balance gets no such section: it stays there
        Assert.False(sent["@unchecked"]!.AsObject().ContainsKey("balance"));
        // every section, entry and path such a client skips starts with '@'
        Assert.All(sent.Select(x => x.Key).Except(["format", "templates", "balance"]), k => Assert.StartsWith("@", k));
    }

    [Fact]
    public void This_client_applies_the_whole_state()
    {
        var got = Doc(UncheckedReferences.Apart(Export));
        UncheckedReferences.Back(got);
        var want = Doc(Export);
        want.Remove("@unchecked");
        Assert.True(JsonNode.DeepEquals(want, got), got.ToJsonString());
    }

    [Fact]
    public void Matching_the_server_keeps_what_it_sent_apart()
    {
        // the client's own mod set the same reference: the server names it, so it is no local-only change
        var server = Doc(UncheckedReferences.Apart(Export));
        UncheckedReferences.Back(server);
        var local = Doc($$$$"""{"format":1,"templates":{"0x1f2e3d4c":{"@name":"Enemy","ModelResource.model":"{{{{Model}}}}","Health.maxHealth":5}}}""");
        var into = new JsonObject();
        Assert.Equal(1, ContentSync.AddResets(server, local, null, into));
        Assert.Null(into["templates"]!["0x1f2e3d4c"]!["ModelResource.model"]);
    }

    [Theory]
    [InlineData("""{"format":1}""")]
    [InlineData("""{"format":1,"@unchecked":5}""")]
    [InlineData("""{"format":1,"@unchecked":{"@programs":{"a":{"b":1}},"format":{"a":{"b":1}},"templates":[1]}}""")]
    public void What_is_no_such_list_changes_nothing(string json)
    {
        var doc = Doc(json);
        UncheckedReferences.Back(doc);
        Assert.Equal("""{"format":1}""", doc.ToJsonString());
        doc = Doc(UncheckedReferences.Apart(json));
        doc.Remove("@unchecked");
        Assert.Equal("""{"format":1}""", doc.ToJsonString());
    }

    [Fact]
    public void A_value_in_its_place_wins_over_one_sent_apart()
    {
        var doc = Doc("""{"templates":{"a":{"p":1}},"@unchecked":{"templates":{"a":{"p":2,"q":3}}}}""");
        UncheckedReferences.Back(doc);
        Assert.Equal("""{"templates":{"a":{"p":1,"q":3}}}""", doc.ToJsonString());
    }
}
