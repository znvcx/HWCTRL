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
        var lightsOk = false;
        try { fansOk = Fans(w, data); } catch (Exception e) { w.WriteLine($"ERREUR ventilateurs : {FormatError(e)}"); }
        try { lightsOk = Lights(w, data); } catch (Exception e) { w.WriteLine($"ERREUR lumière : {FormatError(e)}"); }
        w.WriteLine("FIN");
        return fansOk && lightsOk ? 0 : 1;
    }

    internal static int ReportAlreadyRunning(string report)
    {
        using var w = new StreamWriter(report) { AutoFlush = true };
        const string message = "ERREUR : HWCTRL est déjà ouvert. Quittez HWCTRL avant de lancer la vérification.";
        Log.Write($"Diagnostic : {message}");
        w.WriteLine(message);
        w.WriteLine("FIN");
        return 1;
    }

    static string FormatError(Exception e) => $"{e.GetType().Name} (0x{e.HResult:X8})";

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
        var refused = new HashSet<string>();
        try { during = Settle(8, () => PushFans(w, hw, before.Fans, refused)); }
        finally { restored = RestoreFans(w, hw, before.Fans); }
        if (!restored) return false;
        var after = Settle(9);
        w.WriteLine("Ventilateurs : avant -> à fond -> rendu au BIOS");
        foreach (var f in before.Fans)
        {
            var (d, a) = (during.Fans.First(x => x.Id == f.Id), after.Fans.First(x => x.Id == f.Id));
            w.WriteLine($"  {f.Name,-18} {f.Rpm,5:0} tr/min {f.Duty,4:0} %  -> {d.Rpm,5:0} tr/min {d.Duty,4:0} %  -> {a.Rpm,5:0} tr/min {a.Duty,4:0} %   {f.Id}");
        }
        return refused.Count == 0;
    }

    /// <summary>Met les ventilateurs à fond. Un refus est signalé une fois et n'empêche pas de tester les autres.</summary>
    internal static void PushFans(TextWriter w, IHardwareSource hw, IReadOnlyList<FanReading> fans, ISet<string> refused)
    {
        foreach (var f in fans)
        {
            try { hw.SetDuty(f.Id, 100); }
            catch (Exception e)
            {
                if (!refused.Add(f.Id)) continue;
                var failure = $"Commande du ventilateur {f.Id} refusée ({FormatError(e)}). Fermez les autres logiciels de ventilation, puis relancez la vérification.";
                Log.Write($"Diagnostic : {failure}");
                w.WriteLine($"ERREUR ventilateurs : {failure}");
            }
        }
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

    static bool Lights(TextWriter w, string data)
    {
        using var backend = new OpenRgbBackend(Program.EnginePath, Path.Combine(data, "openrgb"), new AppConfig { Light = { Touched = true } });
        backend.Start();
        var clock = Stopwatch.StartNew();
        while (backend.State == BackendState.Starting && clock.Elapsed.TotalSeconds < 40) Thread.Sleep(100);
        var state = backend.State;
        if (state != BackendState.Ready)
        {
            w.WriteLine($"ERREUR lumière : moteur RGB {state} après {clock.Elapsed.TotalSeconds:0.0} s");
            return false;
        }
        Thread.Sleep(1500);
        w.WriteLine($"Moteur RGB : {backend.State} en {clock.Elapsed.TotalSeconds:0.0} s");
        var ok = backend.State == BackendState.Ready;
        foreach (var d in backend.Devices)
        {
            w.WriteLine($"  {d.Name} [{d.Type}] pilotable={d.Live} : " + string.Join(", ", d.Zones.Select(z => $"{z.Name}={z.Leds}")));
            if (!d.Live) continue;
            var leds = new Rgb[d.Leds];
            var before = backend.ConfirmedSends;
            var t = Stopwatch.StartNew();
            const int requested = 60;
            for (var i = 0; i < requested; i++) { Effects.Render(new() { Kind = "rainbow", Speed = 70 }, i / 30.0, null, leds); backend.Push(d, leds); Thread.Sleep(33); }
            Thread.Sleep(250);
            var confirmed = backend.ConfirmedSends - before;
            if (confirmed == 0 || backend.State != BackendState.Ready) ok = false;
            w.WriteLine($"    {requested} images demandées, {confirmed} envoyées en {t.Elapsed.TotalSeconds:0.0} s, état {backend.State}");
        }
        return ok;
    }
}
