// SPDX-License-Identifier: MIT
// The index behind WorldFinds (since 1.0): every placed entity of the world scene, kept compactly (20 bytes each; about
// 1.6 million of them, some 32 MB). It exists only once a mod asks WorldFinds something: a server without such a mod reads
// and keeps nothing more than before. Its own background thread reads the scene one chunk at a time, the areas asked about
// first, and the rest once the world progress index (WorldIndex.cs, whose templates and route it shares) has finished.
using System.Collections.Concurrent;

namespace Kiln;

internal static class PlacedIndex
{
    /// <summary>One placed entity: its template (an index into <see cref="Templates"/>), scene loot id and position
    /// (16.16 fixed point, as the game data stores it).</summary>
    internal readonly record struct Record(int Template, uint LootId, uint X, uint Y, uint Z)
    {
        public WorldPosition Position => new(X / Scale, Y / Scale, Z / Scale);
    }

    /// <summary>A chunk's placed entities, or why it did not read (then an ask reads it again from RetryAt on).</summary>
    internal sealed record Chunk(Record[] Items, string? Error = null, long RetryAt = 0);

    private const double Scale = 65536.0;
    private static readonly TimeSpan ChunkRetry = TimeSpan.FromSeconds(30);

    internal static readonly ConcurrentDictionary<int, Chunk> Chunks = new();
    private static readonly ConcurrentQueue<int> Asked = new();   // chunks read before the next in line
    private static readonly object Gate = new();
    private static readonly Dictionary<Guid, int> TemplateIndices = [];
    private static TemplateData[] _templates = [];
    private static Thread? _thread;
    private static int _next;                                     // the sequential pass's next chunk
    private static volatile WorldIndexState _state;
    private static volatile bool _stop;

    /// <summary>The templates the records index into. A snapshot: it only grows.</summary>
    internal static TemplateData[] Templates => Volatile.Read(ref _templates);

    internal static WorldIndexState State => _state;

    /// <summary>Starts the index (and the world progress index it builds on). Any thread; never waits.</summary>
    internal static void EnsureStarted()
    {
        WorldIndex.EnsureStarted();
        if (_state is WorldIndexState.Ready or WorldIndexState.Failed && Asked.IsEmpty) return;
        lock (Gate)
        {
            if (_thread is not null) return;
            if (_state == WorldIndexState.NotStarted) _state = WorldIndexState.Building;
            _thread = new Thread(Run) { IsBackground = true, Name = "kiln world finds", Priority = ThreadPriority.BelowNormal };
            _thread.Start();
        }
    }

    /// <summary>Waits until every chunk is read (or the index failed). For callers off the tick thread.</summary>
    internal static bool Wait(TimeSpan timeout)
    {
        EnsureStarted();
        var endless = timeout == Timeout.InfiniteTimeSpan || timeout.TotalMilliseconds > int.MaxValue;
        var until = endless ? long.MaxValue : Environment.TickCount64 + (long)Math.Max(0, timeout.TotalMilliseconds);
        while (_state == WorldIndexState.Building && Environment.TickCount64 < until) Thread.Sleep(20);
        return _state == WorldIndexState.Ready;
    }

    /// <summary>Asks for a chunk: true while it is not read yet (the thread takes it next). Any thread; never reads.</summary>
    internal static bool Pending(int part)
    {
        if (Chunks.TryGetValue(part, out var c))
        {
            if (c.Error is not null && Environment.TickCount64 >= c.RetryAt) Asked.Enqueue(part);
            return false;
        }
        if (_state == WorldIndexState.Failed) return false;
        Asked.Enqueue(part);
        return true;
    }

    private static void Run()
    {
        try
        {
            while (!_stop)
            {
                // the places are listed once the route and the scene are chosen
                if (WorldIndex.PlacesState == WorldIndexState.Building) { Thread.Sleep(20); continue; }
                if (WorldIndex.PlacesState != WorldIndexState.Ready || WorldIndex.Scene is not { Width: > 0 } scene)
                {
                    _state = WorldIndexState.Failed;
                    Asked.Clear();
                    break;
                }
                if (Asked.TryDequeue(out var part))
                {
                    if (part >= 0 && part <= scene.Global && Wanted(part)) Read(part);
                    continue;
                }
                if (_next > scene.Global)
                {
                    _state = WorldIndexState.Ready;
                    break;
                }
                // the whole pass waits for the world progress scan, which has read the templates by then
                if (WorldIndex.BossesState == WorldIndexState.Building) { Thread.Sleep(20); continue; }
                part = _next++;
                if (Wanted(part)) Read(part);
            }
        }
        catch (Exception e)
        {
            WorldIndex.Problem($"world finds: {e.GetType().Name}: {e.Message}");
            _state = WorldIndexState.Failed;
            Asked.Clear();
        }
        finally
        {
            lock (Gate) _thread = null;
        }
    }

    private static bool Wanted(int part) =>
        !Chunks.TryGetValue(part, out var c) || (c.Error is not null && Environment.TickCount64 >= c.RetryAt);

    private static void Read(int part)
    {
        try
        {
            var placements = WorldIndex.EveryPlacement(part);
            var records = new Record[placements.Count];
            var n = 0;
            foreach (var p in placements)
            {
                if (WorldIndex.TemplateOf(p.Template) is not { } t) continue;
                records[n++] = new Record(Register(t), p.LootId, Fixed(p.Position.X), Fixed(p.Position.Y), Fixed(p.Position.Z));
            }
            if (n != records.Length) Array.Resize(ref records, n);
            Chunks[part] = new(records);
        }
        catch (Exception e) when (e is InvalidDataException or ArgumentException)
        {
            var msg = $"chunk {part} of the world scene did not read: {e.Message}";
            Chunks[part] = new([], msg, Environment.TickCount64 + (long)ChunkRetry.TotalMilliseconds);
            WorldIndex.Problem(msg);
        }
    }

    private static uint Fixed(double metres) => (uint)Math.Clamp(Math.Round(metres * Scale), 0, uint.MaxValue);

    private static int Register(TemplateData t)
    {
        if (TemplateIndices.TryGetValue(t.Guid, out var i)) return i;   // only the index thread registers
        var now = _templates;
        var next = new TemplateData[now.Length + 1];
        now.CopyTo(next, 0);
        next[now.Length] = t;
        Volatile.Write(ref _templates, next);                           // before any chunk that names it is published
        return TemplateIndices[t.Guid] = now.Length;
    }

    /// <summary>Tests: ends the thread and forgets everything. No lookup may be running.</summary>
    internal static void Reset()
    {
        _stop = true;
        Thread? thread;
        lock (Gate) thread = _thread;
        thread?.Join();
        _stop = false;
        _thread = null;
        _state = WorldIndexState.NotStarted;
        _next = 0;
        Chunks.Clear();
        Asked.Clear();
        TemplateIndices.Clear();
        _templates = [];
    }
}
