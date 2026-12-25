// SPDX-License-Identifier: MIT
// wind-test: kiln.wind on a real server, without a player (docs/kiln/services/time.md "How windy is it").
//   1. the drift: there once the weather ran, 10 to 35 m/s, heading and direction one thing, readable on a worker thread;
//   2. ten minutes of the weather's clock under each of the game's four cloud weathers: one line a minute, the same between
//      two rolls, turning (not jumping) at a roll of the game's; a choice of Time.SetWeather starts another at once;
//   3. no clouds: no drift, no direction, and Kiln's number is the dry 0.10;
//   4. rain everywhere it can rain: a grid over the map finds where; there the weights are right, high up it is snow, off
//      the map it is clear, and Kiln's number is the documented rule (recomputed here) at every place asked;
//   5. what a hundred places a step cost;
//   6. a restart: the last drift goes to <data>/wind.json once a second; the next start says whether it is the same.
// The clock runs 20 times faster for 2 to 4, and is given back. Every line starts with PASS, FAIL or INFO; the last one is
// "wind-test done: <n> passed, <n> failed". What only eyes can check: docs/re/wind.md "Only the real game can show".
using System.Diagnostics;
using System.Text.Json;
using Kiln;

namespace WindTest;

public sealed class WindTestMod : Mod
{
    private const double ClockSpeed = 20;
    private static readonly WorldPosition FarAway = new(900_000, 500, 900_000);

    private sealed record Saved(string Clouds, float Heading, float Speed);

    private int _pass, _fail;
    private bool _unloaded;

    private string SavePath => Path.Combine(Context.DataDirectory, "wind.json");

    private void Check(string name, bool ok, string detail)
    {
        if (ok) _pass++;
        else _fail++;
        Log.Info($"{(ok ? "PASS" : "FAIL")} {name}: {detail}");
    }

    private async Task Steps(int n)
    {
        for (var i = 0; i < n; i++) await Context.Scheduler.NextTick();
    }

    // a server makes 25 to 60 steps a second: time is measured, not counted in steps
    private async Task<bool> Until(Func<bool> done, TimeSpan atMost)
    {
        var clock = Stopwatch.StartNew();
        while (clock.Elapsed < atMost && !done()) await Steps(1);
        return done();
    }

    private Task Wait(TimeSpan time) => Until(() => false, time);

    // how long so many seconds of the weather's clock take while it runs at ClockSpeed
    private static TimeSpan GameSeconds(double s) => TimeSpan.FromSeconds(s / ClockSpeed);

    private static string Text(CloudDrift? d) => d is { } v ? $"to heading {v.Heading:0.0} at {v.Speed:0.00} m/s" : "none";
    private static string Text(PlaceWeather w) => $"clear {w.Clear:0.00} rain {w.Rain:0.00} snow {w.Snow:0.00} blizzard {w.Blizzard:0.00}";
    private static string Clouds() => Time.Weather.Count > 0 ? Time.Weather[0].Current?.Name ?? "nothing yet" : "no layers";
    private static float Turn(float from, float to) => Math.Abs((to - from + 540f) % 360f - 180f);
    private static bool Same(CloudDrift a, CloudDrift b) => Turn(a.Heading, b.Heading) < 0.01f && Math.Abs(a.Speed - b.Speed) < 0.001f;

    public override void OnLoad()
    {
        Log.Info($"INFO wind-test: Time.WindAvailable {Time.WindAvailable}, capability: {Capabilities.Why("time.wind")}");
        _ = Run();
    }

    public override void OnUnload() => _unloaded = true;

    private async Task Run()
    {
        try
        {
            await All();
        }
        catch (Exception e)
        {
            Check("wind.threw", false, e.ToString());
        }
        Log.Info($"INFO wind-test done: {_pass} passed, {_fail} failed");
        while (!_unloaded)
        {
            Remember();
            await Wait(TimeSpan.FromSeconds(1));
        }
    }

    private void Remember()
    {
        if (Time.WindAvailable && Time.CloudDrift is { } d)
            File.WriteAllText(SavePath, JsonSerializer.Serialize(new Saved(Clouds(), d.Heading, d.Speed)));
    }

    private async Task All()
    {
        Check("wind.available", Time.WindAvailable, $"Time.WindAvailable {Time.WindAvailable}");
        if (!Time.WindAvailable) return;
        // a new world is made first: up to ten minutes
        var there = await Until(() => Time.WeatherChoiceAvailable && Time.CloudDrift != null, TimeSpan.FromMinutes(10));
        Check("wind.drift.there", there, $"{Text(Time.CloudDrift)} under {Clouds()}");
        if (!there) return;
        AfterRestart();
        await Basics();

        var speed = Time.HeldSpeed;
        Time.SetSpeed(ClockSpeed);
        try
        {
            await FourSkies();
            await NoClouds();
            await Rain();
        }
        finally
        {
            Time.SetSpeed(speed);
            await Time.ReleaseWeather(now: true);
        }
    }

    // ------------------------------------------------------------------ 6. what the start before this one left
    private void AfterRestart()
    {
        if (!File.Exists(SavePath))
        {
            Log.Info("INFO wind.restart: first start, nothing to compare");
            return;
        }
        var before = JsonSerializer.Deserialize<Saved>(File.ReadAllText(SavePath))!;
        var now = Time.CloudDrift!.Value;
        var same = Turn(before.Heading, now.Heading) < 0.5f && Math.Abs(before.Speed - now.Speed) < 0.05f;
        // either answer is allowed; time.md and docs/re/wind.md say NEW (the game rolls its weather anew after a load)
        Log.Info($"INFO wind.restart: {(same ? "SAME" : "NEW")} drift: before the stop to heading {before.Heading:0.0} at {before.Speed:0.00} m/s " +
                 $"under {before.Clouds}, now {Text(now)} under {Clouds()}");
    }

    // ------------------------------------------------------------------ 1. the drift
    private async Task Basics()
    {
        var d = Time.CloudDrift!.Value;
        var rad = d.Heading * MathF.PI / 180f;
        Check("wind.drift.range", d.Speed is >= 9.99f and <= 35.01f && d.Heading is >= 0f and < 360f, Text(d));
        Check("wind.drift.direction", Math.Abs(d.Direction.Length() - 1f) < 0.001f && d.Direction.Y == 0f &&
              Math.Abs(d.Direction.X - MathF.Sin(rad)) < 0.001f && Math.Abs(d.Direction.Z - MathF.Cos(rad)) < 0.001f,
            $"heading {d.Heading:0.0}, direction east {d.Direction.X:0.000} north {d.Direction.Z:0.000}");
        var (worker, refused) = await Task.Run(() =>
        {
            var read = Time.CloudDrift;
            try
            {
                Time.WeatherAt(FarAway);
                return (read, false);
            }
            catch (InvalidOperationException)
            {
                return (read, true);
            }
        });
        await Steps(1);
        Check("wind.threads", worker != null && refused, $"a worker thread reads the drift ({Text(worker)}); WeatherAt there {(refused ? "throws" : "ANSWERED")}");
    }

    // ------------------------------------------------------------------ 2. ten minutes under each cloud weather
    private async Task FourSkies()
    {
        var skies = Time.Weather[0].Choices.Where(c => !c.IsNothing).Select(c => c.Name).ToList();
        Check("wind.skies", skies.Count == 4, string.Join(", ", skies));
        var starts = new List<CloudDrift>();
        foreach (var sky in skies)
        {
            var set = await Time.SetWeather(sky, layer: 0);  // held: Kiln picks it at each of the game's rolls
            await Steps(2);
            if (!set.Ok || Time.CloudDrift is not { } last)
            {
                Check($"wind.sky.{sky}", false, $"{set}; drift {Text(Time.CloudDrift)}");
                continue;
            }
            starts.Add(last);
            // a change is one or more steps in a row in which the drift moved
            int steps = 0, still = 0, moving = 0, changes = 0, jumps = 0, outside = 0, gone = 0, minute = 0;
            var from = last;
            float biggest = 0;
            var clock = Stopwatch.StartNew();
            while (clock.Elapsed < GameSeconds(600))
            {
                if (clock.Elapsed >= GameSeconds(60 * minute))
                    Log.Info($"INFO wind.sky.{sky}: minute {minute++}: {Text(Time.CloudDrift)}; {Time.Weather[0]}");
                await Steps(1);
                steps++;
                if (Time.CloudDrift is not { } now)
                {
                    gone++;
                    continue;
                }
                if (now.Speed is < 9.99f or > 35.01f) outside++;
                if (Same(last, now))
                {
                    still++;
                    if (moving > 0) EndChange(last);
                }
                else
                {
                    if (moving++ == 0) from = last;
                    biggest = Math.Max(biggest, Turn(last.Heading, now.Heading));
                }
                last = now;
            }
            if (moving > 0) Log.Info($"INFO wind.sky.{sky}: still turning at the end");

            void EndChange(CloudDrift to)
            {
                var whole = Turn(from.Heading, to.Heading);
                // a turn of 30 degrees or more has to take several steps, or it was a jump
                var jump = whole >= 30f && biggest > whole / 2f;
                changes++;
                if (jump) jumps++;
                Log.Info($"INFO wind.sky.{sky}: roll: {Text(from)} -> {Text(to)} in {moving} steps, at most {biggest:0.0} degrees in one");
                moving = 0;
                biggest = 0;
            }

            Check($"wind.sky.{sky}", gone == 0 && outside == 0 && changes >= 1 && jumps == 0 && still > steps / 3,
                $"ten minutes: {changes} rolls, {jumps} jumps, {still} of {steps} steps unchanged, {outside} outside 10..35 m/s, {gone} without a drift");
        }
        Check("wind.sky.own", starts.Count == 4 && starts.Zip(starts.Skip(1)).All(p => !Same(p.First, p.Second)),
            $"each start has its own drift: {string.Join(" | ", starts.Select(s => Text(s)))}");
    }

    // ------------------------------------------------------------------ 3. no clouds
    private async Task NoClouds()
    {
        var set = await Time.SetWeather("none");
        await Steps(2);
        var wind = Time.KilnWindAt(FarAway);
        Check("wind.none", set.Ok && Time.CloudDrift == null && wind is { Direction: null, Heading: null, Force: KilnWindForce.Calm } w && Math.Abs(w.Strength - 0.10f) < 0.0001f,
            $"{set}; drift {Text(Time.CloudDrift)}, wind {wind}");
    }

    // ------------------------------------------------------------------ 4. and 5. rain, snow, the rule, the cost
    private async Task Rain()
    {
        var held = new List<WeatherResult>
        {
            await Time.SetWeather("rain"),
            await Time.SetWeather("rain_snow"),
            await Time.SetWeather("clouds_overcast", layer: 0),
        };
        await Wait(GameSeconds(90));  // past the longest fade-in
        Time.SetSpeed(1);             // and the fronts stay about where they are while the grid is asked
        Log.Info($"INFO wind.rain: {string.Join(" | ", held.Select(r => r.ToString()))}; {string.Join(" | ", Time.Weather)}");

        int asked = 0, wet = 0, white = 0, badSum = 0, badRule = 0, nulls = 0;
        (WorldPosition At, PlaceWeather W)? wettest = null, whitest = null;
        var firstBad = "";
        foreach (var y in new[] { 200.0, 600.0, 1000.0, 1400.0 })
        {
            for (var x = -1000.0; x <= 12000.0; x += 125.0)
            {
                for (var z = -1000.0; z <= 12000.0; z += 125.0)
                {
                    var at = new WorldPosition(x, y, z);
                    asked++;
                    if (Time.WeatherAt(at) is not { } w || Time.KilnWindAt(at) is not { } k)
                    {
                        nulls++;
                        continue;
                    }
                    float[] all = [w.Clear, w.Rain, w.Snow, w.Blizzard];
                    if (all.Any(v => v is < 0f or > 1f) || Math.Abs(all.Sum() - 1f) > 0.001f || Math.Abs(all[(int)w.Kind] - all.Max()) > 0f)
                    {
                        badSum++;
                        firstBad = firstBad.Length > 0 ? firstBad : $"{at}: {Text(w)} {w.Kind}";
                    }
                    if (!FollowsTheRule(Time.CloudDrift, w, k))
                    {
                        badRule++;
                        firstBad = firstBad.Length > 0 ? firstBad : $"{at}: {Text(w)}, drift {Text(Time.CloudDrift)}, {k}";
                    }
                    if (w.Rain > 0.01f) wet++;
                    if (w.Snow > 0.01f) white++;
                    if (wettest == null || w.Rain > wettest.Value.W.Rain) wettest = (at, w);
                    if (whitest == null || w.Snow > whitest.Value.W.Snow) whitest = (at, w);
                }
                await Steps(1);  // a row a step
            }
        }
        Check("wind.places", nulls == 0 && badSum == 0, $"{asked} places: {nulls} without an answer, {badSum} with odd weights; {firstBad}");
        Check("wind.rule", badRule == 0, $"Kiln's number is the documented rule at {asked - badRule} of {asked} places; {firstBad}");
        Check("wind.rain", wet > 0 && wettest!.Value.W.Rain > 0.5f && wet + white < asked,
            $"{wet} places with rain; the most at {wettest?.At}: {(wettest is { } r ? Text(r.W) : "")}, {(wettest is { } rk ? Time.KilnWindAt(rk.At) : null)}");
        Check("wind.snow", white > 0 && whitest!.Value.W.Snow > 0.5f,
            $"{white} places with snow; the most at {whitest?.At}: {(whitest is { } s ? Text(s.W) : "")}, {(whitest is { } sk ? Time.KilnWindAt(sk.At) : null)}");
        if (whitest is { } top)
        {
            for (var y = 0.0; y <= 1400.0; y += 100.0)
            {
                if (Time.WeatherAt(new WorldPosition(top.At.X, y, top.At.Z)) is { } w)
                    Log.Info($"INFO wind.snow.line: height {y:0}: {Text(w)} ({w.DisplayName})");
            }
        }
        Check("wind.off-the-map", Time.WeatherAt(FarAway) is { Clear: 1f, Rain: 0f, Snow: 0f, Blizzard: 0f }, $"{FarAway}: {Time.WeatherAt(FarAway)}");

        var place = wettest?.At ?? FarAway;
        double worst = 0, sum = 0;
        for (var step = 0; step < 50; step++)
        {
            var t = Stopwatch.GetTimestamp();
            for (var i = 0; i < 100; i++) Time.KilnWindAt(new WorldPosition(place.X + i * 7, place.Y, place.Z - i * 7));
            var ms = Stopwatch.GetElapsedTime(t).TotalMilliseconds;
            worst = Math.Max(worst, ms);
            sum += ms;
            await Steps(1);
        }
        Check("wind.cost", sum / 50 < 2.0, $"a hundred places in one step: {sum / 50:0.000} ms on average, {worst:0.000} ms at most (a step has 40 ms)");
    }

    // time.md "Kiln's wind rule", written out a second time
    private static bool FollowsTheRule(CloudDrift? drift, PlaceWeather w, KilnWind k)
    {
        var d = drift is { } v ? Math.Clamp((v.Speed - 10f) / 25f, 0f, 1f) : 0f;
        var strength = Math.Clamp(0.10f + 0.40f * d + 0.30f * (w.Rain + w.Snow) + 0.65f * w.Blizzard, 0f, 1f);
        var force = k.Strength < 0.25f ? KilnWindForce.Calm : k.Strength < 0.55f ? KilnWindForce.Breezy : k.Strength < 0.75f ? KilnWindForce.Strong : KilnWindForce.Storm;
        return Math.Abs(k.Strength - strength) < 0.0005f && k.Force == force && k.Heading == drift?.Heading && k.Direction == drift?.Direction;
    }
}
