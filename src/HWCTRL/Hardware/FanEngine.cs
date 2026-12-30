using HwCtrl.Core;

namespace HwCtrl.Hardware;

/// <summary>Régulation d'un ventilateur : courbe, lissage de la mesure, variation progressive.</summary>
public sealed class FanRegulator
{
    const double RisePerSecond = 12, FallPerSecond = 4;
    double? _input, _output;

    public static double Evaluate(IReadOnlyList<CurvePoint> points, double x)
    {
        if (x <= points[0].X) return points[0].Y;
        for (var i = 1; i < points.Count; i++)
        {
            var (a, b) = (points[i - 1], points[i]);
            if (x > b.X) continue;
            return b.X - a.X < 1e-6 ? b.Y : a.Y + (b.Y - a.Y) * (x - a.X) / (b.X - a.X);
        }
        return points[^1].Y;
    }

    public static double Floor(FanConfig c) => c.Pump ? Math.Max(60, c.Min) : c.Min;

    /// <returns>Le pourcentage à appliquer, ou null si la mesure manque : il faut alors rendre la main au BIOS.</returns>
    public double? Step(FanConfig c, double? input, double? currentDuty, double dt)
    {
        double target;
        if (c.Mode == FanMode.Fixed) target = c.Fixed;
        else
        {
            if (input is null) { Reset(); return null; }
            // Réagit vite à la hausse, lentement à la baisse : évite les variations audibles.
            var tau = input > _input ? 2.5 : 8;
            _input = _input is null ? input : _input + (input - _input) * (1 - Math.Exp(-dt / tau));
            target = Evaluate(c.Points, _input.Value);
        }
        target = Math.Clamp(target, Floor(c), 100);
        var from = _output ?? currentDuty ?? target;
        _output = target > from ? Math.Min(target, from + RisePerSecond * dt) : Math.Max(target, from - FallPerSecond * dt);
        return _output;
    }

    public void Reset() { _input = null; _output = null; }
}

public sealed class FanEngine(IHardwareSource source, AppConfig config)
{
    public const double CriticalTemp = 95, CriticalRelease = 85;
    readonly object _state = new();
    readonly Dictionary<string, FanRegulator> _regulators = [];
    readonly HashSet<string> _held = [];
    readonly Dictionary<string, DateTime> _tests = [];
    readonly Dictionary<string, int> _failures = [];
    readonly Dictionary<string, int> _releaseFailures = [];

    public bool Critical { get; private set; }
    public bool HasHeld { get { lock (_state) return _held.Count > 0; } }
    public event Action? FansDiscovered;

    public void Test(string id, DateTime now) { lock (_state) _tests[id] = now.AddSeconds(6); }
    /// <summary>Refuse les commandes : laissé à son pilote jusqu'au prochain démarrage.</summary>
    public bool IsFaulty(string id) { lock (_state) return _failures.GetValueOrDefault(id) >= 3; }
    public bool IsTesting(string id) { lock (_state) return _tests.ContainsKey(id); }

    public void Tick(Snapshot s, double dt, DateTime now)
    {
        var discovered = false;
        var snapshots = new List<(FanReading Fan, FanConfig Config)>(s.Fans.Count);
        lock (config.Sync)
        {
            foreach (var fan in s.Fans)
            {
                var c = Discover(fan, out var isNew);
                if (isNew) discovered = true;
                snapshots.Add((fan, c.Clone()));
            }
        }

        var actions = new List<(FanReading Fan, double? Duty, bool Release)>(snapshots.Count);
        lock (_state)
        {
            var hottest = s.Resolve("max.temp");
            var wasCritical = Critical;
            if (hottest >= CriticalTemp) Critical = true;
            else if (hottest is null || hottest < CriticalRelease) Critical = false;
            if (wasCritical && !Critical)
                foreach (var r in _regulators.Values) r.Reset();

            foreach (var (fan, c) in snapshots)
            {
                if (_tests.TryGetValue(fan.Id, out var until) && now >= until) { _tests.Remove(fan.Id); Regulator(fan.Id).Reset(); }

                double? duty;
                if (_failures.GetValueOrDefault(fan.Id) >= 3) duty = null;
                else if (_tests.ContainsKey(fan.Id)) duty = 100;
                else if (c.Mode == FanMode.Auto) duty = null;
                else if (Critical) duty = 100;
                else duty = Regulator(fan.Id).Step(c, s.Resolve(c.Source), fan.Duty, dt);

                if (duty is { } d) actions.Add((fan, d, false));
                else if (_held.Contains(fan.Id))
                {
                    Regulator(fan.Id).Reset();
                    actions.Add((fan, null, true));
                }
            }
        }

        // Appels matériels hors de config.Sync pour ne pas bloquer WebView2 ni le rendu RGB.
        foreach (var (fan, duty, release) in actions)
        {
            if (duty is { } d)
            {
                try
                {
                    lock (_state) _held.Add(fan.Id);
                    source.SetDuty(fan.Id, d);
                    lock (_state) { _failures.Remove(fan.Id); _releaseFailures.Remove(fan.Id); }
                }
                catch (Exception e)
                {
                    // Un ventilateur en panne ne doit pas empêcher de piloter les autres.
                    lock (_state) _failures[fan.Id] = _failures.GetValueOrDefault(fan.Id) + 1;
                    Log.Write($"Commande refusée par {fan.Name} ({fan.Id})", e);
                }
            }
            else if (release)
            {
                try
                {
                    source.Release(fan.Id);
                    lock (_state) { _held.Remove(fan.Id); _releaseFailures.Remove(fan.Id); }
                }
                catch (Exception e)
                {
                    int count;
                    lock (_state)
                    {
                        _failures[fan.Id] = _failures.GetValueOrDefault(fan.Id) + 1;
                        count = _releaseFailures[fan.Id] = _releaseFailures.GetValueOrDefault(fan.Id) + 1;
                    }
                    if (count <= 3 || count % 60 == 0) Log.Write($"Restitution refusée par {fan.Name} ({fan.Id})", e);
                }
            }
        }
        if (discovered) FansDiscovered?.Invoke();
    }

    FanConfig Discover(FanReading fan, out bool isNew)
    {
        if (!config.Fans.TryGetValue(fan.Id, out var c))
        {
            isNew = true;
            // Un canal bloqué à fond par le BIOS alimente presque toujours une pompe.
            config.Fans[fan.Id] = c = new FanConfig
            {
                Pump = !fan.IsGpu && fan.Duty >= 99 && fan.Rpm > 1500,
                Source = fan.IsGpu ? "gpu.temp" : "max.temp",
            };
            FanProfiles.ApplyTo(config.Profile, c, fan.IsGpu);
        }
        else isNew = false;
        if (fan.Rpm > 0) c.Seen = true;
        return c;
    }

    FanRegulator Regulator(string id) => _regulators.TryGetValue(id, out var r) ? r : _regulators[id] = new();

    /// <summary>Rend tous les ventilateurs au BIOS. Appelé à la fermeture, à la mise en veille et en cas de plantage.</summary>
    public void ReleaseAll()
    {
        string[] ids;
        lock (_state)
        {
            ids = [.. _held];
            _tests.Clear();
            _regulators.Clear();
        }
        foreach (var id in ids)
        {
            try
            {
                source.Release(id);
                lock (_state) { _held.Remove(id); _releaseFailures.Remove(id); }
            }
            catch (Exception e) { Log.Write($"Libération de {id} impossible", e); }
        }
    }
}

public static class FanProfiles
{
    static readonly Dictionary<string, List<CurvePoint>> Curves = new()
    {
        ["silent"] = [new(40, 20), new(60, 30), new(75, 55), new(88, 100)],
        ["balanced"] = [new(35, 30), new(55, 45), new(70, 65), new(85, 100)],
        ["performance"] = [new(30, 45), new(50, 65), new(65, 85), new(78, 100)],
    };

    public static bool Exists(string? name) => name is "auto" or "custom" || (name is not null && Curves.ContainsKey(name));

    public static void ApplyTo(string profile, FanConfig c, bool isGpu)
    {
        if (c.Pump || profile == "custom") return;
        // En silence et en équilibré, le pilote graphique gère mieux : il sait arrêter les ventilateurs au repos.
        if (!Curves.TryGetValue(profile, out var points) || (isGpu && profile != "performance")) { c.Mode = FanMode.Auto; return; }
        c.Mode = FanMode.Curve;
        c.Points = [.. points];
        c.Source = isGpu ? "gpu.temp" : "max.temp";
    }

    public static void Apply(string profile, AppConfig config, Func<string, bool> isGpu)
    {
        if (!Exists(profile)) return;
        if (profile == "custom")
        {
            foreach (var (id, c) in config.CustomFans ?? []) config.Fans[id] = Merge(c, config.Fans.GetValueOrDefault(id));
        }
        else foreach (var (id, c) in config.Fans) ApplyTo(profile, c, isGpu(id));
        config.Profile = profile;
    }

    /// <summary>À appeler après une retouche manuelle : on bascule sur « Perso » et on la mémorise.</summary>
    public static void MarkCustom(AppConfig config)
    {
        config.Profile = "custom";
        config.CustomFans = config.Fans.ToDictionary(p => p.Key, p => p.Value.Clone());
    }

    static FanConfig Merge(FanConfig saved, FanConfig? current)
    {
        var c = saved.Clone();
        if (current is not null) { c.Name = current.Name; c.Seen = current.Seen; c.Pump = current.Pump; }
        return c;
    }
}
