// SPDX-License-Identifier: MIT
// 1.0: hit and kill trigger target filtering (TriggerTargets: All, Creatures, Objects via kiln.HasMovement).
using System.Text.Json;
using Xunit;

namespace Kiln.BlockTests;

[Collection("hit target filter")]
public sealed class HitTargetFilterTests : IDisposable
{
    public void Dispose()
    {
        HitTargetFilter.HasMovementOf = HitTargetFilter.ReadHasMovement;
        HitTargetFilter.NativesOff = static () => false;
    }

    private static ModBlocks NewMod(string id) => new(id, 1) { ManifestClients = "mod" };

    private static string ProgramListing(ModBlocks mod) =>
        string.Join("\n---\n", mod.Programs.Values.Select(p => p.Listing));

    private static EffectBlock RestoreMana(int n) => new() { On = EffectOn.Caster, Restores = Restore.Mana(n) };

    [Fact]
    public void DisplayName_is_plain_English_and_never_empty()
    {
        Assert.Equal("All", TriggerTargets.All.DisplayName());
        Assert.Equal("Creatures", TriggerTargets.Creatures.DisplayName());
        Assert.Equal("Objects", TriggerTargets.Objects.DisplayName());
        Assert.False(string.IsNullOrWhiteSpace(((TriggerTargets)99).DisplayName()));
    }

    [Fact]
    public void Native_is_Kiln_owned_with_EntityId_argument()
    {
        Assert.Equal("kiln.HasMovement", HitTargetFilter.NativeName);
        Assert.Equal(RunNatives.Fnv("kiln.HasMovement"), HitTargetFilter.NativeHash);
        Assert.Contains("kiln.HasMovement", Abilities.Natives.KilnOwned);
        Assert.Single(HitTargetFilter.NativeArgs);
        Assert.Equal("ecs.EntityId", HitTargetFilter.NativeArgs[0].Type);
        Assert.Equal(NativeArgDirection.In, HitTargetFilter.NativeArgs[0].Direction);
    }

    [Fact]
    public void Default_All_emits_no_HasMovement_and_preserves_bytecode()
    {
        var modList = NewMod("tf-same");
        Compiler.Lower(modList, "mana-kill", new PerkBlock { Name = "Mana Kill", OnKill = [RestoreMana(30)] });
        var modBlock = NewMod("tf-same");
        Compiler.Lower(modBlock, "mana-kill", new PerkBlock
        {
            Name = "Mana Kill",
            OnKill = new OnHitBlock { Effects = [RestoreMana(30)], Targets = TriggerTargets.All },
        });
        var listBlob = modList.Programs.Values.Single().Blob;
        var blockBlob = modBlock.Programs.Values.Single().Blob;
        Assert.Equal(listBlob, blockBlob);
        Assert.DoesNotContain("kiln.HasMovement", ProgramListing(modList));
    }

    [Fact]
    public void Creatures_and_Objects_emit_HasMovement_on_perk_weapon_wand_armor_and_talent()
    {
        var perkMod = NewMod("tf-perk");
        Compiler.Lower(perkMod, "mana-kill", new PerkBlock
        {
            Name = "Soul Tap",
            OnKill = new OnHitBlock { Effects = [RestoreMana(30)], Targets = TriggerTargets.Creatures },
        });
        var perkListing = ProgramListing(perkMod);
        Assert.Contains("kiln.HasMovement(target)", perkListing);
        Assert.Contains("forEachHitEventInStream(", perkListing);

        var weaponMod = NewMod("tf-weapon");
        Compiler.Lower(weaponMod, "breaker", new WeaponBlock
        {
            Name = "Crate Breaker",
            Class = WeaponClass.Sword,
            OnHit = new OnHitBlock { Effects = [RestoreMana(5)], Targets = TriggerTargets.Objects },
        });
        Assert.Contains("kiln.HasMovement(target)", ProgramListing(weaponMod));

        var wandMod = NewMod("tf-wand");
        Compiler.Lower(wandMod, "wand", new WandBlock
        {
            Name = "Soul Wand",
            Primary = new WandAttack { Cast = new CastBlock(), Delivery = new ProjectileBlock { OnHit = [new EffectBlock { Damage = Damage.Fire(10) }] } },
            OnKill = new OnHitBlock { Effects = [RestoreMana(10)], Targets = TriggerTargets.Creatures },
        });
        Assert.Contains("kiln.HasMovement(target)", ProgramListing(wandMod));

        var armorMod = NewMod("tf-armor");
        Compiler.Lower(armorMod, "thorns", new ArmorBlock
        {
            Name = "Living Thorns",
            Slot = ArmorSlot.Chest,
            OnHitTaken = new OnHitBlock { Effects = [RestoreMana(5)], Targets = TriggerTargets.Creatures },
        });
        Assert.Contains("kiln.HasMovement(by)", ProgramListing(armorMod));

        var talentMod = NewMod("tf-talent");
        var reaper = new TalentBlock
        {
            Name = "Reaper",
            OnKill = new OnHitBlock { Effects = [RestoreMana(15)], Targets = TriggerTargets.Creatures },
            OnHit = new OnHitBlock { Effects = [RestoreMana(2)], Targets = TriggerTargets.Creatures },
        };
        Compiler.Lower(talentMod, "reaper-tree", new TalentTreeBlock { Name = "Reaper Tree", Nodes = new Dictionary<string, PartRef<TalentBlock>> { ["reaper"] = reaper } });
        var talentListing = ProgramListing(talentMod);
        // When OnHit and OnKill share the same filter, kiln.HasMovement is emitted once.
        Assert.Equal(1, talentListing.Split("kiln.HasMovement(target)").Length - 1);
    }

    [Fact]
    public void ReadHasMovement_returns_false_for_None_and_true_for_player_fast_path()
    {
        Assert.False(HitTargetFilter.ReadHasMovement(EntityId.None));
        Assert.True(HitTargetFilter.ReadHasMovement(new EntityId(1)));
    }

    [Fact]
    public void Distinct_OnHit_and_OnKill_filters_evaluate_independently()
    {
        var mod = NewMod("tf-mixed");
        Compiler.Lower(mod, "mixed", new PerkBlock
        {
            Name = "Mixed",
            OnHit = new OnHitBlock { Effects = [RestoreMana(1)], Targets = TriggerTargets.Creatures },
            OnKill = new OnHitBlock { Effects = [RestoreMana(20)], Targets = TriggerTargets.Objects },
        });
        var listing = ProgramListing(mod);
        Assert.Equal(2, listing.Split("kiln.HasMovement(target)").Length - 1);
    }

    [Fact]
    public void NativesOff_compiles_without_HasMovement_call()
    {
        HitTargetFilter.NativesOff = static () => true;
        var mod = NewMod("tf-off");
        Compiler.Lower(mod, "mana-kill", new PerkBlock
        {
            Name = "Soul Tap",
            OnKill = new OnHitBlock { Effects = [RestoreMana(30)], Targets = TriggerTargets.Creatures },
        });
        Assert.DoesNotContain("kiln.HasMovement", ProgramListing(mod));
    }

    [Fact]
    public void Json_deserializes_targets_on_OnHitBlock_and_PerkBlock()
    {
        var perk = BlockJson.Parse<PerkBlock>("""
            {
              "name": "Soul Tap",
              "onKill": {
                "targets": "creatures",
                "effects": [ { "on": "caster", "restores": { "mana": 30 } } ]
              }
            }
            """);
        Assert.NotNull(perk.OnKill?.Part?.Inline);
        Assert.Equal(TriggerTargets.Creatures, perk.OnKill!.Part!.Inline!.Targets);

        var objHit = BlockJson.Parse<OnHitBlock>("""
            { "targets": "objects", "effects": [ { "on": "caster", "restores": { "mana": 5 } } ] }
            """);
        Assert.Equal(TriggerTargets.Objects, objHit.Targets);

        // Plain list form stays All.
        var plain = BlockJson.Parse<PerkBlock>("""
            { "name": "Plain", "onKill": [ { "on": "caster", "restores": { "mana": 10 } } ] }
            """);
        Assert.Null(plain.OnKill?.Part);
    }

    [Fact]
    public void Invalid_enum_value_is_refused_at_compile_time()
    {
        var mod = NewMod("tf-bad");
        var err = Assert.Throws<BlockError>(() => Compiler.Lower(mod, "bad", new PerkBlock
        {
            Name = "Bad",
            OnKill = new OnHitBlock { Effects = [RestoreMana(10)], Targets = (TriggerTargets)99 },
        }));
        Assert.Equal("onKill.targets", err.Field);

        var statusErr = Assert.Throws<BlockError>(() => Compiler.Lower(mod, "bad-status", new StatusBlock
        {
            Name = "Bad Status",
            Seconds = 5,
            OnHitDealt = new HitsDealtBlock { Effects = [RestoreMana(5)], Targets = (TriggerTargets)99 },
        }));
        Assert.Equal("onHitDealt.targets", statusErr.Field);
    }
}
