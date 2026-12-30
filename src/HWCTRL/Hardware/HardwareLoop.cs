using System.Diagnostics;
using HwCtrl.Core;

namespace HwCtrl.Hardware;

/// <summary>Un seul fil d'exécution dialogue avec le matériel, une fois par seconde.</summary>
public sealed class HardwareLoop : IDisposable
{
    readonly IHardwareSource _source;
    readonly CancellationTokenSource _stop = new();
    readonly Thread _thread;
    readonly object _io = new();
    bool _closed;
    volatile bool _suspended;

    public FanEngine Fans { get; }
    public Snapshot Last { get; private set; } = Snapshot.Empty;
    public string? Error { get; private set; }
    public event Action<Snapshot>? Updated;

    public HardwareLoop(IHardwareSource source, AppConfig config)
    {
        _source = source;
        Fans = new FanEngine(source, config);
        _thread = new Thread(Run) { IsBackground = true, Name = "Matériel" };
    }

    public void Start() => _thread.Start();

    void Run()
    {
        try { lock (_io) _source.Open(); }
        catch (Exception e) { Error = e.Message; Log.Write("Ouverture du matériel impossible", e); Updated?.Invoke(Last); return; }

        var clock = Stopwatch.StartNew();
        var previous = clock.Elapsed.TotalSeconds;
        var failures = 0;
        var lastRestore = double.NegativeInfinity;
        while (!_stop.IsCancellationRequested)
        {
            var started = clock.Elapsed.TotalSeconds;
            if (!_suspended)
                try
                {
                    var skipped = false;
                    lock (_io)
                    {
                        if (_closed) return;
                        if (_suspended) skipped = true;
                        else
                        {
                            Last = _source.Read();
                            Fans.Tick(Last, Math.Clamp(started - previous, 0.1, 5), DateTime.UtcNow);
                        }
                    }
                    if (!skipped)
                    {
                        failures = 0; Error = null; lastRestore = double.NegativeInfinity;
                        Updated?.Invoke(Last);
                    }
                }
                catch (Exception e)
                {
                    // Après trois échecs de suite, on ne pilote plus à l'aveugle : retour au BIOS,
                    // sérialisé avec la fermeture et retenté à cadence bornée si des ventilateurs restent tenus.
                    failures++;
                    if (failures >= 3)
                    {
                        Error = e.Message;
                        var now = clock.Elapsed.TotalSeconds;
                        if (now - lastRestore >= 5 || failures == 3)
                        {
                            lastRestore = now;
                            lock (_io) if (!_closed && Fans.HasHeld) Fans.ReleaseAll();
                        }
                        // L'interface doit être prévenue : sans cela elle garde les dernières mesures sans rien signaler.
                        Updated?.Invoke(Last);
                    }
                    if (failures <= 3 || failures % 60 == 0) Log.Write("Erreur de lecture du matériel", e);
                }
            previous = started;
            _stop.Token.WaitHandle.WaitOne(TimeSpan.FromSeconds(Math.Max(0.1, 1 - (clock.Elapsed.TotalSeconds - started))));
        }
    }

    public void Suspend() { _suspended = true; lock (_io) if (!_closed) Fans.ReleaseAll(); }
    public void Resume() => _suspended = false;

    public void Dispose()
    {
        _stop.Cancel();
        // Délai borné : un pilote bloqué ne doit pas empêcher la fermeture.
        if (!Monitor.TryEnter(_io, 4000)) { Log.Write("Matériel occupé, ventilateurs non rendus au BIOS"); return; }
        try { if (!_closed) { _closed = true; Fans.ReleaseAll(); _source.Dispose(); } }
        catch (Exception e) { Log.Write("Fermeture du matériel", e); }
        finally { Monitor.Exit(_io); }
    }
}
