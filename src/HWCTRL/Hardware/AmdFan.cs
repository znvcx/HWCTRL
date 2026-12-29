using System.Runtime.InteropServices;
using System.Text.Json;
using HwCtrl.Core;

namespace HwCtrl.Hardware;

/// <summary>
/// Ventilateurs des Radeon récentes, via ADLX (fourni avec le pilote AMD). Elles n'acceptent qu'une
/// courbe complète : une vitesse donnée devient une courbe plate. L'état d'origine est écrit sur disque
/// avant toute modification, afin de pouvoir le restaurer même après un arrêt brutal.
/// Les numéros de méthode suivent les en-têtes publics du SDK ADLX (IGPUManualFanTuning.h, ISystem.h).
/// </summary>
public sealed unsafe class AmdFan : IDisposable
{
    public sealed record Original(bool Factory, bool ZeroRpm, List<int[]> Points);
    readonly record struct Range(int Min, int Max, int Step);

    readonly string _backup;
    readonly void* _tuning, _gpu, _fan;
    readonly bool _hasZeroRpm;
    readonly Range _speed;
    Original? _original;
    int _applied = -1;
    DateTime _appliedAt;

    public string GpuName { get; }

    /// <returns>null si le pilote ou la carte ne le permet pas.</returns>
    public static AmdFan? TryOpen(string stateDirectory)
    {
        try
        {
            if (!NativeLibrary.TryLoad(Path.Combine(Environment.SystemDirectory, "amdadlx64.dll"), out var dll)) return null;
            var version = (delegate* unmanaged[Cdecl]<ulong*, int>)NativeLibrary.GetExport(dll, "ADLXQueryFullVersion");
            var init = (delegate* unmanaged[Cdecl]<ulong, void**, int>)NativeLibrary.GetExport(dll, "ADLXInitialize");
            ulong v; void* system;
            if (version(&v) != 0 || !Ok(init(v, &system)) || system is null) return null;

            void* tuning, gpus;
            if (!Ok(Get(system, 8, &tuning)) || !Ok(Get(system, 1, &gpus))) return null;
            var count = ((delegate* unmanaged[Stdcall]<void*, uint>)Method(gpus, 3))(gpus);
            for (uint i = 0; i < count; i++)
            {
                void* gpu, any, fan; byte supported = 0;
                if (!Ok(((delegate* unmanaged[Stdcall]<void*, uint, void**, int>)Method(gpus, 11))(gpus, i, &gpu))) continue;
                if (!Ok(((delegate* unmanaged[Stdcall]<void*, void*, byte*, int>)Method(tuning, 10))(tuning, gpu, &supported)) || supported == 0) continue;
                if (!Ok(((delegate* unmanaged[Stdcall]<void*, void*, void**, int>)Method(tuning, 16))(tuning, gpu, &any))) continue;
                fixed (char* iid = "IADLXManualFanTuning")
                    if (!Ok(((delegate* unmanaged[Stdcall]<void*, char*, void**, int>)Method(any, 2))(any, iid, &fan))) continue;
                byte* name;
                var label = Ok(((delegate* unmanaged[Stdcall]<void*, byte**, int>)Method(gpu, 7))(gpu, &name)) ? Marshal.PtrToStringAnsi((nint)name) : null;
                return new AmdFan(tuning, gpu, fan, label ?? "", stateDirectory);
            }
        }
        catch (Exception e) when (e is EntryPointNotFoundException or BadImageFormatException) { Log.Write("ADLX indisponible", e); }
        return null;
    }

    AmdFan(void* tuning, void* gpu, void* fan, string name, string stateDirectory)
    {
        _tuning = tuning; _gpu = gpu; _fan = fan;
        (GpuName, _backup) = (name, Path.Combine(stateDirectory, "gpu-fan.json"));
        Range speed, temp; byte zero;
        _speed = Ok(((delegate* unmanaged[Stdcall]<void*, Range*, Range*, int>)Method(fan, 3))(fan, &speed, &temp)) && speed.Max > 0 ? speed : new(0, 100, 1);
        _hasZeroRpm = Ok(((delegate* unmanaged[Stdcall]<void*, byte*, int>)Method(fan, 8))(fan, &zero)) && zero != 0;
        if (File.Exists(_backup))
        {
            // Le programme s'est arrêté sans rendre la main : on remet d'abord l'état d'origine.
            try { _original = JsonSerializer.Deserialize<Original>(File.ReadAllText(_backup)); Restore(); }
            catch (Exception e) when (e is JsonException or IOException) { Log.Write("Sauvegarde GPU illisible", e); }
        }
    }

    public void Set(double percent)
    {
        var target = percent <= 0 && _hasZeroRpm ? 0 : Math.Clamp((int)Math.Round(percent), Math.Max(1, _speed.Min), _speed.Max);
        // Chaque envoi reprogramme le pilote : on évite les variations infimes.
        var urgent = target >= _speed.Max && _applied < _speed.Max;
        if (target == _applied || (!urgent && _applied >= 0 && (Math.Abs(target - _applied) < 2 || DateTime.UtcNow - _appliedAt < TimeSpan.FromSeconds(2)))) return;
        if (_original is null)
        {
            var o = Capture();
            File.WriteAllText(_backup, JsonSerializer.Serialize(o));
            _original = o;
        }
        if (_hasZeroRpm) SetZeroRpm(target == 0);
        var speed = Math.Max(target, _speed.Min);
        Write([.. _original.Points.Select(p => new[] { p[0], speed })]);
        (_applied, _appliedAt) = (target, DateTime.UtcNow);
    }

    public void Restore()
    {
        if (_original is null) return;
        // ResetToFactory efface aussi overclocking et undervolt : seulement s'il n'y avait aucun réglage.
        if (_original.Factory) Check(((delegate* unmanaged[Stdcall]<void*, void*, int>)Method(_tuning, 5))(_tuning, _gpu), "retour à l'état d'usine");
        else { Write(_original.Points); if (_hasZeroRpm) SetZeroRpm(_original.ZeroRpm); }
        _original = null; _applied = -1;
        File.Delete(_backup);
    }

    Original Capture()
    {
        byte factory = 0, zero = 0;
        Check(((delegate* unmanaged[Stdcall]<void*, void*, byte*, int>)Method(_tuning, 4))(_tuning, _gpu, &factory), "lecture de l'état");
        if (_hasZeroRpm) Check(((delegate* unmanaged[Stdcall]<void*, byte*, int>)Method(_fan, 9))(_fan, &zero), "lecture du mode silencieux");
        var points = new List<int[]>();
        Each(4, state =>
        {
            int s, t;
            Check(((delegate* unmanaged[Stdcall]<void*, int*, int>)Method((void*)state, 3))((void*)state, &s), "lecture de la courbe");
            Check(((delegate* unmanaged[Stdcall]<void*, int*, int>)Method((void*)state, 5))((void*)state, &t), "lecture de la courbe");
            points.Add([t, s]);
        });
        if (points.Count == 0) throw new InvalidOperationException("Courbe du GPU vide");
        return new(factory != 0, zero != 0, points);
    }

    void Write(List<int[]> points)
    {
        var i = 0;
        Each(5, state =>
        {
            var p = points[Math.Min(i++, points.Count - 1)];
            Check(((delegate* unmanaged[Stdcall]<void*, int, int>)Method((void*)state, 6))((void*)state, p[0]), "température");
            Check(((delegate* unmanaged[Stdcall]<void*, int, int>)Method((void*)state, 4))((void*)state, p[1]), "vitesse");
        }, list => Check(((delegate* unmanaged[Stdcall]<void*, void*, int>)Method(_fan, 7))(_fan, (void*)list), "envoi de la courbe"));
    }

    /// <summary>Parcourt une liste d'états (méthode 4 : actuels, 5 : vierges), puis la transmet entière à <paramref name="then"/>.</summary>
    void Each(int method, Action<nint> visit, Action<nint>? then = null)
    {
        void* list;
        Check(Get(_fan, method, &list), "courbe du ventilateur");
        try
        {
            var n = ((delegate* unmanaged[Stdcall]<void*, uint>)Method(list, 3))(list);
            for (uint i = 0; i < n; i++)
            {
                void* state;
                Check(((delegate* unmanaged[Stdcall]<void*, uint, void**, int>)Method(list, 11))(list, i, &state), "point de courbe");
                try { visit((nint)state); } finally { Release(state); }
            }
            then?.Invoke((nint)list);
        }
        finally { Release(list); }
    }

    void SetZeroRpm(bool on) => Check(((delegate* unmanaged[Stdcall]<void*, byte, int>)Method(_fan, 10))(_fan, on ? (byte)1 : (byte)0), "mode silencieux");

    static void* Method(void* instance, int index) => (*(void***)instance)[index];
    static int Get(void* instance, int index, void** result) => ((delegate* unmanaged[Stdcall]<void*, void**, int>)Method(instance, index))(instance, result);
    static void Release(void* instance) => ((delegate* unmanaged[Stdcall]<void*, int>)Method(instance, 1))(instance);
    /// <summary>0 : réussi, 1 : déjà actif, 2 : déjà initialisé.</summary>
    static bool Ok(int result) => result is 0 or 1 or 2;
    static void Check(int result, string what) { if (!Ok(result)) throw new InvalidOperationException($"ADLX, {what} : code {result}"); }

    public void Dispose() { try { Restore(); } catch (Exception e) { Log.Write("Restauration du GPU", e); } }
}
