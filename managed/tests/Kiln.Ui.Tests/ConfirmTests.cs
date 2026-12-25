// SPDX-License-Identifier: MIT
// Ui.Confirm (0.2.0-dev.32.2, EMBER #14c step 3) over a fake kiln.ui.confirm v1 table: the answer mapping, cancellation,
// unload, the unavailable paths, the argument checks and where the task completes (Client.Post in a world, Kiln.Ui's UI
// dispatcher in the menu).
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Xunit;
using Kiln;
using FakeUi = Kiln.FakeUi;

namespace ConfirmTestSuite;

/// <summary>The fake kiln.ui.confirm table: requests and cancels recorded, kiln-core's done() called by the test.</summary>
internal static unsafe class FakeConfirm
{
    public static UiConfirm.Table* Table;
    public static int RequestRc, CancelRc, Available;
    public static string Reason = "";
    public static ulong NextId;
    public static Action? BeforeRequestReturns;
    public static readonly List<(ulong Owner, string Title, string Body, string Yes, string No, ulong Id, nint Done, nint User)> Requests = [];
    public static readonly List<(ulong Owner, ulong Id)> Cancels = [];

    public static void Install()
    {
        Table = (UiConfirm.Table*)NativeMemory.AllocZeroed((nuint)sizeof(UiConfirm.Table));
        *Table = new() { Header = new() { Size = (uint)sizeof(UiConfirm.Table), Version = 1 }, GetStatus = &Status,
            Request = &Request, Cancel = &Cancel };
        FakeUi.FakeUiTable.Other[UiConfirm.Service] = (nint)Table;
        (RequestRc, CancelRc, Available, Reason, NextId) = (0, 0, 1, "", 40);
        Requests.Clear();
        Cancels.Clear();
        BeforeRequestReturns = null;
    }

    /// <summary>Kiln's own question, for tests in a Kiln namespace, where <c>Ui</c> is this project's namespace.</summary>
    public static void Ask(CancellationToken ct) => _ = Ui.Confirm("Title", "Question", "Yes", "No", ct);

    public static void Free()
    {
        FakeUi.FakeUiTable.Other.Remove(UiConfirm.Service);
        NativeMemory.Free(Table);
        Table = null;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Status(UiConfirm.NativeStatus* s)
    {
        s->Available = (uint)Available;
        var bytes = Encoding.UTF8.GetBytes(Reason);
        var n = Math.Min(bytes.Length, UiConfirm.ReasonBytes - 1);
        for (var i = 0; i < n; i++) s->Reason[i] = bytes[i];
        s->Reason[n] = 0;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Request(ulong owner, NativeStr title, NativeStr body, NativeStr yes, NativeStr no,
        delegate* unmanaged[Cdecl]<UiConfirm.Result*, void*, void> done, void* user, ulong* id)
    {
        *id = 0;
        if (RequestRc != 0) return RequestRc;
        *id = ++NextId;
        Requests.Add((owner, title.ToString(), body.ToString(), yes.ToString(), no.ToString(), *id, (nint)done, (nint)user));
        BeforeRequestReturns?.Invoke();
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Cancel(ulong owner, ulong id)
    {
        Cancels.Add((owner, id));
        return CancelRc;
    }

    /// <summary>kiln-core's done() for a request (the last by default), as its UI tick calls it.</summary>
    public static void Deliver(uint status, string reason = "", int index = -1)
    {
        var r = Requests[index < 0 ? Requests.Count - 1 : index];
        UiConfirm.Result result = default;
        result.Size = (uint)sizeof(UiConfirm.Result);
        result.Status = status;
        result.Id = r.Id;
        var bytes = Encoding.UTF8.GetBytes(reason);
        for (var i = 0; i < bytes.Length; i++) result.Reason[i] = bytes[i];
        ((delegate* unmanaged[Cdecl]<UiConfirm.Result*, void*, void>)r.Done)(&result, (void*)r.User);
    }
}

[Collection(FakeUi.UiSerial.Name)]
public sealed class ConfirmTests : IDisposable
{
    private readonly IKilnBackend _previous = Backend.Current;
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static List<(ulong Owner, string Title, string Body, string Yes, string No, ulong Id, nint Done, nint User)> Requests => FakeConfirm.Requests;

    public ConfirmTests()
    {
        FakeUi.FakeUiTable.Install();
        Backend.Current = new FakeUi.FakeUiTable.Backend();
        FakeConfirm.Install();
        UiConfirm.ResetForTests();
        UiKeyDispatch.ResetForTests();
    }

    public void Dispose()
    {
        UiConfirm.ResetForTests();
        UiKeyDispatch.ResetForTests();
        Backend.Current = _previous;
        FakeConfirm.Free();
        FakeUi.FakeUiTable.Free();
    }

    private static ModContext Mod(string id, ulong owner) =>
        HostAccess.CreateContext(new ModInfo(id, id, "1.0.0", Path.GetTempPath()), owner, Path.GetTempPath());

    private static T As<T>(ModContext mod, Func<T> f)
    {
        var previous = HostAccess.Current;
        HostAccess.Current = mod;
        try { return f(); }
        finally { HostAccess.Current = previous; }
    }

    [Fact]
    public void AbiLayoutsMatchTheNativeHeader()
    {
        Assert.Equal((208, 208, 32), (Unsafe.SizeOf<UiConfirm.NativeStatus>(), Unsafe.SizeOf<UiConfirm.Result>(),
            Unsafe.SizeOf<UiConfirm.Table>()));
        Assert.Equal(16, Marshal.OffsetOf<UiConfirm.NativeStatus>(nameof(UiConfirm.NativeStatus.Reason)).ToInt32());
        Assert.Equal(8, Marshal.OffsetOf<UiConfirm.Result>(nameof(UiConfirm.Result.Id)).ToInt32());
        Assert.Equal(16, Marshal.OffsetOf<UiConfirm.Result>(nameof(UiConfirm.Result.Reason)).ToInt32());
        Assert.Equal((8, 16, 24), (Marshal.OffsetOf<UiConfirm.Table>(nameof(UiConfirm.Table.GetStatus)).ToInt32(),
            Marshal.OffsetOf<UiConfirm.Table>(nameof(UiConfirm.Table.Request)).ToInt32(),
            Marshal.OffsetOf<UiConfirm.Table>(nameof(UiConfirm.Table.Cancel)).ToInt32()));
    }

    [Fact]
    public async Task YesIsTrueNoIsFalseAndTheTextsGoAsTheyAre()
    {
        var mod = Mod("confirm-map", 321);
        try
        {
            var yes = As(mod, () => Ui.Confirm("Burn it?", "The letter is gone for good.", "Burn", "Keep", Ct));
            var r = Requests.Single();
            Assert.Equal((321ul, "Burn it?", "The letter is gone for good.", "Burn", "Keep"), (r.Owner, r.Title, r.Body, r.Yes, r.No));
            Assert.True(yes.CreationOptions.HasFlag(TaskCreationOptions.RunContinuationsAsynchronously));
            Assert.False(yes.IsCompleted);
            FakeConfirm.Deliver(UiConfirm.Yes);
            Assert.False(yes.IsCompleted);  // completed from the UI dispatcher, not inside kiln-core's callback
            UiKeyDispatch.Drain();
            Assert.True(yes.IsCompletedSuccessfully);
            Assert.True(await yes);
            var no = As(mod, () => Ui.Confirm("", "", "Ja", "Nein", Ct));
            Assert.Equal(("", ""), (Requests[^1].Title, Requests[^1].Body));
            FakeConfirm.Deliver(UiConfirm.No);
            UiKeyDispatch.Drain();
            Assert.False(await no);
            Assert.Equal(0, UiConfirm.Open);
            FakeConfirm.Deliver(UiConfirm.Yes);  // a second end of the same question is ignored
            UiKeyDispatch.Drain();
            Assert.False(await no);
        }
        finally { mod.Retire(); }
    }

    [Fact]
    public void ArgumentsAreCheckedBeforeKilnIsAsked()
    {
        Assert.Throws<ArgumentNullException>(() => { _ = Ui.Confirm(null!, "b", "y", "n", Ct); });
        Assert.Throws<ArgumentNullException>(() => { _ = Ui.Confirm("t", null!, "y", "n", Ct); });
        Assert.Throws<ArgumentNullException>(() => { _ = Ui.Confirm("t", "b", null!, "n", Ct); });
        Assert.Throws<ArgumentNullException>(() => { _ = Ui.Confirm("t", "b", "y", null!, Ct); });
        Assert.Throws<ArgumentException>(() => { _ = Ui.Confirm("t", "b", "", "n", Ct); });
        Assert.Throws<ArgumentException>(() => { _ = Ui.Confirm("t", "b", "y", "", Ct); });
        Assert.Throws<ArgumentException>(() => { _ = Ui.Confirm("a\0b", "b", "y", "n", Ct); });
        Assert.Throws<ArgumentException>(() => { _ = Ui.Confirm("t", new string('é', 2049), "y", "n", Ct); });  // 4098 bytes
        Assert.Empty(Requests);
        _ = Ui.Confirm("t", new string('a', 4096), "y", "n", Ct);
        Assert.Single(Requests);
    }

    [Fact]
    public async Task CancellationTakesTheQuestionAwayAndCancelsTheTask()
    {
        using var already = new CancellationTokenSource();
        await already.CancelAsync();
        var before = Ui.Confirm("t", "b", "y", "n", already.Token);
        Assert.True(before.IsCanceled);
        Assert.Empty(Requests);

        using var cts = new CancellationTokenSource();
        var task = Ui.Confirm("t", "b", "y", "n", cts.Token);
        var id = Requests.Single().Id;
        await cts.CancelAsync();
        Assert.Equal(id, FakeConfirm.Cancels.Single().Id);
        Assert.True(task.IsCanceled);
        await Assert.ThrowsAsync<TaskCanceledException>(() => task);
        FakeConfirm.Deliver(UiConfirm.Cancelled, "the mod cancelled the question");  // kiln-core's own end of it: ignored
        UiKeyDispatch.Drain();
        Assert.Equal(0, UiConfirm.Open);

        using var late = new CancellationTokenSource();
        var answered = Ui.Confirm("t", "b", "y", "n", late.Token);
        FakeConfirm.Deliver(UiConfirm.Yes);
        await late.CancelAsync();  // the answer came first
        UiKeyDispatch.Drain();
        Assert.True(await answered);
        Assert.Single(FakeConfirm.Cancels);
    }

    [Fact]
    public async Task ANativeAnswerWaitingForDeliveryWinsOverTokenCancellation()
    {
        using var cts = new CancellationTokenSource();
        var task = Ui.Confirm("t", "b", "y", "n", cts.Token);
        // kiln-core has already drawn the answer and queued done() for its post-frame tick.
        FakeConfirm.CancelRc = UiConfirm.NotFound;
        await cts.CancelAsync();
        Assert.False(task.IsCompleted);
        FakeConfirm.Deliver(UiConfirm.Yes);
        UiKeyDispatch.Drain();
        Assert.True(await task);
        Assert.Equal(0, UiConfirm.Open);
    }

    [Fact]
    public async Task UnloadCancelsTheModsQuestionsOnly()
    {
        var leaving = Mod("confirm-leaving", 501);
        var staying = Mod("confirm-staying", 502);
        try
        {
            var a = As(leaving, () => Ui.Confirm("A", "b", "y", "n", Ct));
            var b = As(leaving, () => Ui.Confirm("B", "b", "y", "n", Ct));
            var c = As(staying, () => Ui.Confirm("C", "b", "y", "n", Ct));
            leaving.Retire();
            Assert.True(a.IsCanceled && b.IsCanceled);
            Assert.Equal(new[] { (501ul, Requests[0].Id), (501ul, Requests[1].Id) }, FakeConfirm.Cancels.OrderBy(x => x.Id).ToArray());
            Assert.False(c.IsCompleted);
            FakeConfirm.Deliver(UiConfirm.Yes, index: 0);  // a late end for an unloaded mod's question: nothing happens
            FakeConfirm.Deliver(UiConfirm.No, index: 2);
            UiKeyDispatch.Drain();
            Assert.False(await c);
            Assert.Equal(0, UiConfirm.Open);
            Assert.Throws<InvalidOperationException>(() => { _ = As(leaving, () => Ui.Confirm("late", "b", "y", "n", Ct)); });
        }
        finally { leaving.Retire(); staying.Retire(); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void UnloadCancelsAnAnswerStillWaitingForItsDispatcher(bool inWorld)
    {
        var mod = Mod("confirm-dispatch-unload", 503);
        var client = new List<Action>();
        UiConfirm.InWorld = () => inWorld;
        UiConfirm.PostToClient = client.Add;
        try
        {
            var task = As(mod, () => Ui.Confirm("t", "b", "y", "n", Ct));
            FakeConfirm.Deliver(UiConfirm.Yes);
            Assert.False(task.IsCompleted);
            mod.Retire();
            Assert.True(task.IsCanceled);
            Assert.Equal(0, UiConfirm.Open);
            UiKeyDispatch.Drain();
            foreach (var work in client) work();
            Assert.True(task.IsCanceled);
        }
        finally { mod.Retire(); }
    }

    [Fact]
    public void UnloadDuringRequestDoesNotOrphanTheNativeQuestion()
    {
        var mod = Mod("confirm-request-unload", 504);
        try
        {
            FakeConfirm.BeforeRequestReturns = mod.Retire;
            var task = As(mod, () => Ui.Confirm("t", "b", "y", "n", Ct));
            Assert.True(task.IsCanceled);
            Assert.Equal((504ul, Requests.Single().Id), FakeConfirm.Cancels.Single());
            Assert.Equal(0, UiConfirm.Open);
        }
        finally { mod.Retire(); }
    }

    [Fact]
    public async Task UnavailableIsNotSupportedWithTheNativeReason()
    {
        Assert.True(Ui.CanConfirm);
        Assert.Equal("", Ui.ConfirmUnavailableReason);
        FakeConfirm.Available = 0;
        FakeConfirm.Reason = "the game's confirmation dialog is measured on client build 26430625 only; this game is another build";
        Assert.False(Ui.CanConfirm);
        Assert.Equal(FakeConfirm.Reason, Ui.ConfirmUnavailableReason);
        FakeConfirm.RequestRc = UiConfirm.ErrUnavailable;
        var e = Assert.Throws<KilnUnavailableException>(() => { _ = Ui.Confirm("t", "b", "y", "n", Ct); });
        Assert.IsAssignableFrom<NotSupportedException>(e);
        Assert.Equal(Ui.ConfirmCapability, e.Capability);
        Assert.Equal(FakeConfirm.Reason, e.Reason);
        Assert.Equal(0, UiConfirm.Open);

        // the game's renderer faulted while the question was open: the task faults the same way
        (FakeConfirm.RequestRc, FakeConfirm.Available, FakeConfirm.Reason) = (0, 1, "");
        var open = Ui.Confirm("t", "b", "y", "n", Ct);
        FakeConfirm.Deliver(UiConfirm.Failed, "the game's confirmation dialog faulted inside Kiln's call");
        UiKeyDispatch.Drain();
        var failed = await Assert.ThrowsAsync<KilnUnavailableException>(() => open);
        Assert.Equal("the game's confirmation dialog faulted inside Kiln's call", failed.Reason);

        // no kiln.ui.confirm table at all (a server, an older kiln-core)
        FakeUi.FakeUiTable.Other.Remove(UiConfirm.Service);
        UiConfirm.ResetForTests();
        Assert.False(Ui.CanConfirm);
        Assert.Equal(UiConfirm.NoService, Ui.ConfirmUnavailableReason);
        Assert.Equal(UiConfirm.NoService,
            Assert.Throws<KilnUnavailableException>(() => { _ = Ui.Confirm("t", "b", "y", "n", Ct); }).Reason);
    }

    [Fact]
    public void RefusalsThrowAndLeaveNothingOpen()
    {
        FakeConfirm.RequestRc = UiConfirm.BufferTooSmall;
        Assert.Throws<InvalidOperationException>(() => { _ = Ui.Confirm("t", "b", "y", "n", Ct); });
        FakeConfirm.RequestRc = UiConfirm.Revoked;
        Assert.Throws<InvalidOperationException>(() => { _ = Ui.Confirm("t", "b", "y", "n", Ct); });
        FakeConfirm.RequestRc = UiConfirm.InvalidArgument;
        Assert.Throws<ArgumentException>(() => { _ = Ui.Confirm("t", "b", "y", "n", Ct); });
        Assert.Equal(0, UiConfirm.Open);
    }

    [Fact]
    public async Task InAWorldTheAnswerCompletesThroughClientPostAndTheMenuCatchesAWorldThatEnded()
    {
        var inWorld = true;
        var client = new List<Action>();
        UiConfirm.InWorld = () => inWorld;
        UiConfirm.PostToClient = client.Add;
        var task = Ui.Confirm("t", "b", "y", "n", Ct);
        FakeConfirm.Deliver(UiConfirm.Yes);
        UiKeyDispatch.Drain();  // a UI frame in the world does not complete it
        Assert.False(task.IsCompleted);
        Assert.Single(client);
        client[0]();  // the client world's next step
        Assert.True(await task);

        var second = Ui.Confirm("t", "b", "y", "n", Ct);
        FakeConfirm.Deliver(UiConfirm.No);
        Assert.Equal(2, client.Count);
        UiKeyDispatch.Drain();
        Assert.False(second.IsCompleted);
        inWorld = false;  // the world ended before its next step: Client.Post's work would wait for the next world
        UiKeyDispatch.Drain();
        Assert.True(second.IsCompletedSuccessfully);
        Assert.False(await second);
        client[1]();  // a later client step changes nothing
        Assert.False(await second);
    }

    [ThreadStatic] private static bool _draining;

    [Fact]
    public async Task AContinuationNeverRunsInsideTheCompletion()
    {
        var task = Ui.Confirm("t", "b", "y", "n", Ct);
        FakeConfirm.Deliver(UiConfirm.Yes);
        // even a continuation that asks to run synchronously is queued (RunContinuationsAsynchronously): it never runs on
        // the completing thread inside the dispatcher's drain
        var inline = task.ContinueWith(_ => _draining, Ct, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        _draining = true;
        try { UiKeyDispatch.Drain(); }
        finally { _draining = false; }
        Assert.True(await task);
        Assert.False(await inline);
    }
}
