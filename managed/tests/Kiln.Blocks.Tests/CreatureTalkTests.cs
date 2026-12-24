// SPDX-License-Identifier: MIT
// Creature speech bubbles and creature talk menus (1.0, kiln#426):
//   - Npcs.SpeechCapabilitiesOf (keeping Npcs.CanSpeak unchanged)
//   - Creature Npcs.Say gating (1.0 peers get creature SayMsg; 33.x peers get nothing and stay quiet)
//   - Server-side creature Talk offer lifecycle (add/remove/despawn/non-clobber/never on real NPCs)
//   - Local and remote (1.0 joined client) creature talk windows: MenuLine, MenuSay, Topics, Close, Farewells,
//     localization, range check, vendor/crafting OpenScreen topics, and 33.x peer quietness.
using System.Runtime.InteropServices;
using Xunit;

namespace Kiln.BlockTests;

[Collection("NpcSpeech")]
public sealed unsafe class CreatureTalkTests : IDisposable
{
    private static long _now = 100_000;
    private static bool _host = true;
    private static readonly EntityId HostPlayer = new(10);
    private static readonly EntityId Remote10Player = new(20);
    private static readonly EntityId Remote33Player = new(30);
    private static readonly EntityId FriendlyNpc = new(100);
    private static readonly EntityId CalmMerchant = new(200);
    private static readonly EntityId HostileWolf = new(300);
    private static readonly EntityId WorkshopStation = new(400);

    private static SpeechNative.Table* _table;
    private static readonly List<object> Wire = [];
    private static readonly List<(uint Peer, object Msg)> ToPeers = [];
    private static readonly List<SpeechPeer> Peers = [];
    private static readonly Dictionary<uint, EntitySpeechCapabilities> Caps = new();
    private static readonly Dictionary<uint, Action<OfferAccepted>> ActiveOffers = new();
    private static readonly HashSet<uint> RefusedOffers = [];
    private static readonly List<CreatureTalkSession> OpenedSessions = [];
    private static readonly List<(EntityId Target, EntityScreenKind Kind)> OpenedScreens = [];
    private static readonly List<(uint Entity, UiText Text, uint Ms)> ShownBubbles = [];
    private static readonly List<(uint Npc, uint Kind, uint Lines)> MenuLines = [];
    private static readonly List<(uint Npc, uint Topics)> MenuTopics = [];
    private static bool _inRange = true;

    public CreatureTalkTests()
    {
        if (_table == null)
        {
            _table = (SpeechNative.Table*)NativeMemory.AllocZeroed((nuint)sizeof(SpeechNative.Table));
            _table->HeaderSize = (uint)sizeof(SpeechNative.Table);
            _table->HeaderVersion = SpeechNative.Version;
            _table->Set = &FakeSet;
            _table->Say = &FakeSay;
            _table->Text = &FakeText;
            _table->ClearAll = &FakeClear;
            _table->GetStatus = &FakeStatus;
            _table->SetLines = &FakeSetLines;
            _table->Next = &FakeNext;
            _table->Events = &FakeEvents;
            _table->DialogStatus = &FakeDialogStatus;
            _table->MenuSay = &FakeMenuSay;
            _table->Topics = &FakeTopics;
        }
        _now = 100_000;
        _host = true;
        _inRange = true;
        Wire.Clear();
        ToPeers.Clear();
        Peers.Clear();
        Caps.Clear();
        ActiveOffers.Clear();
        RefusedOffers.Clear();
        OpenedSessions.Clear();
        OpenedScreens.Clear();
        ShownBubbles.Clear();
        MenuLines.Clear();
        MenuTopics.Clear();

        Caps[FriendlyNpc.Value] = EntitySpeechCapabilities.NativeNpcBubble | EntitySpeechCapabilities.NativeNpcMenu;
        Caps[CalmMerchant.Value] = EntitySpeechCapabilities.CreatureBubble | EntitySpeechCapabilities.CreatureTalkMenu;
        Caps[HostileWolf.Value] = EntitySpeechCapabilities.CreatureBubble | EntitySpeechCapabilities.CreatureTalkMenu;

        NpcSpeechEngine.Clock = () => _now;
        NpcSpeechEngine.HostHook = () => _host;
        NpcSpeechEngine.SendHook = m => Wire.Add(m);
        NpcSpeechEngine.SendToHook = (p, m) => { ToPeers.Add((p.Id, m)); return true; };
        NpcSpeechEngine.PeersHook = () => Peers.ToArray();
        NpcSpeechEngine.ServerDialogHook = () => true;
        NpcSpeechEngine.LocalPlayerHook = () => HostPlayer;
        SpeechNative.TableHook = () => (nint)_table;
        Npcs.CapabilitiesHook = e => Caps.TryGetValue(e.Value, out var c) ? c : EntitySpeechCapabilities.None;
        NpcSpeechEngine.AddOfferHook = (e, cb) =>
        {
            if (RefusedOffers.Contains(e.Value)) return (false, "another offer already sits on this entity");
            ActiveOffers[e.Value] = cb;
            return (true, "");
        };
        NpcSpeechEngine.RemoveOfferHook = e => ActiveOffers.Remove(e.Value);
        NpcSpeechEngine.InTalkRangeHook = (_, _) => _inRange;
        NpcSpeechEngine.SpeakerNameHook = e => e == CalmMerchant ? "Vukah Trader" : $"Creature #{e.Value}";
        NpcSpeechEngine.ClientPostHook = work => work();
        CreatureTalkWindow.OpenHook = s => OpenedSessions.Add(s);
        CreatureTalkWindow.OpenScreenHook = (t, k) => OpenedScreens.Add((t, k));
        CreatureTalkWindow.ShowBubbleHook = (e, t, ms) => ShownBubbles.Add((e, t, ms));
        CreatureTalkWindow.LanguageHook = () => "en-us";

        NpcSpeechEngine.ResetForTests();
    }

    public void Dispose()
    {
        NpcSpeechEngine.ResetForTests();
        CreatureTalkWindow.ResetForTests();
        NpcSpeechEngine.Clock = static () => Environment.TickCount64;
        NpcSpeechEngine.HostHook = null;
        NpcSpeechEngine.SendHook = null;
        NpcSpeechEngine.SendToHook = null;
        NpcSpeechEngine.PeersHook = null;
        NpcSpeechEngine.ServerDialogHook = null;
        NpcSpeechEngine.LocalPlayerHook = null;
        SpeechNative.TableHook = null;
        Npcs.CapabilitiesHook = null;
        NpcSpeechEngine.AddOfferHook = null;
        NpcSpeechEngine.RemoveOfferHook = null;
        NpcSpeechEngine.InTalkRangeHook = null;
        NpcSpeechEngine.SpeakerNameHook = null;
        NpcSpeechEngine.ClientPostHook = null;
    }

    [UnmanagedCallersOnly] private static int FakeSet(uint npc, uint mode, uint* tags, uint n) => 0;
    [UnmanagedCallersOnly] private static int FakeSay(uint npc, uint tag, uint ms) => 0;
    [UnmanagedCallersOnly] private static int FakeText(uint tag, byte* json, nuint len) => 0;
    [UnmanagedCallersOnly] private static int FakeClear() => 0;
    [UnmanagedCallersOnly] private static int FakeStatus(SpeechNative.Status* s) => 0;
    [UnmanagedCallersOnly] private static int FakeSetLines(uint npc, uint kind, uint mode, uint* tags, uint n, uint pick, uint seed) { MenuLines.Add((npc, kind, n)); return 0; }
    [UnmanagedCallersOnly] private static int FakeNext(uint npc, uint kind, int line) => 0;
    [UnmanagedCallersOnly] private static int FakeEvents(SpeechNative.Event* o, uint max, uint* n) { if (n != null) *n = 0; return 0; }
    [UnmanagedCallersOnly] private static int FakeDialogStatus(SpeechNative.DialogStatus* s) => 0;
    [UnmanagedCallersOnly] private static int FakeMenuSay(uint npc, uint tag) => 0;
    [UnmanagedCallersOnly] private static int FakeTopics(uint npc, SpeechNative.Topic* t, uint n) { MenuTopics.Add((npc, n)); return 0; }

    [Fact]
    public void Speech_capabilities_distinguish_friendly_npcs_from_creatures_and_none()
    {
        Assert.Equal(EntitySpeechCapabilities.NativeNpcBubble | EntitySpeechCapabilities.NativeNpcMenu,
            Npcs.SpeechCapabilitiesOf(FriendlyNpc));
        Assert.Equal(EntitySpeechCapabilities.CreatureBubble | EntitySpeechCapabilities.CreatureTalkMenu,
            Npcs.SpeechCapabilitiesOf(HostileWolf));
        Assert.Equal(EntitySpeechCapabilities.None, Npcs.SpeechCapabilitiesOf(new EntityId(999)));
    }

    [Fact]
    public void Hostile_creature_say_reaches_1_0_peers_and_keeps_33_x_peers_quiet()
    {
        var peer10 = new SpeechPeer(1, Remote10Player, Dialog: true, CreatureTalk: true);
        var peer33 = new SpeechPeer(2, Remote33Player, Dialog: true, CreatureTalk: false);
        Peers.AddRange([peer10, peer33]);

        var res = Npcs.Say(HostileWolf, UiText.Of(("en", "Intruders!"), ("de", "Eindringlinge!")), TimeSpan.FromSeconds(5));
        Assert.True(res.Ok);
        Assert.True(Npcs.IsSaying(HostileWolf));

        // 1.0 peer got the creature SayMsg; 33.x peer stayed completely quiet.
        Assert.Contains(ToPeers, x => x.Peer == 1 && x.Msg is SayMsg sm && sm.Npc == HostileWolf.Value && sm.Ms == 5000);
        Assert.DoesNotContain(ToPeers, x => x.Peer == 2 && x.Msg is SayMsg sm && sm.Npc == HostileWolf.Value);

        // Join snapshot for a 33.x peer also omits creature SayMsgs while including friendly NPC SayMsgs.
        ToPeers.Clear();
        Npcs.Say(FriendlyNpc, "Welcome!", TimeSpan.FromSeconds(5));
        ToPeers.Clear();
        NpcSpeechEngine.JoinSnapshot(peer33);
        Assert.Contains(ToPeers, x => x.Peer == 2 && x.Msg is SayMsg sm && sm.Npc == FriendlyNpc.Value);
        Assert.DoesNotContain(ToPeers, x => x.Peer == 2 && x.Msg is SayMsg sm && sm.Npc == HostileWolf.Value);

        Npcs.StopSaying(HostileWolf);
        Assert.False(Npcs.IsSaying(HostileWolf));
    }

    [Fact]
    public void Offer_lifecycle_adds_for_creatures_skips_friendly_npcs_and_cleans_up_on_clear_or_despawn()
    {
        Npcs.Topics(FriendlyNpc).Set(new NpcTopic("hi", "Hello"));
        Npcs.Topics(CalmMerchant).Set(new NpcTopic("wares", "Show your wares"));
        NpcSpeechEngine.Tick();

        Assert.False(ActiveOffers.ContainsKey(FriendlyNpc.Value));
        Assert.True(ActiveOffers.ContainsKey(CalmMerchant.Value));

        // Despawn removes the offer cleanly.
        Caps.Remove(CalmMerchant.Value);
        NpcSpeechEngine.Tick();
        Assert.False(ActiveOffers.ContainsKey(CalmMerchant.Value));

        // Re-appearing creature gets the offer again, then clearing topics removes it.
        Caps[CalmMerchant.Value] = EntitySpeechCapabilities.CreatureBubble | EntitySpeechCapabilities.CreatureTalkMenu;
        NpcSpeechEngine.Tick();
        Assert.True(ActiveOffers.ContainsKey(CalmMerchant.Value));

        Npcs.Topics(CalmMerchant).Clear();
        NpcSpeechEngine.Tick();
        Assert.False(ActiveOffers.ContainsKey(CalmMerchant.Value));
    }

    [Fact]
    public void An_npc_that_is_not_in_the_world_yet_gets_its_lines_and_topics_as_every_npc_does()
    {
        var late = new EntityId(4001);  // nobody Kiln knows: its area isn't loaded

        Assert.True(Npcs.Farewells(late).Replace("Safe travels").Ok);
        Assert.True(Npcs.Topics(late).Set(new NpcTopic("rumor", "Heard any rumors?")).Ok);
        Assert.True(Npcs.Say(late, "Hm.", TimeSpan.FromSeconds(5)).Ok);
        Assert.False(NpcSpeechEngine.IsKnownCreature(late.Value));
        Assert.Contains((late.Value, (uint)NpcLineKind.Farewell, 1u), MenuLines);
        Assert.Contains((late.Value, 1u), MenuTopics);
        // told to every player at once, 33.x players too
        Assert.Contains(Wire, m => m is LinesMsg lm && lm.Npc == late.Value);
        Assert.Contains(Wire, m => m is TopicsMsg tm && tm.Npc == late.Value);
        Assert.Contains(Wire, m => m is SayMsg sm && sm.Npc == late.Value);

        // it loads, and it is a villager; its area unloads again, and its page still changes
        Caps[late.Value] = EntitySpeechCapabilities.NativeNpcBubble | EntitySpeechCapabilities.NativeNpcMenu;
        NpcSpeechEngine.Tick();
        Caps.Remove(late.Value);
        NpcSpeechEngine.Tick();
        Assert.False(NpcSpeechEngine.IsKnownCreature(late.Value));
        MenuTopics.Clear();
        Npcs.Topics(late).Set(new NpcTopic("rumor", "Heard any rumors?"), new NpcTopic("work", "Any work?"));
        Assert.Contains((late.Value, 2u), MenuTopics);
        Assert.False(ActiveOffers.ContainsKey(late.Value));
    }

    [Fact]
    public void Who_it_is_shows_once_it_is_in_the_world_and_a_villager_taken_for_a_creature_gets_its_menu_back()
    {
        var late = new EntityId(4002);
        Npcs.Farewells(late).Replace("Safe travels");  // no topics: looked for once a second
        NpcSpeechEngine.Tick();
        Caps[late.Value] = EntitySpeechCapabilities.CreatureBubble;
        _now += 500;
        NpcSpeechEngine.Tick();
        Assert.False(NpcSpeechEngine.IsKnownCreature(late.Value));
        _now += 500;
        NpcSpeechEngine.Tick();
        Assert.True(NpcSpeechEngine.IsKnownCreature(late.Value));

        Npcs.Topics(late).Set(new NpcTopic("wares", "Show your wares"));
        Assert.DoesNotContain(MenuTopics, t => t.Npc == late.Value);
        Caps[late.Value] = EntitySpeechCapabilities.NativeNpcBubble | EntitySpeechCapabilities.NativeNpcMenu;
        NpcSpeechEngine.Tick();
        Assert.False(NpcSpeechEngine.IsKnownCreature(late.Value));
        Assert.Contains((late.Value, 1u), MenuTopics);
    }

    [Fact]
    public void Existing_offer_on_creature_is_not_clobbered()
    {
        RefusedOffers.Add(CalmMerchant.Value);
        Npcs.Topics(CalmMerchant).Set(new NpcTopic("wares", "Show your wares"));
        NpcSpeechEngine.Tick();
        Assert.False(ActiveOffers.ContainsKey(CalmMerchant.Value));
    }

    [Fact]
    public void Local_creature_talk_flow_handles_menu_line_pick_reply_close_and_farewell()
    {
        var picked = new List<(EntityId Player, string TopicId)>();
        var menuLine = Npcs.MenuLine(CalmMerchant);
        menuLine.Pick = SpeechPick.InOrder;
        menuLine.Replace("Welcome, traveler.", "Back again?");
        Npcs.Farewells(CalmMerchant).Replace("Safe travels.");
        Npcs.Topics(CalmMerchant).Set(
            new NpcTopic("ask", "What do you sell?")
            {
                Reply = new UiText("Herbs and charms."),
                Hint = NpcTopicHint.Hint,
                OnPick = ctx =>
                {
                    picked.Add((ctx.Player, ctx.Topic.Id));
                    ctx.Reply("Fresh stock just arrived!");
                },
            },
            new NpcTopic("bye", "Take care.")
            {
                Reply = new UiText("Until next time!"),
                Close = true,
                OnPick = ctx => picked.Add((ctx.Player, ctx.Topic.Id)),
            });

        NpcSpeechEngine.Tick();
        Assert.True(ActiveOffers.TryGetValue(CalmMerchant.Value, out var accept));

        // Out of range -> ignored
        _inRange = false;
        accept(new OfferAccepted(HostPlayer, CalmMerchant));
        Assert.Empty(OpenedSessions);

        // In range -> opens local game-look window with MenuLine and Topics
        _inRange = true;
        accept(new OfferAccepted(HostPlayer, CalmMerchant));
        var session = Assert.Single(OpenedSessions);
        Assert.Equal("Vukah Trader", session.SpeakerName);
        Assert.Equal("Welcome, traveler.", session.MenuLine?.For("en"));
        Assert.Equal("Safe travels.", session.Farewell?.For("en"));
        Assert.Equal(2, session.Topics.Length);

        // Pick non-closing topic -> OnPick runs on Tick -> ctx.Reply updates speech box
        Assert.True(CreatureTalkWindow.SimulatePickForTests(session.Topics[0].WireId));
        Assert.Equal("Herbs and charms.", CreatureTalkWindow.Active?.CurrentSpeech?.For("en"));
        NpcSpeechEngine.Tick();
        Assert.Single(picked);
        Assert.Equal((HostPlayer, "ask"), picked[0]);
        Assert.Equal("Fresh stock just arrived!", CreatureTalkWindow.Active?.CurrentSpeech?.For("en"));

        // Pick closing topic -> closes window, shows reply as 5s creature speech bubble, runs OnPick
        Assert.True(CreatureTalkWindow.SimulatePickForTests(session.Topics[1].WireId));
        Assert.Null(CreatureTalkWindow.Active);
        var bubble = Assert.Single(ShownBubbles);
        Assert.Equal(CalmMerchant.Value, bubble.Entity);
        Assert.Equal("Until next time!", bubble.Text.For("en"));
        Assert.Equal(5000u, bubble.Ms);
        NpcSpeechEngine.Tick();
        Assert.Equal(2, picked.Count);
        Assert.Equal((HostPlayer, "bye"), picked[1]);

        // Second open picks InOrder line #2 ("Back again?"), and Leave shows Farewell as a 4s creature bubble
        ShownBubbles.Clear();
        accept(new OfferAccepted(HostPlayer, CalmMerchant));
        Assert.Equal("Back again?", OpenedSessions[1].MenuLine?.For("en"));
        CreatureTalkWindow.SimulateLeaveForTests();
        var fw = Assert.Single(ShownBubbles);
        Assert.Equal("Safe travels.", fw.Text.For("en"));
        Assert.Equal(4000u, fw.Ms);
    }

    [Fact]
    public void Vendor_crafting_topic_opens_entity_screen_and_suppresses_farewell()
    {
        var pickCount = 0;
        Npcs.Farewells(CalmMerchant).Replace("Goodbye!");
        Npcs.Topics(CalmMerchant).Set(
            new NpcTopic("craft_self", "Trade")
            {
                OpenScreen = EntityScreenKind.NpcCrafting,
                OnPick = _ => pickCount++,
            },
            new NpcTopic("craft_station", "Use Workshop")
            {
                OpenScreen = EntityScreenKind.StationCrafting,
                OpenScreenTarget = WorkshopStation,
                OnPick = _ => pickCount++,
            });

        NpcSpeechEngine.Tick();
        ActiveOffers[CalmMerchant.Value](new OfferAccepted(HostPlayer, CalmMerchant));
        var session = Assert.Single(OpenedSessions);

        // Self-targeted NpcCrafting screen
        Assert.True(CreatureTalkWindow.SimulatePickForTests(session.Topics[0].WireId));
        Assert.Null(CreatureTalkWindow.Active);
        Assert.Empty(ShownBubbles);  // farewell suppressed when opening crafting screen
        Assert.Single(OpenedScreens);
        Assert.Equal((CalmMerchant, EntityScreenKind.NpcCrafting), OpenedScreens[0]);
        NpcSpeechEngine.Tick();
        Assert.Equal(1, pickCount);

        // Explicit station target
        ActiveOffers[CalmMerchant.Value](new OfferAccepted(HostPlayer, CalmMerchant));
        Assert.True(CreatureTalkWindow.SimulatePickForTests(session.Topics[1].WireId));
        Assert.Equal((WorkshopStation, EntityScreenKind.StationCrafting), OpenedScreens[1]);
        NpcSpeechEngine.Tick();
        Assert.Equal(2, pickCount);
    }

    [Fact]
    public void Joined_1_0_client_gets_creature_talk_wire_and_33_x_client_stays_quiet()
    {
        var peer10 = new SpeechPeer(1, Remote10Player, Dialog: true, CreatureTalk: true);
        var peer33 = new SpeechPeer(2, Remote33Player, Dialog: true, CreatureTalk: false);
        Peers.AddRange([peer10, peer33]);

        Npcs.MenuLine(CalmMerchant).Replace([UiText.Of(("en", "Greetings!"), ("de", "Seid gegrüßt!"))]);
        Npcs.Topics(CalmMerchant).Set(new NpcTopic("trade", UiText.Of(("en", "Trade"), ("de", "Handeln")))
        {
            OpenScreen = EntityScreenKind.NpcCrafting,
            OpenScreenTarget = WorkshopStation,
        });
        NpcSpeechEngine.Tick();
        ToPeers.Clear();

        // 33.x player accepts Talk offer -> ZERO messages sent, stays quiet.
        ActiveOffers[CalmMerchant.Value](new OfferAccepted(Remote33Player, CalmMerchant));
        Assert.DoesNotContain(ToPeers, x => x.Peer == 2);

        // 1.0 player accepts Talk offer -> gets CreatureTalkOpenMsg; verify wire encode/decode roundtrip!
        ActiveOffers[CalmMerchant.Value](new OfferAccepted(Remote10Player, CalmMerchant));
        var sent = Assert.Single(ToPeers, x => x.Peer == 1 && x.Msg is CreatureTalkOpenMsg);
        var openMsg = (CreatureTalkOpenMsg)sent.Msg;

        var w = new NetWriter();
        NpcSpeechEngine.EncodeCreatureTalkOpen(openMsg, w);
        var r = new NetReader(w.ToArray());
        var decoded = NpcSpeechEngine.DecodeCreatureTalkOpen(ref r);
        Assert.Equal(CalmMerchant.Value, decoded.Entity);
        Assert.Equal("Vukah Trader", decoded.SpeakerName);
        Assert.Single(decoded.Topics);
        Assert.Equal((byte)EntityScreenKind.NpcCrafting, decoded.Topics[0].OpenScreen);
        Assert.Equal(WorkshopStation.Value, decoded.Topics[0].OpenScreenTarget);

        // Simulate receiving on joined 1.0 client (localized in German)
        _host = false;
        CreatureTalkWindow.LanguageHook = () => "de-de";
        NpcSpeechEngine.Received(decoded);
        var remoteSession = Assert.Single(OpenedSessions);
        Assert.True(remoteSession.IsRemote);
        Assert.Equal("Seid gegrüßt!", remoteSession.MenuLine?.For("de-de"));
        Assert.Equal("Handeln", remoteSession.Topics[0].Label.For("de-de"));
    }

    [Fact]
    public void SpeechCapabilitiesForProbe_excludes_hostile_dead_loot_animals_tameable_pets_ridden_and_existing_offers()
    {
        var calm = new Npcs.CreatureTalkProbe(
            Exists: true, IsPlayer: false, HasTransform: true,
            IsDead: false, IsLootOrCorpse: false, IsFarmAnimal: false,
            IsTameableWild: false, IsPet: false, IsRidden: false, HasOtherOffer: false,
            Faction: Faction.PlayerAlly, EnemyState: EnemyState.Idle, HasCombatTarget: false, CombatDisabled: false);

        // Calm ally creature gets both bubble and talk menu.
        Assert.Equal(EntitySpeechCapabilities.CreatureBubble | EntitySpeechCapabilities.CreatureTalkMenu,
            Npcs.SpeechCapabilitiesForProbe(calm));

        // Hostile factions (Scavenger, Vukah, WildBeast) get bubble only, NEVER a Talk menu.
        Assert.Equal(EntitySpeechCapabilities.CreatureBubble,
            Npcs.SpeechCapabilitiesForProbe(calm with { Faction = Faction.Scavenger }));
        Assert.Equal(EntitySpeechCapabilities.CreatureBubble,
            Npcs.SpeechCapabilitiesForProbe(calm with { Faction = Faction.Vukah }));

        // Pacified Vukah (Combat disabled, not attacking) gets Talk menu; attacking or acquiring a target drops it.
        var pacifiedVukah = calm with { Faction = Faction.Vukah, CombatDisabled = true };
        Assert.Equal(EntitySpeechCapabilities.CreatureBubble | EntitySpeechCapabilities.CreatureTalkMenu,
            Npcs.SpeechCapabilitiesForProbe(pacifiedVukah));
        Assert.Equal(EntitySpeechCapabilities.CreatureBubble,
            Npcs.SpeechCapabilitiesForProbe(calm with { EnemyState = EnemyState.Combat }));
        Assert.Equal(EntitySpeechCapabilities.CreatureBubble,
            Npcs.SpeechCapabilitiesForProbe(calm with { HasCombatTarget = true }));

        // Dead creature or loot bag gets None (never blocks corpse looting).
        Assert.Equal(EntitySpeechCapabilities.None, Npcs.SpeechCapabilitiesForProbe(calm with { IsDead = true }));
        Assert.Equal(EntitySpeechCapabilities.None, Npcs.SpeechCapabilitiesForProbe(calm with { IsLootOrCorpse = true }));

        // Farm animal, tameable wild animal, Kiln pet, ridden mount, or existing game/mod offer -> bubble only, no Talk.
        Assert.Equal(EntitySpeechCapabilities.CreatureBubble, Npcs.SpeechCapabilitiesForProbe(calm with { IsFarmAnimal = true }));
        Assert.Equal(EntitySpeechCapabilities.CreatureBubble, Npcs.SpeechCapabilitiesForProbe(calm with { IsTameableWild = true }));
        Assert.Equal(EntitySpeechCapabilities.CreatureBubble, Npcs.SpeechCapabilitiesForProbe(calm with { IsPet = true }));
        Assert.Equal(EntitySpeechCapabilities.CreatureBubble, Npcs.SpeechCapabilitiesForProbe(calm with { IsRidden = true }));
        Assert.Equal(EntitySpeechCapabilities.CreatureBubble, Npcs.SpeechCapabilitiesForProbe(calm with { HasOtherOffer = true }));
    }

    [Fact]
    public void Talk_offer_drops_on_hostile_death_and_recovers_after_conflict_reload_or_late_1_0_join()
    {
        var peer10 = new SpeechPeer(1, Remote10Player, Dialog: true, CreatureTalk: true);
        var peer33 = new SpeechPeer(2, Remote33Player, Dialog: true, CreatureTalk: false);

        // Dedicated server (no local player) with ONLY a 33.x peer -> no Talk offer is placed!
        NpcSpeechEngine.LocalPlayerHook = () => EntityId.None;
        Peers.Add(peer33);
        Npcs.Topics(CalmMerchant).Set(new NpcTopic("wares", "Show your wares"));
        NpcSpeechEngine.Tick();
        Assert.False(ActiveOffers.ContainsKey(CalmMerchant.Value));

        // A 1.0 player joins later -> Talk offer appears automatically!
        Peers.Add(peer10);
        NpcSpeechEngine.Tick();
        Assert.True(ActiveOffers.ContainsKey(CalmMerchant.Value));

        // 1.0 player opens the talk menu, then creature turns hostile -> offer removed AND CreatureTalkCloseMsg sent!
        ActiveOffers[CalmMerchant.Value](new OfferAccepted(Remote10Player, CalmMerchant));
        ToPeers.Clear();
        Caps[CalmMerchant.Value] = EntitySpeechCapabilities.CreatureBubble;
        NpcSpeechEngine.Tick();
        Assert.False(ActiveOffers.ContainsKey(CalmMerchant.Value));
        Assert.Contains(ToPeers, x => x.Peer == 1 && x.Msg is CreatureTalkCloseMsg cm && cm.Entity == CalmMerchant.Value);

        // Creature calms down again -> Talk offer returns.
        Caps[CalmMerchant.Value] = EntitySpeechCapabilities.CreatureBubble | EntitySpeechCapabilities.CreatureTalkMenu;
        NpcSpeechEngine.Tick();
        Assert.True(ActiveOffers.ContainsKey(CalmMerchant.Value));

        // Creature dies -> Talk offer removed.
        Caps[CalmMerchant.Value] = EntitySpeechCapabilities.None;
        NpcSpeechEngine.Tick();
        Assert.False(ActiveOffers.ContainsKey(CalmMerchant.Value));

        // Another mod puts an offer on it -> refused while busy, then returns once the other offer leaves after backoff.
        Caps[CalmMerchant.Value] = EntitySpeechCapabilities.CreatureBubble | EntitySpeechCapabilities.CreatureTalkMenu;
        RefusedOffers.Add(CalmMerchant.Value);
        NpcSpeechEngine.Tick();
        Assert.False(ActiveOffers.ContainsKey(CalmMerchant.Value));
        RefusedOffers.Remove(CalmMerchant.Value);
        _now += 3_000;
        NpcSpeechEngine.Tick();
        Assert.True(ActiveOffers.ContainsKey(CalmMerchant.Value));

        // External offer loss (e.g. chunk unload/reload drops offer components) -> OfferStatusHook reports None -> re-added.
        NpcSpeechEngine.OfferStatusHook = e => ActiveOffers.ContainsKey(e.Value) ? OfferStatus.Active : OfferStatus.None;
        try
        {
            ActiveOffers.Remove(CalmMerchant.Value);
            NpcSpeechEngine.Tick();
            Assert.True(ActiveOffers.ContainsKey(CalmMerchant.Value));
        }
        finally
        {
            NpcSpeechEngine.OfferStatusHook = null;
        }
    }

    [Fact]
    public void Host_validates_creature_picks_session_peer_range_and_close_while_keeping_33_x_quiet()
    {
        var peer10 = new SpeechPeer(1, Remote10Player, Dialog: true, CreatureTalk: true);
        var peer33 = new SpeechPeer(2, Remote33Player, Dialog: true, CreatureTalk: false);
        Peers.AddRange([peer10, peer33]);

        var picks = new List<(EntityId Player, string TopicId)>();
        Npcs.MenuLine(CalmMerchant).Replace("Welcome!");
        Npcs.Farewells(CalmMerchant).Replace("Farewell!");
        Npcs.Topics(CalmMerchant).Set(
            new NpcTopic("ask", "Ask") { OnPick = ctx => picks.Add((ctx.Player, ctx.Topic.Id)) },
            new NpcTopic("bye", "Bye") { Reply = new UiText("See you!"), Close = true, OnPick = ctx => picks.Add((ctx.Player, ctx.Topic.Id)) });
        NpcSpeechEngine.Tick();

        // 33.x peer received ZERO creature LinesMsg / TopicsMsg / MenuSayMsg / SayMsg on broadcast or snapshot!
        ToPeers.Clear();
        NpcSpeechEngine.JoinSnapshot(peer33);
        Assert.DoesNotContain(ToPeers, x => x.Peer == 2 && x.Msg is LinesMsg lm && lm.Npc == CalmMerchant.Value);
        Assert.DoesNotContain(ToPeers, x => x.Peer == 2 && x.Msg is TopicsMsg tm && tm.Npc == CalmMerchant.Value);
        Assert.DoesNotContain(ToPeers, x => x.Peer == 2 && x.Msg is SayMsg sm && sm.Npc == CalmMerchant.Value);
        var menuSayRes = Npcs.MenuSay(CalmMerchant, Remote33Player, "Should not reach 33.x");
        Assert.False(menuSayRes.Ok);
        Assert.DoesNotContain(ToPeers, x => x.Peer == 2 && x.Msg is MenuSayMsg);

        // Obtain the topic wire IDs by opening for 1.0 peer once, then close first to test forged picks.
        var askWire = NpcSpeechEngine.TopicId("kiln", "ask");
        var byeWire = NpcSpeechEngine.TopicId("kiln", "bye");

        // Forged PickedMsg without an open session (1.0 or 33.x) -> ignored!
        NpcSpeechEngine.Received(new PickedMsg(CalmMerchant.Value, askWire), peer10);
        NpcSpeechEngine.Received(new PickedMsg(CalmMerchant.Value, askWire), peer33);
        NpcSpeechEngine.Tick();
        Assert.Empty(picks);

        // Open legitimate session for 1.0 peer -> in-range pick succeeds.
        ActiveOffers[CalmMerchant.Value](new OfferAccepted(Remote10Player, CalmMerchant));
        NpcSpeechEngine.Received(new PickedMsg(CalmMerchant.Value, askWire), peer10);
        NpcSpeechEngine.Tick();
        Assert.Single(picks);
        Assert.Equal((Remote10Player, "ask"), picks[0]);

        // Player walks out of range -> pick is rejected and CreatureTalkCloseMsg is sent.
        ToPeers.Clear();
        _inRange = false;
        NpcSpeechEngine.Received(new PickedMsg(CalmMerchant.Value, askWire), peer10);
        NpcSpeechEngine.Tick();
        Assert.Single(picks);
        Assert.Contains(ToPeers, x => x.Peer == 1 && x.Msg is CreatureTalkCloseMsg cm && cm.Entity == CalmMerchant.Value);

        // Re-open in range, pick Close topic -> runs once, then a second pick on the closed session is rejected.
        _inRange = true;
        ActiveOffers[CalmMerchant.Value](new OfferAccepted(Remote10Player, CalmMerchant));
        NpcSpeechEngine.Received(new PickedMsg(CalmMerchant.Value, byeWire), peer10);
        NpcSpeechEngine.Tick();
        Assert.Equal(2, picks.Count);
        NpcSpeechEngine.Received(new PickedMsg(CalmMerchant.Value, askWire), peer10);
        NpcSpeechEngine.Tick();
        Assert.Equal(2, picks.Count);

        // Long multi-byte speaker name (> 128 UTF-8 bytes) clamps cleanly on a UTF-8 boundary and round-trips.
        ToPeers.Clear();
        NpcSpeechEngine.SpeakerNameHook = _ => new string('ヴ', 80);  // 240 UTF-8 bytes
        ActiveOffers[CalmMerchant.Value](new OfferAccepted(Remote10Player, CalmMerchant));
        var openMsg = (CreatureTalkOpenMsg)Assert.Single(ToPeers, x => x.Peer == 1 && x.Msg is CreatureTalkOpenMsg).Msg;
        Assert.True(System.Text.Encoding.UTF8.GetByteCount(openMsg.SpeakerName) <= 128);
        var w = new NetWriter();
        NpcSpeechEngine.EncodeCreatureTalkOpen(openMsg, w);
        var r = new NetReader(w.ToArray());
        var decoded = NpcSpeechEngine.DecodeCreatureTalkOpen(ref r);
        Assert.Equal(openMsg.SpeakerName, decoded.SpeakerName);
    }

    [Fact]
    public void LeaveLabel_covers_all_11_kiln_languages_including_polish()
    {
        var langs = new[] { "de-de", "en-us", "es-es", "fr-fr", "it-it", "ja-jp", "ko-kr", "pl-pl", "pt-br", "ru-ru", "zh-cn" };
        foreach (var lang in langs)
        {
            var text = CreatureTalkWindow.LeaveLabelFor(lang);
            Assert.False(string.IsNullOrWhiteSpace(text));
            if (lang != "en-us") Assert.NotEqual("Leave", text);
        }
    }
}
