// SPDX-License-Identifier: MIT
// kiln#408: the panel that shows modded equipment slots on the game's Character page while the Equipment Manager is off, as
// shell scenes (preview.sh --shell-scene equipment-panel...; ShellScenes.cs lists them). The game's page is not drawn.
namespace Kiln.UiPreview;

internal static unsafe class EquipmentPanelScenes
{
    /// <summary>The panel over <paramref name="slots"/> sample slots (up to 32).</summary>
    public static void Page(PlateRun r, int slots)
    {
        var (tab, current) = (EquipmentPanel.CharacterTab, EquipmentPanel.CurrentScreen);
        var screen = new GameScreen(GameUiState.Play, HudScreen.Character, ScreenKind.Character, 0, null, 0, 1);
        EquipmentPanel.CharacterTab = static () => (1, 1);  // the game's menu, on its Character tab in this very frame
        EquipmentPanel.CurrentScreen = () => screen;
        Plates.MenuStatus(false);  // over the game's menu, not Kiln's
        r.Owned.Add(new Undo(() =>
        {
            Plates.MenuStatus(true);
            EquipmentPanel.Tick(screen, false);
            PlayerStorageMirror.ResetForTests();
            (EquipmentPanel.CharacterTab, EquipmentPanel.CurrentScreen) = (tab, current);
        }));
        PlayerStorageMirror.ReceiveSheet(EquipmentScenes.Sample(slots, fits: true));
        EquipmentPanel.Tick(screen, true);
        Plates.Mouse(-1000, -1000, 0);
        r.Settle(2);
        if (EquipmentPanel.Drawn == null) r.Notes.Add("no panel drawn");
    }

    private sealed class Undo(Action undo) : IDisposable
    {
        public void Dispose() => undo();
    }
}
