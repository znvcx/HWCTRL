using System.Diagnostics;

namespace HwCtrl.Hardware;

/// <summary>Machine simulée : permet d'essayer l'interface sans toucher au matériel (--demo).</summary>
public sealed class DemoSource : IHardwareSource
{
    sealed class Fan(string name, double max, double bios) { public string Name = name; public double Max = max, Bios = bios, Duty = bios; public double? Set; }
    readonly Dictionary<string, Fan> _fans = new()
    {
        ["/demo/0"] = new("Ventilateur 1", 1800, 43), ["/demo/1"] = new("Ventilateur 2", 2000, 43), ["/demo/2"] = new("Ventilateur 3", 0, 60),
        ["/demo/3"] = new("Ventilateur 4", 1500, 72), ["/demo/4"] = new("Ventilateur 5", 2370, 100), ["/demo/gpu"] = new("Carte graphique", 3200, 0),
    };
    readonly Stopwatch _clock = Stopwatch.StartNew();
    double _cpu = 46, _gpu = 50;

    public void Open() { }

    public Snapshot Read()
    {
        var t = _clock.Elapsed.TotalSeconds;
        var load = 30 + 25 * Math.Sin(t / 9) + 14 * Math.Sin(t / 2.3);
        var gload = 45 + 40 * Math.Sin(t / 14);
        _cpu += (40 + load * 0.55 - _cpu) * 0.15;
        _gpu += (42 + gload * 0.35 - _gpu) * 0.08;
        foreach (var f in _fans.Values) f.Duty += ((f.Set ?? f.Bios) - f.Duty) * 0.5;
        return new("Carte mère de démonstration",
            new("Processeur de démonstration", _cpu, Math.Clamp(load, 0, 100), 40 + load, 4900),
            new("Carte graphique de démonstration", _gpu, Math.Clamp(gload, 0, 100), 60 + gload * 2, 2450),
            new(14.2, 32, 44),
            [.. _fans.Select(p => new FanReading(p.Key, p.Value.Name, "Démo", Math.Round(p.Value.Max * p.Value.Duty / 100), p.Value.Duty, p.Key == "/demo/gpu"))],
            [new("/demo/t/0", "Carte mère", "Démo", 36), new("/demo/t/1", "SSD", "Démo", 41)]);
    }

    public void SetDuty(string id, double p) { if (_fans.TryGetValue(id, out var f)) f.Set = p; }
    public void Release(string id) { if (_fans.TryGetValue(id, out var f)) f.Set = null; }
    public void Dispose() { }
}
