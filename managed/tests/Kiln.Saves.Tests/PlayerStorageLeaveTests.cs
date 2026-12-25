// SPDX-License-Identifier: MIT
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;

namespace Kiln;

public sealed partial class PlayerStorageStoreTests
{
    private const BindingFlags Hidden = BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static;

    /// <summary>A CharacterSync session of this machine's player (a hosted game): its sidecar is written directly.</summary>
    private sealed class HostedSession : IDisposable
    {
        private readonly string _root = Path.Combine(AppContext.BaseDirectory, "storage-leave", Guid.NewGuid().ToString("N"));
        private readonly string _oldRoot = KilnPaths.Root;
        private readonly bool _oldStarted;
        internal readonly CharacterKey Character = new(1, PlayerStorageDocumentTests.Character);
        internal readonly object Session;

        internal HostedSession()
        {
            typeof(KilnPaths).GetProperty("Root")!.SetValue(null, _root);
            var started = typeof(CharacterSync).GetField("_started", Hidden)!;
            _oldStarted = (bool)started.GetValue(null)!;
            started.SetValue(null, true);
            var type = typeof(CharacterSync).GetNestedType("Session", BindingFlags.NonPublic)!;
            Session = Activator.CreateInstance(type, Hidden, null, [Character, new EntityId(1), "hosted player"], null)!;
            type.GetField("Local", Hidden)!.SetValue(Session, true);
            type.GetField("Speaks", Hidden)!.SetValue(Session, true);
            Sessions.Clear();
            Sessions[1u] = Session;
            // closed sessions of earlier tests have this same character: a world save would still send to them
            ((System.Collections.IList)typeof(CharacterSync).GetField("Leaving", Hidden)!.GetValue(null)!).Clear();
            ((System.Collections.IList)typeof(CharacterSync).GetField("Closed", Hidden)!.GetValue(null)!).Clear();
        }

        internal static System.Collections.IDictionary Sessions =>
            (System.Collections.IDictionary)typeof(CharacterSync).GetField("Sessions", Hidden)!.GetValue(null)!;

        internal string? SidecarWitness()
        {
            var mods = CharacterSidecar.Load(Character.Id).Mods;
            return mods.TryGetValue("kiln-items", out var keys) && keys.TryGetValue("storage", out var json)
                ? JsonNode.Parse(json)!["current"]!["witness"]!.GetValue<string>() : null;
        }

        public void Dispose()
        {
            Sessions.Clear();
            SaveWriter.Shared.Drain("test");  // a hosted player's sidecar is written by the writer (saves-io)
            typeof(CharacterSync).GetField("_started", Hidden)!.SetValue(null, _oldStarted);
            typeof(KilnPaths).GetProperty("Root")!.SetValue(null, _oldRoot);
            if (Directory.Exists(_root)) Directory.Delete(_root, true);
        }
    }

    private static StorageOfferWindow WindowOf(HostedSession hosted) =>
        (StorageOfferWindow)hosted.Session.GetType().GetField("StorageWindow", Hidden)!.GetValue(hosted.Session)!;

    private static StorageOfferWindow HelloWindowOf(HostedSession hosted) =>
        (StorageOfferWindow)hosted.Session.GetType().GetField("HelloWindow", Hidden)!.GetValue(hosted.Session)!;

    /// <summary>Lets the offer window run out, one check a second (one check counts two seconds at most).</summary>
    private static void TimeOut(StorageOfferWindow window)
    {
        var from = CharacterSync.Clock();
        for (var second = 1; !window.Decided && second <= 60; second++) window.Poll(from + TimeSpan.FromSeconds(second), false);
    }

    private static NetPeer ReadyPeer() => (NetPeer)Activator.CreateInstance(typeof(NetPeer), Hidden, null, [7u], null)!;

    /// <summary>A joined client's session over 30 s (<c>seconds</c>) of checks, two a second: the seconds after the join at which a hello
    /// was put on the wire. The peer is ready from <paramref name="readyFrom"/> on.</summary>
    private static List<double> Hellos(Action<HostedSession, double>? meanwhile = null, double readyFrom = 0,
        Func<double, bool>? delivers = null, bool imports = true, bool serverOwned = false, int seconds = 30)
    {
        using var h = new InstanceHarness();
        var clock = CharacterSync.Clock;
        var sender = CharacterSync.HelloSender;
        var joined = TimeSpan.FromHours(1);
        var now = joined;
        var sent = new List<double>();
        try
        {
            InstanceHarness.Store.Storage.Native = null;  // so a session that imports no progress asks for nothing
            CharacterSync.Clock = () => now;
            CharacterSync.HelloSender = (_, hello) =>
            {
                Assert.Equal(imports, hello.Imports);
                var at = (now - joined).TotalSeconds;
                sent.Add(at);
                return delivers?.Invoke(at) ?? true;
            };
            var greet = typeof(CharacterSync).GetMethod("Greet", Hidden)!;
            var peer = ReadyPeer();
            using var hosted = new HostedSession();
            hosted.Session.GetType().GetField("ProgressAllowed")!.SetValue(hosted.Session, imports);
            if (serverOwned)  // as Tick does at the join of a character created here with a profile that keeps mod data
            {
                hosted.Session.GetType().GetField("ServerOwned")!.SetValue(hosted.Session, true);
                hosted.Session.GetType().GetField("ImportRule")!.SetValue(hosted.Session, new PartRule(PartMode.Keep));
                WindowOf(hosted).Poll(now, true);
            }
            for (var check = 0; check <= seconds * 2; check++)
            {
                var at = check * 0.5;
                now = joined + TimeSpan.FromSeconds(at);
                meanwhile?.Invoke(hosted, at);
                WindowOf(hosted).Poll(now, false);  // as in Tick: the windows first, then the hello
                if (serverOwned) HelloWindowOf(hosted).Poll(now, false);
                if (at >= readyFrom) greet.Invoke(null, [hosted.Session, peer]);
            }
            return sent;
        }
        finally
        {
            CharacterSync.Clock = clock;
            CharacterSync.HelloSender = sender;
        }
    }

    // kiln.net can report a hello sent and still drop it, so it is repeated until the client's offer is here.
    [Fact]
    public void A_hello_is_sent_again_every_three_seconds_until_the_offer_or_the_end_of_the_window()
    {
        Assert.Equal<double>([0, 3, 6, 9, 12], Hellos());
        Assert.Equal<double>([0, 3], Hellos(meanwhile: (hosted, at) =>
        {
            if (at == 4) hosted.Session.GetType().GetField("Offered")!.SetValue(hosted.Session, true);
        }));
    }

    // Its storage window is decided at the join, but the mod data its profile keeps is asked for at this one join only.
    [Fact]
    public void A_server_owned_characters_hello_is_repeated_for_the_same_fifteen_seconds()
    {
        Assert.Equal<double>([0, 3, 6, 9, 12], Hellos(serverOwned: true));
        Assert.Equal<double>([0], Hellos(serverOwned: true, imports: false));
        Assert.Equal<double>([5, 8, 11, 14], Hellos(serverOwned: true, readyFrom: 5));  // a channel that opens late
        Assert.Equal<double>([20], Hellos(serverOwned: true, readyFrom: 20));
    }

    // A frozen server must not spend a server-owned character's 15-second hello repeat window while it is stalled.
    [Fact]
    public void A_frozen_server_does_not_use_up_a_server_owned_characters_hello_window()
    {
        using var h = new InstanceHarness();
        var clock = CharacterSync.Clock;
        var sender = CharacterSync.HelloSender;
        var joined = TimeSpan.FromHours(1);
        var now = joined;
        var sent = new List<double>();
        try
        {
            InstanceHarness.Store.Storage.Native = null;
            CharacterSync.Clock = () => now;
            CharacterSync.HelloSender = (_, _) => { sent.Add((now - joined).TotalSeconds); return true; };
            var greet = typeof(CharacterSync).GetMethod("Greet", Hidden)!;
            var peer = ReadyPeer();
            using var hosted = new HostedSession();
            hosted.Session.GetType().GetField("ProgressAllowed")!.SetValue(hosted.Session, true);
            hosted.Session.GetType().GetField("ServerOwned")!.SetValue(hosted.Session, true);
            hosted.Session.GetType().GetField("ImportRule")!.SetValue(hosted.Session, new PartRule(PartMode.Keep));
            WindowOf(hosted).Poll(now, true);

            // t = 0: first hello goes out
            HelloWindowOf(hosted).Poll(now, false);
            greet.Invoke(null, [hosted.Session, peer]);

            // Server stalls for 20 seconds (past raw 15 s): only CheckLimit (2 s) is counted against HelloWindow.
            for (var check = 0; check <= 30; check++)
            {
                now = joined + TimeSpan.FromSeconds(20 + check * 0.5);
                HelloWindowOf(hosted).Poll(now, false);
                greet.Invoke(null, [hosted.Session, peer]);
            }

            Assert.Equal<double>([0, 20, 23, 26, 29, 32], sent);
        }
        finally
        {
            CharacterSync.Clock = clock;
            CharacterSync.HelloSender = sender;
        }
    }

    [Fact]
    public void A_hello_that_asks_for_no_offer_goes_out_once()
    {
        Assert.Equal<double>([0], Hellos(imports: false));
        Assert.Equal<double>([0, 0.5, 1], Hellos(imports: false, delivers: at => at >= 1));
    }

    [Fact]
    public void A_hello_that_did_not_go_out_is_tried_again_only_while_the_offer_window_is_open()
    {
        Assert.Equal<double>([0, 0.5, 1, 4, 7, 10, 13], Hellos(delivers: at => at >= 1));
        // A peer ready only after the window closed still gets its hello (the client's progress travels with the offer): one.
        Assert.Equal<double>([20], Hellos(readyFrom: 20));
        Assert.Equal<double>([20], Hellos(readyFrom: 20, delivers: _ => false));
    }

    // A client that got the hello twice offers twice. The first offer decides; the second changes nothing.
    [Fact]
    public void A_second_offer_changes_nothing()
    {
        using var h = new InstanceHarness();
        var persist = new Persist { JoinWitness = "elsewhere" };
        var store = InstanceHarness.Store.Storage;
        store.Native = persist;
        try
        {
            using var hosted = new HostedSession();
            hosted.Session.GetType().GetField("Local")!.SetValue(hosted.Session, false);  // a joined client: it offers
            var channel = (NetChannel)Activator.CreateInstance(typeof(NetChannel), Hidden, null, ["kiln:character", "1", false, null, 256 * 1024], null)!;
            channel.RegisterJson<CharResult>();
            var peer = ReadyPeer();  // never connected here, so no answer leaves the process
            typeof(NetPeer).GetProperty(nameof(NetPeer.Player))!.SetValue(peer, new EntityId(1));
            var ctx = (NetContext)Activator.CreateInstance(typeof(NetContext), Hidden, null, [channel, peer, NetDirection.ToServer], null)!;
            var onOffer = typeof(CharacterSync).GetMethod("OnOffer", Hidden)!;
            void Offer(long revision, string kills, int slot)
            {
                var mods = new Dictionary<string, Dictionary<string, JsonElement>>
                {
                    ["sword-mod"] = new() { ["kills"] = JsonDocument.Parse(kills).RootElement },
                    ["kiln-items"] = new() { ["storage"] = JsonDocument.Parse(PlayerStorageDocumentTests.Doc("elsewhere", 20, slot: slot).Write(8)).RootElement },
                };
                onOffer.Invoke(null, [new CharOffer(hosted.Character.Id, revision, mods), ctx]);
            }
            string Kills() => CharacterStore.Snapshot(hosted.Character)["sword-mod"]["kills"];
            object? Field(string name) => hosted.Session.GetType().GetField(name)!.GetValue(hosted.Session);

            Offer(1, "5", slot: 1);
            var acked = Field("Acked");
            var storage = Field("StorageOffer");
            var restored = persist.Restored;
            Assert.Equal(1, CharacterStore.RevisionOf(hosted.Character));
            Assert.Equal("5", Kills());
            Assert.NotNull(restored);

            Offer(2, "900", slot: 5);
            Assert.Equal(1, CharacterStore.RevisionOf(hosted.Character));
            Assert.Equal("5", Kills());
            Assert.Same(acked, Field("Acked"));
            Assert.Same(storage, Field("StorageOffer"));
            Assert.Same(restored, persist.Restored);
        }
        finally { store.Native = null; }
    }

    [Fact]
    public void A_closed_sessions_storage_is_followed_for_120_seconds()
    {
        using var h = new InstanceHarness();
        var leaving = (System.Collections.IList)typeof(CharacterSync).GetField("Leaving", Hidden)!.GetValue(null)!;
        var store = InstanceHarness.Store.Storage;
        var clock = CharacterSync.Clock;
        var now = TimeSpan.FromHours(1);
        leaving.Clear();
        store.Native = new Persist();
        try
        {
            CharacterSync.Clock = () => now;
            using var hosted = new HostedSession();
            typeof(CharacterSync).GetMethod("Close", Hidden)!.Invoke(null, [hosted.Session]);
            HostedSession.Sessions.Clear();
            now += TimeSpan.FromSeconds(120);
            CharacterSync.DropExpiredLeaving();
            Assert.Single(leaving);
            now += TimeSpan.FromMilliseconds(1);
            CharacterSync.DropExpiredLeaving();
            Assert.Empty(leaving);
        }
        finally
        {
            CharacterSync.Clock = clock;
            leaving.Clear();
            store.Native = null;
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(40)] // a new character joins at a world save, long into its session, while the writer is busy with it
    public void A_restore_still_waiting_after_30_seconds_says_what_it_waits_for_once(int secondsInSession)
    {
        using var h = new InstanceHarness();
        var persist = new Persist();
        var store = InstanceHarness.Store.Storage;
        var clock = CharacterSync.Clock;
        var now = TimeSpan.FromHours(1);
        var hook = WorldStore.IoHook;
        var backend = Backend.Current;
        try
        {
            store.Native = persist;
            store.Join(new CharacterKey(1, PlayerStorageDocumentTests.Character), new EntityId(1), "join", null, true);
            h.Save(1);
            WorldStore.IoHook = op =>
            {
                if (op == "list") throw new IOException("listing busy");
            };
            h.Restart(1, new FakeInstanceWorld(), tick: false);
            Assert.True(InstanceHarness.Store.LoadDeferred);
            store.Native = persist;
            CharacterSync.Clock = () => now;
            using var hosted = new HostedSession();
            var first = now + TimeSpan.FromSeconds(secondsInSession);
            now = first;
            WindowOf(hosted).Offer();
            var tap = new LogTap(backend);
            Backend.Current = tap;
            var restore = typeof(CharacterSync).GetMethod("RestoreStorage", Hidden)!;
            int Said()
            {
                lock (tap.Lines) return tap.Lines.Count(l => l.Contains("still not restored", StringComparison.Ordinal));
            }
            restore.Invoke(null, [hosted.Session]);
            now = first + TimeSpan.FromSeconds(29.9);
            restore.Invoke(null, [hosted.Session]);
            Assert.Equal(0, Said());
            now = first + TimeSpan.FromSeconds(30);
            restore.Invoke(null, [hosted.Session]);
            now = first + TimeSpan.FromSeconds(60);
            restore.Invoke(null, [hosted.Session]);
            Assert.Equal(1, Said());
            lock (tap.Lines)
                Assert.Contains(tap.Lines, l => l.Contains("hosted player character", StringComparison.Ordinal)
                    && l.Contains("the world's mod data is not read yet", StringComparison.Ordinal));
        }
        finally
        {
            Backend.Current = backend;
            WorldStore.IoHook = hook;
            CharacterSync.Clock = clock;
            store.Native = null;
        }
    }

    [Fact]
    public void A_new_character_in_a_deleted_ones_place_starts_empty_and_leaves_the_old_copy()
    {
        using var h = new InstanceHarness();
        var persist = new Persist();
        var store = InstanceHarness.Store.Storage;
        store.Native = persist;
        try
        {
            // The same account, character slot and player entity; only the character's own id differs.
            var entity = new EntityId(1);
            var deleted = new CharacterKey(1, PlayerStorageDocumentTests.Character);
            var made = new CharacterKey(1, Guid.Parse("00000000-0000-4000-8000-000000000129"));
            string? Stored(CharacterKey key) =>
                InstanceHarness.Store.FindBundle(PlayerStorageStore.Prefix + key.Text)?.Keys["storage"].Json;
            store.Join(deleted, entity, "join", PlayerStorageDocumentTests.Doc("join", 1).Write(8), true);
            h.Save(1);
            var old = Stored(deleted);
            Assert.NotNull(old);

            persist.Restored = null;
            Assert.Null(store.Join(made, entity, "saved", null, true)); // even with the witness of the old one's save
            Assert.NotNull(persist.Restored);
            Assert.Empty(persist.Restored);
            persist.Frozen = new("made", EmptyBag());
            h.Save(2);
            Assert.Equal(old, Stored(deleted));
            Assert.NotEqual(old, Stored(made));

            // A renamed character keeps its id, and with it its storage.
            persist.Restored = null;
            Assert.True(store.Join(deleted, entity, "saved", null, true, name: "Renamed")!.Paired);
            Assert.NotEmpty(persist.Restored!["mod:bag"]!["records"]!.AsArray());
        }
        finally { store.Native = null; }
    }

    [Fact]
    public void The_final_save_of_a_closing_hosted_world_reaches_the_players_sidecar()
    {
        // The game client closes its hosted world: Kiln.Saves closes the character sessions first, then drains the
        // world's last events, whose world-written event commits the final save (with the last storage capture).
        using var h = new InstanceHarness();
        using var hosted = new HostedSession();
        var persist = new Persist();
        var store = InstanceHarness.Store.Storage;
        store.Native = persist;
        try
        {
            store.Join(hosted.Character, new EntityId(1), "join", null, true, local: true);
            h.Save(1);
            CharacterSync.OnWorldSaving(SaveReason.Request);
            Assert.Equal("saved", hosted.SidecarWitness());
            persist.Frozen = new("final", PlayerStorageDocumentTests.Storages(2));
            h.StageOnly(2);                       // the game's shutdown save captured storage with the character
            CharacterSync.OnWorldClosing();       // sessions close before the world's last events are drained
            InstanceHarness.Store.Commit(2, 1002, SaveReason.Shutdown);
            InstanceHarness.Written();
            CharacterSync.OnWorldSaving(SaveReason.Shutdown);
            Assert.Equal("final", hosted.SidecarWitness());
            // The final carried update was merged AFTER OnWorldClosing. Closing the store must forget that one too.
            InstanceHarness.Store.CloseWorld();
            var path = CharacterSidecar.PathOf(hosted.Character.Id);
            var restored = JsonNode.Parse(File.ReadAllBytes(path))!.AsObject();
            restored["revision"] = 1234;
            File.WriteAllText(path, restored.ToJsonString());
            Assert.True(CharacterSidecar.Load(hosted.Character.Id).Revision == 1234,
                "error the post-close final update stayed cached into the next world");
        }
        finally { store.Native = null; }
    }

    [Fact]
    public void A_hosted_players_save_writes_its_sidecar_off_the_tick_thread()
    {
        // saves-io: the hosted world's own player had its sidecar read twice, copied and written with a forced write on the
        // tick thread at every save (twice per save), most of a 205 ms tick on a slow disk. The tick thread now only merges;
        // Kiln.Saves' writer writes the file (written through, not forced), and a read sees the new contents at once.
        using var h = new InstanceHarness();
        using var hosted = new HostedSession();
        var persist = new Persist();
        var store = InstanceHarness.Store.Storage;
        store.Native = persist;
        var hook = WorldStore.IoHook;
        using var disk = new ManualResetEventSlim();
        try
        {
            store.Join(hosted.Character, new EntityId(1), "join", null, true, local: true);
            h.Save(1);
            CharacterSync.OnWorldSaving(SaveReason.Request);  // the first save of the session reads the file once
            Assert.True(SaveWriter.Shared.Drain("test"), "error the writer did not write the first sidecar");
            persist.Frozen = new("second", PlayerStorageDocumentTests.Storages(2));
            h.Save(2);
            var tick = Environment.CurrentManagedThreadId;
            var onTick = new List<string>();
            WorldStore.IoHook = op =>
            {
                if (Environment.CurrentManagedThreadId == tick)
                    lock (onTick) onTick.Add(op);
                else
                    disk.Wait(TimeSpan.FromSeconds(30));  // a disk that does not answer yet
            };
            var through = WorldStore.FilesThrough;
            var forced = WorldStore.FilesForced;
            CharacterSync.OnWorldSaving(SaveReason.Autosave);
            CharacterSync.OnWorldSaving(SaveReason.Autosave);  // the world-written event pushes again: nothing new
            Assert.True(onTick.Count == 0, "error the tick thread did file work: " + string.Join(", ", onTick));
            Assert.Equal("second", hosted.SidecarWitness());   // read while the writer still waits for the disk
            Assert.Empty(onTick);
            disk.Set();
            Assert.True(SaveWriter.Shared.Drain("test"), "error the writer did not write the sidecar");
            var file = JsonNode.Parse(File.ReadAllBytes(CharacterSidecar.PathOf(hosted.Character.Id)))!;
            Assert.Equal("second", JsonNode.Parse(file["mods"]!["kiln-items"]!["storage"]!.ToJsonString())!["current"]!["witness"]!.GetValue<string>());
            Assert.True(WorldStore.FilesThrough > through, "error the sidecar was not written through");
            Assert.Equal(forced, WorldStore.FilesForced);  // no FlushFileBuffers for it (other tests force their own files)
        }
        finally
        {
            WorldStore.IoHook = hook;
            disk.Set();
            store.Native = null;
        }
    }

    [Fact]
    public void An_unchanged_hosted_save_retries_a_failed_sidecar_write()
    {
        using var h = new InstanceHarness();
        using var hosted = new HostedSession();
        var persist = new Persist();
        var store = InstanceHarness.Store.Storage;
        store.Native = persist;
        var hook = WorldStore.IoHook;
        try
        {
            store.Join(hosted.Character, new EntityId(1), "join", null, true, local: true);
            h.Save(1);
            CharacterSync.OnWorldSaving(SaveReason.Request);
            Assert.True(SaveWriter.Shared.Drain("test"));
            persist.Frozen = new("second", PlayerStorageDocumentTests.Storages(2));
            h.Save(2);
            WorldStore.IoHook = op => { if (op == "rename") throw new IOException("temporarily locked sidecar"); };
            CharacterSync.OnWorldSaving(SaveReason.Request);
            Assert.True(SaveWriter.Shared.Drain("test"));
            WorldStore.IoHook = hook;
            CharacterSync.OnWorldSaving(SaveReason.Request); // no new changes: Acked already equals the snapshot
            Assert.True(SaveWriter.Shared.Drain("test"));
            var file = JsonNode.Parse(File.ReadAllBytes(CharacterSidecar.PathOf(hosted.Character.Id)))!;
            var witness = file["mods"]!["kiln-items"]!["storage"]!["current"]!["witness"]!.GetValue<string>();
            Assert.True(witness == "second", "error the unchanged save never retried the failed sidecar write");
        }
        finally
        {
            WorldStore.IoHook = hook;
            store.Native = null;
        }
    }

    [Fact]
    public void The_shutdown_written_event_waits_for_the_final_sidecar_not_only_the_world_manifest()
    {
        using var h = new InstanceHarness();
        using var hosted = new HostedSession();
        var persist = new Persist();
        var store = InstanceHarness.Store.Storage;
        store.Native = persist;
        var hook = WorldStore.IoHook;
        using var reached = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        Task? unblock = null;
        try
        {
            store.Join(hosted.Character, new EntityId(1), "join", null, true, local: true);
            h.Save(1);
            CharacterSync.OnWorldSaving(SaveReason.Request);
            Assert.True(SaveWriter.Shared.Drain("test"));
            using var native = new FakeSavesTable();
            persist.Frozen = new("final", PlayerStorageDocumentTests.Storages(2));
            h.StageOnly(2);
            InstanceHarness.Written();
            // Confirmation 2 does no pruning; this read is the sidecar's Readable check.
            WorldStore.IoHook = op =>
            {
                if (op != "read") return;
                reached.Set();
                release.Wait(TimeSpan.FromSeconds(10));
            };
            unblock = Task.Run(() =>
            {
                reached.Wait(TimeSpan.FromSeconds(10));
                // the read goes on only once the shutdown waits for the writer
                while (!release.IsSet && !SaveWriter.Shared.Awaited) Thread.Sleep(1);
                release.Set();
            });
            typeof(SavesRuntime).GetMethod("Dispatch", Hidden)!.Invoke(null,
                [new SavesNative.Event { Kind = SavesNative.EvWritten, Revision = 2, WorldUnix = 1002, Reason = (uint)SaveReason.Shutdown }]);
            Assert.True(reached.Wait(TimeSpan.FromSeconds(10)), "error the final sidecar was never queued");
            Assert.True(SaveWriter.Shared.Idle, "error shutdown returned with the final sidecar still writing");
            var file = JsonNode.Parse(File.ReadAllBytes(CharacterSidecar.PathOf(hosted.Character.Id)))!;
            Assert.Equal("final", file["mods"]!["kiln-items"]!["storage"]!["current"]!["witness"]!.GetValue<string>());
        }
        finally
        {
            WorldStore.IoHook = hook;
            release.Set();
            unblock?.Wait();
            SaveWriter.Shared.Drain("test");
            store.Native = null;
        }
    }

    [Fact]
    public void A_late_leave_save_reaches_the_player_after_the_session_closed()
    {
        // The player leaves: CharacterSync sees them leaving and closes the session; the game's leave save (and the
        // storage captured with it) commits after that.
        using var h = new InstanceHarness();
        using var hosted = new HostedSession();
        var persist = new Persist();
        var store = InstanceHarness.Store.Storage;
        store.Native = persist;
        try
        {
            store.Join(hosted.Character, new EntityId(1), "join", null, true, local: true);
            h.Save(1);
            CharacterSync.OnWorldSaving(SaveReason.Request);
            var close = typeof(CharacterSync).GetMethod("Close", Hidden)!;
            close.Invoke(null, [hosted.Session]);
            HostedSession.Sessions.Clear();
            persist.Frozen = new("leave", PlayerStorageDocumentTests.Storages(3));
            h.Save(2);
            CharacterSync.OnWorldSaving(SaveReason.PlayerLeft);
            Assert.Equal("leave", hosted.SidecarWitness());
        }
        finally { store.Native = null; }
    }
}

public sealed partial class PlayerStorageStoreTests
{
    [Fact]
    public void A_leave_save_the_gone_player_never_got_leaves_the_progress_revision_alone()
    {
        // A remote player left: their connection is gone when the game's leave save commits, so its storage cannot reach
        // them. This server's counter must stay where the player's sidecar is: raised, it would tie the first update of
        // the next server they play on, and back here this server's older progress would win (Decide keeps it on a tie).
        using var h = new InstanceHarness();
        using var remote = new HostedSession();
        remote.Session.GetType().GetField("Local", Hidden)!.SetValue(remote.Session, false);
        var leaving = (System.Collections.IList)typeof(CharacterSync).GetField("Leaving", Hidden)!.GetValue(null)!;
        leaving.Clear();
        var persist = new Persist();
        var store = InstanceHarness.Store.Storage;
        store.Native = persist;
        try
        {
            store.Join(remote.Character, new EntityId(1), "join", null, true);
            h.Save(1);
            CharacterSync.OnWorldSaving(SaveReason.Request);
            typeof(CharacterSync).GetMethod("Close", Hidden)!.Invoke(null, [remote.Session]);
            HostedSession.Sessions.Clear();
            Assert.Single(leaving);
            var before = CharacterStore.RevisionOf(remote.Character);
            persist.Frozen = new("leave", PlayerStorageDocumentTests.Storages(3));
            h.Save(2);
            CharacterSync.OnWorldSaving(SaveReason.PlayerLeft);
            Assert.Equal(before, CharacterStore.RevisionOf(remote.Character));
            // the server keeps the leave pair for the next join
            Assert.Equal("leave", PlayerStorageDocument.Read(store.Carried(remote.Character)!, remote.Character.Id).Data["current"]!["witness"]!.GetValue<string>());
        }
        finally
        {
            leaving.Clear();
            store.Native = null;
        }
    }

    [Fact]
    public void A_late_offer_after_the_join_timeout_never_swaps_live_storage_and_its_pairs_are_kept()
    {
        // The player's offer came after the 15-second window: storage was restored from this server's copy. The late copy
        // must not replace live storage, but this server's next carried update replaces the player's sidecar value, so the
        // late copy's pairs ride on as history instead of disappearing (it may be the only copy, e.g. of a deleted world).
        using var h = new InstanceHarness();
        var persist = new Persist { JoinWitness = "elsewhere" };
        var store = InstanceHarness.Store.Storage;
        store.Native = persist;
        try
        {
            var character = new CharacterKey(1, PlayerStorageDocumentTests.Character);
            InstanceHarness.Store.GetBundleRaw(PlayerStorageStore.Prefix + character.Text, "kiln-items").Keys["storage"] =
                new WorldStore.Slot { Json = PlayerStorageDocumentTests.Doc("server", 10, slot: 1).Write(32) };
            var type = typeof(CharacterSync).GetNestedType("Session", BindingFlags.NonPublic)!;
            var session = Activator.CreateInstance(type, Hidden, null, [character, new EntityId(1), "late player"], null)!;
            var window = (StorageOfferWindow)type.GetField("StorageWindow", Hidden)!.GetValue(session)!;
            TimeOut(window);
            Assert.True(window.TimedOut);
            typeof(CharacterSync).GetMethod("RestoreStorage", Hidden)!.Invoke(null, [session]);   // server copy only
            var restored = persist.Restored!.ToJsonString();
            var late = PlayerStorageDocumentTests.Doc("elsewhere", 20, slot: 5);                  // pairs with the character
            var offered = new Dictionary<string, Dictionary<string, string>> { ["kiln-items"] = new() { ["storage"] = late.Write(8) } };
            typeof(CharacterSync).GetMethod("Decide", Hidden)!.Invoke(null, [session, 1L, offered]);
            Assert.Equal(restored, persist.Restored!.ToJsonString());                             // no live swap
            h.Save(1);
            var carried = PlayerStorageDocument.Read(store.Carried(character)!, character.Id);
            var kept = carried.Data["history"]!.AsArray().OfType<JsonObject>().Single(p => p["witness"]!.GetValue<string>() == "elsewhere");
            Assert.Equal(5, kept["storages"]!["mod:bag"]!["records"]![0]!["s"]!.GetValue<int>());
            Assert.Contains(store.Read(character)!.Data["history"]!.AsArray().OfType<JsonObject>(), p => p["witness"]!.GetValue<string>() == "elsewhere");
        }
        finally { store.Native = null; }
    }
}
