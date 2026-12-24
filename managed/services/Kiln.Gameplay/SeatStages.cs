// SPDX-License-Identifier: MIT
// A stage of Kiln's own on one of the game's programs, for what a seat changes (since 0.2.0-dev.33.31): put in the first
// time somebody is seated, from the tick thread, and kept. Where it can't be yet it is tried again for as long as somebody
// sits. kiln.log says once when it isn't in after ten seconds of that, or is in and has met nobody seated: then the game
// stays as it is.
namespace Kiln;

/// <param name="program">The game program.</param>
/// <param name="world">The world whose run of it gets the stage.</param>
/// <param name="stages">Reads what the stage needs from the running game and returns what adds it, or null.</param>
/// <param name="without">What the player sees where there is no stage, for the log.</param>
internal sealed class SeatStages(string program, WorldKind world, Func<Action<ProgramWrap>?> stages, string without)
{
    // Milliseconds. Somebody seated is told of every two seconds: after a longer pause it is another ride.
    private const long Patience = 10_000, Pause = 5_000;
    private readonly Lock _lock = new();
    private IDisposable? _tick;
    private int _generation;
    private long? _since;
    private long _last;
    private string _why = "not tried yet";
    private volatile bool _in, _off, _met, _said;

    /// <summary>One of its halves was switched off (a fault, its budget): neither does anything more.</summary>
    internal bool Off => _off;

    /// <summary>From the stage itself: it has somebody seated before it.</summary>
    internal void Met()
    {
        if (!_met) _met = true;
    }

    /// <summary>Any thread, for somebody seated and again every two seconds: the stage goes in at the next step, unless it is
    /// in or was switched off.</summary>
    /// <param name="meets">The program runs for this one in any case. False for somebody who may be too far away.</param>
    internal void Want(bool meets = true)
    {
        if (_off || (_in && (_met || !meets))) return;
        lock (_lock)
        {
            if (meets || !_in)
            {
                var now = SeatedRiders.Now();
                if (_since is null || now - _last > Pause) _since = now;
                _last = now;
                if (now - _since >= Patience) Say(_in ? "it has met nobody seated so far" : _why);
            }
            if (_in || (_tick is not null && _generation == ServiceTick.Generation)) return;
            _generation = ServiceTick.Generation;
            _tick = ServiceTick.Add($"kiln rides {program}", Put);
        }
    }

    private void Put(in TickInfo tick)
    {
        lock (_lock)
        {
            _tick?.Dispose();
            _tick = null;
        }
        if (!_in && !_off) Try();
    }

    private void Try()
    {
        var previous = ModContext.CurrentMod;
        ModContext.CurrentMod = null;  // Kiln's own: no mod's unload takes the stage along
        ProgramWrap? wrap = null;
        try
        {
            if (stages() is not { } add) _why = "the game's data there isn't the one Kiln knows";
            else if (Systems.Wrap(program, new WrapOptions { World = world }) is var made && made is { Ok: true, Wrap: { } put })
            {
                wrap = put;
                wrap.Disabled += e => Stop($"{e.Stage}: {e.Reason}");
                add(wrap);
                lock (_lock) (_in, _since) = (true, null);  // from here on: whether it meets anybody
            }
            else _why = made.Reason ?? "no such program";
        }
        catch (Exception e) when (e is KilnUnavailableException or ArgumentException or InvalidOperationException)
        {
            wrap?.Dispose();
            _why = e.Message;
        }
        finally { ModContext.CurrentMod = previous; }
    }

    private void Stop(string why)
    {
        _off = true;
        Say(why);
    }

    private void Say(string why)
    {
        if (_said) return;
        _said = true;
        Backend.Current.Log(0, LogLevel.Warn, $"kiln rides: {without}: {program} ({world}): {why}");
    }
}
