using System.Diagnostics;
using System.Security;
using System.Security.Principal;
using HwCtrl.Core;
using Microsoft.Win32;

namespace HwCtrl.App;

static class SystemIntegration
{
    const string Task = "HWCTRL";

    public static bool PawnIoInstalled
    {
        get { using var k = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\PawnIO"); return k is not null; }
    }

    public static void OpenPawnIoPage() => Process.Start(new ProcessStartInfo("https://pawnio.eu/") { UseShellExecute = true })?.Dispose();

    public static void OpenFiguresPage() => Process.Start(new ProcessStartInfo(HwCtrl.Core.Telemetry.PublicPage) { UseShellExecute = true })?.Dispose();

    public enum AutostartState { Unknown, Disabled, Enabled }

    public static AutostartState AutostartStatus
    {
        get
        {
            var code = Schtasks("/Query", "/TN", Task);
            if (code == 0) return AutostartState.Enabled;
            if (code == 1) return AutostartState.Disabled;
            Log.Write($"Tâche planifiée (vérification) : code {code}");
            return AutostartState.Unknown;
        }
    }

    /// <summary>
    /// Tâche planifiée plutôt que clé de registre : elle démarre en administrateur sans demande à chaque session.
    /// Passe par un XML pour lever les limites par défaut (arrêt au bout de 72 h, refus sur batterie).
    /// </summary>
    public static bool SetAutostart(bool on)
    {
        int code;
        if (!on) code = Schtasks("/Delete", "/TN", Task, "/F");
        else
        {
            var user = SecurityElement.Escape(WindowsIdentity.GetCurrent().Name);
            var exe = SecurityElement.Escape(Environment.ProcessPath!);
            var xml = $"""
                <?xml version="1.0" encoding="UTF-16"?>
                <Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
                  <Triggers><LogonTrigger><Enabled>true</Enabled><UserId>{user}</UserId></LogonTrigger></Triggers>
                  <Principals><Principal id="Author"><UserId>{user}</UserId><LogonType>InteractiveToken</LogonType><RunLevel>HighestAvailable</RunLevel></Principal></Principals>
                  <Settings><MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy><DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries><StopIfGoingOnBatteries>false</StopIfGoingOnBatteries><ExecutionTimeLimit>PT0S</ExecutionTimeLimit><Priority>5</Priority></Settings>
                  <Actions Context="Author"><Exec><Command>{exe}</Command><Arguments>--tray</Arguments></Exec></Actions>
                </Task>
                """;
            var file = Path.GetTempFileName();
            try
            {
                File.WriteAllText(file, xml, System.Text.Encoding.Unicode);
                // %TEMP% est modifiable sans droits administrateur : le fichier reste verrouillé tant que schtasks le lit.
                using var locked = LockIfUnchanged(file, xml);
                if (locked is null) { Log.Write("Tâche planifiée : fichier temporaire modifié, création annulée"); return false; }
                code = Schtasks("/Create", "/TN", Task, "/XML", file, "/F");
            }
            finally { File.Delete(file); }
        }
        if (code > 0) Log.Write($"Tâche planifiée ({(on ? "création" : "suppression")}) : code {code}");
        return code == 0;
    }

    /// <summary>Interdit toute écriture ou suppression jusqu'à la libération du flux ; null si le contenu n'est plus celui attendu.</summary>
    internal static FileStream? LockIfUnchanged(string file, string expected)
    {
        var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read);
        using (var reader = new StreamReader(stream, System.Text.Encoding.Unicode, true, -1, leaveOpen: true))
            if (reader.ReadToEnd() == expected) return stream;
        stream.Dispose();
        return null;
    }

    static int Schtasks(params string[] args)
    {
        var info = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "schtasks.exe")) { UseShellExecute = false, CreateNoWindow = true };
        foreach (var a in args) info.ArgumentList.Add(a);
        try
        {
            using var p = Process.Start(info)!;
            if (p.WaitForExit(8000)) return p.ExitCode;
            try { p.Kill(); } catch { }
            Log.Write("schtasks : délai d'attente dépassé (8 s)");
            return -1;
        }
        catch (Exception e) { Log.Write("Exécution de schtasks impossible", e); return -1; }
    }
}
