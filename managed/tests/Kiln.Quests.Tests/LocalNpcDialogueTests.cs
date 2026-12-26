// SPDX-License-Identifier: MIT
// Read-only client per-NPC dialogue snapshot (1.0, kiln#435): LocalNpcDialogue over kiln_knowledge.h
// local_npc_dialogue_summary / local_npc_dialogue_read against a synthetic native table.
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Xunit;

namespace Kiln.QuestTests;

[Collection("Flame service")]   // KnowledgeNative's table is static
public sealed unsafe class LocalNpcDialogueTests
{
    private static uint _summaryStatus = 4, _summaryWhy, _version = 12;
    private static ulong _revision = 3;
    private static int _readCalls;
    private static int _summaryListCalls;
    private static uint[] _loadedNpcs = [];
    private static readonly Dictionary<uint, FakeNpc> _npcs = [];

    private sealed record FakeOption(uint Id, byte Hint, byte StaticHint, byte Heard, byte Flags, uint[] QuestIds);
    private sealed record FakeNpc(uint Status, uint Why, byte Overhead, byte Strongest, byte Mask, bool Flame,
        bool HasQuest, bool Indexed, FakeOption[] Options);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Summary(KnowledgeNative.NpcDialogueSummary* outSum, uint* outNpcs, uint cap, uint* outCount)
    {
        if (outSum == null || outSum->Size < 32) return KnowledgeNative.InvalidArgument;
        *outSum = new KnowledgeNative.NpcDialogueSummary
        {
            Size = 32,
            Status = _summaryStatus,
            Why = _summaryWhy,
            LoadedNpcs = (uint)_loadedNpcs.Length,
            KnowledgeVersion = _version,
            Revision = _revision,
        };
        if (outCount != null) *outCount = (uint)_loadedNpcs.Length;
        if (cap > 0 && outNpcs != null)
        {
            _summaryListCalls++;
            var n = (int)Math.Min(cap, (uint)_loadedNpcs.Length);
            for (var i = 0; i < n; i++) outNpcs[i] = _loadedNpcs[i];
            if (cap < _loadedNpcs.Length) return KnowledgeNative.BufferTooSmall;
        }
        return KnowledgeNative.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Read(uint npc, KnowledgeNative.NpcDialogueOption* opts, uint optCap,
        uint* quests, uint questCap, KnowledgeNative.NpcDialogueInfo* outInfo)
    {
        _readCalls++;
        if (outInfo == null || outInfo->Size < 48 || npc == 0) return KnowledgeNative.InvalidArgument;
        if (_summaryStatus != 4)
        {
            *outInfo = new KnowledgeNative.NpcDialogueInfo
            {
                Size = 48, Status = _summaryStatus, Why = _summaryWhy, Npc = npc,
                KnowledgeVersion = _version, Revision = _revision,
            };
            return KnowledgeNative.Ok;
        }
        if (!_npcs.TryGetValue(npc, out var rec))
        {
            *outInfo = new KnowledgeNative.NpcDialogueInfo
            {
                Size = 48, Status = 3, Why = 5, Npc = npc,
                KnowledgeVersion = _version, Revision = _revision, DataIndexed = 1,
            };
            return KnowledgeNative.Ok;
        }
        uint totalQ = 0;
        foreach (var o in rec.Options) totalQ += (uint)o.QuestIds.Length;
        *outInfo = new KnowledgeNative.NpcDialogueInfo
        {
            Size = 48,
            Status = rec.Status,
            Why = rec.Why,
            Npc = npc,
            OverheadHint = rec.Overhead,
            StrongestOptionHint = rec.Strongest,
            EligibleHintMask = rec.Mask,
            IsFlame = rec.Flame ? (byte)1 : (byte)0,
            HasQuestConversation = rec.HasQuest ? (byte)1 : (byte)0,
            DataIndexed = rec.Indexed ? (byte)1 : (byte)0,
            KnowledgeVersion = _version,
            OptionCount = (uint)rec.Options.Length,
            QuestIdCount = totalQ,
            Revision = _revision,
        };
        if (rec.Status != 4) return KnowledgeNative.Ok;

        uint qAt = 0;
        var copyOpt = (int)Math.Min(optCap, (uint)rec.Options.Length);
        for (var i = 0; i < copyOpt; i++)
        {
            var o = rec.Options[i];
            opts[i] = new KnowledgeNative.NpcDialogueOption
            {
                OptionId = o.Id,
                Hint = o.Hint,
                StaticHint = o.StaticHint,
                Heard = o.Heard,
                Flags = o.Flags,
                QuestOffset = qAt,
                QuestCount = (uint)o.QuestIds.Length,
            };
            if (quests != null && qAt < questCap)
            {
                var takeQ = (int)Math.Min((uint)o.QuestIds.Length, questCap - qAt);
                for (var k = 0; k < takeQ; k++) quests[qAt + k] = o.QuestIds[k];
                qAt += (uint)takeQ;
            }
        }
        if ((optCap > 0 && optCap < rec.Options.Length) || (questCap > 0 && questCap < totalQ))
            return KnowledgeNative.BufferTooSmall;
        return KnowledgeNative.Ok;
    }

    private static T With<T>(uint tableSize, Func<T> body)
    {
        var field = typeof(KnowledgeNative).GetField("_table", BindingFlags.NonPublic | BindingFlags.Static)!;
        var saved = field.GetValue(null);
        var t = (KnowledgeNative.NpcDialogueTable*)NativeMemory.AllocZeroed((nuint)sizeof(KnowledgeNative.NpcDialogueTable));
        try
        {
            t->V10Label.V10GuardGet.V3317.V3214.V3214.V3213.V29.V1.Header.Size = tableSize;
            t->LocalNpcDialogueSummary = &Summary;
            t->LocalNpcDialogueRead = &Read;
            field.SetValue(null, Pointer.Box(t, typeof(KnowledgeNative.Table*)));
            return body();
        }
        finally
        {
            LocalNpcDialogue.ResetForTests();
            field.SetValue(null, saved);
            NativeMemory.Free(t);
        }
    }

    private static void Reset(uint status = 4, uint why = 0)
    {
        (_summaryStatus, _summaryWhy, _version, _revision) = (status, why, 12, 3);
        _readCalls = 0;
        _summaryListCalls = 0;
        _loadedNpcs = [];
        _npcs.Clear();
    }

    private static readonly uint Full = (uint)sizeof(KnowledgeNative.NpcDialogueTable);

    [Fact]
    public void Layouts_match_kiln_knowledge_h()
    {
        Assert.Equal(16, sizeof(KnowledgeNative.NpcDialogueOption));
        Assert.Equal(48, sizeof(KnowledgeNative.NpcDialogueInfo));
        Assert.Equal(32, sizeof(KnowledgeNative.NpcDialogueSummary));
        Assert.Equal(392, sizeof(KnowledgeNative.NpcDialogueTable));
        KnowledgeNative.NpcDialogueTable t = default;
        Assert.Equal(376, (int)((byte*)&t.LocalNpcDialogueSummary - (byte*)&t));
        Assert.Equal(384, (int)((byte*)&t.LocalNpcDialogueRead - (byte*)&t));
    }

    [Fact]
    public void Ready_snapshot_returns_overhead_hint_options_heard_and_quest_ids()
    {
        Reset();
        _loadedNpcs = [101u, 102u];
        _npcs[101u] = new FakeNpc(
            Status: 4, Why: 0, Overhead: 2, Strongest: 1, Mask: (1 << 0) | (1 << 1), Flame: false,
            HasQuest: true, Indexed: true,
            Options: [
                new FakeOption(0x4001u, Hint: 1, StaticHint: 1, Heard: 1, Flags: 1, QuestIds: [0x1001u]),
                new FakeOption(0x4002u, Hint: 0, StaticHint: 3, Heard: 2, Flags: 1, QuestIds: [0x1001u, 0x1002u]),
                new FakeOption(0x4005u, Hint: 0, StaticHint: 0xff, Heard: 0, Flags: 0, QuestIds: []),
            ]);
        With(Full, () =>
        {
            Assert.True(LocalNpcDialogue.Available);
            Assert.Equal(LocalNpcDialogueStatus.Ready, LocalNpcDialogue.Status);
            Assert.Equal(3ul, LocalNpcDialogue.Revision);
            Assert.Equal([new EntityId(101u), new EntityId(102u)], LocalNpcDialogue.LoadedNpcs());

            var snap = LocalNpcDialogue.Read(new EntityId(101u));
            Assert.True(snap.IsReady);
            Assert.Equal(LocalNpcDialogueStatus.Ready, snap.Status);
            Assert.Null(snap.Reason);
            Assert.NotNull(snap.DisplayName);
            Assert.Equal(3ul, snap.Revision);
            Assert.Equal(12u, snap.KnowledgeVersion);
            Assert.Equal(LocalNpcDialogueHint.Attention, snap.OverheadHint);
            Assert.Equal(LocalNpcDialogueHint.Hint, snap.StrongestOptionHint);
            Assert.Equal((byte)((1 << 0) | (1 << 1)), snap.EligibleHintMask);
            Assert.True(snap.HasQuestConversation);
            Assert.True(snap.HasUnheardQuestConversation);
            Assert.True(snap.DataIndexed);
            Assert.Equal(3, snap.Options.Count);

            var barber = snap.Options[0];
            Assert.Equal(0x4001u, barber.OptionId);
            Assert.Equal(LocalNpcDialogueHint.Hint, barber.Hint);
            Assert.Equal(LocalNpcDialogueHint.Hint, barber.StaticHint);
            Assert.False(barber.Heard);
            Assert.True(barber.IsQuestRelated);
            Assert.Equal([0x1001u], barber.QuestIds);
            Assert.NotNull(barber.DisplayName);

            var heard = snap.Options[1];
            Assert.True(heard.Heard);
            Assert.Equal(LocalNpcDialogueHint.MainQuest, heard.StaticHint);
            Assert.Equal([0x1001u, 0x1002u], heard.QuestIds);

            var unknownMeta = snap.Options[2];
            Assert.Null(unknownMeta.StaticHint);
            Assert.Null(unknownMeta.Heard);
            Assert.False(unknownMeta.IsQuestRelated);
            Assert.Empty(unknownMeta.QuestIds);
            return 0;
        });
    }

    [Fact]
    public void Buffer_grows_past_initial_stack_capacity()
    {
        Reset();
        _loadedNpcs = Enumerable.Range(1, 80).Select(i => (uint)i).ToArray();
        var manyOpts = Enumerable.Range(1, 40)
            .Select(i => new FakeOption((uint)(0x5000 + i), 1, 1, 1, 1, [(uint)(0x1000 + i), (uint)(0x2000 + i)]))
            .ToArray();
        _npcs[1u] = new FakeNpc(4, 0, 1, 1, 2, false, true, true, manyOpts);
        With(Full, () =>
        {
            Assert.Equal(80, LocalNpcDialogue.LoadedNpcs().Count);
            var snap = LocalNpcDialogue.Read(new EntityId(1u));
            Assert.True(snap.IsReady);
            Assert.Equal(40, snap.Options.Count);
            Assert.Equal([0x1028u, 0x2028u], snap.Options[39].QuestIds);
            return 0;
        });
    }

    [Fact]
    public void Unknown_no_world_off_and_older_native_table_report_reasons()
    {
        Reset();
        _npcs[200u] = new FakeNpc(3, 6, 0, 0, 0, true, false, true, []);
        With(Full, () =>
        {
            var missing = LocalNpcDialogue.Read(new EntityId(999u));
            Assert.Equal(LocalNpcDialogueStatus.Unknown, missing.Status);
            Assert.Contains("not loaded", missing.Reason);

            var incomplete = LocalNpcDialogue.Read(new EntityId(200u));
            Assert.Equal(LocalNpcDialogueStatus.Unknown, incomplete.Status);
            Assert.True(incomplete.IsFlame);
            Assert.Contains("still loading", incomplete.Reason);

            var none = LocalNpcDialogue.Read(EntityId.None);
            Assert.Equal(LocalNpcDialogueStatus.Unknown, none.Status);

            _summaryStatus = 1;
            Assert.Equal(LocalNpcDialogueStatus.NoWorld, LocalNpcDialogue.Status);
            Assert.Contains("main menu", LocalNpcDialogue.Read(new EntityId(101u)).Reason);

            (_summaryStatus, _summaryWhy) = (0, 1);
            Assert.Equal(LocalNpcDialogueStatus.Off, LocalNpcDialogue.Status);
            Assert.Contains("dedicated server", LocalNpcDialogue.Read(new EntityId(101u)).Reason);
            return 0;
        });

        // Older kiln.knowledge (368 bytes, before local_npc_dialogue was appended):
        Reset();
        With(368, () =>
        {
            Assert.False(LocalNpcDialogue.Available);
            Assert.Equal(LocalNpcDialogueStatus.Off, LocalNpcDialogue.Status);
            Assert.Empty(LocalNpcDialogue.LoadedNpcs());
            var snap = LocalNpcDialogue.Read(new EntityId(1u));
            Assert.Equal(LocalNpcDialogueStatus.Off, snap.Status);
            Assert.Contains("older than 1.0", snap.Reason);
            return 0;
        });
    }

    [Fact]
    public void Changed_fires_only_when_revision_moves()
    {
        Reset();
        With(Full, () =>
        {
            var seen = new List<ulong>();
            Action<ulong> h = r => seen.Add(r);
            LocalNpcDialogue.Changed += h;
            LocalNpcDialogue.PollChanged();
            Assert.Empty(seen);

            _revision = 4;
            LocalNpcDialogue.PollChanged();
            LocalNpcDialogue.PollChanged();
            Assert.Equal([4ul], seen);

            LocalNpcDialogue.Changed -= h;
            _revision = 5;
            LocalNpcDialogue.PollChanged();
            Assert.Equal([4ul], seen);
            return 0;
        });
    }

    [Fact]
    public void Per_frame_read_and_loaded_npcs_cache_by_revision_and_invalidate_on_change()
    {
        Reset();
        _loadedNpcs = [101u];
        _npcs[101u] = new FakeNpc(4, 0, 1, 1, 2, false, true, true, [
            new FakeOption(0x4001u, Hint: 1, StaticHint: 1, Heard: 1, Flags: 1, QuestIds: [0x1001u]),
        ]);
        With(Full, () =>
        {
            var first = LocalNpcDialogue.Read(new EntityId(101u));
            var second = LocalNpcDialogue.Read(new EntityId(101u));
            var third = LocalNpcDialogue.Read(new EntityId(101u));
            Assert.Same(first, second);
            Assert.Same(first, third);
            Assert.Equal(1, _readCalls);

            var list1 = LocalNpcDialogue.LoadedNpcs();
            var list2 = LocalNpcDialogue.LoadedNpcs();
            Assert.Same(list1, list2);
            Assert.Equal(1, _summaryListCalls);

            // Revision advances -> cache refreshes immediately.
            _revision = 4;
            _npcs[101u] = new FakeNpc(4, 0, 0, 0, 1, false, false, true, [
                new FakeOption(0x4005u, Hint: 0, StaticHint: 0, Heard: 2, Flags: 0, QuestIds: []),
            ]);
            var updated = LocalNpcDialogue.Read(new EntityId(101u));
            Assert.NotSame(first, updated);
            Assert.False(updated.HasQuestConversation);
            Assert.Equal(2, _readCalls);

            // Leaving world without changing revision invalidates cached snapshots immediately.
            _summaryStatus = 1;
            var noWorld = LocalNpcDialogue.Read(new EntityId(101u));
            Assert.Equal(LocalNpcDialogueStatus.NoWorld, noWorld.Status);
            Assert.Empty(LocalNpcDialogue.LoadedNpcs());
            return 0;
        });
    }

    [Fact]
    public void Asker_scenarios_crafting_only_and_multiple_quest_options_with_heard_actionable()
    {
        Reset();
        _loadedNpcs = [10u, 20u];
        // Ordinary / crafting-only NPC with an unrelated Hint option -> HasQuestConversation is false.
        _npcs[10u] = new FakeNpc(4, 0, 1, 1, 2, false, false, true, [
            new FakeOption(0x5001u, Hint: 1, StaticHint: 1, Heard: 1, Flags: 0, QuestIds: []),
        ]);
        // Survivor with two quest topics: one unheard Barber Hint, one already-heard MainQuest that stays actionable.
        _npcs[20u] = new FakeNpc(4, 0, 1, 1, (1 << 0) | (1 << 1), false, true, true, [
            new FakeOption(0x4001u, Hint: 1, StaticHint: 1, Heard: 1, Flags: 1, QuestIds: [0x1001u]),
            new FakeOption(0x4002u, Hint: 0, StaticHint: 3, Heard: 2, Flags: 1, QuestIds: [0x1002u]),
        ]);
        With(Full, () =>
        {
            var plain = LocalNpcDialogue.Read(new EntityId(10u));
            Assert.True(plain.IsReady);
            Assert.False(plain.HasQuestConversation);
            Assert.False(plain.HasUnheardQuestConversation);

            var both = LocalNpcDialogue.Read(new EntityId(20u));
            Assert.True(both.IsReady);
            Assert.True(both.HasQuestConversation);
            Assert.True(both.HasUnheardQuestConversation);

            // Complete/remove the first quest topic; the heard actionable quest topic keeps HasQuestConversation true.
            _revision = 4;
            _npcs[20u] = new FakeNpc(4, 0, 0, 0, 1, false, true, true, [
                new FakeOption(0x4002u, Hint: 0, StaticHint: 3, Heard: 2, Flags: 1, QuestIds: [0x1002u]),
            ]);
            var remaining = LocalNpcDialogue.Read(new EntityId(20u));
            Assert.True(remaining.IsReady);
            Assert.True(remaining.HasQuestConversation);
            Assert.False(remaining.HasUnheardQuestConversation);

            // Clear the last qualifying topic -> HasQuestConversation clears without relog.
            _revision = 5;
            _npcs[20u] = new FakeNpc(4, 0, 0, 0, 0, false, false, true, []);
            var cleared = LocalNpcDialogue.Read(new EntityId(20u));
            Assert.True(cleared.IsReady);
            Assert.False(cleared.HasQuestConversation);
            Assert.False(cleared.HasUnheardQuestConversation);
            return 0;
        });
    }
}
