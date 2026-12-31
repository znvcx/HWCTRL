using System.Text.Json;
using System.Text.Json.Nodes;
using HwCtrl.Core;
using HwCtrl.Hardware;
using HwCtrl.Lighting;

namespace HwCtrl.App;

/// <summary>Traduit les actions de l'interface en changements de configuration, et l'état en messages JSON.</summary>
sealed class Bridge(ConfigStore store, AppConfig config, HardwareLoop hardware, ILightBackend backend, LightEngine light, Rivals rivals, Telemetry telemetry, bool demo = false) : IDisposable
{
    static readonly JsonSerializerOptions Json = ConfigStore.Json;
    readonly object _saveGate = new();
    readonly System.Threading.Timer _save = new(_ =>
    {
        try { store.Save(config); } catch (Exception e) { Log.Write("Enregistrement impossible", e); }
    });
    bool _disposed;
    bool? _autostart;
    string? _autostartError;
    readonly bool _pawnIoInstalled = demo || SystemIntegration.PawnIoInstalled;

    public string Page { get; private set; } = "overview";
    public event Action? ConfigChanged;
    public event Action? Ready;

    public void Handle(string message)
    {
        var m = JsonNode.Parse(message)!.AsObject();
        string Text(string k) => m[k]?.GetValue<string>() ?? "";
        switch (Text("t"))
        {
            case "ready": Ready?.Invoke(); return;
            case "page": Page = Text("page"); return;
            case "fan": PatchFan(Text("id"), m["patch"]!.AsObject()); break;
            case "profile": SetProfile(Text("name")); return;
            case "test": hardware.Fans.Test(Text("id"), DateTime.UtcNow); return;
            case "light": PatchLight(m["patch"]!.AsObject()); break;
            case "effect":
                if (m["device"] is not JsonValue device || !device.TryGetValue<string>(out var key) ||
                    !m.TryGetPropertyValue("effect", out var effect) || (effect is null && key == "")) return;
                SetEffect(key, effect);
                break;
            case "zone": ResizeZone(Text("device"), m["zone"]!.GetValue<int>(), m["leds"]!.GetValue<int>()); break;
            case "rescan": backend.Rescan(); return;
            case "identify": light.Identify(Text("device"), m["zone"]!.GetValue<int>()); return;
            case "rivals": if (m["on"]!.GetValue<bool>()) rivals.Restore(); else rivals.Disable(); return;
            case "participate": _ = telemetry.Set(m["on"]!.GetValue<bool>()); return;
            case "participateDismiss": telemetry.DismissForSession(); return;
            case "figures": SystemIntegration.OpenFiguresPage(); return;
            case "pawnio": SystemIntegration.OpenPawnIoPage(); return;
            case "closeToTray": lock (config.Sync) config.CloseToTray = m["on"]!.GetValue<bool>(); break;
            case "autostart":
                if (demo) return;
                var want = m["on"]!.GetValue<bool>();
                if (SystemIntegration.SetAutostart(want)) { _autostart = want; _autostartError = null; }
                else { _autostart = null; _autostartError = $"Impossible de {(want ? "créer" : "supprimer")} la tâche de démarrage automatique."; }
                ConfigChanged?.Invoke();
                return;
            default: return;
        }
        Changed();
    }

    void Changed() { ScheduleSave(600); ConfigChanged?.Invoke(); }

    void ScheduleSave(int dueTime)
    {
        lock (_saveGate) if (!_disposed) _save.Change(dueTime, Timeout.Infinite);
    }

    public void SetProfile(string name)
    {
        var gpu = hardware.Last.Fans.Where(f => f.IsGpu).Select(f => f.Id).ToHashSet();
        lock (config.Sync) FanProfiles.Apply(name, config, gpu.Contains);
        Changed();
    }

    public void ToggleLight()
    {
        bool on; lock (config.Sync) on = config.Light.On;
        PatchLight(new JsonObject { ["on"] = !on });
        Changed();
    }

    void PatchFan(string id, JsonObject patch)
    {
        lock (config.Sync)
        {
            if (!config.Fans.TryGetValue(id, out var current)) return;
            var next = Merge(current, patch);
            next.Sanitize();
            config.Fans[id] = next;
            // Renommer n'est pas un réglage de vitesse : le profil actif reste actif.
            if (patch.Any(p => p.Key is not "name" and not "pump")) FanProfiles.MarkCustom(config);
        }
    }

    void PatchLight(JsonObject patch)
    {
        bool? on = null;
        double? brightness = null;
        if (patch["on"] is { } onNode) on = onNode.GetValue<bool>();
        if (patch["brightness"] is { } bNode)
        {
            var value = bNode.GetValue<double>();
            if (!double.IsFinite(value)) throw new FormatException("Luminosité invalide");
            brightness = Math.Clamp(value, 0, 100);
        }
        bool shouldTouch;
        lock (config.Sync)
        {
            var l = config.Light;
            if (on is { } v) l.On = v;
            if (brightness is { } b) l.Brightness = b;
            shouldTouch = on is not null || l.Touched;
        }
        if (shouldTouch) Touch();
    }

    void SetEffect(string device, JsonNode? effect)
    {
        lock (config.Sync)
        {
            var l = config.Light;
            if (effect is null) l.Overrides.Remove(device);
            else
            {
                var fx = effect.Deserialize<EffectConfig>(Json)!;
                fx.Sanitize();
                if (device == "") l.Effect = fx; else l.Overrides[device] = fx;
                l.On = true;
            }
        }
        Touch();
    }

    void Touch()
    {
        bool first;
        lock (config.Sync) { first = !config.Light.Touched; config.Light.Touched = true; }
        if (first) backend.TakeOver();
    }

    void ResizeZone(string key, int zone, int leds)
    {
        var d = backend.Devices.FirstOrDefault(x => x.Live && x.Key == key);
        var z = d?.Zones.FirstOrDefault(x => x.Index == zone);
        if (d is null || z is null || !z.Resizable) return;
        leds = Math.Clamp(leds, z.Min, z.Max);
        lock (config.Sync) config.Light.ZoneSizes[$"{key}|{zone}"] = leds;
        Task.Run(() => backend.Resize(d, z, leds));
    }

    static T Merge<T>(T current, JsonObject patch)
    {
        var node = JsonSerializer.SerializeToNode(current, Json)!.AsObject();
        foreach (var (k, v) in patch) node[k] = v?.DeepClone();
        return node.Deserialize<T>(Json)!;
    }

    public string ConfigMessage()
    {
        if (_autostart is null)
        {
            if (demo) _autostart = false;
            else
            {
                var state = SystemIntegration.AutostartStatus;
                if (state == SystemIntegration.AutostartState.Enabled) { _autostart = true; _autostartError = null; }
                else if (state == SystemIntegration.AutostartState.Disabled) { _autostart = false; _autostartError = null; }
                else _autostartError = "Impossible de vérifier la tâche de démarrage automatique. Vérifiez le Planificateur de tâches Windows.";
            }
        }
        lock (config.Sync) return JsonSerializer.Serialize(new { t = "config", config, autostart = _autostart ?? false, autostartError = _autostartError, demo, pawnio = _pawnIoInstalled }, Json);
    }

    public string DevicesMessage() => JsonSerializer.Serialize(new { t = "devices", state = backend.State, devices = backend.Devices }, Json);

    public string RivalsMessage()
    {
        int suspended; lock (config.Sync) suspended = config.Light.Suspended.Count;
        return JsonSerializer.Serialize(new { t = "rivals", list = rivals.Active, busy = rivals.Busy, suspended, error = rivals.LastError }, Json);
    }

    public string TelemetryMessage()
    {
        var s = telemetry.Current;
        return JsonSerializer.Serialize(new { t = "telemetry", s.Available, s.Ask, s.Enabled, s.LastSentAt, s.Version, s.Error }, Json);
    }

    public string CatalogMessage() => JsonSerializer.Serialize(Catalog.ToMessage(), Json);

    /// <summary>À appeler quand la configuration a été modifiée ailleurs que par l'interface.</summary>
    public void Persist() => ScheduleSave(0);

    /// <summary>Enregistre immédiatement la configuration sur disque, par exemple avant une fermeture de session.</summary>
    public void SaveNow()
    {
        lock (_saveGate)
        {
            if (_disposed) return;
            _save.Change(Timeout.Infinite, Timeout.Infinite);
        }
        try { store.Save(config); } catch (Exception e) { Log.Write("Enregistrement impossible", e); }
    }

    public string TickMessage(Snapshot s) => JsonSerializer.Serialize(new
    {
        t = "tick", s.Board, s.Cpu, s.Gpu, s.Ram, s.Temps, hardware.Fans.Critical, hardware.Error,
        fans = s.Fans.Select(f => new { f.Id, f.Name, f.Device, f.Rpm, f.Duty, f.IsGpu, testing = hardware.Fans.IsTesting(f.Id), faulty = hardware.Fans.IsFaulty(f.Id) }),
    }, Json);

    public string LedMessage()
    {
        EffectConfig fx; lock (config.Sync) fx = config.Light.Effect;
        return JsonSerializer.Serialize(new { t = "leds", devices = light.Current(), previews = Page == "light" ? light.Previews(fx) : null }, Json);
    }

    public void Dispose()
    {
        lock (_saveGate)
        {
            if (_disposed) return;
            _disposed = true;
            _save.Dispose();
        }
    }
}
