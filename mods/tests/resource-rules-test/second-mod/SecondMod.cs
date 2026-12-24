// SPDX-License-Identifier: MIT
using Kiln;

namespace ResourceRulesSecond;

/// <summary>
/// Labs 13 and 14 of resource-rules-test: the other mod. It sends its mod context to resource-rules-test, which overrides a
/// resource (lab 13) or edits a field before the world starts (lab 14) as this mod (Kiln's ModInvoke), and unloads it (lab 14).
/// </summary>
public sealed class SecondMod : Mod
{
    private volatile bool _stop;

    public override void OnLoad() => _ = Hand();

    public override void OnUnload() => _stop = true;

    // resource-rules-test may load after this mod: Mods.Send is false until it is loaded.
    private async Task Hand()
    {
        for (var i = 0; i < 6000 && !_stop; i++)
        {
            if (Mods.Send("resource-rules-test", "rr-second", Context)) return;
            await Context.Scheduler.NextTick();
        }
    }
}
