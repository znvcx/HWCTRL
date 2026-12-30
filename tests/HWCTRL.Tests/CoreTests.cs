using HwCtrl.App;
using HwCtrl.Core;
using HwCtrl.Hardware;
using HwCtrl.Lighting;
using Xunit;

public class FanTests
{
    sealed class FakeSource : IHardwareSource
    {
        public Dictionary<string, double> Duties = [];
        public List<string> Released = [];
        public void Open() { }
        public Snapshot Read() => Snapshot.Empty;
        public string? Broken;
        public bool FailRelease;
        public string? FailReleaseFor;
        public void SetDuty(string id, double p) { if (id == Broken) throw new InvalidOperationException(); Duties[id] = p; }
        public void Release(string id)
        {
            if (FailRelease || id == FailReleaseFor) throw new InvalidOperationException("Détail de panne privé");
            Duties.Remove(id);
            Released.Add(id);
        }
        public void Dispose() { }
    }

    static Snapshot Snap(double? cpu, double? gpu, params FanReading[] fans) =>
        new("", cpu is null ? null : new("cpu", cpu, 10, null, null), gpu is null ? null : new("gpu", gpu, 10, null, null), null, fans, []);
    static FanReading Fan(string id = "a", double duty = 40, double rpm = 900, bool gpu = false) => new(id, id, "", rpm, duty, gpu);
    static readonly DateTime Now = new(2026, 1, 1);

    [Fact]
    public void Diagnostic_restores_other_fans_after_a_release_failure()
    {
        using var src = new FakeSource { FailReleaseFor = "a" };
        using var report = new StringWriter();

        Assert.False(Diagnostic.RestoreFans(report, src, [Fan("a"), Fan("b")]));

        Assert.Equal(["b"], src.Released);
        Assert.Contains("Restitution du ventilateur a impossible (InvalidOperationException", report.ToString());
        Assert.DoesNotContain("Détail de panne privé", report.ToString());
    }

    [Fact]
    public void Diagnostic_tests_other_fans_after_a_refused_command()
    {
        var src = new FakeSource { Broken = "a" };
        using var report = new StringWriter();
        var refused = new HashSet<string>();

        Diagnostic.PushFans(report, src, [Fan("a"), Fan("b")], refused);
        Diagnostic.PushFans(report, src, [Fan("a"), Fan("b")], refused);

        Assert.Equal(100, src.Duties["b"]);
        Assert.Equal("a", Assert.Single(refused));
        Assert.Single(report.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries));
        Assert.Contains("Commande du ventilateur a refusée (InvalidOperationException", report.ToString());
    }

    [Theory]
    [InlineData(10, 30)] [InlineData(35, 30)] [InlineData(45, 37.5)] [InlineData(85, 100)] [InlineData(120, 100)]
    public void Curve_interpolates_and_clamps(double t, double expected) =>
        Assert.Equal(expected, FanRegulator.Evaluate(new FanConfig().Points, t), 6);

    [Fact]
    public void First_run_changes_nothing()
    {
        var (src, cfg) = (new FakeSource(), new AppConfig());
        new FanEngine(src, cfg).Tick(Snap(70, 70, Fan()), 1, Now);
        Assert.Empty(src.Duties);
    }

    [Fact]
    public void Output_ramps_faster_up_than_down()
    {
        var c = new FanConfig { Mode = FanMode.Fixed, Fixed = 100 };
        var r = new FanRegulator();
        Assert.Equal(52, r.Step(c, null, 40, 1));
        c.Fixed = 20;
        Assert.Equal(48, r.Step(c, null, 40, 1));
    }

    [Fact]
    public void Curve_step_smooths_asymmetrically_clamps_to_min_and_resets_on_null()
    {
        var c = new FanConfig { Mode = FanMode.Curve, Min = 30, Points = [new(30, 20), new(80, 100)] };
        FanRegulator up = new(), down = new();
        var baseUp = up.Step(c, 55, 50, 1)!.Value;
        var baseDown = down.Step(c, 55, 50, 1)!.Value;

        var rose = up.Step(c, 75, null, 1)!.Value - baseUp;
        var fell = baseDown - down.Step(c, 35, null, 1)!.Value;
        Assert.True(rose > fell);

        Assert.Null(up.Step(c, null, null, 1));
        Assert.Equal(30, up.Step(c, 30, null, 1));
    }

    [Fact]
    public void Missing_sensor_returns_fan_to_bios()
    {
        var (src, cfg) = (new FakeSource(), new AppConfig());
        cfg.Fans["a"] = new() { Mode = FanMode.Curve, Source = "cpu.temp" };
        var e = new FanEngine(src, cfg);
        e.Tick(Snap(60, null, Fan()), 1, Now);
        Assert.True(src.Duties.ContainsKey("a"));
        e.Tick(Snap(null, null, Fan()), 1, Now);
        Assert.Equal(["a"], src.Released);
    }

    [Fact]
    public void Failed_bios_release_is_retried_while_sensor_is_missing()
    {
        var (src, cfg) = (new FakeSource(), new AppConfig());
        cfg.Fans["a"] = new() { Mode = FanMode.Curve, Source = "cpu.temp" };
        var e = new FanEngine(src, cfg);
        e.Tick(Snap(60, null, Fan()), 1, Now);

        src.FailRelease = true;
        e.Tick(Snap(null, null, Fan()), 1, Now.AddSeconds(1));
        Assert.True(src.Duties.ContainsKey("a"));

        src.FailRelease = false;
        e.Tick(Snap(null, null, Fan()), 1, Now.AddSeconds(2));
        Assert.Equal(["a"], src.Released);
        Assert.Empty(src.Duties);
    }

    [Fact]
    public void Critical_temperature_forces_full_speed_until_cooled()
    {
        var (src, cfg) = (new FakeSource(), new AppConfig());
        cfg.Fans["a"] = new() { Mode = FanMode.Fixed, Fixed = 20 };
        var e = new FanEngine(src, cfg);
        e.Tick(Snap(96, 50, Fan()), 1, Now); Assert.Equal(100, src.Duties["a"]);
        e.Tick(Snap(90, 50, Fan()), 1, Now); Assert.Equal(100, src.Duties["a"]);
        e.Tick(Snap(80, 50, Fan()), 1, Now); Assert.True(src.Duties["a"] < 100);
    }

    [Fact]
    public void Exiting_critical_resets_regulator_and_ramps_down_from_full_speed()
    {
        var (src, cfg) = (new FakeSource(), new AppConfig());
        cfg.Fans["a"] = new() { Mode = FanMode.Fixed, Fixed = 20 };
        var e = new FanEngine(src, cfg);
        e.Tick(Snap(50, 50, Fan(duty: 30)), 1, Now); Assert.Equal(26, src.Duties["a"]);
        e.Tick(Snap(96, 50, Fan(duty: 100)), 1, Now); Assert.Equal(100, src.Duties["a"]);
        e.Tick(Snap(80, 50, Fan(duty: 100)), 1, Now); Assert.Equal(96, src.Duties["a"]);
    }

    [Fact]
    public void Pump_is_detected_protected_and_skipped_by_profiles()
    {
        var (src, cfg) = (new FakeSource(), new AppConfig());
        var e = new FanEngine(src, cfg);
        e.Tick(Snap(50, 50, Fan("pump", 100, 2368), Fan("a")), 1, Now);
        Assert.True(cfg.Fans["pump"].Pump); Assert.False(cfg.Fans["a"].Pump);
        FanProfiles.Apply("silent", cfg, _ => false);
        Assert.Equal(FanMode.Auto, cfg.Fans["pump"].Mode);
        Assert.Equal(FanMode.Curve, cfg.Fans["a"].Mode);
        Assert.Equal(60, new FanRegulator().Step(new() { Pump = true, Mode = FanMode.Fixed, Fixed = 10 }, null, 60, 1));
    }

    [Fact]
    public void Test_runs_full_speed_then_releases()
    {
        var (src, cfg) = (new FakeSource(), new AppConfig());
        var e = new FanEngine(src, cfg);
        e.Test("a", Now);
        e.Tick(Snap(50, 50, Fan()), 1, Now); Assert.Equal(100, src.Duties["a"]);
        e.Tick(Snap(50, 50, Fan()), 1, Now.AddSeconds(7)); Assert.Equal(["a"], src.Released);
    }

    [Fact]
    public void Custom_settings_survive_a_profile_switch()
    {
        var cfg = new AppConfig { Fans = { ["a"] = new() { Mode = FanMode.Fixed, Fixed = 63 } } };
        FanProfiles.MarkCustom(cfg);
        FanProfiles.Apply("performance", cfg, _ => false);
        Assert.Equal(FanMode.Curve, cfg.Fans["a"].Mode);
        FanProfiles.Apply("custom", cfg, _ => false);
        Assert.Equal((FanMode.Fixed, 63.0), (cfg.Fans["a"].Mode, cfg.Fans["a"].Fixed));
    }

    [Fact]
    public void New_hardware_inherits_active_profile()
    {
        var (src, cfg) = (new FakeSource(), new AppConfig { Profile = "balanced" });
        new FanEngine(src, cfg).Tick(Snap(50, 50, Fan("nouveau")), 1, Now);
        Assert.True(src.Duties.ContainsKey("nouveau"));
    }

    [Fact]
    public void FansDiscovered_fires_only_when_new_fan_appears()
    {
        var (src, cfg) = (new FakeSource(), new AppConfig());
        var e = new FanEngine(src, cfg);
        var count = 0;
        e.FansDiscovered += () => count++;

        e.Tick(Snap(50, 50, Fan("a")), 1, Now);
        e.Tick(Snap(50, 50, Fan("a")), 1, Now.AddSeconds(1));
        Assert.Equal(1, count);

        e.Tick(Snap(50, 50, Fan("a"), Fan("b")), 1, Now.AddSeconds(2));
        Assert.Equal(2, count);
    }

    [Fact]
    public void Broken_fan_is_released_without_affecting_others()
    {
        var (src, cfg) = (new FakeSource { Broken = "a" }, new AppConfig { Profile = "balanced" });
        var e = new FanEngine(src, cfg);
        for (var i = 0; i < 4; i++) e.Tick(Snap(50, 50, Fan("a"), Fan("b")), 1, Now);
        Assert.True(e.IsFaulty("a")); Assert.False(e.IsFaulty("b"));
        Assert.Contains("a", src.Released); Assert.True(src.Duties.ContainsKey("b"));
    }

    [Fact]
    public void ReleaseAll_hands_back_every_held_fan()
    {
        var (src, cfg) = (new FakeSource(), new AppConfig { Profile = "balanced" });
        var e = new FanEngine(src, cfg);
        e.Tick(Snap(50, 50, Fan("a"), Fan("b")), 1, Now);
        e.ReleaseAll();
        Assert.Equal(["a", "b"], src.Released.Order());
    }

    [Fact]
    public void Failed_global_release_is_retried_when_sensor_is_missing()
    {
        var (src, cfg) = (new FakeSource(), new AppConfig());
        cfg.Fans["a"] = new() { Mode = FanMode.Curve, Source = "cpu.temp" };
        var e = new FanEngine(src, cfg);
        e.Tick(Snap(60, null, Fan()), 1, Now);

        src.FailRelease = true;
        e.ReleaseAll();
        Assert.True(src.Duties.ContainsKey("a"));

        src.FailRelease = false;
        e.Tick(Snap(null, null, Fan()), 1, Now.AddSeconds(1));
        Assert.Equal(["a"], src.Released);
        Assert.Empty(src.Duties);
    }
}

public class LightTests
{
    [Fact]
    public void Every_effect_renders_any_length_without_failing()
    {
        foreach (var kind in Effects.Kinds)
            foreach (var n in new[] { 0, 1, 4, 120 })
                foreach (var colors in new[] { 1, 5 })
                    foreach (var reverse in new[] { false, true })
                        for (var t = 0.0; t < 4000; t += 97.3)
                            Effects.Render(new() { Kind = kind, Colors = [.. Enumerable.Repeat("#FF0000", colors)], Reverse = reverse }, t, 150, new Rgb[n]);
    }

    [Fact]
    public void Animated_effects_move_and_static_does_not()
    {
        foreach (var kind in Effects.Kinds)
        {
            Rgb[] a = new Rgb[20], b = new Rgb[20];
            Effects.Render(new() { Kind = kind }, 10, 50, a); Effects.Render(new() { Kind = kind }, 11.3, 50, b);
            Assert.Equal(kind is "static" or "temperature" or "load", a.SequenceEqual(b));
        }
    }

    [Fact]
    public void Load_gauge_fills_with_load()
    {
        int Lit(double load) { var l = new Rgb[10]; Effects.Render(new() { Kind = "load", Colors = ["#FFFFFF"] }, 0, load, l); return l.Count(c => c.R > 128); }
        Assert.Equal((0, 5, 10), (Lit(0), Lit(50), Lit(100)));
    }

    [Fact]
    public void Breathing_walks_through_each_colour()
    {
        var seen = new HashSet<string>();
        var fx = new EffectConfig { Kind = "breathe", Colors = ["#FF0000", "#00FF00", "#0000FF"], Speed = 0 };
        // Vitesse 0 : un souffle dure 20 s, maximum à mi-parcours.
        for (var i = 0; i < 3; i++) { var l = new Rgb[1]; Effects.Render(fx, 10 + i * 20, null, l); seen.Add($"{l[0].R / 200}{l[0].G / 200}{l[0].B / 200}"); }
        Assert.Equal(["001", "010", "100"], seen.Order());
    }

    [Fact]
    public void Heat_goes_from_blue_to_red()
    {
        Assert.True(Effects.HeatColor(20).B > 200); Assert.True(Effects.HeatColor(95).R > 200 && Effects.HeatColor(95).G == 0);
    }
}

public class ConfigTests
{
    static string Temp() => Directory.CreateTempSubdirectory("hwctrl").FullName;

    [Fact]
    public void Round_trips()
    {
        var store = new ConfigStore(Temp());
        var c = store.Load();
        c.Fans["x"] = new() { Name = "Avant", Mode = FanMode.Curve, Points = [new(20, 10), new(90, 95)] };
        c.Light.ZoneSizes["k|1"] = 42;
        store.Save(c);
        var r = store.Load();
        Assert.Equal(("Avant", FanMode.Curve, 42), (r.Fans["x"].Name, r.Fans["x"].Mode, r.Light.ZoneSizes["k|1"]));
        Assert.Equal(new CurvePoint(90, 95), r.Fans["x"].Points[1]);
    }

    [Theory]
    [InlineData("{ cassé")] [InlineData("null")] [InlineData("{\"light\":null,\"fans\":null}")]
    [InlineData("{\"profile\":null}")] [InlineData("{\"profile\":\"inconnu\"}")]
    [InlineData("{\"fans\":{\"a\":{\"mode\":99,\"points\":[],\"min\":-5,\"fixed\":900}},\"light\":{\"effect\":{\"kind\":\"inconnu\",\"colors\":[\"zz\"]}}}")]
    public void Damaged_file_falls_back_to_safe_values(string text)
    {
        var dir = Temp();
        File.WriteAllText(Path.Combine(dir, "config.json"), text);
        var c = new ConfigStore(dir).Load();
        Assert.True(FanProfiles.Exists(c.Profile));
        Assert.All(c.Fans.Values, f => { Assert.True(Enum.IsDefined(f.Mode)); Assert.True(f.Points.Count >= 2); Assert.InRange(f.Fixed, 0, 100); Assert.InRange(f.Min, 0, 100); });
        Assert.Contains(c.Light.Effect.Kind, Effects.Kinds);
        Assert.NotEmpty(c.Light.Effect.Colors);
    }

    [Fact]
    public void Invalid_profile_resets_non_pump_fans_to_auto()
    {
        var dir = Temp();
        File.WriteAllText(Path.Combine(dir, "config.json"), "{\"profile\":\"inconnu\",\"fans\":{\"a\":{\"mode\":\"fixed\",\"fixed\":60},\"p\":{\"mode\":\"fixed\",\"fixed\":80,\"pump\":true}}}");
        var c = new ConfigStore(dir).Load();
        Assert.Equal("auto", c.Profile);
        Assert.Equal(FanMode.Auto, c.Fans["a"].Mode);
        Assert.Equal(FanMode.Fixed, c.Fans["p"].Mode);
    }

    [Fact]
    public async Task Concurrent_saves_do_not_collide()
    {
        var store = new ConfigStore(Temp());
        var c = store.Load();
        var tasks = Enumerable.Range(0, 16).Select(i => Task.Run(() =>
        {
            for (var j = 0; j < 20; j++)
            {
                lock (c.Sync) c.Light.Brightness = (i * 20 + j) % 100;
                store.Save(c);
            }
        })).ToArray();
        await Task.WhenAll(tasks);
        Assert.InRange(store.Load().Light.Brightness, 0, 100);
    }

    [Fact]
    public void Demo_rivals_populate_and_clear_suspended()
    {
        var cfg = new AppConfig();
        using var rivals = new Rivals(cfg, demo: true);
        var done = new ManualResetEventSlim();
        rivals.Changed += () => { if (!rivals.Busy) done.Set(); };

        rivals.Disable();
        Assert.True(done.Wait(3000));
        lock (cfg.Sync) Assert.NotEmpty(cfg.Light.Suspended);

        done.Reset();
        rivals.Restore();
        Assert.True(done.Wait(3000));
        lock (cfg.Sync) Assert.Empty(cfg.Light.Suspended);
    }
}

public class LightEngineTests
{
    sealed class Recorder : ILightBackend
    {
        public readonly List<(string Key, Rgb[] Leds)> Sent = [];
        public readonly List<string> Held = [];
        public BackendState State => BackendState.Ready;
        public IReadOnlyList<LightDevice> Devices { get; init; } =
        [
            new(0, "ram", "RAM", "Dram", true, [new(0, "1", 2, 2, 2)]),
            new(1, "mouse", "Souris", "Mouse", true, [new(0, "1", 2, 2, 2), new(1, "2", 2, 2, 2)]),
        ];
        public event Action? Changed { add { } remove { } }
        public void Start() { }
        public void Rescan() { }
        public void Resize(LightDevice d, LightZone z, int n) { }
        public void TakeOver() { }
        public void Hold(LightDevice d) { lock (Sent) Held.Add(d.Key); }
        public void Push(LightDevice d, ReadOnlySpan<Rgb> leds) { lock (Sent) Sent.Add((d.Key, leds.ToArray())); }
        public void Dispose() { }
    }

    static Recorder Play(AppConfig c, Action<LightEngine>? act = null)
    {
        var r = new Recorder();
        using (var e = new LightEngine(r, c, () => Snapshot.Empty)) { act?.Invoke(e); e.Start(); Thread.Sleep(900); }
        Thread.Sleep(100);
        return r;
    }

    [Fact]
    public void Direct_mode_is_reasserted_and_memory_gets_fewer_frames()
    {
        var r = Play(new() { Light = { On = true, Touched = true, Effect = new() { Kind = "rainbow", Speed = 90 } } });
        Assert.Contains("mouse", r.Held);
        Assert.DoesNotContain("ram", r.Held);
        Assert.InRange(r.Sent.Count(x => x.Key == "ram"), 1, 5);
        Assert.True(r.Sent.Count(x => x.Key == "mouse") > 8);
    }

    [Fact]
    public void Identify_lights_only_the_requested_zone()
    {
        var white = new Rgb(255, 255, 255);
        var r = Play(new() { Light = { On = true, Touched = true, Effect = new() { Kind = "rainbow" } } }, e => e.Identify("mouse", 1));
        Assert.Equal([default, default, white, white], r.Sent.First(x => x.Key == "mouse").Leds);
        Assert.All(r.Sent.First(x => x.Key == "ram").Leds, c => Assert.Equal(default, c));
    }

    [Theory]
    [InlineData("missing", 0)]
    [InlineData("mouse", 99)]
    [InlineData("offline", 0)]
    [InlineData("empty", 0)]
    public void Identify_ignores_unavailable_or_empty_zones(string device, int zone)
    {
        var r = new Recorder
        {
            Devices =
            [
                new(0, "mouse", "Souris", "Mouse", true, [new(0, "1", 2, 2, 2)]),
                new(1, "offline", "Clavier", "Keyboard", false, [new(0, "1", 2, 2, 2)]),
                new(2, "empty", "Vide", "Strip", true, [new(0, "1", 0, 0, 0)]),
            ],
        };
        var cfg = new AppConfig { Light = { On = true, Touched = true, Effect = new() { Kind = "static", Colors = ["#00FF00"] } } };
        using (var e = new LightEngine(r, cfg, () => Snapshot.Empty))
        {
            e.Identify(device, zone);
            e.Start();
            Thread.Sleep(250);
        }
        var mouseFrames = r.Sent.Where(x => x.Key == "mouse").ToList();
        Assert.NotEmpty(mouseFrames);
        Assert.All(mouseFrames.First().Leds, c => Assert.Equal(new Rgb(0, 255, 0), c));
    }

    [Fact]
    public void Nothing_is_sent_before_first_choice()
    {
        var r = Play(new());
        Assert.Empty(r.Sent); Assert.Empty(r.Held);
    }

    [Theory]
    [InlineData(0, 0)] [InlineData(3, 0)] [InlineData(61, 64)] [InlineData(252, 255)] [InlineData(255, 255)]
    public void Memory_colors_are_rounded(byte from, byte to) => Assert.Equal(new Rgb(to, to, to), LightEngine.Coarse(new(from, from, from)));

    [Fact]
    public void Reactive_effect_gives_all_zones_the_same_smoothed_color_per_frame()
    {
        var temp = 35.0;
        var r = new Recorder();
        var cfg = new AppConfig { Light = { On = true, Touched = true, Effect = new() { Kind = "temperature", Source = "cpu.temp" } } };
        using (var e = new LightEngine(r, cfg, () => new("", new("cpu", temp, 10, null, null), null, null, [], [])))
        {
            e.Start();
            Thread.Sleep(150);
            temp = 90.0;
            Thread.Sleep(300);
        }
        var mouseFrames = r.Sent.Where(x => x.Key == "mouse").Select(x => x.Leds).ToList();
        Assert.NotEmpty(mouseFrames);
        Assert.All(mouseFrames, leds => Assert.Single(leds.Distinct()));
    }

    [Fact]
    public void LightEngine_disposes_cleanly_and_idempotently()
    {
        var r = new Recorder();
        using var e = new LightEngine(r, new AppConfig(), () => Snapshot.Empty);
        e.Start();
        Thread.Sleep(80);
        e.Dispose();
        e.Dispose();
        e.Start();
    }

    [Fact]
    public void OpenRgbBackend_and_ChildProcesses_dispose_cleanly_and_idempotently()
    {
        using var job = new ChildProcesses();
        job.Dispose();

        var missing = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "OpenRGB.exe");
        using var backend = new OpenRgbBackend(missing, Path.GetTempPath(), new AppConfig());
        backend.Start();
        backend.Dispose();
        backend.Dispose();
    }

    [Fact]
    public void OpenRgbBackend_only_accumulates_failures_that_are_close_together()
    {
        Assert.Equal(5, OpenRgbBackend.NextFailures(4, TimeSpan.Zero));
        Assert.Equal(5, OpenRgbBackend.NextFailures(4, TimeSpan.FromMinutes(5)));
        Assert.Equal(1, OpenRgbBackend.NextFailures(4, TimeSpan.FromHours(2)));
    }
}

public class TemperatureServerTests
{
    static readonly Snapshot Snap = new("", new("cpu", 54.26, 10, null, null), null, null, [], []);
    static readonly Snapshot Both = new("", new("cpu", 54.26, 10, null, null), new("gpu", 67.84, 30, null, null), null, [], []);

    [Fact]
    public void Answer_formats_cpu_gpu_missing_and_unknown_sensors_without_listener()
    {
        using var cpu = System.Text.Json.JsonDocument.Parse(TemperatureServer.Answer(Both, "cpu.temp"));
        Assert.Equal("ok", cpu.RootElement.GetProperty("result").GetString());
        Assert.Equal(54.3, cpu.RootElement.GetProperty("value").GetDouble());
        Assert.Equal("{0:F1} °", cpu.RootElement.GetProperty("format").GetString());

        using var gpu = System.Text.Json.JsonDocument.Parse(TemperatureServer.Answer(Both, "gpu.temp"));
        Assert.Equal("ok", gpu.RootElement.GetProperty("result").GetString());
        Assert.Equal(67.8, gpu.RootElement.GetProperty("value").GetDouble());

        using var missing = System.Text.Json.JsonDocument.Parse(TemperatureServer.Answer(Snap, "gpu.temp"));
        Assert.Equal("fail", missing.RootElement.GetProperty("result").GetString());

        using var unknown = System.Text.Json.JsonDocument.Parse(TemperatureServer.Answer(Both, "cpu.load"));
        Assert.Equal("fail", unknown.RootElement.GetProperty("result").GetString());

        using var none = System.Text.Json.JsonDocument.Parse(TemperatureServer.Answer(Both, null));
        Assert.Equal("fail", none.RootElement.GetProperty("result").GetString());
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task Gives_temperatures_and_nothing_else()
    {
        const int port = 18734;
        using var server = new TemperatureServer(() => Snap, port);
        server.Start();
        using var http = new HttpClient { BaseAddress = new($"http://127.0.0.1:{port}") };
        async Task<string> Ask(string id) => await (await http.PostAsync($"/Sensor?action=Get&id={id}", new StringContent(""))).Content.ReadAsStringAsync();

        using var cpu = System.Text.Json.JsonDocument.Parse(await Ask("cpu.temp"));
        Assert.Equal("ok", cpu.RootElement.GetProperty("result").GetString());
        Assert.Equal(54.3, cpu.RootElement.GetProperty("value").GetDouble());
        Assert.Contains("fail", await Ask("gpu.temp"));
        Assert.Contains("fail", await Ask("cpu.load"));
        Assert.Equal(System.Net.HttpStatusCode.NotFound, (await http.GetAsync("/Sensor?action=Set&id=cpu.temp&value=1")).StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.NotFound, (await http.GetAsync("/")).StatusCode);
    }
}
