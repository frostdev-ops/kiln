// SPDX-License-Identifier: MIT
// kiln#436, second half: the log lines that say what the player's copy got.
using System.Text.RegularExpressions;
using Xunit;

namespace Kiln;

public sealed partial class PlayerStorageStoreTests
{
    // ---- what kiln.log says ----

    private static NetContext From(NetPeer peer, NetDirection direction, Action<NetChannel> register)
    {
        var channel = (NetChannel)Activator.CreateInstance(typeof(NetChannel), Hidden, null, ["kiln:character", "1", false, null, 256 * 1024], null)!;
        register(channel);
        return (NetContext)Activator.CreateInstance(typeof(NetContext), Hidden, null, [channel, peer, direction], null)!;
    }

    private static void Close(object session) => typeof(CharacterSync).GetMethod("Close", Hidden)!.Invoke(null, [session]);

    [Fact]
    public void A_visit_that_never_updated_the_players_copy_says_so_when_it_ends()
    {
        using var h = new InstanceHarness();
        using var s = new HostedSession();
        var backend = Backend.Current;
        var tap = new Tap();
        try
        {
            Backend.Current = tap;
            var type = s.Session.GetType();
            type.GetField("Local")!.SetValue(s.Session, false);
            type.GetField("Speaks")!.SetValue(s.Session, false);
            type.GetField("HelloTried")!.SetValue(s.Session, true);  // a player with Kiln, whose offer never came
            Close(s.Session);
            var line = Assert.Single(tap.With("hosted player character"));
            Assert.Contains("left; its copy was never updated in this visit", line.Text);
        }
        finally { Backend.Current = backend; }
    }

    [Fact]
    public void The_end_of_a_visit_says_the_last_revision_sent_and_the_next_join_a_copy_that_differs()
    {
        using var h = new InstanceHarness();
        using var s = new HostedSession();
        var store = InstanceHarness.Store.Storage;
        store.Native = new Persist();
        var leaving = (System.Collections.IList)typeof(CharacterSync).GetField("Leaving", Hidden)!.GetValue(null)!;
        var backend = Backend.Current;
        var tap = new Tap();
        try
        {
            Backend.Current = tap;
            store.Join(s.Character, new EntityId(1), "join", null, true, local: true);
            h.Save(1);
            CharacterSync.OnWorldSaving(SaveReason.Request);
            SaveWriter.Shared.Drain("test");
            Close(s.Session);
            HostedSession.Sessions.Clear();
            Assert.Contains("left; the last revision sent to its copy: 1", Assert.Single(tap.With(" left")).Text);

            // the same file again: nothing to say
            Offer(s);
            Assert.Empty(tap.With("this server last sent"));
            // an older file (the last update never got there, or a restored copy)
            CharacterSidecar.Apply(s.Character.Id, 0, new(), null);
            Offer(s);
            Assert.Contains("offers revision 0, this server last sent revision 1", Assert.Single(tap.With("this server last sent")).Text);
        }
        finally
        {
            Backend.Current = backend;
            leaving.Clear();
            store.Native = null;
        }
    }

    [Fact]
    public void An_acknowledgement_that_comes_after_the_session_closed_is_said_once()
    {
        using var h = new InstanceHarness();
        using var s = new HostedSession();
        var store = InstanceHarness.Store.Storage;
        store.Native = new Persist();
        var leaving = (System.Collections.IList)typeof(CharacterSync).GetField("Leaving", Hidden)!.GetValue(null)!;
        var sender = typeof(CharacterSync).GetProperty("UpdateSender", Hidden);
        var oldSender = sender?.GetValue(null);
        var backend = Backend.Current;
        var tap = new Tap();
        var sent = new List<CharUpdate>();
        try
        {
            Backend.Current = tap;
            sender?.SetValue(null, (Func<NetPeer, CharUpdate, bool>)((_, u) => { sent.Add(u); return true; }));
            var peer = ReadyPeer();
            var type = s.Session.GetType();
            type.GetField("Local")!.SetValue(s.Session, false);
            type.GetField("Peer")!.SetValue(s.Session, peer);
            store.Join(s.Character, new EntityId(1), "join", null, true);
            h.Save(1);
            CharacterSync.OnWorldSaving(SaveReason.Request);
            var revision = Assert.Single(sent).Revision;
            Close(s.Session);
            HostedSession.Sessions.Clear();
            var onAck = typeof(CharacterSync).GetMethod("OnAck", Hidden)!;
            var ctx = From(peer, NetDirection.ToServer, c => c.RegisterJson<CharAck>());
            onAck.Invoke(null, [new CharAck(s.Character.Id, revision), ctx]);
            onAck.Invoke(null, [new CharAck(s.Character.Id, revision), ctx]);
            Assert.Contains($"confirmed revision {revision} after the session closed", Assert.Single(tap.With("after the session closed")).Text);
        }
        finally
        {
            sender?.SetValue(null, oldSender);
            Backend.Current = backend;
            leaving.Clear();
            store.Native = null;
        }
    }

    [Fact]
    public void The_players_game_logs_the_revision_it_wrote_not_at_every_save()
    {
        using var h = new InstanceHarness();
        using var s = new HostedSession();
        var backend = Backend.Current;
        var tap = new Tap();
        try
        {
            Backend.Current = tap;
            var onHello = typeof(CharacterSync).GetMethod("OnHello", Hidden)!;
            var onUpdate = typeof(CharacterSync).GetMethod("OnUpdate", Hidden)!;
            var ctx = From(ReadyPeer(), NetDirection.ToClient, c => { c.RegisterJson<CharAck>(); c.RegisterJson<CharOffer>(); });
            onHello.Invoke(null, [new CharHello(s.Character.Id, null, true, 204800, 0), ctx]);
            void Update(long revision, bool final) => onUpdate.Invoke(null, [new CharUpdate(s.Character.Id, revision, new(), final), ctx]);
            Update(4, false);
            Update(5, false);
            Update(6, false);
            Update(7, true);
            var info = tap.With("is on disk").Where(l => l.Level == LogLevel.Info).Select(l => l.Text).ToList();
            Assert.Equal(2, info.Count);
            Assert.Contains("revision 4", info[0]);
            Assert.Contains("revision 7", info[1]);
        }
        finally
        {
            Backend.Current = backend;
            CharacterSync.ResetClientHelloForTests();
        }
    }

    // ---- what became of a closed visit's updates ----

    /// <summary>A remote player's visit whose join save's storage went to their game: the updates that went out, the log
    /// and the clock.</summary>
    private sealed class RemoteVisit : IDisposable
    {
        private readonly InstanceHarness _h = new();
        private readonly HostedSession _player = new();
        private readonly Persist _native = new();
        private readonly IKilnBackend _backend = Backend.Current;
        private readonly Func<NetPeer, CharUpdate, bool> _sender = CharacterSync.UpdateSender;
        private readonly Func<TimeSpan> _clock = CharacterSync.Clock;
        private TimeSpan _now = TimeSpan.FromSeconds(1000);
        private object? _next;
        internal readonly Tap Log = new();
        internal readonly List<long> Sent = [];
        internal readonly NetPeer Peer = ReadyPeer();

        internal RemoteVisit()
        {
            Backend.Current = Log;
            CharacterSync.Clock = () => _now;
            CharacterSync.UpdateSender = (_, u) =>
            {
                Sent.Add(u.Revision);
                return true;
            };
            Remote(_player.Session, Peer);
            InstanceHarness.Store.Storage.Native = _native;
            InstanceHarness.Store.Storage.Join(_player.Character, new EntityId(1), "join", null, true);
            Save(1);
        }

        private static void Remote(object session, NetPeer peer)
        {
            session.GetType().GetField("Local")!.SetValue(session, false);
            session.GetType().GetField("Speaks")!.SetValue(session, true);
            session.GetType().GetField("Peer")!.SetValue(session, peer);
        }

        internal void Save(uint number)
        {
            _native.Frozen = new($"w{number}", PlayerStorageDocumentTests.Storages((int)number));
            _h.Save(number);
            CharacterSync.OnWorldSaving(SaveReason.Request);
            SaveWriter.Shared.Drain("test");
        }

        internal void Leave()
        {
            Close(_player.Session);
            HostedSession.Sessions.Clear();
        }

        internal void Pass(TimeSpan time)
        {
            _now += time;
            CharacterSync.DropExpiredLeaving();
        }

        /// <summary>The character joins again on a new connection, on the same entity, as in Tick.</summary>
        internal void Rejoin()
        {
            typeof(CharacterSync).GetMethod("Returned", Hidden)!.Invoke(null, [_player.Character]);
            var next = Activator.CreateInstance(_player.Session.GetType(), Hidden, null, [_player.Character, new EntityId(1), "hosted player"], null)!;
            Remote(next, (NetPeer)Activator.CreateInstance(typeof(NetPeer), Hidden, null, [8u], null)!);
            HostedSession.Sessions[1u] = _next = next;
            // a late message of the old connection still names that entity
            typeof(NetPeer).GetProperty("Player")!.SetValue(Peer, new EntityId(1));
        }

        internal long NextConfirmed => (long)_next!.GetType().GetField("Confirmed")!.GetValue(_next)!;

        internal void Ack(long revision, NetPeer? from = null) => typeof(CharacterSync).GetMethod("OnAck", Hidden)!.Invoke(null,
            [new CharAck(_player.Character.Id, revision), From(from ?? Peer, NetDirection.ToServer, c => c.RegisterJson<CharAck>())]);

        /// <summary>"(visit N)", as the line at the end of the visit names it.</summary>
        internal string Visit => Regex.Match(Assert.Single(Log.With(" left")).Text, @"\(visit \d+\)").Value;

        public void Dispose()
        {
            Backend.Current = _backend;
            CharacterSync.UpdateSender = _sender;
            CharacterSync.Clock = _clock;
            ((System.Collections.IList)typeof(CharacterSync).GetField("Leaving", Hidden)!.GetValue(null)!).Clear();
            _player.Dispose();
            InstanceHarness.Store.Storage.Native = null;
            _h.Dispose();
        }
    }

    [Fact]
    public void A_closed_visit_says_what_was_sent_after_it_and_what_became_of_each_update()
    {
        using var v = new RemoteVisit();
        v.Leave();
        v.Save(2);  // the leave save: its storage goes alone
        var sent = v.Sent.Distinct().ToList();  // the end of the visit sends the unconfirmed one again, same number
        Assert.Equal(2, sent.Count);
        var visit = v.Visit;
        Assert.NotEqual("", visit);
        Assert.Contains($"{visit}: its leave save's storage (revision {sent[1]}) sent after", Assert.Single(v.Log.With("sent after the session closed")).Text);
        v.Ack(sent[1], from: (NetPeer)Activator.CreateInstance(typeof(NetPeer), Hidden, null, [8u], null)!);  // another connection
        v.Ack(sent[1] + 5);  // never sent
        Assert.Empty(v.Log.With("confirmed revision"));
        v.Ack(sent[0]);      // the update from before the end, answered after it
        v.Ack(sent[1]);
        v.Ack(sent[1]);
        var said = v.Log.With("confirmed revision");
        Assert.Equal(2, said.Count);
        Assert.Contains($"{visit}: the player's game confirmed revision {sent[0]} after", said[0].Text);
        Assert.Contains($"{visit}: the player's game confirmed revision {sent[1]} after", said[1].Text);
        v.Pass(CharacterSync.LeavingTime + TimeSpan.FromSeconds(1));
        Assert.Empty(v.Log.With("no acknowledgement"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]  // the character joined again meanwhile
    public void A_closed_visit_without_an_acknowledgement_says_so_and_a_later_one_is_still_recorded(bool again)
    {
        using var v = new RemoteVisit();
        v.Leave();
        var visit = v.Visit;
        if (again) v.Rejoin();
        else v.Pass(CharacterSync.LeavingTime + TimeSpan.FromSeconds(1));
        v.Pass(TimeSpan.Zero);
        Assert.Contains($"{visit}: no acknowledgement from its game for revision {v.Sent[0]}", Assert.Single(v.Log.With("no acknowledgement")).Text);
        v.Ack(v.Sent[0]);
        v.Ack(v.Sent[0]);
        Assert.Contains($"{visit}: the player's game confirmed revision {v.Sent[0]} after", Assert.Single(v.Log.With("confirmed revision")).Text);
        if (again) Assert.Equal(0, v.NextConfirmed);  // not the new visit's
    }

    [Fact]
    public void The_players_game_says_when_an_update_could_not_be_written()
    {
        using var h = new InstanceHarness();
        using var s = new HostedSession();
        var backend = Backend.Current;
        var tap = new Tap();
        var path = CharacterSidecar.PathOf(s.Character.Id);
        try
        {
            Backend.Current = tap;
            var ctx = From(ReadyPeer(), NetDirection.ToClient, c => { c.RegisterJson<CharAck>(); c.RegisterJson<CharOffer>(); });
            typeof(CharacterSync).GetMethod("OnHello", Hidden)!.Invoke(null, [new CharHello(s.Character.Id, null, true, 204800, 0), ctx]);
            Directory.CreateDirectory(path);  // a file that cannot be written
            typeof(CharacterSync).GetMethod("OnUpdate", Hidden)!.Invoke(null, [new CharUpdate(s.Character.Id, 5, new(), true), ctx]);
            var line = Assert.Single(tap.With("could not be written"));
            Assert.Contains("revision 5 from the server could not be written", line.Text);
            Assert.Empty(tap.With("is on disk"));
        }
        finally
        {
            if (Directory.Exists(path)) Directory.Delete(path);
            CharacterSidecar.RetryPending();  // the bytes still waiting are written before the folder goes
            SaveWriter.Shared.Drain("test");
            Backend.Current = backend;
            CharacterSync.ResetClientHelloForTests();
        }
    }
}
