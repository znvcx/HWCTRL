using System.Diagnostics;
using HwCtrl.Core;
using HwCtrl.Hardware;

namespace HwCtrl.Lighting;

/// <summary>Calcule les images et les envoie aux appareils, 30 fois par seconde.</summary>
public sealed class LightEngine(ILightBackend backend, AppConfig config, Func<Snapshot> readings) : IDisposable
{
    readonly CancellationTokenSource _stop = new();
    readonly Stopwatch _clock = Stopwatch.StartNew();
    readonly Dictionary<string, (Rgb[] Colors, double At)> _sent = [];
    readonly Dictionary<string, double> _smooth = [];
    readonly Dictionary<string, double?> _smoothed = [];
    volatile Dictionary<string, Rgb[][]> _frame = [];
    readonly Dictionary<string, double> _held = [];
    Rgb[] _flat = [];
    /// <summary>Délai entre deux rappels du mode direct : un autre programme peut le changer à tout moment.</summary>
    const double HoldEvery = 5;
    volatile Spot? _spot;
    bool _failed;
    readonly object _gate = new();
    Thread? _thread;
    bool _disposed;

    sealed record Spot(string Device, int Zone, double Start) { public const double Length = 6; }

    public void Start()
    {
        lock (_gate)
        {
            if (_disposed || _thread is not null) return;
            _thread = new Thread(Run) { IsBackground = true, Name = "Effets" };
            _thread.Start();
        }
    }

    /// <summary>Fait clignoter une zone en blanc, le reste éteint, pour savoir à quoi elle correspond dans le boîtier.</summary>
    public void Identify(string device, int zone)
    {
        if (!CanIdentify(device, zone)) return;
        _spot = new(device, zone, _clock.Elapsed.TotalSeconds);
    }

    bool CanIdentify(string device, int zone) =>
        backend.Devices.Any(d => d.Live && d.Key == device && d.Zones.Any(z => z.Index == zone && z.Leds > 0));

    void Run()
    {
        while (!_stop.IsCancellationRequested)
        {
            var start = _clock.Elapsed.TotalSeconds;
            try { Draw(start); _failed = false; }
            catch (Exception e) { if (!_failed) Log.Write("Envoi des couleurs", e); _failed = true; _stop.Token.WaitHandle.WaitOne(500); }
            _stop.Token.WaitHandle.WaitOne(TimeSpan.FromSeconds(Math.Max(0.005, 1 / 30.0 - (_clock.Elapsed.TotalSeconds - start))));
        }
    }

    void Draw(double now)
    {
        var s = readings();
        _smoothed.Clear();
        double? ReadSmooth(string source) => _smoothed.TryGetValue(source, out var v) ? v : _smoothed[source] = Smooth(source, s);
        if (_spot is { } old && (now - old.Start > Spot.Length || !CanIdentify(old.Device, old.Zone))) _spot = null;
        var spot = _spot;
        var frame = new Dictionary<string, Rgb[][]>();
        foreach (var d in backend.Devices)
        {
            EffectConfig fx; bool on, touched; double brightness;
            lock (config.Sync)
            {
                var l = config.Light;
                (on, touched, brightness) = (l.On, l.Touched, l.Brightness / 100);
                fx = l.Overrides.GetValueOrDefault(d.Key) ?? l.Effect;
                var zones = new Rgb[d.Zones.Count][];
                for (var i = 0; i < zones.Length; i++)
                {
                    zones[i] = new Rgb[d.Zones[i].Leds];
                    if (spot is not null)
                    {
                        // Une seconde allumé, une seconde éteint : assez lent pour la mémoire vive.
                        if (spot.Device == d.Key && spot.Zone == d.Zones[i].Index && (now - spot.Start) % 2 < 1) Array.Fill(zones[i], new Rgb(255, 255, 255));
                        continue;
                    }
                    if (!on) continue;
                    Effects.Render(fx, now, ReadSmooth(fx.Source), zones[i]);
                    for (var j = 0; j < zones[i].Length; j++) zones[i][j] = zones[i][j].Scale(brightness);
                }
                frame[d.Key] = zones;
            }
            if (!touched || !d.Live || backend.State != BackendState.Ready) continue;

            var last = _sent.GetValueOrDefault(d.Key);
            // Chaque valeur écrite dans une barrette coûte 10 ms : jusqu'à 0,4 s pour une image entière.
            // Moins d'images et des teintes arrondies, donc moins de valeurs changées, suivent mieux l'effet.
            var ram = d.Type == "Dram";
            var interval = ram ? 0.25 : 0;
            if (now - last.At < interval) continue;

            var deviceZones = frame[d.Key];
            var total = 0;
            foreach (var z in deviceZones) total += z.Length;
            if (_flat.Length < total) _flat = new Rgb[total];
            var flat = _flat.AsSpan(0, total);
            var offset = 0;
            foreach (var z in deviceZones) { z.CopyTo(flat[offset..]); offset += z.Length; }
            if (ram) for (var i = 0; i < flat.Length; i++) flat[i] = Coarse(flat[i]);
            // Image identique : inutile de renvoyer, sauf un rappel toutes les deux secondes.
            if (last.Colors is not null && now - last.At < 2 && flat.SequenceEqual(last.Colors)) continue;
            // Sans effet sur la mémoire vive : le moteur RGB y retient le dernier mode écrit et ne le renvoie pas.
            if (!ram && now - _held.GetValueOrDefault(d.Key, double.MinValue) >= HoldEvery) { backend.Hold(d); _held[d.Key] = now; }
            backend.Push(d, flat);
            var stored = last.Colors is not null && last.Colors.Length == total ? last.Colors : new Rgb[total];
            flat.CopyTo(stored);
            _sent[d.Key] = (stored, now);
        }
        _frame = frame;
    }

    internal static Rgb Coarse(Rgb c)
    {
        static byte Step(byte v) => (byte)Math.Min(255, (v + 4) / 8 * 8);
        return new(Step(c.R), Step(c.G), Step(c.B));
    }

    double? Smooth(string source, Snapshot s)
    {
        if (s.Resolve(source) is not { } v) return null;
        return _smooth[source] = _smooth.TryGetValue(source, out var p) ? p + (v - p) * 0.03 : v;
    }

    /// <summary>Image courante, par appareil puis par zone, en hexadécimal compact.</summary>
    public Dictionary<string, string[]> Current() => _frame.ToDictionary(p => p.Key, p => p.Value.Select(Hex).ToArray());

    /// <summary>Vignettes animées de tous les effets : calculées par le vrai moteur, donc fidèles.</summary>
    public Dictionary<string, string> Previews(EffectConfig current)
    {
        var s = readings();
        var leds = new Rgb[20];
        var result = new Dictionary<string, string>();
        var fx = new EffectConfig { Colors = current.Colors, Speed = current.Speed, Reverse = current.Reverse };
        foreach (var kind in Effects.Kinds)
        {
            fx.Kind = kind;
            var reading = kind == "load" ? s.Resolve("cpu.load") : s.Resolve("max.temp");
            Effects.Render(fx, _clock.Elapsed.TotalSeconds, reading, leds);
            result[kind] = Hex(leds);
        }
        return result;
    }

    static string Hex(Rgb[] leds) => string.Create(leds.Length * 6, leds, static (span, src) =>
    {
        const string digits = "0123456789abcdef";
        for (var i = 0; i < src.Length; i++)
        {
            var c = src[i];
            var o = i * 6;
            span[o] = digits[c.R >> 4]; span[o + 1] = digits[c.R & 0xF];
            span[o + 2] = digits[c.G >> 4]; span[o + 3] = digits[c.G & 0xF];
            span[o + 4] = digits[c.B >> 4]; span[o + 5] = digits[c.B & 0xF];
        }
    });

    public void Dispose()
    {
        Thread? thread;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            thread = _thread;
            _stop.Cancel();
        }
        if (thread is null || thread.Join(2000)) _stop.Dispose();
    }
}
