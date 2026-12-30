using System.Diagnostics;
using HwCtrl.Core;
using Microsoft.Win32;

namespace HwCtrl.Lighting;

/// <param name="Fix">Vrai si HWCTRL sait le désactiver ; sinon <paramref name="Advice"/> dit quoi faire.</param>
public sealed record Rival(string Id, string Name, bool Fix, string? Advice);

/// <summary>
/// Repère les programmes qui écrivent sur les mêmes LED. Deux programmes ne peuvent pas partager une LED :
/// le dernier qui écrit gagne, et la mémoire vive ignore alors nos couleurs sans signaler d'erreur.
/// Tout ce qui est désactivé ici est noté dans la configuration et peut être rétabli.
/// </summary>
public sealed class Rivals(AppConfig config, bool demo, Action? persist = null) : IDisposable
{
    sealed record Known(string Id, string Name, string[] Processes, string? Service = null, string? Advice = null);

    static readonly Known[] Catalog =
    [
        new("aura", "AURA (Armoury Crate)", ["LightingService", "AacKingstonDramHal_x64", "AacKingstonDramHal_x86", "Aac3572DramHal_x86", "Aac3572MbHal_x86"], "LightingService"),
        new("fury", "Kingston FURY CTRL", ["FuryControllerService", "FURYCTRL"], "FURYController_Service"),
        new("chroma", "Razer Chroma", ["RzSDKServer", "RzSDKService"], "Razer Chroma SDK Service"),
        new("icue", "Corsair iCUE", ["iCUE"], Advice: "Quittez-le depuis la zone de notification."),
        new("signalrgb", "SignalRGB", ["SignalRgb"], Advice: "Quittez-le depuis la zone de notification."),
    ];
    const string Ambient = "windows.ambient";
    const string AmbientKey = @"Software\Microsoft\Lighting", AmbientValue = "AmbientLightingEnabled";

    readonly object _work = new();
    System.Threading.Timer? _timer;
    bool _demoFixed;
    bool _disposed;

    public IReadOnlyList<Rival> Active { get; private set; } = [];
    public bool Busy { get; private set; }
    public string? LastError { get; private set; }
    public event Action? Changed;
    /// <summary>Un concurrent a disparu : le moteur doit relire l'état réel des LED.</summary>
    public event Action? Cleared;

    public void Start() => _timer = new(_ => { if (Monitor.TryEnter(_work)) try { Refresh(); } finally { Monitor.Exit(_work); } }, null, 0, 4000);

    void Refresh()
    {
        List<Rival> now;
        try { now = Detect(); } catch (Exception e) { Log.Write("Recherche des programmes concurrents", e); return; }
        if (now.SequenceEqual(Active)) return;
        var gone = Active.Any(a => now.All(n => n.Id != a.Id));
        Active = now;
        Changed?.Invoke();
        if (gone) Cleared?.Invoke();
    }

    List<Rival> Detect()
    {
        if (demo) return _demoFixed ? [] : [new("aura", "AURA (Armoury Crate)", true, null), new("fury", "Kingston FURY CTRL", true, null)];
        var running = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in Process.GetProcesses()) using (p) running.Add(p.ProcessName);
        var list = Catalog.Where(k => k.Processes.Any(running.Contains)).Select(k => new Rival(k.Id, k.Name, k.Service is not null, k.Advice)).ToList();
        using var key = Registry.CurrentUser.OpenSubKey(AmbientKey);
        if (key?.GetValue(AmbientValue) is 1) list.Add(new(Ambient, "Éclairage dynamique de Windows", true, null));
        return list;
    }

    /// <summary>Désactive durablement les concurrents connus, à la demande de l'utilisateur.</summary>
    public void Disable() => Run("Désactivation des programmes concurrents", () =>
    {
        _demoFixed = true;
        if (demo)
        {
            foreach (var k in Catalog.Where(k => k.Id is "aura" or "fury" && k.Service is not null)) Remember(k.Service!, 2);
            return;
        }
        var ids = Detect().Where(r => r.Fix).Select(r => r.Id).ToHashSet();
        var targets = Catalog.Where(k => ids.Contains(k.Id)).ToList();
        var failed = new List<string>();
        foreach (var k in targets)
        {
            var start = StartType(k.Service!);
            if (start is null) continue;
            // 4 = déjà désactivé : on garde le réglage d'origine noté la première fois.
            if (start != 4) Remember(k.Service!, start.Value);
            var cfgOk = Sc(false, "config", k.Service!, "start=", "disabled");
            var stopOk = Sc(true, "stop", k.Service!);
            if (!cfgOk || !stopOk) failed.Add(k.Name);
        }
        if (ids.Contains(Ambient)) { Remember(Ambient, 1); SetAmbient(1, 0); }
        var names = targets.SelectMany(k => k.Processes).ToHashSet(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < 20 && Leftovers(names, false) > 0; i++) Thread.Sleep(250);
        if (Leftovers(names, true) > 0) Thread.Sleep(500);
        if (failed.Count > 0)
            LastError = $"Impossible de désactiver {string.Join(", ", failed)}. Le service est peut-être protégé ou n'a pas répondu à temps : fermez le programme ou désactivez son service dans services.msc.";
    });

    public void Restore() => Run("Rétablissement des programmes", () =>
    {
        _demoFixed = false;
        if (demo)
        {
            lock (config.Sync)
                foreach (var k in Catalog.Where(k => k.Id is "aura" or "fury" && k.Service is not null))
                    config.Light.Suspended.Remove(k.Service!);
            return;
        }
        Dictionary<string, int> saved; lock (config.Sync) saved = new(config.Light.Suspended);
        var failed = new List<string>();
        foreach (var (name, start) in saved)
        {
            bool ok;
            if (name == Ambient) { SetAmbient(0, 1); ok = true; }
            // La configuration est un simple fichier : on n'agit que sur les services du catalogue.
            else if (Catalog.All(k => k.Service != name)) ok = true;
            else
            {
                ok = Sc(false, "config", name, "start=", start == 2 ? "auto" : "demand");
                if (ok && start == 2) ok = Sc(false, "start", name);
            }
            if (ok) lock (config.Sync) config.Light.Suspended.Remove(name);
            else failed.Add(Catalog.FirstOrDefault(k => k.Service == name)?.Name ?? name);
        }
        if (failed.Count > 0)
            LastError = $"Impossible de réactiver {string.Join(", ", failed)}. Vérifiez ou redémarrez le service dans services.msc.";
    });

    void Run(string what, Action action) => Task.Run(() =>
    {
        lock (_work)
        {
            if (_disposed) return;
            LastError = null;
            Busy = true; Changed?.Invoke();
            try { action(); }
            catch (Exception e)
            {
                Log.Write(what, e);
                LastError ??= $"{what} : échec ({e.Message}).";
            }
            Busy = false;
            if (!_disposed) Refresh();
            Changed?.Invoke();
        }
    });

    void Remember(string name, int value)
    {
        lock (config.Sync) config.Light.Suspended[name] = value;
        persist?.Invoke();
    }

    static int? StartType(string service)
    {
        using var k = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Services\{service}");
        return k?.GetValue("Start") as int?;
    }

    static void SetAmbient(int from, int to)
    {
        using var k = Registry.CurrentUser.OpenSubKey(AmbientKey, true);
        if (k?.GetValue(AmbientValue) is int v && v == from) k.SetValue(AmbientValue, to, RegistryValueKind.DWord);
    }

    static int Leftovers(HashSet<string> names, bool kill)
    {
        var n = 0;
        foreach (var p in Process.GetProcesses())
            using (p)
            {
                if (!names.Contains(p.ProcessName)) continue;
                n++;
                if (kill) try { p.Kill(); } catch (Exception e) { Log.Write($"Arrêt de {p.ProcessName}", e); }
            }
        return n;
    }

    static bool Sc(bool ignoreStopped, params string[] args)
    {
        var info = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "sc.exe")) { UseShellExecute = false, CreateNoWindow = true };
        foreach (var a in args) info.ArgumentList.Add(a);
        using var p = Process.Start(info)!;
        var exited = p.WaitForExit(10000);
        if (!exited) try { p.Kill(); } catch { }
        // 1062 : le service était déjà arrêté.
        var ok = exited && (p.ExitCode == 0 || (ignoreStopped && p.ExitCode == 1062));
        if (!ok) Log.Write($"sc {string.Join(' ', args)} : {(exited ? $"code {p.ExitCode}" : "délai d'attente dépassé (10 s)")}");
        return ok;
    }

    public void Dispose()
    {
        _disposed = true;
        _timer?.Dispose();
        if (Monitor.TryEnter(_work, 3000)) Monitor.Exit(_work);
        else Log.Write("Modification des concurrents encore en cours à la fermeture");
    }
}
