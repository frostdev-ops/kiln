# Wired DualSense buttons, rumble and touchpad; mod content on Windows 11

Since Kiln 0.2.0-dev.33.3 a **DualSense or DualSense Edge plugged in by USB** rumbles with `PadRumble` and its touchpad
reaches client mods. Before, only XInput controllers rumbled: an Xbox controller, or a DualSense with Steam Input on.
Kiln drives the wired DualSense itself and never touches one on Bluetooth. Since 1.0.0 the buttons, sticks and triggers of
a wired DualSense reach mods as well. Reference and rules:
[../services/windows-content-and-controller.md](../services/windows-content-and-controller.md).

> **Rumble and touchpad: not checked with a real controller yet.** Host tests with fake controller reports and C# tests
> cover them. The buttons were tried in the game on Windows. Tell us what you see.

## Buttons, sticks and triggers

There is nothing to add for a DualSense: what your mod does for an Xbox controller works with it too. That goes for `Pad:`
key bindings, `KeyInput.Listen` with `KeyListenFlags.Pad`, and `PadInput.Read`.

```csharp
KeyBindings.Register("whistle", "Pad:LB+Y", Whistle);   // L1 + Triangle on a DualSense

var pad = PadInput.Read(0);
if (pad.Connected && pad.IsDown(PadButtons.A))          // Cross
    Climb(pad.LeftStick);
```

| DualSense | In Kiln |
|---|---|
| Cross, Circle, Square, Triangle | `A`, `B`, `X`, `Y` |
| L1, R1, L2, R2 | `LB`, `RB`, `LT`, `RT` |
| L3, R3 | `Pad:LS`, `Pad:RS`; `PadButtons.LeftStick`, `PadButtons.RightStick` |
| Create, Options | `Back`, `Start` |

- **Which number.** An Xbox controller comes first. The DualSense has the lowest free number, so it is controller 0 when
  it is the only one. It moves when an Xbox controller takes its number.
- **What is left out.** The PS button and the touchpad click are not `Pad:` buttons. For the click use
  `PadInput.OnTouchpad`, below. A DualSense Edge, a DualShock 4 and a DualSense over Bluetooth need Steam Input for their
  buttons.
- **Is it there?** `Capabilities.Is("ui.pad_input.dinput")` says whether Kiln can read it on this game build.

## Touchpad and rumble, with cleanup

```csharp
using Kiln;

public sealed class TouchpadPing : Mod
{
    private IDisposable? _touch;

    public override void OnLoad()
    {
        var pad = PadInput.Touchpad(0);
        Log.Info(pad.Available ? "touchpad ready" : $"no touchpad yet: {pad.Reason}");

        try
        {
            _touch = PadInput.OnTouchpad(t =>
            {
                if (t.ClickDown)
                    PadRumble.Play(t.Controller, 0.2f, 0.6f, TimeSpan.FromMilliseconds(120));
                if (t.Fingers is [{ Active: true } finger, ..])
                    Log.Info($"controller {t.Controller}: finger at {finger.X:P0} from the left");
            });
        }
        catch (KilnUnavailableException e)
        {
            Log.Info($"Touchpad events unavailable this start ({e.Message})");
        }
    }

    public override void OnUnload() => _touch?.Dispose();
}
```

- **The handler.** It runs on the game's UI thread, once per change and in order. A press and a release between two
  frames are two calls (`ClickDown`, then `ClickUp`).
- **What a sample carries.** `t.Fingers` holds the first contact. Its `X` runs from 0 (left edge) to 1 (right edge). Y
  and a second finger are unverified and omitted from the API.
- **Kiln's releases.** When the game window loses the front, the world changes or the controller is unplugged, Kiln sends
  a release with `t.Reset` set. A held click stays released across focus and world changes
  until the player lets go. The same goes for a click already down when Kiln starts reading the controller, including
  after a replug.
- **Cleanup.** Dispose the subscription in `OnUnload`. Kiln also ends it when the mod unloads.
- **No backend.** `PadInput.Touchpad(c)` never throws for one: `Available` is false and `Reason` says why (none
  connected, Bluetooth, Steam Input has it, an Xbox controller, Wine/Proton).
- **Subscription unavailable.** On a dedicated server or older Kiln, or if the UI tick or first history read fails,
  `OnTouchpad` throws `KilnUnavailableException` for `ui.pad_touch`. On a supported client you can subscribe before plugging in.

## Which controller rumbles

`PadRumble.Play(PadRumble.ActiveController, ...)` rumbles the controller the player used last, XInput or wired DualSense.
`PadRumble.State(c)` says where a slot's rumble goes and why:

```csharp
var s = PadRumble.State(1);
Log.Info($"{s.Backend.DisplayName()}: {s.Reason}");   // "wired DualSense: a wired DualSense (USB): Kiln sets its motors"
```

Effects stop when they end, on `PadRumble.Stop` or `StopAll`, when your mod unloads, while the game window is in the back,
and when the controller is unplugged.

## Testing with the TestKit

```csharp
using var kiln = new KilnHarness();
kiln.Step();
kiln.Input.PlugDualSense(0);
var got = new List<PadTouch>();
using var sub = kiln.Run(() => PadInput.OnTouchpad(got.Add));
kiln.Input.Touch(0, clicked: false, x: 0.25f);   // a finger down
kiln.Input.Touch(0, clicked: true, x: 0.25f);    // pressed: got[^1].ClickDown
kiln.Input.FocusLost();                          // Kiln's release: got[^1].Reset
```

Buttons, sticks and triggers (`SetDualSense` is since 1.0.0):

```csharp
kiln.Input.PlugDualSense(0);
kiln.Input.SetDualSense(0, PadButtons.A, leftStick: new Vector2(0, 1));   // Cross held, the left stick up
Assert.True(kiln.Run(() => PadInput.Read(0)).IsDown(PadButtons.A));
kiln.Input.Down(KeyChord.Parse("Pad:A").VirtualKey);                      // the press, for listeners and bindings
```

## Mod content on Windows 11

Keep using `Assets.AddBlob`, `Assets.OverrideBlob` and assets.json. Since 0.2.0-dev.33.20 the Windows 11
default `"assets": {"ioRing": "auto"}` requests the same file as `"disk"`. Kiln writes each blob to its own
range and reads it back before listing it. If setup fails, Kiln uses memory when it expects mod files.
If the game later refuses the queue or fails to open the file, restart with `"ioRing": "off"` to force memory.
Once the file is in use, a failed write refuses that registration with `KilnUnavailableException`.
Registrations before queue creation still depend on the game opening the file. `Capabilities.Is("assets.disk_container")` says whether this
start uses the file.
