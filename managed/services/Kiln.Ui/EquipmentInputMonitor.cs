// SPDX-License-Identifier: MIT
using System.Numerics;

namespace Kiln;

// Per visit. No input claims, binding actions, widget activation or inventory access.
// A quiet sample describes only these channels. It cannot authorize a transaction or prove
// the game did not also receive a message.
internal sealed class EquipmentInputMonitor : IDisposable
{
    private const int MaxEdges = 32;
    private readonly object _gate = new();
    private readonly HashSet<uint> _keys = [];
    private int _edges;
    private readonly KeyBinding? _binding = KeyBindings.Find(EquipmentLauncher.Id);
    private KeyListener? _listener;
    private volatile bool _disposed;
    private int _lost;
    private uint _wheel;
    private ulong _frame;
    private SampleState? _last;
    private readonly PadState[] _pads = new PadState[PadInput.Controllers];
    internal bool Changed { get; private set; }
    internal bool Interrupted { get; private set; }
    // A key or wheel callback can run after the render sample and before a
    // posted menu switch. Only sampling may publish true, under the same lock
    // used to enqueue input. A new observation invalidates it immediately.
    private volatile bool _neutral;
    internal bool Neutral => _neutral;
    internal bool ObservationFailed => _listener is { Ok: false };
    internal bool NeutralAt(ulong frame) => !_disposed && _frame == frame && Neutral;
    internal int Wheel { get; private set; }
    // A release may go to another foreground window. The host also revokes
    // gestures and requires a new neutral sample after focus returns.
    internal void ForgetHeldKeys()
    {
        lock (_gate)
        {
            _neutral = false;
            _edges = 0;
            _keys.Clear();
            _lost = 0;
            _wheel = 0;
        }
    }

    // Window thread. Filter before queuing. Ignore text fields, non-captured presses and
    // unrelated keys. A matching up still clears a hold if capture changed in between.
    internal bool Observe(KeyPress key)
    {
        if (key.Repeat) return false;
        var vk = key.VirtualKey;
        lock (_gate)
        {
            if (_disposed) return false;
            if (key.Down)
            {
                if (!key.Captured || key.TextInput) return false;
                if (MouseKeys.IsWheel(vk))
                {
                    _neutral = false;
                    _wheel |= 1u << (int)(vk - MouseKeys.WheelUp);
                    return false;
                }
                // Count all non-text holds, including
                // remapped shortcuts. Never print or keep their key history.
                if (!_keys.Add(vk)) return false;
            }
            else if (!_keys.Remove(vk)) return false;
            _neutral = false;
            if (_edges < MaxEdges) ++_edges;
            else _lost++;
        }
        return false;
    }

    public void Dispose()
    {
        KeyListener? listener;
        lock (_gate)
        {
            _disposed = true;
            listener = _listener;
            _listener = null;
            _edges = 0;
            _keys.Clear();
        }
        listener?.Dispose(); // never wait for a window callback while holding its lock
    }

    internal bool Sample(UiDraw ui)
    {
        if (_disposed) return false;
        if (_listener == null)
        {
            var listener = KeyInput.Listen(Observe, KeyListenFlags.Mouse);
            lock (_gate)
            {
                if (!_disposed) _listener = listener;
            }
            if (_disposed) { listener.Dispose(); return false; }
            else if (!listener.Ok) return false;
        }
        var input = UiWidgets.Input;
        Span<PadState> pads = stackalloc PadState[PadInput.Controllers];
        for (var i = 0; i < pads.Length; i++) pads[i] = PadInput.Read(i);
        return Sample(new SampleState(ui.FrameNumber, ui.Capturing, input, ui.Pointer, ui.ButtonHeld(),
            ui.ButtonHeld(UiMouseButton.Right), ui.HeldMods, _binding?.IsDown == true,
            ui.KeyPressed(UiKey.Escape) || ui.MouseBackPressed() || ui.KeyPressed(UiKey.GamepadB) ||
            ui.KeyPressed(UiKey.GamepadBack), ui.ButtonHeld(UiMouseButton.Middle)), pads);
    }

    internal readonly record struct SampleState(ulong Frame, bool Capturing, UiWidgetInput Input,
        Vector2? Pointer = null, bool Left = false, bool Right = false, KeyMods Mods = 0,
        bool Launcher = false, bool Back = false, bool Middle = false);

    internal bool Sample(SampleState s, ReadOnlySpan<PadState> pads)
    {
        _frame = s.Frame;
        var input = s.Input;
        var last = _last.GetValueOrDefault();
        Changed = _last != null && (input.Device != last.Input.Device || input.DeviceFrame != last.Input.DeviceFrame ||
            input.PadConnected != last.Input.PadConnected || input.Live != last.Input.Live ||
            input.TextActive != last.Input.TextActive || s.Capturing != last.Capturing);
        Interrupted = s.Middle || (s.Left && s.Right) || (last.Left && s.Right) || (last.Right && s.Left);
        bool neutral = input.Live && s.Capturing && !input.TextActive && !s.Launcher && !s.Left && !s.Right && !s.Middle &&
            !s.Back && s.Mods == 0 && input.PadHeld == 0 && input.LeftTrigger == 0 && input.RightTrigger == 0;
        int activePads = 0;
        for (int i = 0; i < _pads.Length; i++)
        {
            var pad = i < pads.Length ? pads[i] : default;
            var old = _pads[i];
            if (_last != null && pad.Connected != old.Connected) Changed = true;
            // Buttons and triggers only: a worn stick rests a little off its middle and would never let go.
            if (pad.Connected && (pad.Buttons != 0 || pad.LeftTrigger != 0 || pad.RightTrigger != 0))
            {
                neutral = false;
                activePads++;
            }
            _pads[i] = pad;
        }
        bool pointer = last.Left || last.Right || s.Left || s.Right;
        if (pointer && (s.Mods != 0 || s.Back || s.Launcher || activePads > 0 || input.PadHeld != 0))
            Interrupted = true;
        _last = s;
        DrainKeys(neutral, pointer);
        return Neutral;
    }

    private void DrainKeys(bool neutral, bool pointer)
    {
        int n, lost;
        uint wheel;
        lock (_gate)
        {
            n = _edges;
            _edges = 0;
            lost = _lost;
            _lost = 0;
            wheel = _wheel;
            _wheel = 0;
            bool quiet = !_disposed && _keys.Count == 0 && n == 0 && wheel == 0 && lost == 0;
            if (lost != 0 || (pointer && !quiet)) Interrupted = true;
            _neutral = neutral && quiet && !Interrupted;
        }
        Wheel = wheel switch { 1 => -1, 2 => 1, _ => 0 };
    }

}
