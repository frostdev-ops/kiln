// SPDX-License-Identifier: MIT
// Whose a journal guide is (Guides.Define, since 1.0): the mod's whose code defines it, also from a thread of its own. The
// guide's entry ids come from that mod's id, so one that nobody owns would never be in the journal.
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using Kiln.TestKit;
using Xunit;

namespace Kiln.Contract.Tests;

public sealed class GuidesOwnerTests : ContractTest
{
    public GuidesOwnerTests() => ModAttribution.ForgetLogged();

    private static ModContext NewMod(string id, ulong owner) =>
        HostAccess.CreateContext(new ModInfo(id, id, "1.0.0", "/mods/" + id), owner, ".");

    private static GuideDefinition Guide(string id) =>
        new() { Id = id, Title = id, Pages = [new GuidePageDefinition { Id = "p", Text = "x" }] };

    private static void OnAThread(Action call)
    {
        Exception? error = null;
        var worker = new Thread(() => error = Record.Exception(call)) { IsBackground = true };
        worker.Start();
        Assert.True(worker.Join(TimeSpan.FromSeconds(30)));
        Assert.Null(error);
    }

    [Fact]
    public void A_late_call_of_an_unloaded_mod_defines_no_guide()
    {
        var mod = NewMod("late-guides", 961);
        var guide = Guide("late-handbook");
        LateCalls.LateCall(mod, () => Guides.Define(guide), () => Guides.Definitions.Count(d => d.Id == "late-handbook"));
        Assert.Null(Guides.Find("late-handbook"));
    }

    // a thread the mod started in OnLoad, or the rest of an await there: its flow names the mod
    [Fact]
    public void A_guide_from_a_mods_own_thread_is_the_mods_and_goes_with_it()
    {
        Backend.TickThread = false;
        var mod = NewMod("thread-guides", 962);
        var guide = Guide("own-handbook");
        var flow = ModAttribution.Enter(mod);
        try { OnAThread(() => Guides.Define(guide)); }
        finally { ModAttribution.Restore(flow); }
        Backend.TickThread = true;
        Assert.Equal("thread-guides:own-handbook", guide.FullId);
        Assert.Equal(NativeIds.Guide("thread-guides", "own-handbook"), guide.EntryId);
        Assert.Same(guide, Guides.Find("thread-guides:own-handbook"));
        mod.Retire();
        Assert.Null(Guides.Find("thread-guides:own-handbook"));
    }

    // a thread the mod started in an event or command handler has no flow: the code that calls names the mod
    [Fact]
    public void A_guide_from_a_thread_a_handler_started_is_the_mods()
    {
        Backend.TickThread = false;
        var mod = NewMod("handler-guides", 963);
        var guide = Guide("handler-handbook");
        FromModCode(mod, guide);
        Backend.TickThread = true;
        Assert.Equal("handler-guides:handler-handbook", guide.FullId);
        mod.Retire();
        Assert.Null(Guides.Find("handler-guides:handler-handbook"));
    }

    // a second copy of this assembly in a load context that is the mod's: its DefineOne is the mod's code
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void FromModCode(ModContext mod, GuideDefinition guide)
    {
        var context = new AssemblyLoadContext("code of " + mod.Info.Id, isCollectible: true);
        try
        {
            var copy = context.LoadFromAssemblyPath(typeof(GuidesOwnerTests).Assembly.Location);
            ModContext.Remember(copy, mod);
            var define = copy.GetType(typeof(GuidesOwnerTests).FullName!, throwOnError: true)!.GetMethod(nameof(DefineOne), BindingFlags.Static | BindingFlags.NonPublic)!;
            OnAThread(() => define.Invoke(null, BindingFlags.DoNotWrapExceptions, null, [guide], null));
        }
        finally { context.Unload(); }
    }

    private static void DefineOne(GuideDefinition guide) => Guides.Define(guide);
}
