namespace HwCtrl.Lighting;

public sealed record LightZone(int Index, string Name, int Leds, int Min, int Max)
{
    public bool Resizable => Max > Min;
}

/// <param name="Key">Identité stable (type + nom), indépendante du port ou de l'ordre de détection.</param>
/// <param name="Live">Accepte des couleurs en continu sans écrire dans sa mémoire permanente.</param>
public sealed record LightDevice(int Index, string Key, string Name, string Type, bool Live, IReadOnlyList<LightZone> Zones)
{
    public int Leds => Zones.Sum(z => z.Leds);
}

public enum BackendState { Starting, Ready, Missing, Failed }

public interface ILightBackend : IDisposable
{
    BackendState State { get; }
    IReadOnlyList<LightDevice> Devices { get; }
    event Action? Changed;
    void Start();
    void Rescan();
    void Push(LightDevice device, ReadOnlySpan<Rgb> leds);
    void Resize(LightDevice device, LightZone zone, int leds);
    /// <summary>Passe les appareils en pilotage direct, au premier usage de la lumière.</summary>
    void TakeOver();
    /// <summary>Réaffirme le pilotage direct d'un appareil, au cas où un autre programme ou sa mise en veille l'aurait annulé.</summary>
    void Hold(LightDevice device);
}

public sealed class DemoBackend : ILightBackend
{
    public BackendState State => BackendState.Ready;
    public IReadOnlyList<LightDevice> Devices { get; private set; } =
    [
        new(0, "Motherboard|Carte mère", "Carte mère", "Motherboard", true, [new(0, "Carte mère", 4, 4, 4), new(1, "Prise ARGB 1", 60, 0, 500), new(2, "Prise ARGB 2", 24, 0, 500)]),
        new(1, "Dram|Mémoire", "Mémoire RGB", "Dram", true, [new(0, "Barrette 1", 12, 12, 12), new(1, "Barrette 2", 12, 12, 12)]),
        new(2, "Mouse|Souris", "Souris", "Mouse", true, [new(0, "Souris", 8, 8, 8)]),
    ];
    public event Action? Changed;
    public void Start() => Changed?.Invoke();
    public void Rescan() => Changed?.Invoke();
    public void Push(LightDevice device, ReadOnlySpan<Rgb> leds) { }
    public void TakeOver() { }
    public void Hold(LightDevice device) { }
    public void Resize(LightDevice d, LightZone z, int n)
    {
        Devices = [.. Devices.Select(x => x.Key != d.Key ? x : x with { Zones = [.. x.Zones.Select(y => y.Index == z.Index ? y with { Leds = n } : y)] })];
        Changed?.Invoke();
    }
    public void Dispose() { }
}
