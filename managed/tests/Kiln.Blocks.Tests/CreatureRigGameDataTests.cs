// SPDX-License-Identifier: MIT
using System.IO.Compression;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;
using Xunit;

namespace Kiln.BlockTests;

/// <summary>Every animation graph of the game under a GUID of its own, as a mod's copy is, read by Kiln's own reader
/// (CreatureRigSlots over ReflectedResources: only the two native tables are stand-ins, over the game's bytes and its own type
/// records) and compared with tools/kfc's reader and with the generated table. KILN_RIGS_RAW names the file that
/// <c>creature_points.py --raw</c> writes from a client's or a server's data; without it the test is skipped.</summary>
[Collection("CreatureRigSlots")]
public sealed class CreatureRigGameDataTests
{
    [Fact]
    public void ACopyOfEachOfTheGamesGraphsHasThePointsOfTheTable()
    {
        var file = Environment.GetEnvironmentVariable("KILN_RIGS_RAW");
        if (string.IsNullOrEmpty(file) || !File.Exists(file))
            Assert.Skip("KILN_RIGS_RAW is not set (the game's own bytes, written by tools/kfc/creature_points.py --raw, never committed)");
        using var zip = ZipFile.OpenRead(file);
        var rigs = JsonNode.Parse(Bytes(zip, "rigs.json"))!.AsObject();
        using var game = new RigGame(JsonNode.Parse(Bytes(zip, "types.json"))!.AsArray());
        CreatureRigSlots.Reset();
        var (tested, wrong, slowest) = (0, new List<string>(), TimeSpan.Zero);
        try
        {
            foreach (var (name, row) in rigs)
            {
                var (graph, skeleton) = (new Guid(name), new Guid(row!["skeleton"]!.GetValue<string>()));
                var copy = Guid.NewGuid();
                game.Serve(copy, "keen::anim_graph::runtime_graph::AnimationGraphResource2_0", Bytes(zip, $"graphs/{name}"));
                game.Serve(skeleton, "keen::ModelHierarchyResource", Bytes(zip, $"skeletons/{skeleton:D}"));
                var from = System.Diagnostics.Stopwatch.GetTimestamp();
                var (read, why) = CreatureRigSlots.Read(copy);
                var took = System.Diagnostics.Stopwatch.GetElapsedTime(from);
                if (tested++ > 0 && took > slowest) slowest = took;  // the first one also loads the types
                if (read is not { Broken: null }) wrong.Add($"{name}: {read?.Broken ?? why}");
                else if (!read.Joints.SequenceEqual(row["slots"]!.AsArray().Select(j => j!.GetValue<long>()))) wrong.Add($"{name}: other joints");
                else if (read.JointCount != row["jointCount"]!.GetValue<int>()) wrong.Add($"{name}: {read.JointCount} joints");
                // the client has one graph more than the table, which holds what both sides have
                else if (CreatureRigs.Slots.TryGetValue(graph, out var stock) &&
                    (CreatureRigSlots.Of(copy) != stock ||
                     !CreatureVisuals.Names(copy, ulong.MaxValue, null).SequenceEqual(CreatureVisuals.Names(graph, ulong.MaxValue, null))))
                    wrong.Add($"{name}: 0x{CreatureRigSlots.Of(copy):x}, not 0x{stock:x}");
            }
        }
        finally
        {
            CreatureRigSlots.Reset();
        }
        TestContext.Current.TestOutputHelper?.WriteLine($"{tested} graphs, {wrong.Count} wrong, the slowest read {slowest.TotalMilliseconds:0.00} ms");
        Assert.Empty(wrong);
        Assert.Empty(CreatureRigs.Slots.Keys.Where(k => !rigs.ContainsKey(k.ToString("D"))));
    }

    private static byte[] Bytes(ZipArchive zip, string name)
    {
        using var from = (zip.GetEntry(name) ?? throw new FileNotFoundException(name)).Open();
        using var to = new MemoryStream();
        from.CopyTo(to);
        return to.ToArray();
    }

    /// <summary>kiln.types over a dump of the game's type records (tools/kfc's refl.py keeps them as they are) and the reads of
    /// kiln.assets over served bytes. What it allocates is kept: GameTypes remembers types by handle for the process.</summary>
    private sealed unsafe class RigGame : IKilnBackend, IDisposable
    {
        private sealed record Meta(NativeStr Name, JsonNode Row, (NativeStr Name, nint Type, ulong Offset)[] Fields, (NativeStr Name, long Value)[] Values);

        private static readonly Dictionary<string, nint> Handles = new(StringComparer.Ordinal);
        private static readonly Dictionary<nint, Meta> Types = [];
        private static readonly Dictionary<ResourceId, (nint At, int Length)> Resources = [];
        private readonly IKilnBackend _previous = Backend.Current;
        private readonly TypesNative.Table* _types = Zeroed<TypesNative.Table>();
        private readonly ResourceStore.TableReads* _assets = Zeroed<ResourceStore.TableReads>();

        internal RigGame(JsonArray types)
        {
            Resources.Clear();
            foreach (var t in types) Handles[(string)t!["name"]!] = (nint)NativeMemory.AllocZeroed(16);
            foreach (var t in types)
                Types[Handles[(string)t!["name"]!]] = new(Text((string)t["name"]!), t,
                    (t["fields"]?.AsArray() ?? []).Select(f => (Text((string)f!["name"]!), Of((string?)f["type"]), f["offset"]!.GetValue<ulong>())).ToArray(),
                    (t["values"]?.AsArray() ?? []).Select(v => (Text((string)v!["name"]!), unchecked((long)v["value"]!.GetValue<ulong>()))).ToArray());
            _types->Header = new ServiceHeader { Size = (uint)sizeof(TypesNative.Table), Version = 1 };
            _types->TypeCount = &Count;
            _types->TypeByName = &Find;
            _types->TypeInfo = &Info;
            _types->TypeField = &Field;
            _types->TypeEnum = &Value;
            _assets->Front.Header = new ServiceHeader { Size = (uint)sizeof(ResourceStore.TableReads), Version = 1 };
            _assets->Front.ResourceRead = &Read;
            _assets->ResourceData = &Data;
            Backend.Current = this;
        }

        internal void Serve(Guid guid, string type, byte[] bytes)
        {
            var at = (nint)NativeMemory.Alloc((nuint)bytes.Length);
            bytes.CopyTo(new Span<byte>((void*)at, bytes.Length));
            Resources[new(guid, (uint)Types[Handles[type]].Row["hash"]!.GetValue<long>(), 0)] = (at, bytes.Length);
        }

        public string Version => _previous.Version;
        public bool IsTickThread => true;
        public bool HasFeature(string name) => name == ResourceStore.ResourcesRow || _previous.HasFeature(name);
        public void Log(ulong owner, LogLevel level, string text) => _previous.Log(owner, level, text);
        public nint Service(string name, uint version) =>
            name == TypesNative.Name ? (nint)_types : name == ResourceStore.Name ? (nint)_assets : _previous.Service(name, version);
        public void Dispose() => Backend.Current = _previous;

        private static T* Zeroed<T>() where T : unmanaged => (T*)NativeMemory.AllocZeroed((nuint)sizeof(T));
        private static nint Of(string? type) => type is not null && Handles.TryGetValue(type, out var handle) ? handle : 0;

        private static NativeStr Text(string text)
        {
            var bytes = Encoding.UTF8.GetBytes(text);
            var at = (byte*)NativeMemory.Alloc((nuint)Math.Max(bytes.Length, 1));
            bytes.CopyTo(new Span<byte>(at, bytes.Length));
            return new NativeStr { Ptr = at, Len = (nuint)bytes.Length };
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        private static uint Count() => (uint)Types.Count;

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        private static void* Find(NativeStr name) => (void*)Of(name.ToString());

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        private static int Info(void* type, TypesNative.TypeInfo* info)
        {
            if (!Types.TryGetValue((nint)type, out var t)) return 2;
            info->Name = info->QualifiedName = t.Name;
            info->TypeSize = t.Row["size"]!.GetValue<uint>();
            info->Alignment = t.Row["align"]!.GetValue<ushort>();
            info->Kind = t.Row["kind"]!.GetValue<byte>();
            info->Hash = t.Row["hash"]!.GetValue<uint>();
            info->FieldCount = t.Row["count"]!.GetValue<uint>();
            info->Inner = (void*)Of((string?)t.Row["inner"]);
            return 0;
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        private static int Field(void* type, uint index, TypesNative.TypeField* field)
        {
            if (!Types.TryGetValue((nint)type, out var t) || index >= t.Fields.Length) return 2;
            (field->Name, var of, field->Offset) = t.Fields[index];
            field->Type = (void*)of;
            return 0;
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        private static int Value(void* type, uint index, NativeStr* name, long* value)
        {
            if (!Types.TryGetValue((nint)type, out var t) || index >= t.Values.Length) return 2;
            (*name, *value) = t.Values[index];
            return 0;
        }

        private static bool Served(ResourceStore.Key* key, out (nint At, int Length) found) =>
            Resources.TryGetValue(new(new Guid(new ReadOnlySpan<byte>(key->Guid, 16)), key->Type, key->Part), out found);

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        private static int Read(ResourceStore.Key* key, void* buffer, nuint capacity, nuint* length)
        {
            if (!Served(key, out var r)) return 2;
            *length = (nuint)r.Length;
            if (capacity < (nuint)r.Length) return 5;
            NativeMemory.Copy((void*)r.At, buffer, (nuint)r.Length);
            return 0;
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        private static int Data(ResourceStore.Key* key, void** data, nuint* length)
        {
            if (!Served(key, out var r)) return 2;
            *data = (void*)r.At;
            *length = (nuint)r.Length;
            return 0;
        }
    }
}
