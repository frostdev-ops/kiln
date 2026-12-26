// SPDX-License-Identifier: MIT
using Xunit;

namespace Kiln.TestKit.Tests;

/// <summary>The kit's kiln.npcspeech fake (Fakes/NpcSpeech): Kiln.Npcs runs on it unchanged, as the host of a world, and
/// KilnHarness.NpcSpeech reads what a Kiln client's speech bubble of each NPC would be told.</summary>
public sealed class NpcSpeechFakeTests
{
    private static readonly EntityId Npc = new(1159);

    [Fact]
    public void A_hungry_craftsperson_says_so_then_complains_then_greets_again()
    {
        using var h = new KilnHarness();
        h.Step();
        Assert.True(h.Run(() => Npcs.Available));
        Assert.True(h.Run(() => Npcs.Say(Npc, UiText.Of(("en", "I'm starving..."), ("de", "Ich verhungere...")), TimeSpan.FromSeconds(30)).Ok));
        Assert.Equal("I'm starving...", h.NpcSpeech.Saying(Npc));
        Assert.Equal("Ich verhungere...", h.NpcSpeech.Saying(Npc, "de-de"));

        Assert.True(h.Run(() => Npcs.Speech(Npc).Replace("No food, no work.", "My stomach...").Ok));
        Assert.Equal(SpeechMode.Replace, h.NpcSpeech.ModeOf(Npc));
        Assert.Equal(["No food, no work.", "My stomach..."], h.NpcSpeech.LinesOf(Npc));

        h.Run(() => Npcs.StopSaying(Npc));
        Assert.Null(h.NpcSpeech.Saying(Npc));
        h.Run(() => Npcs.Speech(Npc).Clear());
        Assert.Equal(SpeechMode.Game, h.NpcSpeech.ModeOf(Npc));
        Assert.Empty(h.NpcSpeech.LinesOf(Npc));
    }

    [Fact]
    public void Suppress_is_recorded_and_the_same_call_again_sends_nothing()
    {
        using var h = new KilnHarness();
        h.Step();
        h.Run(() => Npcs.Speech(Npc).Suppress());
        Assert.Equal(SpeechMode.Suppress, h.NpcSpeech.ModeOf(Npc));
        var calls = h.NpcSpeech.Calls;
        h.Run(() => Npcs.Speech(Npc).Suppress());
        Assert.Equal(calls, h.NpcSpeech.Calls);
        h.Run(() => Npcs.Speech(Npc).Clear());
    }

    [Fact]
    public void A_replace_says_how_it_picks_per_greeting()
    {
        using var h = new KilnHarness();
        h.Step();
        h.Run(() => Npcs.Speech(Npc).Replace("No food, no work.", "My stomach..."));
        Assert.Equal("Random", h.NpcSpeech.PickOf(Npc));
        h.Run(() =>
        {
            var s = Npcs.Speech(Npc);
            s.Pick = SpeechPick.InOrder;
            s.Replace("No food, no work.", "My stomach...");
        });
        Assert.Equal("InOrder", h.NpcSpeech.PickOf(Npc));
        Assert.Equal(["No food, no work.", "My stomach..."], h.NpcSpeech.LinesOf(Npc));
        h.Run(() =>
        {
            var s = Npcs.Speech(Npc);
            s.Pick = SpeechPick.Seeded(7);
            s.Replace("No food, no work.", "My stomach...");
        });
        Assert.Equal("Seeded(7)", h.NpcSpeech.PickOf(Npc));
        h.Run(() => Npcs.Speech(Npc).Clear());
        Assert.Null(h.NpcSpeech.PickOf(Npc));
    }

    [Fact]
    public void A_farewell_is_recorded_per_language_apart_from_the_greeting()
    {
        using var h = new KilnHarness();
        h.Step();
        h.Run(() => Npcs.Farewells(Npc).Replace(new[] { UiText.Of(("en", "Eat well!"), ("de", "Guten Appetit!")) }));
        Assert.Equal(["Eat well!"], h.NpcSpeech.FarewellsOf(Npc));
        Assert.Equal(["Guten Appetit!"], h.NpcSpeech.FarewellsOf(Npc, "de-de"));
        Assert.Equal("Random", h.NpcSpeech.PickOf(Npc, NpcLineKind.Farewell));
        Assert.Equal(SpeechMode.Game, h.NpcSpeech.ModeOf(Npc));
        h.Run(() => Npcs.Farewells(Npc).Clear());
        Assert.Empty(h.NpcSpeech.FarewellsOf(Npc));
    }

    [Fact]
    public void The_menu_line_and_replies_to_a_player_are_recorded()
    {
        using var h = new KilnHarness();
        h.Step();
        var player = new EntityId(501);
        h.Run(() => Npcs.MenuLine(Npc).Replace("I can't work like this."));
        Assert.Equal(["I can't work like this."], h.NpcSpeech.MenuLinesOf(Npc));
        Assert.True(h.Run(() => Npcs.MenuSay(Npc, player, "Thank you!").Ok));
        Assert.Equal([(Npc, "Thank you!")], h.NpcSpeech.RepliesTo(player));
        h.Run(() => Npcs.MenuLine(Npc).Clear());
        Assert.Empty(h.NpcSpeech.MenuLinesOf(Npc));
    }

    [Fact]
    public void A_talk_page_of_a_mods_topics_and_a_pick_by_a_player()
    {
        using var h = new KilnHarness();
        h.Step();
        var player = new EntityId(501);
        EntityId? fedBy = null;
        h.Run(() => Npcs.Topics(Npc).Set(new NpcTopic("feed", "Here, have some bread.")
        {
            Reply = "Thank you!",
            OnPick = ctx =>
            {
                fedBy = ctx.Player;
                ctx.Reply("Now I can work again.");
            },
        }));
        Assert.Equal(["Here, have some bread."], h.NpcSpeech.TopicsOf(Npc));
        Assert.True(h.NpcSpeech.PickTopic(Npc, "feed", player));
        Assert.Equal(player, fedBy);
        Assert.Equal([(Npc, "Now I can work again.")], h.NpcSpeech.RepliesTo(player));
        Assert.False(h.NpcSpeech.PickTopic(Npc, "nothing", player));
        h.Run(() => Npcs.Topics(Npc).Clear());
        Assert.Empty(h.NpcSpeech.TopicsOf(Npc));
    }

    [Fact]
    public void A_creatures_talk_window_reads_as_an_npcs_menu_does()
    {
        using var h = new KilnHarness();
        h.Step();
        var merchant = h.Entities.Create(new WorldPosition(10, 0, 10));
        var player = new EntityId(501);
        EntityId? asked = null;
        h.Run(() =>
        {
            Npcs.Farewells(merchant).Replace(new[] { UiText.Of(("en", "Come again!"), ("de", "Komm wieder!")) });
            Npcs.MenuLine(merchant).Replace("What will it be?");
            Npcs.Topics(merchant).Set(new NpcTopic("wares", "Show me your wares") { OnPick = c => asked = c.Player });
        });
        Assert.Equal(EntitySpeechCapabilities.CreatureBubble,
            h.Run(() => Npcs.SpeechCapabilitiesOf(merchant)) & EntitySpeechCapabilities.CreatureBubble);
        Assert.Equal(["Komm wieder!"], h.NpcSpeech.FarewellsOf(merchant, "de-de"));
        Assert.Equal(["What will it be?"], h.NpcSpeech.MenuLinesOf(merchant));
        Assert.Equal("Random", h.NpcSpeech.PickOf(merchant, NpcLineKind.Farewell));
        Assert.Equal(["Show me your wares"], h.NpcSpeech.TopicsOf(merchant));
        Assert.True(h.NpcSpeech.PickTopic(merchant, "wares", player));
        Assert.Equal(player, asked);
        h.Run(() =>
        {
            Npcs.Farewells(merchant).Clear();
            Npcs.Topics(merchant).Clear();
        });
        Assert.Empty(h.NpcSpeech.FarewellsOf(merchant));
        Assert.Null(h.NpcSpeech.PickOf(merchant, NpcLineKind.Farewell));
        Assert.Empty(h.NpcSpeech.TopicsOf(merchant));
    }

    [Fact]
    public void A_second_harness_shows_the_same_texts_and_starts_clear()
    {
        for (var round = 0; round < 2; round++)
        {
            using var h = new KilnHarness();
            h.Step();
            Assert.Equal(SpeechMode.Game, h.NpcSpeech.ModeOf(Npc));   // nothing left from the last harness
            Assert.True(h.Run(() => Npcs.Say(Npc, "Same words", TimeSpan.FromSeconds(30)).Ok));
            Assert.Equal("Same words", h.NpcSpeech.Saying(Npc));
            Assert.True(h.Run(() => Npcs.Speech(Npc).Replace("Same line").Ok));
            Assert.Equal(["Same line"], h.NpcSpeech.LinesOf(Npc));
        }
    }
}
