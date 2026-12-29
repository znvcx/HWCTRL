using System.Diagnostics;
using System.Text;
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
    volatile Dictionary<string, Rgb[][]> _frame = [];
    readonly Dictionary<string, double> _held = [];
    /// <summary>Délai entre deux rappels du mode direct : un autre programme peut le changer à tout moment.</summary>
    const double HoldEvery = 5;
    volatile Spot? _spot;
    bool _failed;

    sealed record Spot(string Device, int Zone, double Start) { public const double Length = 6; }

    public void Start() => new Thread(Run) { IsBackground = true, Name = "Effets" }.Start();

    /// <summary>Fait clignoter une zone en blanc, le reste éteint, pour savoir à quoi elle correspond dans le boîtier.</summary>
    public void Identify(string device, int zone) => _spot = new(device, zone, _clock.Elapsed.TotalSeconds);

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
        if (_spot is { } old && now - old.Start > Spot.Length) _spot = null;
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
                    Effects.Render(fx, now, Smooth(fx.Source, s), zones[i]);
                    for (var j = 0; j < zones[i].Length; j++) zones[i][j] = zones[i][j].Scale(brightness);
                }
                frame[d.Key] = zones;
            }
            if (!touched || !d.Live || backend.State != BackendState.Ready) continue;

            var flat = frame[d.Key].SelectMany(z => z).ToArray();
            var last = _sent.GetValueOrDefault(d.Key);
            // Chaque valeur écrite dans une barrette coûte 10 ms : jusqu'à 0,4 s pour une image entière.
            // Moins d'images et des teintes arrondies, donc moins de valeurs changées, suivent mieux l'effet.
            var ram = d.Type == "Dram";
            if (ram) for (var i = 0; i < flat.Length; i++) flat[i] = Coarse(flat[i]);
            var interval = ram ? 0.25 : 0;
            if (now - last.At < interval) continue;
            // Image identique : inutile de renvoyer, sauf un rappel toutes les deux secondes.
            if (last.Colors is not null && now - last.At < 2 && flat.AsSpan().SequenceEqual(last.Colors)) continue;
            // Sans effet sur la mémoire vive : le moteur RGB y retient le dernier mode écrit et ne le renvoie pas.
            if (!ram && now - _held.GetValueOrDefault(d.Key, double.MinValue) >= HoldEvery) { backend.Hold(d); _held[d.Key] = now; }
            backend.Push(d, flat);
            _sent[d.Key] = (flat, now);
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
        foreach (var kind in Effects.Kinds)
        {
            var fx = new EffectConfig { Kind = kind, Colors = current.Colors, Speed = current.Speed, Reverse = current.Reverse };
            var reading = kind == "load" ? s.Resolve("cpu.load") : s.Resolve("max.temp");
            Effects.Render(fx, _clock.Elapsed.TotalSeconds, reading, leds);
            result[kind] = Hex(leds);
        }
        return result;
    }

    static string Hex(Rgb[] leds)
    {
        var b = new StringBuilder(leds.Length * 6);
        foreach (var c in leds) b.Append(c.R.ToString("x2")).Append(c.G.ToString("x2")).Append(c.B.ToString("x2"));
        return b.ToString();
    }

    public void Dispose() => _stop.Cancel();
}
