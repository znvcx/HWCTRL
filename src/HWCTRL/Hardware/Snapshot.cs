namespace HwCtrl.Hardware;

public sealed record Component(string Name, double? Temp, double? Load, double? Power, double? Clock);
public sealed record Memory(double UsedGb, double TotalGb, double Load);
public sealed record FanReading(string Id, string Name, string Device, double? Rpm, double? Duty, bool IsGpu);
public sealed record TempReading(string Id, string Name, string Device, double Value);

public sealed record Snapshot(
    string Board, Component? Cpu, Component? Gpu, Memory? Ram,
    IReadOnlyList<FanReading> Fans, IReadOnlyList<TempReading> Temps)
{
    public static readonly Snapshot Empty = new("", null, null, null, [], []);

    /// <summary>
    /// Traduit une source en valeur. Les clés logiques survivent à un changement de composant :
    /// "gpu.temp" désigne toujours la carte graphique présente, quelle qu'elle soit.
    /// </summary>
    public double? Resolve(string source) => source switch
    {
        "cpu.temp" => Cpu?.Temp,
        "gpu.temp" => Gpu?.Temp,
        "cpu.load" => Cpu?.Load,
        "gpu.load" => Gpu?.Load,
        "max.temp" => Max(Cpu?.Temp, Gpu?.Temp),
        "max.load" => Max(Cpu?.Load, Gpu?.Load),
        _ => Temps.FirstOrDefault(t => t.Id == source)?.Value,
    };

    static double? Max(double? a, double? b) => a is null ? b : b is null ? a : Math.Max(a.Value, b.Value);
}

/// <summary>Accès au matériel. Une implémentation réelle, une simulée pour la démonstration et les tests.</summary>
public interface IHardwareSource : IDisposable
{
    void Open();
    Snapshot Read();
    void SetDuty(string fanId, double percent);
    /// <summary>Rend le ventilateur au BIOS ou au pilote graphique.</summary>
    void Release(string fanId);
}
