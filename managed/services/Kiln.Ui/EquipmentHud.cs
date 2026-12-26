// SPDX-License-Identifier: MIT
namespace Kiln;

// Only the ordinary manager sees a blurred game frame. Hide the buff row
// independently of its parent so health and hazard meters remain visible.
// No layout edits or saved settings.
internal sealed class EquipmentHud : IDisposable
{
    private IDisposable? _bar, _quests, _crosshair, _buffs;
    private EquipmentHud() { }

    internal static EquipmentHud? Acquire()
    {
        EquipmentHud? result = null;
        try
        {
            if (!GameHudParts.Available(out _, wantRead: false)) return null;
            result = new EquipmentHud();
            result._bar = GameHudParts.Hide(null, GameHudPart.Hotbar);
            result._quests = GameHudParts.Hide(null, GameHudPart.Quests);
            result._crosshair = GameHudParts.Hide(null, GameHudPart.Crosshair);
            result._buffs = GameHudParts.Hide(null, GameHudPart.Buffs);
            return result;
        }
        catch (Exception ex)
        {
            result?.Dispose();
            UiEngine.Log(LogLevel.Warn, $"Equipment HUD suppression unavailable ({ex.GetType().Name})");
            return null;
        }
    }

    public void Dispose()
    {
        Interlocked.Exchange(ref _buffs, null)?.Dispose();
        Interlocked.Exchange(ref _crosshair, null)?.Dispose();
        Interlocked.Exchange(ref _quests, null)?.Dispose();
        Interlocked.Exchange(ref _bar, null)?.Dispose();
    }
}
