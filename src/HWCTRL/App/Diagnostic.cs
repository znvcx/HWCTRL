using System.Diagnostics;
using HwCtrl.Core;
using HwCtrl.Hardware;
using HwCtrl.Lighting;

namespace HwCtrl.App;

/// <summary>
/// Vérifie sur le matériel réel que les commandes ont un effet (--check rapport.txt).
/// Pousse les ventilateurs à fond quelques secondes, les rend au BIOS, puis envoie des couleurs aux LED.
/// </summary>
static class Diagnostic
{
    public static int Run(string report, string data)
    {
        using var w = new StreamWriter(report) { AutoFlush = true };
        var fansOk = false;
        try { fansOk = Fans(w, data); } catch (Exception e) { w.WriteLine("ERREUR ventilateurs : " + e); }
        try { Lights(w, data); } catch (Exception e) { w.WriteLine("ERREUR lumière : " + e); }
        w.WriteLine("FIN");
        return fansOk ? 0 : 1;
    }

    static bool Fans(TextWriter w, string data)
    {
        using var hw = new LhmSource(data);
        hw.Open();
        Snapshot Settle(int seconds, Action? each = null)
        {
            var s = hw.Read();
            for (var i = 0; i < seconds; i++) { each?.Invoke(); Thread.Sleep(1000); s = hw.Read(); }
            return s;
        }

        var before = Settle(2);
        w.WriteLine($"PawnIO : {SystemIntegration.PawnIoInstalled}");
        w.WriteLine($"Carte mère : {before.Board}\nCPU : {before.Cpu}\nGPU : {before.Gpu}\nRAM : {before.Ram}");
        foreach (var t in before.Temps) w.WriteLine($"  {t.Value,6:0.0} °C  {t.Name} ({t.Device})");
        Snapshot during;
        bool restored;
        try { during = Settle(8, () => { foreach (var f in before.Fans) hw.SetDuty(f.Id, 100); }); }
        finally { restored = RestoreFans(w, hw, before.Fans); }
        if (!restored) return false;
        var after = Settle(9);
        w.WriteLine("Ventilateurs : avant -> à fond -> rendu au BIOS");
        foreach (var f in before.Fans)
        {
            var (d, a) = (during.Fans.First(x => x.Id == f.Id), after.Fans.First(x => x.Id == f.Id));
            w.WriteLine($"  {f.Name,-18} {f.Rpm,5:0} tr/min {f.Duty,4:0} %  -> {d.Rpm,5:0} tr/min {d.Duty,4:0} %  -> {a.Rpm,5:0} tr/min {a.Duty,4:0} %   {f.Id}");
        }
        return true;
    }

    internal static bool RestoreFans(TextWriter w, IHardwareSource hw, IReadOnlyList<FanReading> fans)
    {
        var failures = new List<string>();
        foreach (var f in fans)
        {
            try { hw.Release(f.Id); }
            catch (Exception e) { failures.Add($"Restitution du ventilateur {f.Id} impossible ({e.GetType().Name}, 0x{e.HResult:X8}). Vérifiez son mode automatique dans le BIOS ou le pilote graphique."); }
        }
        foreach (var failure in failures)
        {
            Log.Write($"Diagnostic : {failure}");
            w.WriteLine($"ERREUR ventilateurs : {failure}");
        }
        return failures.Count == 0;
    }

    static void Lights(TextWriter w, string data)
    {
        using var backend = new OpenRgbBackend(Program.EnginePath, Path.Combine(data, "openrgb"), new AppConfig { Light = { Touched = true } });
        backend.Start();
        var clock = Stopwatch.StartNew();
        while (backend.State == BackendState.Starting && clock.Elapsed.TotalSeconds < 40) Thread.Sleep(100);
        Thread.Sleep(1500);
        w.WriteLine($"Moteur RGB : {backend.State} en {clock.Elapsed.TotalSeconds:0.0} s");
        foreach (var d in backend.Devices)
        {
            w.WriteLine($"  {d.Name} [{d.Type}] pilotable={d.Live} : " + string.Join(", ", d.Zones.Select(z => $"{z.Name}={z.Leds}")));
            var leds = new Rgb[d.Leds];
            var t = Stopwatch.StartNew();
            for (var i = 0; i < 60; i++) { Effects.Render(new() { Kind = "rainbow", Speed = 70 }, i / 30.0, null, leds); backend.Push(d, leds); Thread.Sleep(33); }
            w.WriteLine($"    60 images envoyées en {t.Elapsed.TotalSeconds:0.0} s, état {backend.State}");
        }
    }
}
