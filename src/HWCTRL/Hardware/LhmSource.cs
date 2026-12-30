using HwCtrl.Core;
using LibreHardwareMonitor.Hardware;

namespace HwCtrl.Hardware;

/// <summary>
/// Matériel réel, via LibreHardwareMonitor. Rien n'est codé en dur pour une machine donnée :
/// tout composant exposant une sonde ou une commande de ventilateur apparaît de lui-même.
/// </summary>
public sealed class LhmSource(string stateDirectory) : IHardwareSource
{
    static readonly HardwareType[] Gpus = [HardwareType.GpuAmd, HardwareType.GpuNvidia, HardwareType.GpuIntel];
    readonly Computer _computer = new()
    {
        IsCpuEnabled = true, IsGpuEnabled = true, IsMemoryEnabled = true, IsMotherboardEnabled = true,
        IsControllerEnabled = true, IsStorageEnabled = true, IsPsuEnabled = true,
    };
    readonly Dictionary<string, IControl> _controls = [];
    readonly Dictionary<string, AmdFan> _amdById = [];
    readonly Dictionary<string, int> _readFailures = [];
    IReadOnlyList<AmdFan> _amdFans = [];
    int _reads;

    public void Open()
    {
        _computer.Open();
        if (_computer.Hardware.Any(h => h.HardwareType == HardwareType.GpuAmd)) _amdFans = AmdFan.TryOpenAll(stateDirectory);
    }

    public Snapshot Read()
    {
        var all = _computer.Hardware.SelectMany(Flatten).ToList();
        foreach (var h in all)
        {
            // Interroger les disques est lent et les empêcherait de se mettre en veille.
            if (h.HardwareType == HardwareType.Storage && _reads % 15 != 0) continue;
            try
            {
                h.Update();
                _readFailures.Remove(h.Identifier.ToString());
            }
            catch (Exception e)
            {
                var key = h.Identifier.ToString();
                var count = _readFailures.GetValueOrDefault(key) + 1;
                _readFailures[key] = count;
                if (count == 1 || count % 300 == 0) Log.Write($"Lecture de {h.Name} impossible", e);
            }
        }
        _reads++;

        var fans = new List<FanReading>();
        var temps = new List<TempReading>();
        var usedAmd = new HashSet<AmdFan>();
        lock (_controls)
        {
            _controls.Clear();
            _amdById.Clear();
            foreach (var h in all)
            {
                var isGpu = Gpus.Contains(h.HardwareType);
                foreach (var s in h.Sensors)
                {
                    var id = s.Identifier.ToString();
                    if (s.SensorType == SensorType.Temperature && IsUsable(s))
                        temps.Add(new(id, s.Name, h.Name, Math.Round(s.Value!.Value, 1)));
                    if (s.Control is null) continue;
                    var rpm = h.Sensors.FirstOrDefault(f => f.SensorType == SensorType.Fan && f.Index == s.Index)
                        ?? h.Sensors.FirstOrDefault(f => f.SensorType == SensorType.Fan && f.Name == s.Name);
                    _controls[id] = s.Control;
                    if (h.HardwareType == HardwareType.GpuAmd && _amdFans.Count > 0)
                    {
                        var amd = _amdFans.FirstOrDefault(a => !usedAmd.Contains(a) && a.GpuName.Trim() == h.Name.Trim());
                        if (amd is not null) { _amdById[id] = amd; usedAmd.Add(amd); }
                    }
                    fans.Add(new(id, isGpu ? "Carte graphique" : s.Name.Replace("Fan #", "Ventilateur "), h.Name, rpm?.Value, s.Value, isGpu));
                }
            }
        }

        var cpu = all.FirstOrDefault(h => h.HardwareType == HardwareType.Cpu);
        // Carte dédiée plutôt que puce intégrée : celle qui a le plus de mémoire propre.
        var gpu = all.Where(h => Gpus.Contains(h.HardwareType)).MaxBy(h => Value(h, SensorType.Data, "Memory Total") ?? 0);
        var board = all.FirstOrDefault(h => h.HardwareType == HardwareType.Motherboard)?.Name ?? "";

        return new(board, Describe(cpu, ["CPU Package", "Tctl/Tdie", "Core Max", "Core Average", ""], ["CPU Total", ""], ["CPU Package", "Package"]),
            Describe(gpu, ["GPU Core", "Hot Spot", ""], ["GPU Core", "D3D 3D", ""], ["GPU Package", "GPU Power", ""]), ReadMemory(), fans, temps);
    }

    static IEnumerable<IHardware> Flatten(IHardware h) => h.SubHardware.SelectMany(Flatten).Prepend(h);

    /// <summary>Écarte les entrées non câblées (valeurs fantaisistes) et les seuils constructeur.</summary>
    static bool IsUsable(ISensor s) => s.Value is > 10 and < 120
        && !s.Name.Contains("Distance") && !s.Name.Contains("Warning") && !s.Name.Contains("Critical") && !s.Name.Contains("Limit");

    static Component? Describe(IHardware? h, string[] temp, string[] load, string[] power)
    {
        if (h is null) return null;
        var clocks = h.Sensors.Where(s => s is { SensorType: SensorType.Clock, Value: > 0 } && s.Name.Contains("Core")).Select(s => (double)s.Value!.Value).ToList();
        return new(h.Name.Trim(), First(h, SensorType.Temperature, temp), First(h, SensorType.Load, load), First(h, SensorType.Power, power), clocks.Count > 0 ? clocks.Max() : null);
    }

    static double? First(IHardware h, SensorType type, string[] names) =>
        names.Select(n => Value(h, type, n)).FirstOrDefault(v => v is not null);

    static double? Value(IHardware h, SensorType type, string name) =>
        h.Sensors.FirstOrDefault(s => s.SensorType == type && s.Value is { } v && float.IsFinite(v) && s.Name.Contains(name)
            && (type != SensorType.Temperature || IsUsable(s)))?.Value;

    static Memory? ReadMemory()
    {
        var info = new Microsoft.VisualBasic.Devices.ComputerInfo();
        double total = info.TotalPhysicalMemory, used = total - info.AvailablePhysicalMemory;
        return total <= 0 ? null : new(used / (1L << 30), total / (1L << 30), used / total * 100);
    }

    public void SetDuty(string fanId, double percent)
    {
        AmdFan? amd; IControl? ctrl;
        lock (_controls) { _amdById.TryGetValue(fanId, out amd); _controls.TryGetValue(fanId, out ctrl); }
        if (amd is not null) amd.Set(percent);
        else ctrl?.SetSoftware((float)Math.Round(percent));
    }

    public void Release(string fanId)
    {
        AmdFan? amd; IControl? ctrl;
        lock (_controls) { _amdById.TryGetValue(fanId, out amd); _controls.TryGetValue(fanId, out ctrl); }
        if (amd is not null) amd.Restore();
        else ctrl?.SetDefault();
    }

    public void Dispose()
    {
        foreach (var amd in _amdFans) amd.Dispose();
        _computer.Close();
    }
}
