// SPDX-License-Identifier: MIT
// Parts in mods' places on the player character and hidden regions of the body (0.2.0-dev.33.34, experimental KILNX037):
// BodyPlaces and BodyRegions on the server (saved in the look layer, drawn, look events, presets) and on a joined client
// (what the server sent, TryOn). The blocks that make places are tested in Kiln.Blocks.Tests.
using System.Text.Json;
using Kiln;
using Xunit;

namespace VisualsTests;

#pragma warning disable KILNX037 // experimental body place APIs under test

[Collection("VisualsRuntime")]
public sealed class BodyPlacesTests : IDisposable
{
    private sealed class FakeLookHost : IAppearanceHost
    {
        public readonly List<EntityId> PlayerList = [];
        public readonly Dictionary<uint, byte[]> Setups = new();
        public readonly Dictionary<uint, CharacterKey> Keys = new();
        public readonly Dictionary<CharacterKey, LookOverlayValue> Store = new();
        public readonly List<(uint Entity, PlacedDraw? Draw)> Places = [];
        public readonly List<string> Logs = [];
        public bool Joined;

        public IReadOnlyList<EntityId> Players => PlayerList;
        public bool Exists(EntityId entity) => Setups.ContainsKey(entity.Value);
        public byte[]? ReadSetup(EntityId entity) => Setups.TryGetValue(entity.Value, out var b) ? (byte[])b.Clone() : null;

        public Task<bool>? WriteSetup(EntityId entity, byte[] setup)
        {
            if (!Setups.ContainsKey(entity.Value) || setup.Length != CharacterLook.ComponentSize) return null;
            Setups[entity.Value] = (byte[])setup.Clone();
            return Task.FromResult(true);
        }

        public CharacterKey KeyOf(EntityId entity) => Keys.GetValueOrDefault(entity.Value);
        public LookOverlayValue? LoadOverlay(CharacterKey character) => Store.TryGetValue(character, out var v) ? v.Copy() : null;

        public void SaveOverlay(CharacterKey character, LookOverlayValue? value)
        {
            if (value is null || value.IsEmpty) Store.Remove(character);
            else Store[character] = value.Copy();
        }

        public void Draw(EntityId entity, VisualSlot slot, VisualOverride? entry) { }
        public void DrawShape(EntityId entity, BodyShape? shape) { }
        public void ClearShapes() { }
        public void ApplyPhysics(EntityId entity, BodyShape? shape) { }
        public void ClearPhysics() { }
        public void DrawPlaces(EntityId entity, PlacedDraw? draw) => Places.Add((entity.Value, draw));
        public bool JoinedClient => Joined;
        public bool IsClient => Joined;
        public void Log(LogLevel level, string text) => Logs.Add($"{level}: {text}");
    }

    private readonly VisualsRuntimeTests.MockVisualsHost _visuals = new();
    private readonly FakeLookHost _host = new();
    private readonly List<CharacterLookChangingEvent> _changing = [];
    private readonly List<BodyPartsShownEvent> _shown = [];
    private readonly List<IDisposable> _subs = [];
    private readonly Action<IReadOnlyList<PlacedPartDef>> _oldPublish = BodyPlaceCatalog.Publish;
    private readonly Action<uint, PlacedDraw?>? _oldWrite = BodyPlacesClient.Write;
    private readonly List<(uint Entity, PlacedDraw? Draw)> _written = [];
    private Action<CharacterLookChangingEvent>? _handler;

    private static readonly EntityId P = new(10);
    private static readonly CharacterKey Key = new(7, Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee"));
    private static readonly Color Copper = new(0xb8, 0x73, 0x33);
    private static readonly Guid EarShape = Guid.Parse("11111111-2222-3333-4444-555555555555");
    private const uint Pack = 0x51a0d001, Cape = 0x51a0d002, Ears = 0x51a0d003;

    public BodyPlacesTests()
    {
        CharacterCatalog.ResetForTests();
        ModLooks.ResetForTests();
        BodyPlaceCatalog.ResetForTests();
        BodyPlaceCatalog.Publish = _ => { };
        BodyPlacesClient.Reset();
        VisualsRuntime.Reset(_visuals);
        VisualsRuntime.TickThreadCheckOverride = () => true;
        VisualsRuntime.CallerOwnerOverride = () => 100;
        AppearanceRuntime.Reset(_host);
        _subs.Add(Events.On<CharacterLookChangingEvent>(e =>
        {
            _changing.Add(e);
            _handler?.Invoke(e);
        }));
        _subs.Add(Events.On<BodyPartsShownEvent>(_shown.Add));

        Place("back");
        Place("head-top");
        Part("pack", Pack, "back");
        Part("cape", Cape, "back");
        Part("ears", Ears, "head-top", "m:human-ears");
        BodyPlaceCatalog.Register(new ModRegion("m", "human-ears", "m:human-ears", "Ears", BodyPartSlot.Head, EarShape));
    }

    public void Dispose()
    {
        foreach (var s in _subs) s.Dispose();
        AppearanceRuntime.Reset();
        VisualsRuntime.Reset();
        BodyPlacesClient.Reset();
        BodyPlacesClient.Write = _oldWrite;
        BodyPlaceCatalog.ResetForTests();
        BodyPlaceCatalog.Publish = _oldPublish;
        ModLooks.ResetForTests();
        CharacterCatalog.ResetForTests();
    }

    private static void Place(string name) =>
        Assert.True(BodyPlaceCatalog.TryRegister(new ModPlace("m", name, $"m:{name}", name, null, LookUnlock.Always), out _));

    private static void Part(string name, uint item, string place, params string[] regions) =>
        BodyPlaceCatalog.Register(new ModPlacedPart("m", name, item, $"m:{place}", name,
            new PlacedPartDef(item, BodyPlaceCatalog.NumberOf($"m:{place}"), 0, 0, 0, 0, 0, 0, [new(0, Guid.Empty, 0)], []), regions));

    private static uint Number(string place) => BodyPlaceCatalog.NumberOf($"m:{place}");

    private static CharacterPresetInfo Preset(int i = 0) => CharacterCatalog.Presets
        .Where(p => p.Offered && CharacterCatalog.IsGameStyle(p.Hair) && CharacterCatalog.IsGameStyle(p.Beard)).ElementAt(i);

    private void Spawn(EntityId e, CharacterLook look)
    {
        var b = new byte[CharacterLook.ComponentSize];
        look.EncodeComponent(b);
        _host.Setups[e.Value] = b;
        _host.PlayerList.Add(e);
        _host.Keys[e.Value] = Key;
    }

    private void Join()
    {
        Spawn(P, Preset().Look);
        AppearanceRuntime.Pump(1);
        _changing.Clear();
        _host.Places.Clear();
    }

    private PlacedDraw? LastDraw => _host.Places[^1].Draw;

    [Fact]
    public void Set_Of_and_Clear_save_the_place_and_draw_it()
    {
        Join();
        Assert.True(BodyPlaces.Set(P, "m:back", new LookItemRef(Pack), new PartColors { Main = Copper }));

        var (place, worn) = Assert.Single(BodyPlaces.Of(P));
        Assert.Equal(("m:back", Pack, Copper), (place.Key, worn.Part.Value, worn.Colors!.Main!.Value));
        var saved = _host.Store[Key].Places!["m:back"];
        Assert.Equal((Pack, 0xb87333u), (saved.Part, saved.Colors![0]!.Value));
        Assert.Equal(new PlacedRow(Number("back"), Pack, 1, 0xb87333, 0, 0), Assert.Single(LastDraw!.Parts));
        Assert.Single(_changing);

        // one part per place: the last one wins; a short name of a part is taken
        Assert.True(BodyPlaces.Set(P, "back", "cape"));
        Assert.Equal(Cape, Assert.Single(BodyPlaces.Of(P)).Value.Part.Value);

        Assert.True(BodyPlaces.Set(P, "m:head-top", new LookItemRef(Ears)));
        Assert.True(BodyPlaces.Clear(P, "m:back"));
        Assert.Equal("m:head-top", Assert.Single(BodyPlaces.Of(P)).Key.Key);
        Assert.True(BodyPlaces.ClearAll(P));
        Assert.Empty(BodyPlaces.Of(P));
        Assert.Null(LastDraw);
        Assert.False(_host.Store.ContainsKey(Key));
    }

    [Fact]
    public void An_unknown_place_or_part_is_an_argument_error()
    {
        Join();
        Assert.Throws<ArgumentException>(() => BodyPlaces.Set(P, "m:nowhere", new LookItemRef(Pack)));
        Assert.Throws<ArgumentException>(() => BodyPlaces.Set(P, "m:back", new LookItemRef(0x999)));
        Assert.Throws<ArgumentException>(() => BodyPlaces.Set(P, "m:back", "no-such-part"));
        Assert.Empty(_changing);
    }

    [Fact]
    public void A_handler_sees_the_places_edits_them_or_cancels()
    {
        Join();
        _handler = e => e.Look = e.Look.WithPlace("m:head-top", new PlacedPart(new LookItemRef(Ears)));
        Assert.True(BodyPlaces.Set(P, "m:back", new LookItemRef(Pack)));
        Assert.Equal(Pack, Assert.Single(_changing).Look.Place("m:back")!.Part.Value);
        Assert.Equal([Pack, Ears], BodyPlaces.Of(P).Values.Select(v => v.Part.Value).Order());

        _handler = e => e.Cancel();
        Assert.False(BodyPlaces.Set(P, "m:back", new LookItemRef(Cape)));
        Assert.Equal(Pack, BodyPlaces.Of(P)["m:back"].Part.Value);
        _handler = null;
    }

    [Fact]
    public void A_preset_clears_the_places()
    {
        Join();
        BodyPlaces.Set(P, "m:back", new LookItemRef(Pack));
        Assert.True(Appearance.Set(P, Appearance.Of(P)!.WithPreset(Preset(1).Id)));
        Assert.Empty(BodyPlaces.Of(P));
        Assert.Null(LastDraw);
    }

    [Fact]
    public void An_entry_of_a_mod_that_is_not_loaded_is_not_drawn_and_survives_a_save()
    {
        _host.Store[Key] = new LookOverlayValue { Places = new(StringComparer.Ordinal) { ["gone:tail"] = new LookPlaceValue { Part = 0x77 } } };
        Spawn(P, Preset().Look);
        AppearanceRuntime.Pump(1);
        Assert.Null(_host.Places.LastOrDefault().Draw);

        Assert.True(BodyPlaces.Set(P, "m:back", new LookItemRef(Pack)));
        Assert.True(Appearance.Set(P, Appearance.Of(P)! with { Skin = CharacterCatalog.SkinColors[^1].Id }));
        Assert.Equal(["gone:tail", "m:back"], _host.Store[Key].Places!.Keys.Order());
        Assert.Equal(Pack, Assert.Single(LastDraw!.Parts).Item);
    }

    [Fact]
    public void A_look_layer_without_places_is_byte_for_byte_what_it_was()
    {
        // what 0.2.0-dev.33.33 writes, field for field
        const string before = """{"Body":null,"Preset":0,"Voice":0,"Hair":5,"Beard":0,"HairColor":0,"BeardColor":0,"Skin":0,"EyeBrows":0,"Eyes":0}""";
        Assert.Equal(before, JsonSerializer.Serialize(new LookOverlayValue { Hair = 5 }));
        Assert.Equal(before, JsonSerializer.Serialize(new LookOverlayValue { Hair = 5 }.Copy()));
        var full = new LookOverlayValue
        {
            Hair = 5,
            Places = new(StringComparer.Ordinal) { ["m:back"] = new LookPlaceValue { Part = Pack, Colors = [0xff0000u, null, null] } },
            Regions = ["m:human-ears"],
        };
        var back = JsonSerializer.Deserialize<LookOverlayValue>(JsonSerializer.Serialize(full))!;
        Assert.True(back.SameAs(full));
        Assert.Contains("\"Places\":{\"m:back\":{\"part\":", JsonSerializer.Serialize(full));
        Assert.False(back.SameAs(new LookOverlayValue { Hair = 5 }));
    }

    [Fact]
    public void Code_hides_and_shows_a_region_and_a_worn_part_hides_its_own()
    {
        Join();
        Assert.True(BodyRegions.Hide(P, "m:human-ears"));
        Assert.Equal(["m:human-ears"], _host.Store[Key].Regions);
        Assert.Equal([EarShape], LastDraw!.Regions);
        var hidden = Assert.Single(BodyRegions.HiddenOn(P));
        Assert.Equal(("m:human-ears", "code"), (hidden.Region.Key, hidden.By));
        Assert.Empty(_changing);   // not a field of the look

        // a change of the look keeps what code hides
        Assert.True(BodyPlaces.Set(P, "m:head-top", new LookItemRef(Ears)));
        Assert.Equal(["m:human-ears"], _host.Store[Key].Regions);
        Assert.Equal(["code", "m:ears"], BodyRegions.HiddenOn(P).Select(h => h.By).Order());

        Assert.True(BodyRegions.Show(P, "m:human-ears"));
        Assert.Null(_host.Store[Key].Regions);
        // the placed part's own regions are in its definition, not in the list
        Assert.Empty(LastDraw!.Regions);
        Assert.Equal("m:ears", Assert.Single(BodyRegions.HiddenOn(P)).By);
        Assert.Throws<ArgumentException>(() => BodyRegions.Hide(P, "m:nothing"));
    }

    [Fact]
    public void A_slot_part_that_hides_a_region_puts_its_shape_in_the_list()
    {
        const uint head = 0x51a0e001;
        BodyPlaceCatalog.RegisterSlotRegions("m", "bare-head", head, ["m:human-ears"]);
        Join();
        Assert.True(BodyParts.Wear(P, BodyPartSlot.Head, new LookItemRef(head)));
        Assert.Equal([EarShape], LastDraw!.Regions);
    }

    [Fact]
    public void A_joined_client_reads_what_the_server_sent_and_tries_parts_on_over_it()
    {
        _host.Joined = true;
        BodyPlacesClient.Write = (e, d) => _written.Add((e, d));
        var sent = new PlacedDraw([new PlacedRow(Number("back"), Pack, 0, 0, 0, 0)], []);
        Assert.Same(sent, BodyPlacesClient.Received(P.Value, sent));
        Assert.Equal(Pack, BodyPlaces.Of(P)["m:back"].Part.Value);
        Assert.False(Assert.Single(_shown).TryOn);

        Assert.True(BodyPlaces.TryOn(P, "m:head-top", new LookItemRef(Ears)));
        Assert.Equal([Pack, Ears], _written[^1].Draw!.Parts.Select(r => r.Item).Order());
        Assert.Equal((true, "m:human-ears"), (_shown[^1].TryOn, Assert.Single(_shown[^1].HiddenRegions).Key));
        // TryOn is not what the character wears
        Assert.Equal(["m:back"], BodyPlaces.Of(P).Keys.Select(k => k.Key));

        Assert.True(BodyPlaces.TryOn(P, "m:back", null));
        Assert.Equal(Ears, Assert.Single(_written[^1].Draw!.Parts).Item);
        BodyPlaces.EndTryOn(P);
        Assert.Equal(Pack, Assert.Single(_written[^1].Draw!.Parts).Item);
        Assert.False(_shown[^1].TryOn);
    }

    [Fact]
    public void TryOn_is_a_clients_and_false_without_a_drawing_side()
    {
        Join();
        Assert.False(BodyPlaces.TryOn(P, "m:back", new LookItemRef(Pack)));
        _host.Joined = true;
        BodyPlacesClient.Write = null;
        Assert.False(BodyPlaces.TryOn(P, "m:back", new LookItemRef(Pack)));
        Assert.Equal(PlacedPartState.Unavailable, BodyPlaces.StateOf(P, "m:back"));
    }

    [Fact]
    public void The_catalogue_lists_places_with_their_parts_and_forgets_a_mods()
    {
        Assert.Equal(["m:back", "m:head-top"], BodyPlaces.All.Select(p => p.Place.Key));
        Assert.Equal(["m:cape", "m:pack"], BodyPlaces.PartsFor("m:back").Select(p => p.BlockKey).Order());
        Assert.Equal("m:pack", BodyPlaces.FindPart("pack")!.BlockKey);
        Assert.Equal("m:back", BodyPlaces.FindPart("m:pack")!.Place.Key);
        BodyPlaceCatalog.Forget("m");
        Assert.Empty(BodyPlaces.All);
        Assert.Null(BodyPlaces.Find("back"));
        Assert.Empty(BodyRegions.All);
    }
}
