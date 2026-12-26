// SPDX-License-Identifier: MIT
// In-game Mods page (ModCatalog) with a native mod that hosts Greeneye mods:
// greeneye.json written with a custom "plugin", stepped aside for a host ("hostedBy"), or host failed ("hostFailed").
using System.Text.Json;
using Xunit;

namespace Kiln.Ui.Tests;

public sealed class GreeneyeNativeHostTests
{
    private static JsonElement Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.Clone();
    }

    [Fact]
    public void EngineNote_names_running_native_host()
    {
        var d = Parse("""{"format":1,"plugin":"sample-host","hostName":"Sample Host","status":"running","steppedAside":false,"mods":[{"id":"gtest","status":"started"}]}""");
        var (health, note) = ModCatalog.EngineNote("greeneye", d, ModCatalog.Headline(d));
        Assert.Equal(EngineHealth.Ok, health);
        Assert.Contains("Sample Host", note);
    }

    [Fact]
    public void EngineNote_names_host_when_kiln_greeneye_stepped_aside_for_native_host()
    {
        var d = Parse("""{"format":1,"plugin":"kiln-greeneye","status":"stepped aside","steppedAside":true,"steppedAsideReason":"Sample Host hosts the Greeneye mods","hostedBy":{"id":"sample-host","name":"Sample Host"}}""");
        var (health, note) = ModCatalog.EngineNote("greeneye", d, ModCatalog.Headline(d));
        Assert.Equal(EngineHealth.Idle, health);
        Assert.Contains("Sample Host", note);
        Assert.DoesNotContain("another Greeneye loader", note ?? "");
    }

    [Fact]
    public void EngineNote_marks_problem_and_names_failed_host()
    {
        var d = Parse("""{"format":1,"plugin":"sample-host","hostName":"Sample Host","hostedBy":{"id":"sample-host","name":"Sample Host"},"status":"failed","hostFailed":true,"reason":"Sample Host was to host them and failed: init returned 1"}""");
        var (health, note) = ModCatalog.EngineNote("greeneye", d, ModCatalog.Headline(d));
        Assert.Equal(EngineHealth.Problem, health);
        Assert.Contains("Sample Host was to host them and failed", note);
    }

    [Fact]
    public void EngineNote_keeps_plain_kiln_greeneye_behavior_without_host()
    {
        var running = Parse("""{"format":1,"plugin":"kiln-greeneye","status":"running","steppedAside":false,"mods":[]}""");
        var (h1, n1) = ModCatalog.EngineNote("greeneye", running, ModCatalog.Headline(running));
        Assert.Equal(EngineHealth.Ok, h1);
        Assert.Null(n1);

        var aside = Parse("""{"format":1,"plugin":"kiln-greeneye","status":"stepped aside","steppedAside":true,"steppedAsideReason":"Greeneye Loader runs in this process"}""");
        var (h2, n2) = ModCatalog.EngineNote("greeneye", aside, ModCatalog.Headline(aside));
        Assert.Equal(EngineHealth.Idle, h2);
        Assert.Contains("Greeneye Loader runs in this process", n2);
    }

    [Fact]
    public void Read_uses_greeneye_json_written_by_custom_native_host()
    {
        var root = Path.Combine(Path.GetTempPath(), $"kiln-ui-gehost-{Guid.NewGuid():N}");
        try
        {
            var kiln = Path.Combine(root, "kiln");
            var state = Path.Combine(kiln, "state");
            Directory.CreateDirectory(state);
            var pid = Environment.ProcessId;
            var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            File.WriteAllText(Path.Combine(state, "greeneye.json"),
                $$"""{"format":1,"plugin":"sample-host","hostName":"Sample Host","pid":{{pid}},"updatedUnixMs":{{nowMs}},"status":"running","started":1,"failed":0,"steppedAside":false,"mods":[{"id":"gtest","name":"GTest","version":"1.0","status":"started","reason":""}]}""");
            var snap = ModCatalog.Read(new CatalogSources
            {
                KilnRoot = kiln,
                ConfigDir = Path.Combine(kiln, "config"),
                Side = "client",
                Pid = pid,
                ProcessStartUtc = DateTime.UtcNow.AddSeconds(-5),
                KilnMods = () => [],
            });
            var ge = Assert.Single(snap.Engines, e => e.Kind == "greeneye");
            Assert.Equal(EngineHealth.Ok, ge.Health);
            Assert.Contains("Sample Host", ge.Note);
            var mod = Assert.Single(snap.Mods, m => m.Engine == "greeneye" && m.Id == "gtest");
            Assert.Equal(ModRunState.Loaded, mod.State);
        }
        finally
        {
            try { Directory.Delete(root, true); } catch { }
        }
    }
}
