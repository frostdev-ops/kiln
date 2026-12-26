// SPDX-License-Identifier: MIT
// BuildOptions.Scale (since 0.2.0-dev.32.17): a prop placed at an absolute uniform scale, or (null, the default) at its
// template's own scale untouched, and the journal putting a prop back at the scale Kiln gave it on undo and redo. The fake
// kiln.build table stands in for the engine (FakeBuildTable.TemplateScales: templates with a ScaleComponent of their
// own); what the game does with the scale (the collider, a joined client, a restart) is lab and client evidence
// (out/kp-scale/LAB.md).
using System.Numerics;
using Kiln;
using Kiln.TestKit;
using Xunit;

namespace TerrainTests;

[Collection(nameof(BuildGuardTests))]
public sealed class BuildPropScaleTests
{
    private static readonly WorldPosition At = new(32, 52, 32);

    private static KilnHarness Start(bool scale = true)
    {
        FakeBuildTable.Use();
        var kiln = new KilnHarness(); kiln.Step(2); FakeBuildTable.Reset();
        if (scale) kiln.Capabilities.Override("build.prop_scale", true);
        else kiln.Capabilities.Override("build.prop_scale", false, "switched off by the test");
        return kiln;
    }

    // actors 93171-93179: Build's history lives for the process, so no other test of this suite may use them
    private static BuildOptions Options(uint actor, float? scale = null) => new() { Actor = new EntityId(actor), Scale = scale };

    // a template with a scale of its own (its ScaleComponent's uniformScale)
    private static Guid TemplateAt(float own)
    {
        var t = Guid.NewGuid();
        FakeBuildTable.TemplateScales[t] = own;
        return t;
    }

    [Fact]
    public void The_default_leaves_the_templates_own_scale_and_a_value_is_absolute()
    {
        using var kiln = Start();
        Assert.Null(BuildOptions.Default.Scale);
        var template = TemplateAt(1.4f);
        var plain = kiln.Run(() => Build.PlaceProp(template, At, options: Options(93171)));
        Assert.Equal(120u, FakeBuildTable.LastPlaceSize);
        Assert.Equal(0f, FakeBuildTable.LastPlaceScale);  // untouched
        Assert.Equal(new Vector3(1.4f), kiln.Run(() => Build.Prop(plain))!.Scale);
        var big = kiln.Run(() => Build.PlaceProp(template, At, options: Options(93171, 2f)));
        Assert.Equal(2f, FakeBuildTable.LastPlaceScale);
        Assert.Equal(new Vector3(2f), kiln.Run(() => Build.Prop(big))!.Scale);
        var one = kiln.Run(() => Build.PlaceProp(template, At, options: Options(93171, 1f)));  // absolute, not "template size"
        Assert.Equal(1f, FakeBuildTable.LastPlaceScale);
        Assert.Equal(Vector3.One, kiln.Run(() => Build.Prop(one))!.Scale);
        var huge = kiln.Run(() => Build.PlaceProp(template, At, options: Options(93171, 1e6f)));  // no upper limit
        Assert.Equal(new Vector3(1e6f), kiln.Run(() => Build.Prop(huge))!.Scale);
        Assert.True(kiln.Run(() => Build.PropScaleAvailable));
    }

    [Theory]
    [InlineData(0f)]
    [InlineData(-1f)]
    [InlineData(float.NaN)]
    [InlineData(float.PositiveInfinity)]
    public void A_scale_that_is_not_finite_and_above_zero_throws_and_places_nothing(float scale)
    {
        using var kiln = Start();
        var before = FakeBuildTable.LastPlaced;
        var e = kiln.Run(() => Assert.Throws<ArgumentOutOfRangeException>(() => Build.PlaceProp(Guid.NewGuid(), At, options: Options(93172, scale))));
        Assert.Contains("BuildOptions.Scale", e.Message);
        Assert.Equal(before, FakeBuildTable.LastPlaced);
        Assert.Empty(Build.History("player:93172"));
    }

    [Fact]
    public void A_scale_needs_build_prop_scale_and_the_templates_own_does_not()
    {
        using var kiln = Start(scale: false);
        Assert.False(kiln.Run(() => Build.PropScaleAvailable));
        foreach (var value in (float[])[2f, 1f])
        {
            var e = kiln.Run(() => Assert.Throws<KilnUnavailableException>(() => Build.PlaceProp(Guid.NewGuid(), At, options: Options(93173, value))));
            Assert.Equal("build.prop_scale", e.Capability);
        }
        Assert.Empty(Build.History("player:93173"));
        var own = kiln.Run(() => Build.PlaceProp(TemplateAt(1.4f), At, options: Options(93173)));
        Assert.False(own.IsNone);
        Assert.Equal(new Vector3(1.4f), FakeBuildTable.ScaleOf(own));
    }

    [Fact]
    public async Task Undo_and_redo_of_a_scaled_placement_keep_its_scale()
    {
        using var kiln = Start();
        const string owner = "player:93174";
        var prop = kiln.Run(() => Build.PlaceProp(Guid.NewGuid(), At, options: Options(93174, 2f)));
        var undo = await kiln.Run(() => Build.Undo(owner));
        Assert.Equal(1, undo!.PropsRemoved);
        Assert.True(undo.Complete, undo.Reason);
        Assert.Null(kiln.Run(() => Build.Prop(prop)));
        var redo = await kiln.Run(() => Build.Redo(owner));
        Assert.Equal(1, redo!.PropsRestored);
        Assert.True(redo.Complete, redo.Reason);
        Assert.Equal(new Vector3(2f), FakeBuildTable.ScaleOf(FakeBuildTable.LastPlaced));
        var again = await kiln.Run(() => Build.Undo(owner));
        Assert.Equal(1, again!.PropsRemoved);
        Assert.True(again.Complete, again.Reason);
    }

    [Fact]
    public async Task Undo_and_redo_after_a_scaled_removal_restore_the_scale()
    {
        using var kiln = Start();
        const string owner = "player:93175";
        var template = TemplateAt(1.4f);
        var prop = kiln.Run(() => Build.PlaceProp(template, At, options: new BuildOptions { Journal = false, Scale = 3f }));
        Assert.True(kiln.Run(() => Build.RemoveProp(prop, Options(93175))));
        var undo = await kiln.Run(() => Build.Undo(owner));
        Assert.Equal(1, undo!.PropsRestored);
        Assert.True(undo.Complete, undo.Reason);
        var back = FakeBuildTable.LastPlaced;
        Assert.Equal(new Vector3(3f), FakeBuildTable.ScaleOf(back));
        var redo = await kiln.Run(() => Build.Redo(owner));   // removes it again
        Assert.Equal(1, redo!.PropsRemoved);
        Assert.True(redo.Complete, redo.Reason);
        Assert.Null(kiln.Run(() => Build.Prop(back)));
        var undo2 = await kiln.Run(() => Build.Undo(owner));  // and puts it back again, still at 3
        Assert.True(undo2!.Complete, undo2.Reason);
        Assert.Equal(new Vector3(3f), FakeBuildTable.ScaleOf(FakeBuildTable.LastPlaced));
    }

    [Fact]
    public async Task A_prop_at_its_templates_own_scale_is_put_back_untouched_without_the_row_or_a_kept_record()
    {
        using var kiln = Start(scale: false);
        var kept = new List<EntityId>();
        var before = Build.KeepScale;
        Build.KeepScale = (e, _, _) => { kept.Add(e); return true; };
        try
        {
            const string owner = "player:93179";
            var prop = kiln.Run(() => Build.PlaceProp(TemplateAt(1.4f), At, options: new BuildOptions { Journal = false }));
            Assert.True(kiln.Run(() => Build.RemoveProp(prop, Options(93179))));
            var undo = await kiln.Run(() => Build.Undo(owner));
            Assert.Equal(1, undo!.PropsRestored);
            Assert.True(undo.Complete, undo.Reason);
            Assert.Equal("", undo.Reason);  // never null
            Assert.Equal(0f, FakeBuildTable.LastPlaceScale);  // the put-back left the scale to the template
            Assert.Equal(new Vector3(1.4f), FakeBuildTable.ScaleOf(FakeBuildTable.LastPlaced));
            var redo = await kiln.Run(() => Build.Redo(owner));
            Assert.True(redo!.Complete, redo.Reason);
            Assert.Empty(kept);
        }
        finally { Build.KeepScale = before; }
    }

    [Fact]
    public async Task A_scale_undo_cannot_restore_is_put_back_at_the_templates_own_and_named()
    {
        using var kiln = Start();
        // a non-uniform scale (World.SetTransformScale can set one): a placement takes one factor
        var prop = kiln.Run(() => Build.PlaceProp(Guid.NewGuid(), At, options: new BuildOptions { Journal = false }));
        FakeBuildTable.ScaleProp(prop, 1f, 2f, 1f);
        Assert.True(kiln.Run(() => Build.RemoveProp(prop, Options(93176))));
        var undo = await kiln.Run(() => Build.Undo("player:93176"));
        Assert.Equal(1, undo!.PropsRestored);
        Assert.False(undo.Complete);
        Assert.Contains("not uniform", undo.Reason);
        Assert.Equal(0f, FakeBuildTable.LastPlaceScale);
        Assert.Equal(Vector3.One, FakeBuildTable.ScaleOf(FakeBuildTable.LastPlaced));

        // a scale Kiln gave while build.prop_scale is off
        var template = TemplateAt(1.4f);
        var other = kiln.Run(() => Build.PlaceProp(template, At, options: new BuildOptions { Journal = false, Scale = 2f }));
        Assert.True(kiln.Run(() => Build.RemoveProp(other, Options(93177))));
        kiln.Capabilities.Override("build.prop_scale", false, "switched off by the test");
        var off = await kiln.Run(() => Build.Undo("player:93177"));
        Assert.Equal(1, off!.PropsRestored);
        Assert.False(off.Complete);
        Assert.Contains("build.prop_scale", off.Reason);
        Assert.Equal(new Vector3(1.4f), FakeBuildTable.ScaleOf(FakeBuildTable.LastPlaced));
    }

    private sealed class ScaleStore : ServiceEntityData.IStore
    {
        private readonly Dictionary<(EntityId, string, string), string> data = new();
        public bool Set(EntityId entity, string scope, string key, string? json)
        {
            if (json is null) data.Remove((entity, scope, key));
            else data[(entity, scope, key)] = json;
            return true;
        }
        public string? Get(EntityId entity, string scope, string key) => data.GetValueOrDefault((entity, scope, key));
        public IReadOnlyList<EntityId> Entities(string scope) => [.. data.Keys.Where(k => k.Item2 == scope).Select(k => k.Item1).Distinct()];
        public IReadOnlyDictionary<string, string> Values(EntityId entity, string scope) =>
            data.Where(p => p.Key.Item1 == entity && p.Key.Item2 == scope).ToDictionary(p => p.Key.Item3, p => p.Value);
        public bool Holds(EntityId entity, string scope, string key) => data.ContainsKey((entity, scope, key));
    }

    [Fact]
    public void An_absolute_scale_of_one_is_kept_when_the_template_has_a_different_scale()
    {
        using var kiln = Start();
        var previousStore = ServiceEntityData.Store;
        var store = new ScaleStore();
        var mod = HostAccess.CreateContext(new ModInfo("scale-mod", "Scale mod", "1.0.0", AppContext.BaseDirectory), 93180, AppContext.BaseDirectory);
        ServiceEntityData.Store = store;
        try
        {
            var prop = kiln.Run(() =>
            {
                var previousMod = HostAccess.Current;
                HostAccess.Current = mod;
                try { return Build.PlaceProp(TemplateAt(1.4f), At, options: new BuildOptions { Scale = 1f, Journal = false }); }
                finally { HostAccess.Current = previousMod; }
            });
            Assert.Equal(Vector3.One, FakeBuildTable.ScaleOf(prop));
            var json = store.Get(prop, "kiln:world", "transform-scale");
            Assert.NotNull(json);
            using var saved = System.Text.Json.JsonDocument.Parse(json);
            Assert.Equal("scale-mod", saved.RootElement.GetProperty("mod").GetString());
            Assert.Equal(1f, saved.RootElement.GetProperty("scale").GetProperty("x").GetSingle());
            Assert.Equal(System.Text.Json.JsonValueKind.Null, saved.RootElement.GetProperty("base").ValueKind);
            ServiceEntityData.RaiseWorldChanged();
            Assert.Equal(json, store.Get(prop, "kiln:world", "transform-scale"));
        }
        finally
        {
            ServiceEntityData.RaiseWorldChanged();
            ServiceEntityData.Store = previousStore;
            mod.Retire();
        }
    }

    [Fact]
    public void A_scaled_placement_is_kept_for_the_next_start_only_in_a_mods_name()
    {
        using var kiln = Start();
        var kept = new List<(EntityId Entity, float Scale, string? Mod)>();
        var before = Build.KeepScale;
        Build.KeepScale = (e, s, mod) => { kept.Add((e, s, mod)); return true; };
        try
        {
            kiln.Run(() => Build.PlaceProp(TemplateAt(1.4f), At, options: Options(93178)));
            Assert.Empty(kept);  // the template's own scale: nothing to keep
            var big = kiln.Run(() => Build.PlaceProp(Guid.NewGuid(), At, options: Options(93178, 1.5f)));
            var (entity, scale, mod) = Assert.Single(kept);
            Assert.Equal(big, entity);
            Assert.Equal(1.5f, scale);
            Assert.Null(mod);  // no mod context (Kiln's own tools): this session only, as World.SetTransformScale
            Assert.Equal(ModContext.CurrentMod?.Info.Id, mod);
        }
        finally { Build.KeepScale = before; }
    }
}
