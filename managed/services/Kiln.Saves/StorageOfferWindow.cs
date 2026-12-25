// SPDX-License-Identifier: MIT
namespace Kiln;

/// <summary>A negotiated Kiln peer gets fifteen seconds to offer its copy. After the server-only decision, late offers
/// cannot replace live storage. The times are those of a monotonic clock (<see cref="CharacterSync.Clock"/>), not counts
/// of service steps: a server runs about 60 a second, so a window counted at 25 a second closed after 6.25 s.
/// The fifteen seconds are added up check by check, <see cref="CheckLimit"/> at most each, so a server that stood still
/// does not close the window before it has read what arrived meanwhile.</summary>
internal sealed class StorageOfferWindow(TimeSpan joinedAt)
{
    private TimeSpan _checkedAt = joinedAt, _open;
    internal static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);
    internal static readonly TimeSpan CheckLimit = TimeSpan.FromSeconds(2);  // checks are up to 1.7 s apart on a slow server
    internal bool Decided { get; private set; }
    internal bool TimedOut { get; private set; }
    /// <summary>Decided without an offer: the time ran out, or the client had not opened the channel. One that comes now is late.</summary>
    internal bool Missed { get; private set; }
    internal bool Offer()
    {
        if (Decided) return false;
        Decided = true;
        return true;
    }
    internal bool Poll(TimeSpan now, bool vanilla)
    {
        if (Decided) return false;
        var since = now - _checkedAt;
        _checkedAt = now;
        _open += since < CheckLimit ? since : CheckLimit;
        if (!vanilla && _open < Timeout) return false;
        Decided = Missed = true;
        TimedOut = !vanilla;
        return true;
    }
}
