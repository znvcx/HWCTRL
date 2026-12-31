using System.Text.Json;
using HwCtrl.App;
using HwCtrl.Core;
using HwCtrl.Hardware;
using HwCtrl.Lighting;
using Xunit;

public class BridgeTests
{
    [Fact]
    public void Catalog_and_led_previews_share_effect_ids()
    {
        using var rig = new Rig();
        var ready = false;
        rig.Bridge.Ready += () => ready = true;
        rig.Bridge.Handle("""{"t":"ready"}""");
        Assert.True(ready);

        var catalog = Read(rig.Bridge.CatalogMessage(), "catalog");
        var profiles = catalog.GetProperty("profiles").EnumerateArray().ToArray();
        Assert.Equal(Catalog.Profiles.Select(p => p.Id), profiles.Select(p => p.GetProperty("id").GetString()));
        Assert.Equal(Catalog.Profiles[0].Label, profiles[0].GetProperty("label").GetString());
        Assert.Equal(Catalog.Profiles[0].Hint, profiles[0].GetProperty("hint").GetString());
        var sources = catalog.GetProperty("sources").EnumerateArray();
        Assert.Equal(Catalog.Sources.Select(s => (s.Id, s.Label)),
            sources.Select(s => (s[0].GetString()!, s[1].GetString()!)));
        var effects = catalog.GetProperty("effects").EnumerateArray().ToArray();
        Assert.Equal(Catalog.EffectKinds, effects.Select(e => e.GetProperty("id").GetString()));
        foreach (var (effect, entry) in Catalog.Effects.Zip(effects))
        {
            Assert.Equal(effect.Label, entry.GetProperty("label").GetString());
            Assert.Equal(effect.Options, entry.GetProperty("options").EnumerateArray().Select(o => o.GetString()));
        }

        var leds = Read(rig.Bridge.LedMessage(), "leds");
        Assert.Equal(JsonValueKind.Object, leds.GetProperty("devices").ValueKind);
        Assert.Equal(JsonValueKind.Null, leds.GetProperty("previews").ValueKind);
        rig.Bridge.Handle("""{"t":"page","page":"light"}""");
        var previews = Read(rig.Bridge.LedMessage(), "leds").GetProperty("previews");
        Assert.Equal(Catalog.EffectKinds.Order(), previews.EnumerateObject().Select(p => p.Name).Order());
        Assert.All(previews.EnumerateObject(), p => Assert.Matches("^[0-9a-f]{120}$", p.Value.GetString()!));
    }

    [Fact]
    public void Participation_is_asked_until_answered()
    {
        using var rig = new Rig();
        Assert.True(Read(rig.Bridge.TelemetryMessage(), "telemetry").GetProperty("ask").GetBoolean());
        var changed = 0;
        rig.Telemetry.Changed += () => changed++;
        rig.Bridge.Handle("""{"t":"participate","on":false}""");
        var message = Read(rig.Bridge.TelemetryMessage(), "telemetry");
        Assert.False(message.GetProperty("ask").GetBoolean());
        Assert.False(message.GetProperty("enabled").GetBoolean());
        Assert.Equal(1, changed);
    }

    [Fact]
    public void Fan_commands_are_reflected_in_config_and_tick()
    {
        using var rig = new Rig();
        rig.Config.Fans["cpu-fan"] = new FanConfig();
        rig.Bridge.Handle("""{"t":"profile","name":"balanced"}""");
        Assert.Equal("balanced", Read(rig.Bridge.ConfigMessage(), "config").GetProperty("config").GetProperty("profile").GetString());
        rig.Bridge.Handle("""{"t":"fan","id":"cpu-fan","patch":{"mode":"fixed","fixed":120,"min":-5,"name":"CPU"}}""");
        rig.Bridge.Handle("""{"t":"test","id":"cpu-fan"}""");
        rig.Bridge.Handle("""{"t":"closeToTray","on":false}""");
        var message = Read(rig.Bridge.ConfigMessage(), "config");
        Assert.True(message.GetProperty("demo").GetBoolean());
        Assert.False(message.GetProperty("autostart").GetBoolean());
        Assert.Equal(JsonValueKind.Null, message.GetProperty("autostartError").ValueKind);
        Assert.True(message.GetProperty("pawnio").GetBoolean());
        var config = message.GetProperty("config");
        Assert.False(config.GetProperty("closeToTray").GetBoolean());
        Assert.Equal("custom", config.GetProperty("profile").GetString());
        var fan = config.GetProperty("fans").GetProperty("cpu-fan");
        Assert.Equal("fixed", fan.GetProperty("mode").GetString());
        Assert.Equal("CPU", fan.GetProperty("name").GetString());
        Assert.Equal(100, fan.GetProperty("fixed").GetDouble());
        Assert.Equal(0, fan.GetProperty("min").GetDouble());

        var snapshot = new Snapshot("Carte mère", new("CPU", 45, 12, null, null), null, new(4, 16, 25),
            [new("cpu-fan", "Ventilateur CPU", "Carte mère", 800, 35, false)],
            [new("cpu-sensor", "CPU", "Carte mère", 45)]);
        var tick = Read(rig.Bridge.TickMessage(snapshot), "tick");
        Assert.Equal("Carte mère", tick.GetProperty("board").GetString());
        Assert.Equal(45, tick.GetProperty("cpu").GetProperty("temp").GetDouble());
        Assert.Equal(JsonValueKind.Null, tick.GetProperty("gpu").ValueKind);
        Assert.Equal(16, tick.GetProperty("ram").GetProperty("totalGb").GetDouble());
        Assert.Equal("cpu-sensor", tick.GetProperty("temps")[0].GetProperty("id").GetString());
        Assert.False(tick.GetProperty("critical").GetBoolean());
        Assert.Equal(JsonValueKind.Null, tick.GetProperty("error").ValueKind);
        var reading = Assert.Single(tick.GetProperty("fans").EnumerateArray());
        Assert.Equal("cpu-fan", reading.GetProperty("id").GetString());
        Assert.Equal(800, reading.GetProperty("rpm").GetDouble());
        Assert.Equal(35, reading.GetProperty("duty").GetDouble());
        Assert.False(reading.GetProperty("isGpu").GetBoolean());
        Assert.True(reading.GetProperty("testing").GetBoolean());
        Assert.False(reading.GetProperty("faulty").GetBoolean());
    }

    [Fact]
    public void Light_commands_clamp_brightness_and_allow_clearing_an_override()
    {
        using var rig = new Rig();
        rig.Bridge.Handle("""{"t":"light","patch":{"on":false,"brightness":-15}}""");
        var light = Read(rig.Bridge.ConfigMessage(), "config").GetProperty("config").GetProperty("light");
        Assert.False(light.GetProperty("on").GetBoolean());
        Assert.Equal(0, light.GetProperty("brightness").GetDouble());
        rig.Bridge.Handle("""{"t":"effect","device":"live","effect":{"kind":"breathe","speed":105,"colors":["bad","#112233"],"reverse":true}}""");
        light = Read(rig.Bridge.ConfigMessage(), "config").GetProperty("config").GetProperty("light");
        Assert.True(light.GetProperty("on").GetBoolean());
        Assert.Equal("rainbow", light.GetProperty("effect").GetProperty("kind").GetString());
        var effect = light.GetProperty("overrides").GetProperty("live");
        Assert.Equal("breathe", effect.GetProperty("kind").GetString());
        Assert.Equal(100, effect.GetProperty("speed").GetDouble());
        Assert.True(effect.GetProperty("reverse").GetBoolean());
        Assert.Equal("#112233", Assert.Single(effect.GetProperty("colors").EnumerateArray()).GetString());
        rig.Bridge.Handle("""{"t":"effect","device":"live","effect":null}""");
        light = Read(rig.Bridge.ConfigMessage(), "config").GetProperty("config").GetProperty("light");
        Assert.Empty(light.GetProperty("overrides").EnumerateObject());
    }

    [Fact]
    public void Adjusting_brightness_before_touch_does_not_take_over_leds()
    {
        using var rig = new Rig();
        rig.Bridge.Handle("""{"t":"light","patch":{"brightness":42}}""");
        Assert.Equal(42, rig.Config.Light.Brightness);
        Assert.False(rig.Config.Light.Touched);
        Assert.False(rig.Config.Light.On);

        rig.Bridge.Handle("""{"t":"light","patch":{"on":true}}""");
        Assert.True(rig.Config.Light.Touched);
        Assert.True(rig.Config.Light.On);
    }

    [Fact]
    public void Invalid_light_patch_does_not_partially_update_config()
    {
        using var rig = new Rig();
        rig.Config.Light.On = true;
        rig.Config.Light.Brightness = 65;
        rig.Config.Light.Touched = false;

        Assert.ThrowsAny<Exception>(() => rig.Bridge.Handle("""{"t":"light","patch":{"on":false,"brightness":"invalide"}}"""));

        Assert.True(rig.Config.Light.On);
        Assert.Equal(65, rig.Config.Light.Brightness);
        Assert.False(rig.Config.Light.Touched);
    }

    [Theory]
    [InlineData("""{"t":"effect","device":"live"}""")]
    [InlineData("""{"t":"effect","effect":{"kind":"static"}}""")]
    [InlineData("""{"t":"effect","device":null,"effect":{"kind":"static"}}""")]
    [InlineData("""{"t":"effect","device":"","effect":null}""")]
    public void Incomplete_effect_commands_leave_lighting_unchanged(string message)
    {
        using var rig = new Rig();
        var common = rig.Config.Light.Effect;
        var own = new EffectConfig { Kind = "breathe" };
        rig.Config.Light.Overrides["live"] = own;
        var changed = 0;
        rig.Bridge.ConfigChanged += () => changed++;

        rig.Bridge.Handle(message);

        Assert.Same(common, rig.Config.Light.Effect);
        Assert.Same(own, rig.Config.Light.Overrides["live"]);
        Assert.False(rig.Config.Light.On);
        Assert.False(rig.Config.Light.Touched);
        Assert.Equal(0, changed);
    }

    [Theory]
    [InlineData(-1, 5)]
    [InlineData(999, 20)]
    public async Task Zone_commands_only_resize_live_resizable_zones_within_their_bounds(int leds, int expected)
    {
        using var rig = new Rig();
        var devices = Read(rig.Bridge.DevicesMessage(), "devices");
        Assert.Equal("ready", devices.GetProperty("state").GetString());
        var device = devices.GetProperty("devices")[0];
        Assert.Equal("live", device.GetProperty("key").GetString());
        Assert.True(device.GetProperty("live").GetBoolean());
        var zone = device.GetProperty("zones")[0];
        Assert.Equal(3, zone.GetProperty("index").GetInt32());
        Assert.Equal(10, zone.GetProperty("leds").GetInt32());
        Assert.Equal(5, zone.GetProperty("min").GetInt32());
        Assert.Equal(20, zone.GetProperty("max").GetInt32());

        rig.Bridge.Handle("""{"t":"zone","device":"offline","zone":3,"leds":11}""");
        rig.Bridge.Handle("""{"t":"zone","device":"live","zone":4,"leds":11}""");
        rig.Bridge.Handle("""{"t":"zone","device":"live","zone":99,"leds":11}""");
        Assert.Empty(rig.Config.Light.ZoneSizes);

        rig.Bridge.Handle(JsonSerializer.Serialize(new { t = "zone", device = "live", zone = 3, leds }));
        Assert.Equal(expected, rig.Config.Light.ZoneSizes["live|3"]);
        Assert.Equal(("live", 3, expected), await rig.Backend.Resized.Task.WaitAsync(TimeSpan.FromSeconds(3)));
    }

    [Theory]
    [InlineData(false, 2)]
    [InlineData(true, 0)]
    public async Task Rivals_command_reports_the_result(bool on, int suspended)
    {
        using var rig = new Rig();
        if (on)
        {
            rig.Config.Light.Suspended["LightingService"] = 2;
            rig.Config.Light.Suspended["FURYController_Service"] = 2;
        }
        var changed = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Rivals.Changed += () =>
        {
            if (!rig.Rivals.Busy) changed.TrySetResult(rig.Bridge.RivalsMessage());
        };
        rig.Bridge.Handle(JsonSerializer.Serialize(new { t = "rivals", on }));
        var message = Read(await changed.Task.WaitAsync(TimeSpan.FromSeconds(3)), "rivals");
        Assert.False(message.GetProperty("busy").GetBoolean());
        Assert.Equal(suspended, message.GetProperty("suspended").GetInt32());
        Assert.Equal(JsonValueKind.Null, message.GetProperty("error").ValueKind);
        var list = message.GetProperty("list").EnumerateArray();
        if (on)
        {
            Assert.Equal(new[] { "aura", "fury" }, list.Select(r => r.GetProperty("id").GetString()));
            Assert.All(list, r =>
            {
                Assert.True(r.GetProperty("fix").GetBoolean());
                Assert.False(string.IsNullOrEmpty(r.GetProperty("name").GetString()));
                Assert.Equal(JsonValueKind.Null, r.GetProperty("advice").ValueKind);
            });
        }
        else Assert.Empty(list);
    }

    [Theory]
    [InlineData("pas du JSON")]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("""{"t":7}""")]
    [InlineData("""{"t":"fan","id":"cpu-fan"}""")]
    [InlineData("""{"t":"fan","id":"cpu-fan","patch":[]}""")]
    [InlineData("""{"t":"fan","id":"cpu-fan","patch":{"mode":"turbo"}}""")]
    [InlineData("""{"t":"fan","id":"cpu-fan","patch":{"fixed":"vite"}}""")]
    [InlineData("""{"t":"fan","id":"cpu-fan","patch":{"points":[null]}}""")]
    [InlineData("""{"t":"light"}""")]
    [InlineData("""{"t":"effect","device":"live","effect":"static"}""")]
    [InlineData("""{"t":"zone","device":"live","zone":"3","leds":11}""")]
    [InlineData("""{"t":"zone","device":"live","zone":3,"leds":11.5}""")]
    [InlineData("""{"t":"zone","device":"live","zone":3}""")]
    [InlineData("""{"t":"identify","device":"live"}""")]
    [InlineData("""{"t":"rivals"}""")]
    [InlineData("""{"t":"participate","on":1}""")]
    [InlineData("""{"t":"closeToTray","on":"non"}""")]
    public void Malformed_messages_are_rejected_without_changing_anything(string message)
    {
        using var rig = new Rig();
        rig.Config.Fans["cpu-fan"] = new FanConfig();
        var before = JsonSerializer.Serialize(rig.Config, ConfigStore.Json);
        var changed = 0;
        rig.Bridge.ConfigChanged += () => changed++;

        // MainForm journalise l'exception : le message est simplement abandonné.
        Assert.ThrowsAny<Exception>(() => rig.Bridge.Handle(message));

        Assert.Equal(before, JsonSerializer.Serialize(rig.Config, ConfigStore.Json));
        Assert.True(rig.Telemetry.Current.Ask);
        Assert.Equal(0, changed);
    }

    [Theory]
    [InlineData("""{}""")]
    [InlineData("""{"t":"inconnu"}""")]
    [InlineData("""{"t":"autostart","on":true}""")]
    public void Unknown_commands_and_demo_autostart_are_ignored(string message)
    {
        using var rig = new Rig();
        var before = JsonSerializer.Serialize(rig.Config, ConfigStore.Json);
        var changed = 0;
        rig.Bridge.ConfigChanged += () => changed++;

        rig.Bridge.Handle(message);

        Assert.Equal(before, JsonSerializer.Serialize(rig.Config, ConfigStore.Json));
        Assert.Equal(0, changed);
    }

    [Theory]
    [InlineData("""{"t":"profile","name":"turbo"}""")]
    [InlineData("""{"t":"fan","id":"absent","patch":{"mode":"fixed"}}""")]
    public void Unknown_profile_or_fan_leaves_config_unchanged(string message)
    {
        using var rig = new Rig();
        rig.Config.Fans["cpu-fan"] = new FanConfig();
        var before = JsonSerializer.Serialize(rig.Config, ConfigStore.Json);

        rig.Bridge.Handle(message);

        Assert.Equal(before, JsonSerializer.Serialize(rig.Config, ConfigStore.Json));
    }

    [Fact]
    public void Curve_patch_is_returned_with_the_field_names_read_by_the_page()
    {
        using var rig = new Rig();
        rig.Config.Fans["cpu-fan"] = new FanConfig();
        rig.Bridge.Handle("""{"t":"fan","id":"cpu-fan","patch":{"mode":"curve","source":"cpu.load","pump":true,"points":[{"x":80,"y":150},{"x":-10,"y":20}]}}""");

        var config = Read(rig.Bridge.ConfigMessage(), "config").GetProperty("config");
        var fan = config.GetProperty("fans").GetProperty("cpu-fan");
        Assert.Equal("curve", fan.GetProperty("mode").GetString());
        Assert.Equal("cpu.load", fan.GetProperty("source").GetString());
        Assert.True(fan.GetProperty("pump").GetBoolean());
        Assert.False(fan.GetProperty("seen").GetBoolean());
        Assert.Equal(new[] { (0d, 20d), (80d, 100d) },
            fan.GetProperty("points").EnumerateArray().Select(p => (p.GetProperty("x").GetDouble(), p.GetProperty("y").GetDouble())));
        Assert.Equal("curve", config.GetProperty("customFans").GetProperty("cpu-fan").GetProperty("mode").GetString());
    }

    [Fact]
    public void Page_and_rescan_commands_and_telemetry_fields()
    {
        using var rig = new Rig();
        var rescans = 0;
        rig.Backend.Changed += () => rescans++;

        rig.Bridge.Handle("""{"t":"page","page":"system"}""");
        rig.Bridge.Handle("""{"t":"rescan"}""");

        Assert.Equal("system", rig.Bridge.Page);
        Assert.Equal(1, rescans);
        var telemetry = Read(rig.Bridge.TelemetryMessage(), "telemetry");
        Assert.True(telemetry.GetProperty("available").GetBoolean());
        Assert.Equal(JsonValueKind.Null, telemetry.GetProperty("lastSentAt").ValueKind);
        Assert.False(string.IsNullOrEmpty(telemetry.GetProperty("version").GetString()));
    }

    [Fact]
    public async Task Slow_autostart_query_does_not_block_the_config_message()
    {
        using var release = new ManualResetEventSlim();
        using var rig = new Rig(() => { release.Wait(TimeSpan.FromSeconds(5)); return SystemIntegration.AutostartState.Enabled; });
        var changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Bridge.ConfigChanged += () => changed.TrySetResult();

        var pending = Read(await Task.Run(rig.Bridge.ConfigMessage).WaitAsync(TimeSpan.FromSeconds(2)), "config");
        Assert.False(pending.GetProperty("autostart").GetBoolean());
        Assert.Equal(JsonValueKind.Null, pending.GetProperty("autostartError").ValueKind);
        Assert.True(pending.GetProperty("autostartLoading").GetBoolean());

        release.Set();
        await changed.Task.WaitAsync(TimeSpan.FromSeconds(3));
        var answered = Read(rig.Bridge.ConfigMessage(), "config");
        Assert.True(answered.GetProperty("autostart").GetBoolean());
        Assert.False(answered.GetProperty("autostartLoading").GetBoolean());
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task Slow_autostart_change_does_not_block_the_command(bool succeeds, bool expected)
    {
        using var release = new ManualResetEventSlim();
        using var rig = new Rig(() => SystemIntegration.AutostartState.Disabled,
            _ => { release.Wait(TimeSpan.FromSeconds(5)); return succeeds; });
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var changes = 0;
        // Première notification : valeur demandée ; seconde : résultat réel.
        rig.Bridge.ConfigChanged += () => { if (Interlocked.Increment(ref changes) == 2) done.TrySetResult(); };

        await Task.Run(() => rig.Bridge.Handle("""{"t":"autostart","on":true}""")).WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(Read(rig.Bridge.ConfigMessage(), "config").GetProperty("autostart").GetBoolean());

        release.Set();
        await done.Task.WaitAsync(TimeSpan.FromSeconds(3));
        var message = Read(rig.Bridge.ConfigMessage(), "config");
        Assert.Equal(expected, message.GetProperty("autostart").GetBoolean());
        Assert.Equal(JsonValueKind.Null, message.GetProperty("autostartError").ValueKind);
    }

    [Fact]
    public async Task Unknown_autostart_state_is_retried_without_a_notification_loop()
    {
        var state = SystemIntegration.AutostartState.Unknown;
        using var rig = new Rig(() => state);
        var changes = 0;
        var notified = new SemaphoreSlim(0);
        // Comme MainForm : chaque notification reconstruit le message.
        rig.Bridge.ConfigChanged += () => { Interlocked.Increment(ref changes); rig.Bridge.ConfigMessage(); notified.Release(); };

        rig.Bridge.ConfigMessage();
        Assert.True(await notified.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.False(await notified.WaitAsync(TimeSpan.FromMilliseconds(300)));
        Assert.Equal(1, changes);
        Assert.Equal(JsonValueKind.String, Read(rig.Bridge.ConfigMessage(), "config").GetProperty("autostartError").ValueKind);
        await Task.Delay(100);

        state = SystemIntegration.AutostartState.Enabled;
        rig.Bridge.ConfigMessage();
        Assert.True(await notified.WaitAsync(TimeSpan.FromSeconds(3)));
        var message = Read(rig.Bridge.ConfigMessage(), "config");
        Assert.True(message.GetProperty("autostart").GetBoolean());
        Assert.Equal(JsonValueKind.Null, message.GetProperty("autostartError").ValueKind);
    }

    static JsonElement Read(string json, string type)
    {
        using var document = JsonDocument.Parse(json);
        Assert.Equal(type, document.RootElement.GetProperty("t").GetString());
        return document.RootElement.Clone();
    }

    sealed class Rig : IDisposable
    {
        public AppConfig Config { get; } = new();
        public BackendStub Backend { get; } = new();
        public Rivals Rivals { get; }
        public Bridge Bridge { get; }
        public Telemetry Telemetry { get; }
        readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("hwctrl-bridge");
        readonly HardwareLoop _hardware;
        readonly LightEngine _light;

        public Rig(Func<SystemIntegration.AutostartState>? status = null, Func<bool, bool>? setAutostart = null)
        {
            _hardware = new HardwareLoop(new DemoSource(), Config);
            _light = new LightEngine(Backend, Config, () => _hardware.Last);
            Rivals = new Rivals(Config, demo: true);
            Telemetry = new Telemetry(_directory.FullName, "http://127.0.0.1:9/"); // personne n'écoute : rien ne sort
            Bridge = new Bridge(new ConfigStore(_directory.FullName), Config, _hardware, Backend, _light, Rivals, Telemetry, demo: status is null, status, setAutostart);
        }

        public void Dispose()
        {
            Bridge.Dispose();
            Telemetry.Dispose();
            Rivals.Dispose();
            _light.Dispose();
            _hardware.Dispose();
            Backend.Dispose();
            // La synchronisation lancée en arrière-plan par la réponse peut encore lire participation.json.
            for (var attempt = 0; ; attempt++)
                try { _directory.Delete(recursive: true); break; }
                catch (IOException) when (attempt < 50) { Thread.Sleep(20); }
        }
    }

    sealed class BackendStub : ILightBackend
    {
        public BackendState State => BackendState.Ready;
        public IReadOnlyList<LightDevice> Devices { get; } =
        [
            new(0, "live", "Carte mère", "Motherboard", true, [new(3, "ARGB", 10, 5, 20), new(4, "Fixe", 4, 4, 4)]),
            new(1, "offline", "Souris", "Mouse", false, [new(3, "LED", 10, 5, 20)]),
        ];
        public TaskCompletionSource<(string Device, int Zone, int Leds)> Resized { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public event Action? Changed;
        public void Start() => Changed?.Invoke();
        public void Rescan() => Changed?.Invoke();
        public void Resize(LightDevice device, LightZone zone, int leds) => Resized.TrySetResult((device.Key, zone.Index, leds));
        public void Push(LightDevice device, ReadOnlySpan<Rgb> leds) { }
        public void TakeOver() { }
        public void Hold(LightDevice device) { }
        public void Dispose() { }
    }
}
