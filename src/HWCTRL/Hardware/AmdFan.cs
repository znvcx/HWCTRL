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
    void* _tuning, _gpu, _fan;
    readonly bool _hasZeroRpm;
    readonly Range _speed;
    Original? _original;
    int _applied = -1;
    DateTime _appliedAt;
    bool _disposed;

    sealed class AdlxRef(void* ptr) : IDisposable
    {
        public void* Ptr { get; private set; } = ptr;
        public void* Detach() { var p = Ptr; Ptr = null; return p; }
        public void Dispose() { if (Ptr is not null) { Release(Ptr); Ptr = null; } }
    }

    public string GpuName { get; }

    /// <returns>Toutes les Radeon pilotables via ADLX (vide si le pilote ou la carte ne le permet pas).</returns>
    public static IReadOnlyList<AmdFan> TryOpenAll(string stateDirectory)
    {
        var result = new List<AmdFan>();
        try
        {
            if (!NativeLibrary.TryLoad(Path.Combine(Environment.SystemDirectory, "amdadlx64.dll"), out var dll)) return result;
            var version = (delegate* unmanaged[Cdecl]<ulong*, int>)NativeLibrary.GetExport(dll, "ADLXQueryFullVersion");
            var init = (delegate* unmanaged[Cdecl]<ulong, void**, int>)NativeLibrary.GetExport(dll, "ADLXInitialize");
            ulong v; void* sysPtr;
            if (version(&v) != 0 || !Ok(init(v, &sysPtr)) || sysPtr is null) return result;
            using var system = new AdlxRef(sysPtr);

            void* tuningPtr, gpusPtr;
            if (!Ok(Get(system.Ptr, 8, &tuningPtr)) || tuningPtr is null) return result;
            using var tuning = new AdlxRef(tuningPtr);
            if (!Ok(Get(system.Ptr, 1, &gpusPtr)) || gpusPtr is null) return result;
            using var gpus = new AdlxRef(gpusPtr);

            var count = ((delegate* unmanaged[Stdcall]<void*, uint>)Method(gpus.Ptr, 3))(gpus.Ptr);
            for (uint i = 0; i < count; i++)
            {
                void* gpuPtr, anyPtr, fanPtr; byte supported = 0;
                if (!Ok(((delegate* unmanaged[Stdcall]<void*, uint, void**, int>)Method(gpus.Ptr, 11))(gpus.Ptr, i, &gpuPtr)) || gpuPtr is null) continue;
                using var gpu = new AdlxRef(gpuPtr);
                if (!Ok(((delegate* unmanaged[Stdcall]<void*, void*, byte*, int>)Method(tuning.Ptr, 10))(tuning.Ptr, gpu.Ptr, &supported)) || supported == 0) continue;
                if (!Ok(((delegate* unmanaged[Stdcall]<void*, void*, void**, int>)Method(tuning.Ptr, 16))(tuning.Ptr, gpu.Ptr, &anyPtr)) || anyPtr is null) continue;
                using var any = new AdlxRef(anyPtr);
                fixed (char* iid = "IADLXManualFanTuning")
                    if (!Ok(((delegate* unmanaged[Stdcall]<void*, char*, void**, int>)Method(any.Ptr, 2))(any.Ptr, iid, &fanPtr)) || fanPtr is null) continue;
                using var fan = new AdlxRef(fanPtr);
                byte* name;
                var label = Ok(((delegate* unmanaged[Stdcall]<void*, byte**, int>)Method(gpu.Ptr, 7))(gpu.Ptr, &name)) ? Marshal.PtrToStringAnsi((nint)name) : null;
                var backupName = result.Count == 0 ? "gpu-fan.json" : $"gpu-fan-{result.Count}.json";
                Acquire(tuning.Ptr);
                result.Add(new AmdFan(tuning.Ptr, gpu.Detach(), fan.Detach(), label ?? "", Path.Combine(stateDirectory, backupName)));
            }
        }
        catch (Exception e) when (e is EntryPointNotFoundException or BadImageFormatException) { Log.Write("ADLX indisponible", e); }
        return result;
    }

    AmdFan(void* tuning, void* gpu, void* fan, string name, string backupPath)
    {
        _tuning = tuning; _gpu = gpu; _fan = fan;
        (GpuName, _backup) = (name, backupPath);
        Range speed, temp; byte zero;
        _speed = Ok(((delegate* unmanaged[Stdcall]<void*, Range*, Range*, int>)Method(fan, 3))(fan, &speed, &temp)) && speed.Max > 0 ? speed : new(0, 100, 1);
        _hasZeroRpm = Ok(((delegate* unmanaged[Stdcall]<void*, byte*, int>)Method(fan, 8))(fan, &zero)) && zero != 0;
        if (File.Exists(_backup))
        {
            // Le programme s'est arrêté sans rendre la main : on remet d'abord l'état d'origine.
            try
            {
                var parsed = ParseOriginal(File.ReadAllText(_backup));
                if (parsed is null) Log.Write("Sauvegarde GPU invalide ou incomplète, GPU laissé au pilote");
                else { _original = parsed; Restore(); }
            }
            catch (Exception e) when (e is JsonException or IOException) { Log.Write("Sauvegarde GPU illisible", e); }
            catch (InvalidOperationException e) { Log.Write("Restauration du GPU impossible", e); }
        }
    }

    internal readonly record struct SetpointDecision(bool Apply, int Target, int Speed, bool ZeroRpm);

    internal static Original? ParseOriginal(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object) return null;
        if (!TryGetBool(root, "Factory", out var factory) && !TryGetBool(root, "factory", out factory)) return null;
        if (!TryGetBool(root, "ZeroRpm", out var zeroRpm) && !TryGetBool(root, "zeroRpm", out zeroRpm)) return null;
        if (!root.TryGetProperty("Points", out var pointsEl) && !root.TryGetProperty("points", out pointsEl)) return null;
        if (pointsEl.ValueKind != JsonValueKind.Array || pointsEl.GetArrayLength() == 0) return null;
        var points = new List<int[]>(pointsEl.GetArrayLength());
        foreach (var item in pointsEl.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Array || item.GetArrayLength() != 2) return null;
            if (!item[0].TryGetInt32(out var temp) || !item[1].TryGetInt32(out var speed)) return null;
            points.Add([temp, speed]);
        }
        return new Original(factory, zeroRpm, points);

        static bool TryGetBool(JsonElement obj, string name, out bool value)
        {
            value = false;
            if (!obj.TryGetProperty(name, out var prop)) return false;
            if (prop.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return false;
            value = prop.GetBoolean();
            return true;
        }
    }

    internal static SetpointDecision DecideSetpoint(
        double percent, bool hasZeroRpm, int minSpeed, int maxSpeed,
        int applied, DateTime appliedAt, DateTime now)
    {
        var target = percent <= 0 && hasZeroRpm ? 0 : Math.Clamp((int)Math.Round(percent), Math.Max(1, minSpeed), maxSpeed);
        var urgent = target >= maxSpeed && applied < maxSpeed;
        if (target == applied || (!urgent && applied >= 0 && (Math.Abs(target - applied) < 2 || now - appliedAt < TimeSpan.FromSeconds(2))))
            return new(false, target, Math.Max(target, minSpeed), target == 0);
        return new(true, target, Math.Max(target, minSpeed), target == 0);
    }

    public void Set(double percent)
    {
        var now = DateTime.UtcNow;
        var decision = DecideSetpoint(percent, _hasZeroRpm, _speed.Min, _speed.Max, _applied, _appliedAt, now);
        if (!decision.Apply) return;
        if (_original is null)
        {
            var o = Capture();
            File.WriteAllText(_backup, JsonSerializer.Serialize(o));
            _original = o;
        }
        if (_hasZeroRpm) SetZeroRpm(decision.ZeroRpm);
        Write([.. _original.Points.Select(p => new[] { p[0], decision.Speed })]);
        (_applied, _appliedAt) = (decision.Target, now);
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
    static void Acquire(void* instance) => ((delegate* unmanaged[Stdcall]<void*, int>)Method(instance, 0))(instance);
    static void Release(void* instance) => ((delegate* unmanaged[Stdcall]<void*, int>)Method(instance, 1))(instance);
    /// <summary>0 : réussi, 1 : déjà actif, 2 : déjà initialisé.</summary>
    static bool Ok(int result) => result is 0 or 1 or 2;
    static void Check(int result, string what) { if (!Ok(result)) throw new InvalidOperationException($"ADLX, {what} : code {result}"); }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { Restore(); } catch (Exception e) { Log.Write("Restauration du GPU", e); }
        if (_fan is not null) { Release(_fan); _fan = null; }
        if (_gpu is not null) { Release(_gpu); _gpu = null; }
        if (_tuning is not null) { Release(_tuning); _tuning = null; }
    }
}
