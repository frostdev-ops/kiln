// SPDX-License-Identifier: MIT
namespace Kiln;

// One transaction gate for all input devices and visits. Only the owner's published
// sheet ever supplies inventory data. A submit is not evidence of a committed move.
internal static class EquipmentMoves
{
    internal readonly record struct Session(ClientState State, uint World, uint Server, EntityId Player, NetPeer? Peer = null);

    // Independent of presentation and pause. A replacement peer is a different
    // connection even when a character rejoins with the same numeric identifiers.
    internal static Session ObserveSession()
    {
        if (!Client.Available) return default;
        var side = Client.State;
        if (side is not (ClientState.Hosting or ClientState.Remote)) return default;
        var peer = side == ClientState.Remote ? Network.Server : null;
        if (side == ClientState.Remote && (peer is not { State: NetPeerState.Ready } ||
            !peer.HasChannel(PlayerStorageMirror.ChannelName))) return default;
        var session = new Session(side, Client.ClientWorldSession, Client.ServerWorldSession, Client.LocalPlayer, peer);
        return session.World == 0 || session.Player.IsNone || (side == ClientState.Hosting && session.Server == 0)
            ? default : session;
    }

    private static Session Current() =>
        Ui.Screens.Current is { InGame: true, IsPaused: false, PopupOpen: false } ? ObserveSession() : default;

    private static readonly Gate Live = new(Current, static () => Environment.TickCount64,
        PlayerStorageMirror.PickHostedEquipment, UiEngine.Log);
    private static IDisposable? _tick;

    // While the Equipment Manager is installed: a host's own moves wait for the next server step.
    internal static void Install() =>
        Interlocked.Exchange(ref _tick, ServiceTick.Add("kiln equipment moves", static (in TickInfo tick) =>
        {
            if (PlayerStorageMirror.Sheet is { Slots.Length: > 0 } && Game.IsTickThread)
                Live.Tick(tick.Step, tick.WallDeltaMs);
        }))?.Dispose();

    internal static void Uninstall()
    {
        Live.Cancel();
        Interlocked.Exchange(ref _tick, null)?.Dispose();
    }

    internal static void SheetChanged() => Live.Refresh();
    internal static bool Pending(EquipmentSheet shown) => Live.Pending(shown);
    internal static (bool Enabled, string Message) Status(EquipmentSheet shown) => Live.Status(shown);
    internal static bool Submit(EquipmentSheet shown, int slot, int choice, Func<bool> canAct) =>
        Live.Submit(shown, slot, choice, canAct);
    internal static void Cancel() => Live.Cancel();

    internal sealed class Gate(Func<Session> current, Func<long> time,
        Func<EntityId, EquipmentSheet, int, int, bool> hosted, Action<LogLevel, string>? log = null)
    {
        // Fail closed on a stalled host. An intent is valid only for the immediately
        // following server step, even when multiple steps run in the same UI frame.
        internal const int MaxStepMs = 120;
        // Without a newer sheet for this long the player may try again. Two picks of one sheet cannot both move an item:
        // the server takes one pick per sheet (Kiln.Items' EquipmentSheet).
        internal const int AnswerMs = 5000;
        private sealed record Request(int Number, EquipmentSheet Sheet, int Slot, int Choice, Session Session, long Started)
        {
            // By the slot's own id: slots of other mods can come and go around it.
            internal bool Changed(EquipmentSheet next)
            {
                var old = Sheet.Slots[Slot];
                foreach (var row in next.Slots)
                    if (row.FullId == old.FullId) return (row.Item, row.Count, row.Level) != (old.Item, old.Count, old.Level);
                return false;
            }
        }
        private sealed record Intent(Request Pick, ulong Step, Func<bool> CanAct);
        private readonly object _sync = new();
        private Session _host, _owner;
        private ulong _step;
        private long _last;
        private int _epoch, _number;
        private Intent? _intent;
        private Request? _sent;
        private EquipmentSheet? _bound;
        private string? _message;

        // Also called by the mirror with no window open.
        internal void Refresh()
        {
            lock (_sync) Reconcile();
        }

        // Under _sync, before every read. The server sends no newer sheet of a view while it carries out a pick, and drops a
        // pick of an older one: any newer sheet ends the wait, whatever it shows.
        private void Reconcile()
        {
            var next = PlayerStorageMirror.Sheet;
            if (ReferenceEquals(next, _bound))
            {
                if (_sent is not { } waiting || time() - waiting.Started < AnswerMs) return;
                _sent = null;
                _message = KilnText.T("equipment_manager.no_answer");
                log?.Invoke(LogLevel.Warn, $"Equipment move #{waiting.Number}: no answer from the server");
                return;
            }
            var sent = _sent;
            if (next == null || _bound == null || next.View != _bound.View || next.Seq <= _bound.Seq)
                _owner = default;
            _bound = next;
            _intent = null;
            _sent = null;
            _message = null;
            if (sent == null || next == null || next.View != sent.Sheet.View) return;
            log?.Invoke(LogLevel.Debug, $"Equipment move #{sent.Number} answered: {next.Result}");
            // Done is also the status of an ordinary update: the slot itself says whether the pick got there in time.
            if (next.Result == ItemsStatus.Done && !sent.Changed(next)) _message = KilnText.T("equipment_manager.inventory_changed");
        }

        internal bool Pending(EquipmentSheet shown)
        {
            lock (_sync)
            {
                Reconcile();
                return ReferenceEquals(_bound, shown) && (_sent != null || _intent != null);
            }
        }

        // Closing retires only an unsubmitted gesture. An accepted request is never
        // resubmitted, recalled or forgotten by closing, reopening or changing device.
        internal void Cancel()
        {
            lock (_sync)
            {
                _epoch++;
                _intent = null;
            }
        }

        private bool Ready(Session session, long now) =>
            (_owner == default || _owner == session) && session.World != 0 && !session.Player.IsNone &&
                (session.State == ClientState.Remote ||
                (session.State == ClientState.Hosting && session.Server != 0 && _host == session &&
                 _step != 0 && now - _last is >= 0 and <= MaxStepMs));

        internal (bool Enabled, string Message) Status(EquipmentSheet shown)
        {
            var session = current();
            var now = time();
            lock (_sync)
            {
                Reconcile();
                if (!ReferenceEquals(_bound, shown) || shown.Slots.Length == 0)
                    return (false, KilnText.T("equipment_manager.loading"));
                if (_sent != null) return (false, KilnText.T("equipment_manager.waiting_for_server"));
                if (!StorageAvailable(shown)) return (false, KilnText.T("equipment_manager.storage_unavailable"));
                if (!Ready(session, now))
                {
                    _intent = null;
                    return (false, KilnText.T("equipment_manager.not_now"));
                }
                _owner = session;
                if (_intent != null) return (false, KilnText.T("equipment_manager.one_moment"));
                return (true, _message ?? Explanation(shown.Result));
            }
        }

        private static bool StorageAvailable(EquipmentSheet sheet) =>
            sheet.Result is not (ItemsStatus.NoInventory or ItemsStatus.Unavailable);

        private bool Refuse(string reason)
        {
            _message = reason;
            return false;
        }

        private bool Valid(Session session, Func<bool> canAct)
        {
            try { return canAct() && session == current(); }
            catch (Exception) { return false; } // Validation failed before any send.
        }

        internal bool Submit(EquipmentSheet shown, int slot, int choice, Func<bool> canAct)
        {
            var epoch = Volatile.Read(ref _epoch);
            var session = current();
            if (!Valid(session, canAct)) return false;
            Intent request;
            lock (_sync)
            {
                Reconcile();
                var now = time();
                if (epoch != _epoch || !ReferenceEquals(_bound, shown) || !Ready(session, now) ||
                    !StorageAvailable(shown) || _sent != null || _intent != null) return false;
                _owner = session;
                if (!shown.Allows(slot, choice))
                    return Refuse((uint)slot >= shown.Slots.Length ? KilnText.T("equipment_manager.select_slot_first") :
                        choice == -1 ? KilnText.T("equipment_manager.slot_empty") :
                        !shown.Slots[slot].Item.IsNone ? KilnText.T("equipment_manager.unequip_first") :
                        KilnText.T("equipment_manager.does_not_fit"));
                _message = null;
                request = _intent = new(new(++_number, shown, slot, choice, session, now), _step, canAct);
                if (session.State == ClientState.Hosting) return true;
            }
            return Send(request);
        }

        internal void Tick(ulong step, double elapsed)
        {
            var now = time();
            var session = current();
            Intent? request;
            lock (_sync)
            {
                Reconcile();
                request = _intent;
                var consecutive = step == _step + 1 && elapsed is >= 0 and <= MaxStepMs && Ready(session, now);
                _step = step;
                _last = now;
                _host = session;
                if (request == null || request.Pick.Session.State != ClientState.Hosting) return;
                if (!consecutive || request.Step + 1 != step || request.Pick.Session != session)
                {
                    _intent = null;
                    Refuse(KilnText.T("equipment_manager.interrupted"));
                    return;
                }
            }
            Send(request);
        }

        private bool Send(Intent request)
        {
            var pick = request.Pick;
            // This callback can run on the server tick. No draw functions or
            // locks around visit validation, transport or inventory services.
            var valid = Valid(pick.Session, request.CanAct);
            var local = pick.Session.State == ClientState.Hosting;
            lock (_sync)
            {
                Reconcile();
                if (!ReferenceEquals(_intent, request)) return false;
                _intent = null;
                if (!valid || (local && (_step != request.Step + 1 || time() - pick.Started is < 0 or > MaxStepMs)))
                    return Refuse(KilnText.T("equipment_manager.interrupted"));
                // Cancel can revoke the intent up to this handoff. Retain no
                // visit, input callback or draw context while waiting for a reply.
                _sent = pick;
            }
            bool accepted;
            try
            {
                accepted = local
                    ? hosted(pick.Session.Player, pick.Sheet, pick.Slot, pick.Choice)
                    : PlayerStorageMirror.PickEquipment(pick.Sheet, pick.Slot, pick.Choice, remoteOnly: true);
            }
            catch (Exception)
            {
                // It may have gone out: wait for the answer like any other.
                log?.Invoke(LogLevel.Warn, $"Equipment move #{pick.Number} outcome unknown, no retry");
                return false;
            }
            if (accepted)
            {
                log?.Invoke(LogLevel.Debug, $"Equipment move #{pick.Number} submitted ({pick.Session.State}, {(pick.Choice == -1 ? "unequip" : "equip")})");
                return true;
            }
            lock (_sync)
            {
                if (!ReferenceEquals(_sent, pick)) return false;
                _sent = null;
                return Refuse(KilnText.T("equipment_manager.not_sent"));
            }
        }
    }

    internal static string Explanation(ItemsStatus status) => status switch
    {
        ItemsStatus.Done => "",
        ItemsStatus.NoRoom => KilnText.T("equipment_manager.no_room"),
        ItemsStatus.SlotChanged or ItemsStatus.NotEnough => KilnText.T("equipment_manager.inventory_changed"),
        ItemsStatus.NoInventory or ItemsStatus.Unavailable => KilnText.T("equipment_manager.storage_unavailable"),
        ItemsStatus.UnknownItem or ItemsStatus.Filtered or ItemsStatus.Invalid => KilnText.T("equipment_manager.cant_equip"),
        ItemsStatus.Dropped => KilnText.T("equipment_manager.not_sent"),
        ItemsStatus.Refused => KilnText.T("equipment_manager.refused"),
        _ => KilnText.T("equipment_manager.unclear")
    };
}
