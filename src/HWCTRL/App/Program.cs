using System.ComponentModel;
using System.Diagnostics;
using System.Security.AccessControl;
using System.Security.Principal;
using HwCtrl.Core;
using HwCtrl.Hardware;
using HwCtrl.Lighting;

namespace HwCtrl.App;

static class Program
{
    static readonly string Data = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "HWCTRL");

    public static readonly string EnginePath = Path.Combine(AppContext.BaseDirectory, "engine", "OpenRGB", "OpenRGB.exe");

    [STAThread]
    static int Main(string[] args)
    {
        var options = Options.Parse(args);
        var data = options.DataDirectory ?? (options.Demo ? Path.Combine(Data, "demo") : Data);
        Log.Init(data);
        if (options.WatchPid is { } pid) return Watchdog.Run(pid, data);

        ApplicationConfiguration.Initialize();
        var wakeName = options.Demo ? "HWCTRL.Demo.Show" : "HWCTRL.Main.Show";
        // L'accès aux sondes et aux ventilateurs exige les droits administrateur, mais réveiller l'instance déjà ouverte non.
        if (!options.Demo && !options.NoElevate && !IsAdmin())
        {
            if (TrySignalExisting(wakeName)) return 0;
            return Elevate(args);
        }

        using var mutex = new Mutex(true, options.Demo ? "HWCTRL.Demo" : "HWCTRL.Main", out var first);
        if (options.Check is { } report) return first ? Diagnostic.Run(report, data) : Diagnostic.ReportAlreadyRunning(report);
        using var wake = CreateWakeEvent(wakeName);
        if (!first) { wake.Set(); return 0; }

        var store = new ConfigStore(data);
        var config = store.Load();
        using var hardware = new HardwareLoop(options.Demo ? new DemoSource() : new LhmSource(data), config);
        using ILightBackend backend = options.Demo ? new DemoBackend()
            : new OpenRgbBackend(EnginePath, Path.Combine(data, "openrgb"), config);
        using var rivals = new Rivals(config, options.Demo, () => store.Save(config));
        using var light = new LightEngine(backend, config, () => hardware.Last);
        using var temperatures = new TemperatureServer(() => hardware.Last, options.Demo ? TemperatureServer.DemoPort : TemperatureServer.Port);

        // Vide en démonstration : ni question, ni envoi.
        using var telemetry = new Telemetry(data, Environment.GetEnvironmentVariable("HWCTRL_PING_URL") ?? (options.Demo ? "" : Telemetry.PublicPage));

        // En cas de plantage, les ventilateurs repassent sous le contrôle du BIOS avant tout le reste.
        AppDomain.CurrentDomain.UnhandledException += (_, e) => { Log.Write("Plantage", e.ExceptionObject as Exception); hardware.Dispose(); };
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += (_, e) => Log.Write("Erreur d'interface", e.Exception);

        var running = Path.Combine(data, "running");
        if (!options.Demo) { File.WriteAllText(running, Environment.ProcessId.ToString()); Watchdog.Launch(options.DataDirectory); }

        hardware.Start(); backend.Start(); light.Start(); temperatures.Start(); telemetry.Start();
        using (var form = new MainForm(store, config, hardware, backend, light, rivals, telemetry, options, wake)) { rivals.Start(); Application.Run(form); }

        hardware.Dispose();
        try { File.Delete(running); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Log.Write("Fermeture", e); }
        try { store.Save(config); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Log.Write("Fermeture", e); }
        return 0;
    }

    static bool IsAdmin()
    {
        using var id = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
    }

    static bool TrySignalExisting(string name)
    {
        try
        {
            if (!EventWaitHandleAcl.TryOpenExisting(name, EventWaitHandleRights.Modify, out var existing)) return false;
            using (existing) { existing.Set(); return true; }
        }
        catch (UnauthorizedAccessException e) { Log.Write("Réveil de l'instance existante refusé", e); return false; }
    }

    static EventWaitHandle CreateWakeEvent(string name)
    {
        try
        {
            using var id = WindowsIdentity.GetCurrent();
            var userSid = id.User?.Value;
            if (userSid is not null)
            {
                var security = new EventWaitHandleSecurity();
                // Autorise le même utilisateur non élevé (niveau Medium) à signaler le réveil de la fenêtre.
                security.SetSecurityDescriptorSddlForm($"D:(A;;GA;;;SY)(A;;GA;;;BA)(A;;0x00100002;;;{userSid})S:(ML;;NW;;;ME)");
                return EventWaitHandleAcl.Create(false, EventResetMode.AutoReset, name, out _, security);
            }
        }
        catch (Exception e) when (e is PlatformNotSupportedException or UnauthorizedAccessException or InvalidOperationException)
        {
            Log.Write("Droits de l'événement de réveil par défaut utilisés", e);
        }
        return new EventWaitHandle(false, EventResetMode.AutoReset, name);
    }

    static int Elevate(string[] args)
    {
        try
        {
            var info = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = true, Verb = "runas" };
            foreach (var a in args) info.ArgumentList.Add(a);
            Process.Start(info);
            return 0;
        }
        catch (Win32Exception)
        {
            MessageBox.Show("HWCTRL a besoin des droits administrateur pour lire les températures et régler les ventilateurs.\n\nRelancez-le et répondez « Oui » à la demande de Windows.",
                "HWCTRL", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return 1;
        }
    }
}

sealed record Options(bool Demo, bool NoElevate, bool Tray, int? WatchPid, string? DataDirectory, string? Shots, string? Check)
{
    public static Options Parse(string[] a)
    {
        string? After(string name) { var i = Array.IndexOf(a, name); return i >= 0 && i + 1 < a.Length ? a[i + 1] : null; }
        return new(a.Contains("--demo"), a.Contains("--no-elevate"), a.Contains("--tray"),
            int.TryParse(After("--watch"), out var pid) ? pid : null, After("--data"), After("--shots"), After("--check"));
    }
}

/// <summary>
/// Second processus minuscule. Si le programme disparaît sans avoir rendu les ventilateurs au BIOS
/// (processus tué, plantage natif), il le relance pour qu'ils ne restent pas figés à une vitesse trop basse.
/// </summary>
static class Watchdog
{
    public static void Launch(string? data)
    {
        try
        {
            var info = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, CreateNoWindow = true, ArgumentList = { "--watch", Environment.ProcessId.ToString() } };
            if (data is not null) { info.ArgumentList.Add("--data"); info.ArgumentList.Add(data); }
            Process.Start(info)?.Dispose();
        }
        catch (Exception e) { Log.Write("Surveillance non lancée", e); }
    }

    public static int Run(int pid, string data)
    {
        try { using var p = Process.GetProcessById(pid); p.WaitForExit(); } catch (ArgumentException) { }
        Thread.Sleep(1500);
        var running = Path.Combine(data, "running");
        if (!ShouldRestart(running, pid)) return 0;

        // Trois relances au plus en dix minutes : au-delà, le problème ne se réglera pas tout seul.
        var history = Path.Combine(data, "restarts");
        var now = DateTime.UtcNow;
        var recent = FilterRecentRestarts(File.Exists(history) ? File.ReadAllLines(history) : [], now);
        if (recent.Count >= 3) { Log.Write("Trop d'arrêts inattendus, relance abandonnée"); return 1; }
        File.WriteAllLines(history, recent.Append(now.Ticks.ToString()));
        Log.Write("Arrêt inattendu, relance");
        var info = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, ArgumentList = { "--tray" } };
        if (data != Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "HWCTRL")) { info.ArgumentList.Add("--data"); info.ArgumentList.Add(data); }
        Process.Start(info)?.Dispose();
        return 0;
    }

    internal static bool ShouldRestart(string runningFile, int pid) =>
        File.Exists(runningFile) && File.ReadAllText(runningFile) == pid.ToString();

    internal static List<string> FilterRecentRestarts(IEnumerable<string> lines, DateTime now)
    {
        var min = DateTime.MinValue.Ticks;
        var max = DateTime.MaxValue.Ticks;
        var window = TimeSpan.FromMinutes(10);
        return [.. lines.Where(l =>
            long.TryParse(l, out var t) && t >= min && t <= max &&
            now - new DateTime(t, DateTimeKind.Utc) < window)];
    }
}
