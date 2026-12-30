using System.Diagnostics;
using System.Runtime.InteropServices;
using HwCtrl.Core;

namespace HwCtrl.Lighting;

/// <summary>Job Windows : garantit que le moteur RGB s'arrête avec le programme, même en cas de plantage.</summary>
sealed partial class ChildProcesses : IDisposable
{
    [LibraryImport("kernel32.dll", EntryPoint = "CreateJobObjectW", SetLastError = true)] private static partial nint CreateJobObject(nint a, nint name);
    [LibraryImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool SetInformationJobObject(nint job, int cls, nint info, int len);
    [LibraryImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool AssignProcessToJobObject(nint job, nint process);
    [LibraryImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool CloseHandle(nint h);

    nint _job;
    readonly bool _ready;

    public ChildProcesses()
    {
        _job = CreateJobObject(0, 0);
        if (_job == 0)
        {
            Log.Write($"Création du Job Windows impossible (erreur {Marshal.GetLastWin32Error()})");
            return;
        }
        // JOBOBJECT_EXTENDED_LIMIT_INFORMATION (144 octets en x64), LimitFlags à l'octet 16 = KILL_ON_JOB_CLOSE.
        var info = Marshal.AllocHGlobal(144);
        try
        {
            for (var i = 0; i < 144; i++) Marshal.WriteByte(info, i, 0);
            Marshal.WriteInt32(info, 16, 0x2000);
            _ready = SetInformationJobObject(_job, 9, info, 144);
            if (!_ready) Log.Write($"Configuration du Job Windows impossible (erreur {Marshal.GetLastWin32Error()})");
        }
        finally { Marshal.FreeHGlobal(info); }
    }

    public bool Add(Process p)
    {
        var j = _job;
        if (!_ready || j == 0) return false;
        if (AssignProcessToJobObject(j, p.Handle)) return true;
        Log.Write($"Attachement au Job Windows impossible (erreur {Marshal.GetLastWin32Error()})");
        return false;
    }

    public void Dispose() { var j = Interlocked.Exchange(ref _job, 0); if (j != 0) CloseHandle(j); }
}
