// SPDX-License-Identifier: MIT
// kiln#449: /creative give answered "Giving…" and gave nothing when the server refuses the request without asking the game
// (a count over the stack, a level on what is not gear): the refusal came later, to a chat line that may not exist, and was
// in no log. The command now fails with that message: it and CreativeTools.Give ask the same method.
using System.Reflection;
using Xunit;

namespace Kiln.Rules.Tests;

public sealed class CreativeGiveCommandTests : IDisposable
{
    private const BindingFlags PrivateStatic = BindingFlags.Static | BindingFlags.NonPublic;
    private static readonly EntityId P = new(77);
    private static readonly ItemInfo Wood = new(new ItemId(7), "Material_Wood", null, 100, ItemCategory.Materials, ItemRarity.Common,
        false, 2, 55, 0, 0, Guid.Empty);

    // the command's two argument lookups and the server's two give lookups, all without a game
    private static readonly FieldInfo Players_ = typeof(Arg).GetField("OnlinePlayers", PrivateStatic)!;
    private static readonly FieldInfo FindItem = typeof(Arg).GetField("FindItem", PrivateStatic)!;
    private readonly object? _players = Players_.GetValue(null), _findItem = FindItem.GetValue(null);
    private readonly Func<bool> _ready = CreativeTools.GiveReady;
    private readonly Func<ItemId, ItemInfo?> _item = CreativeTools.GiveItem;

    private readonly Dictionary<EntityId, RuleSet> _creative =
        (Dictionary<EntityId, RuleSet>)typeof(Creative).GetField("Sets", PrivateStatic)!.GetValue(null)!;
    private readonly RuleSet _set = new(RuleScope.ForPlayer(P), PlayerRules.Creative, "kiln", "creative", null);

    public CreativeGiveCommandTests()
    {
        Creative.RegisterCommand();
        Players_.SetValue(null, (Func<IReadOnlyList<Player>>)(() => [new Player { Entity = P, Name = "Ann", State = PlayerState.InGame }]));
        FindItem.SetValue(null, (Func<string, ItemInfo?>)(name => name == "wood" ? Wood : null));
        CreativeTools.GiveReady = () => true;
        CreativeTools.GiveItem = id => id == Wood.Id ? Wood : null;
        _creative[P] = _set;
    }

    public void Dispose()
    {
        _creative.Remove(P);
        _set.Dispose();
        Creative.Forget();
        CreativeTools.GiveReady = _ready;
        CreativeTools.GiveItem = _item;
        Players_.SetValue(null, _players);
        FindItem.SetValue(null, _findItem);
    }

    private static CommandResult Run(string line) => Commands.Execute(
        (CommandSource)typeof(CommandSource).GetMethod("HostConsole", PrivateStatic)!.Invoke(null, [P, "console"])!, line);

    [Theory]
    [InlineData("creative give Ann wood 101", "Take between 1 and 100 items (at most one stack).")]
    [InlineData("creative give Ann wood 5 3", "Only gear has a level or rarity.")]
    public void A_give_the_server_refuses_without_asking_the_game_fails_the_command(string line, string why)
    {
        var result = Run(line);
        Assert.False(result.Ok);
        Assert.Equal(why, result.Error);
        Assert.Empty(result.Output);
    }

    [Fact]
    public void A_give_on_a_build_that_cannot_give_fails_the_command()
    {
        CreativeTools.GiveReady = () => false;
        var result = Run("creative give Ann wood 5");
        Assert.False(result.Ok);
        Assert.Equal("This server's game build cannot give items (kiln.items).", result.Error);
    }

    [Fact]
    public void A_good_give_still_answers_Giving()
    {
        var result = Run("creative give Ann wood 100");
        Assert.True(result.Ok, result.Error);
        Assert.StartsWith($"Giving 100 x {Wood.Label} to ", Assert.Single(result.Output));
    }

    [Fact]
    public void A_refusal_that_comes_after_the_reply_is_in_the_log()
    {
        // no game here: Items.Give itself refuses, when the command has already said it is giving
        var stderr = Console.Error;
        using var log = new StringWriter();
        Console.SetError(log);  // where Kiln.Api logs without a host
        try { Assert.True(Run("creative give Ann wood 100").Ok); }
        finally { Console.SetError(stderr); }
        Assert.Matches("creative: /creative give 100 x .+ for .+ gave nothing: .+", log.ToString());
    }
}
