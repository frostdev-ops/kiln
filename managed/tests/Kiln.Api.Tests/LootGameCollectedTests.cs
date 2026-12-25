// SPDX-License-Identifier: MIT
using Xunit;

namespace Kiln.Api.Tests;

public sealed class LootGameCollectedTests
{
    // The game's own collecting (the auto-collect option, the area-loot key) names no offer and skips the interaction.
    // Pressing E names its offer; a mod's own loot is Injected.
    [Theory]
    [InlineData(1u, 0u, true, false, true)]
    [InlineData(1u, 7u, true, false, false)]
    [InlineData(1u, 0u, false, false, false)]
    [InlineData(1u, 0u, true, true, false)]
    [InlineData(5000u, 0u, true, false, false)]
    public void A_loot_event_says_that_the_game_collected_it(uint guest, uint offer, bool bypass, bool injected, bool collected)
    {
        var e = new LootEvent { Guest = new EntityId(guest), OfferId = offer, BypassInteraction = bypass, Injected = injected };
        Assert.Equal(collected, e.GameCollected);
    }
}
