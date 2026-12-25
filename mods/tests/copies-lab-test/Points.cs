// SPDX-License-Identifier: MIT
// A creature and a villager on a copied animation graph beside the same on the game's: the body points a mod is told, and a
// look put on one. Only API the release before 33.33 has too, so this can be run on it and seen to fail.
using Kiln;

namespace CopiesLabTest;

public sealed partial class CopiesLabMod
{
    private CreatureVisualHandle? _chest, _hand;

    private void Looks()
    {
        try
        {
            _chest = Blocks.Define("lab-chest", new CreatureVisualBlock { Model = "item:Material_T1_Twigs", Point = "Chest" });
            _hand = Blocks.Define("lab-hand", new CreatureVisualBlock { Model = "item:Material_T1_Twigs", Point = "HandR" });
        }
        catch (Exception e) { Log.Info($"copies-lab: BOOT looks: {e.GetType().Name}: {e.Message.ReplaceLineEndings(" ")}"); }
    }

    private async Task SamePoints(string what, EntityId stock, EntityId copy, CreatureVisualHandle? look)
    {
        var a = EntityRef.Of(stock);
        var b = EntityRef.Of(copy);
        await Until(() => CreatureVisuals.Points(a).Count > 0, 300);
        await Steps(30);
        var sa = CreatureVisuals.Points(a);
        var sb = CreatureVisuals.Points(b);
        Check(sb.Count > 1 && sa.SequenceEqual(sb), $"{what}: body points on the game's graph [{string.Join(' ', sa)}], on the copy [{string.Join(' ', sb)}]");
        if (look is null) { Check(false, $"{what}: the look was not defined"); return; }
        var on = look.Attach(b);
        if (on is null) { Check(false, $"{what}: a look could not be put on the copy's body"); return; }
        await Until(() => on.Status == AttachmentStatus.Active, 150);
        Check(on.Status == AttachmentStatus.Active, $"{what}: a look on the copy's body is {on.Status}");
        on.Remove();
    }

    private async Task PointsPoint()
    {
        var home = Pos(_bot);
        var plain = await Put(Vukah, home with { X = home.X + 30 });
        var copy = await Put(Plant("nopoints") ? "Prop_Deco_Steppeprops_Barrel_01" : "CL_Vukah_Thrower", home with { X = home.X + 30, Z = home.Z + 8 });
        await Steps(90);
        var (g1, g2) = (Graph(plain), Graph(copy));
        Check(g1 != "none" && g2 != "none" && g1 != g2, $"the two Vukahs are on different graphs: {g1} and {g2}");
        await SamePoints("Vukah", plain, copy, _chest);
        var stock = await Put(Townfolk, home with { X = home.X + 14 });
        var villager = await Put("CL_Townfolk_Copy", home with { X = home.X + 14, Z = home.Z + 8 });
        await Steps(120);
        var (g3, g4) = (Graph(stock), Graph(villager));
        Check(g3 != "none" && g4 != "none" && g3 != g4, $"the two townfolk are on different graphs: {g3} and {g4}");
        await SamePoints("villager", stock, villager, _hand);
    }

    // the component is the entity's own or its template's
    private static string Graph(EntityId e) =>
        (World.ReadBytes(e, "AnimationGraphResourceComponent2") is { Length: >= 16 } own ? own : TemplateBytes(e, "AnimationGraphResourceComponent2")) is { Length: >= 16 } b
            ? new Guid(b.AsSpan(0, 16)).ToString() : "none";
}
