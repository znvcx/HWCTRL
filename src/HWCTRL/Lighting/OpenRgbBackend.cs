using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using HwCtrl.Core;
using OpenRGB.NET;
using Color = OpenRGB.NET.Color;

namespace HwCtrl.Lighting;

/// <summary>
/// Pilote les LED via OpenRGB, lancé sans fenêtre et accessible uniquement depuis cette machine.
/// Un fil de surveillance le relance s'il s'arrête.
/// </summary>
public sealed class OpenRgbBackend(string enginePath, string configDirectory, AppConfig config) : ILightBackend
{
    /// <summary>Longueur supposée d'une prise adressable : la carte mère ne peut pas savoir ce qui y est branché.</summary>
    const int DefaultHeaderLeds = 60;

    readonly CancellationTokenSource _stop = new();
    readonly object _gate = new();
    readonly object _procGate = new();
    readonly object _sendGate = new();
    readonly Dictionary<string, PendingFrame> _pending = [];
    readonly AutoResetEvent _sendSignal = new(false);
    readonly ChildProcesses _job = new();
    readonly HashSet<string> _resized = [];
    readonly ConditionalWeakTable<LightDevice, DeviceEpoch> _epochs = new();
    readonly Dictionary<string, LightDevice> _byKey = [];
    Thread? _thread, _senderThread;
    Process? _process;
    OpenRgbClient? _client;
    Action<int>? _setCustomMode;
    Action<int, Color[]>? _updateLeds;
    int _connectionId, _inventoryId;
    DeviceEpoch? _takenOverEpoch;
    long _confirmedSends;
    volatile bool _restart, _reload;
    int _disposed;

    sealed record DeviceEpoch(int Connection, int Inventory);

    sealed class PendingFrame(LightDevice device, DeviceEpoch? epoch)
    {
        public LightDevice Device { get; set; } = device;
        public DeviceEpoch? Epoch { get; set; } = epoch;
        public Color[]? Colors { get; set; }
        public bool Hold { get; set; }
    }

    internal long ConfirmedSends => Interlocked.Read(ref _confirmedSends);

    public BackendState State { get; private set; } = BackendState.Starting;
    public IReadOnlyList<LightDevice> Devices { get; private set; } = [];
    public event Action? Changed;

    public void Start()
    {
        lock (_procGate)
        {
            if (Volatile.Read(ref _disposed) != 0 || _thread is not null) return;
            _thread = new Thread(Supervise) { IsBackground = true, Name = "Lumière" };
            _senderThread = new Thread(SendLoop) { IsBackground = true, Name = "Lumière (envoi)" };
            _thread.Start();
            _senderThread.Start();
        }
    }
    public void Rescan() => _restart = true;

    void Supervise()
    {
        if (!File.Exists(enginePath)) { Log.Write(@"Moteur RGB introuvable : engine\OpenRGB\OpenRGB.exe"); Set(BackendState.Missing, []); return; }
        var failures = 0;
        while (!_stop.IsCancellationRequested)
        {
            var since = new Stopwatch();
            try
            {
                Set(BackendState.Starting, []);
                Launch();
                since.Start();
                Watch();
                // Watch ne revient normalement que pour une relance demandée ou un arrêt.
                failures = 0;
            }
            catch (Exception e) { failures = NextFailures(failures, since.Elapsed); Log.Write("Moteur RGB", e); }
            _restart = false;
            Close();
            if (_stop.IsCancellationRequested) return;
            if (failures >= 5)
            {
                Set(BackendState.Failed, []);
                while (!_restart && !_stop.IsCancellationRequested) Thread.Sleep(300);
                failures = 0;
            }
            else if (failures > 0) _stop.Token.WaitHandle.WaitOne(2000);
        }
    }

    /// <summary>Seuls les échecs rapprochés s'additionnent : après cinq minutes de marche, le décompte repart.</summary>
    internal static int NextFailures(int failures, TimeSpan uptime) => uptime > TimeSpan.FromMinutes(5) ? 1 : failures + 1;

    void Launch()
    {
        Directory.CreateDirectory(configDirectory);
        var port = FreePort();
        var info = new ProcessStartInfo(enginePath)
        {
            WorkingDirectory = Path.GetDirectoryName(enginePath)!, UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden,
            ArgumentList = { "--config", configDirectory, "--noautoconnect", "--server", "--server-host", "127.0.0.1", "--server-port", port.ToString() },
        };
        Process proc;
        lock (_procGate)
        {
            _stop.Token.ThrowIfCancellationRequested();
            proc = Process.Start(info)!;
            if (!_job.Add(proc))
            {
                try { if (!proc.HasExited) { proc.Kill(); proc.WaitForExit(2000); } } catch (Exception) { }
                proc.Dispose();
                throw new InvalidOperationException("Attachement du moteur RGB au Job Windows impossible");
            }
            _process = proc;
        }

        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (true)
        {
            _stop.Token.ThrowIfCancellationRequested();
            if (proc.HasExited) throw new InvalidOperationException($"Le moteur RGB s'est arrêté (code {proc.ExitCode})");
            OpenRgbClient? c = null;
            try
            {
                c = new OpenRgbClient("127.0.0.1", port, "HWCTRL", false, 3000);
                c.Connect();
                c.DeviceListUpdated += (_, _) => _reload = true;
                lock (_gate) { _client = c; _connectionId++; _byKey.Clear(); }
                return;
            }
            catch (Exception) when (DateTime.UtcNow < deadline) { c?.Dispose(); Thread.Sleep(300); }
        }
    }

    void Watch()
    {
        _reload = true;
        lock (_resized) _resized.Clear();
        var count = 0; var stableSince = DateTime.UtcNow; var lastPoll = DateTime.MinValue;
        while (!_stop.IsCancellationRequested && !_restart)
        {
            if (_process is null || _process.HasExited) throw new InvalidOperationException("Le moteur RGB s'est arrêté");
            if (DateTime.UtcNow - lastPoll > TimeSpan.FromSeconds(State == BackendState.Ready ? 5 : 1))
            {
                lastPoll = DateTime.UtcNow;
                int n; lock (_gate) n = _client!.GetControllerCount();
                if (n != count) { count = n; stableSince = DateTime.UtcNow; _reload = true; }
            }
            if (_reload) { Thread.Sleep(250); _reload = false; Load(); }
            // La détection matérielle s'étale sur quelques secondes ; on attend que la liste se stabilise.
            else if (State == BackendState.Starting && DateTime.UtcNow - stableSince > TimeSpan.FromSeconds(count > 0 ? 5 : 12)) Set(BackendState.Ready, Devices);
            Thread.Sleep(150);
        }
    }

    void Load()
    {
        var list = new List<LightDevice>();
        lock (_gate)
        {
            _inventoryId++;
            _byKey.Clear();
            var epoch = new DeviceEpoch(_connectionId, _inventoryId);
            var drive = ShouldDrive();
            var seen = new Dictionary<string, int>();
            foreach (var d in _client!.GetAllControllerData())
            {
                var key = $"{d.Type}|{d.Name}";
                seen[key] = seen.GetValueOrDefault(key) + 1;
                if (seen[key] > 1) key += "#" + seen[key];
                // Uniquement les modes temps réel : les autres peuvent user la mémoire du composant à chaque écriture.
                var live = d.Modes.Any(m => m.Name is "Direct" or "Custom");
                var device = new LightDevice(d.Index, key, d.Name, d.Type.ToString(), live,
                    [.. d.Zones.Select(z => new LightZone(z.Index, z.Name.Replace("Addressable RGB Header", "Prise ARGB"), (int)z.LedCount, (int)z.LedsMin, (int)z.LedsMax))]);
                _epochs.AddOrUpdate(device, epoch);
                _byKey[key] = device;
                list.Add(device);
                if (live && drive) _client.SetCustomMode(d.Index);
                if (live) foreach (var z in device.Zones.Where(z => z.Resizable)) ApplySize(device, z);
            }
            _takenOverEpoch = drive ? epoch : null;
        }
        Set(State, list);
    }

    bool ShouldDrive() { lock (config.Sync) return config.Light.Touched; }

    void ApplySize(LightDevice d, LightZone z)
    {
        var key = $"{d.Key}|{z.Index}";
        int? saved; lock (config.Sync) saved = config.Light.ZoneSizes.TryGetValue(key, out var v) ? v : null;
        var wanted = Math.Clamp(saved ?? (z.Leds == 0 ? DefaultHeaderLeds : z.Leds), z.Min, z.Max);
        lock (_resized) if (wanted == z.Leds || !_resized.Add(key)) return;
        _client!.ResizeZone(d.Index, z.Index, wanted);
        _reload = true;
    }

    public void Resize(LightDevice d, LightZone z, int leds)
    {
        lock (_gate)
            try
            {
                if (_client is null || !_byKey.TryGetValue(d.Key, out var current) || !current.Live) return;
                var zone = current.Zones.FirstOrDefault(x => x.Index == z.Index && x.Resizable);
                if (zone is null) return;
                _client.ResizeZone(current.Index, zone.Index, Math.Clamp(leds, zone.Min, zone.Max));
                _reload = true;
            }
            catch (Exception e) { Log.Write("Redimensionnement de zone", e); }
    }

    public void Push(LightDevice d, ReadOnlySpan<Rgb> leds)
    {
        if (!d.Live || leds.Length == 0 || Volatile.Read(ref _disposed) != 0) return;
        var colors = new Color[leds.Length];
        for (var i = 0; i < leds.Length; i++) colors[i] = new Color(leds[i].R, leds[i].G, leds[i].B);
        Enqueue(d, item => item.Colors = colors);
    }

    public void TakeOver()
    {
        lock (_gate) EnsureTakeOverLocked();
    }

    void EnsureTakeOverLocked()
    {
        if (_client is null && _setCustomMode is null) return;
        var epoch = new DeviceEpoch(_connectionId, _inventoryId);
        if (_takenOverEpoch == epoch) return;
        _takenOverEpoch = epoch;
        try
        {
            foreach (var d in _byKey.Values) if (d.Live) SetCustomMode(d.Index);
        }
        catch (Exception e) { Log.Write("Passage en mode direct", e); }
    }

    void SetCustomMode(int index) { if (_setCustomMode is not null) _setCustomMode(index); else _client!.SetCustomMode(index); }
    void UpdateLeds(int index, Color[] colors) { if (_updateLeds is not null) _updateLeds(index, colors); else _client!.UpdateLeds(index, colors); }

    internal void SeedDevicesForTest(IEnumerable<LightDevice> devices, Action<int> setCustomMode, Action<int, Color[]> updateLeds)
    {
        lock (_gate)
        {
            _setCustomMode = setCustomMode;
            _updateLeds = updateLeds;
            _connectionId++;
            _inventoryId++;
            _byKey.Clear();
            var epoch = new DeviceEpoch(_connectionId, _inventoryId);
            var list = new List<LightDevice>();
            foreach (var d in devices)
            {
                _epochs.AddOrUpdate(d, epoch);
                _byKey[d.Key] = d;
                list.Add(d);
            }
            _takenOverEpoch = null;
            Set(BackendState.Ready, list);
        }
        lock (_procGate)
        {
            if (_senderThread is null)
            {
                _senderThread = new Thread(SendLoop) { IsBackground = true, Name = "Lumière (envoi)" };
                _senderThread.Start();
            }
        }
    }

    public void Hold(LightDevice d)
    {
        if (!d.Live || Volatile.Read(ref _disposed) != 0) return;
        Enqueue(d, item => item.Hold = true);
    }

    /// <summary>Complète l'envoi en attente d'un appareil : couleurs et rappel du mode direct s'y cumulent.</summary>
    void Enqueue(LightDevice d, Action<PendingFrame> fill)
    {
        _epochs.TryGetValue(d, out var epoch);
        lock (_sendGate)
        {
            if (!_pending.TryGetValue(d.Key, out var item)) _pending[d.Key] = item = new(d, epoch);
            item.Device = d;
            item.Epoch = epoch;
            fill(item);
        }
        _sendSignal.Set();
    }

    void SendLoop()
    {
        var batch = new List<PendingFrame>();
        while (!_stop.IsCancellationRequested)
        {
            _sendSignal.WaitOne(200);
            if (_stop.IsCancellationRequested) return;
            batch.Clear();
            lock (_sendGate)
            {
                if (_pending.Count == 0) continue;
                batch.AddRange(_pending.Values);
                _pending.Clear();
            }
            foreach (var item in batch)
            {
                if (_stop.IsCancellationRequested) return;
                try
                {
                    lock (_gate)
                    {
                        if (_client is null && _updateLeds is null) continue;
                        if (item.Epoch is not { } ep || ep.Connection != _connectionId || ep.Inventory != _inventoryId) continue;
                        if (ShouldDrive()) EnsureTakeOverLocked();
                        if (item.Hold) SetCustomMode(item.Device.Index);
                        if (item.Colors is { } colors)
                        {
                            UpdateLeds(item.Device.Index, colors);
                            Interlocked.Increment(ref _confirmedSends);
                        }
                    }
                }
                catch (Exception e) { Log.Write("Envoi des couleurs", e); }
            }
        }
    }

    void Set(BackendState state, IReadOnlyList<LightDevice> devices) { State = state; Devices = devices; Changed?.Invoke(); }

    void Close()
    {
        lock (_sendGate) _pending.Clear();
        Process? p;
        lock (_procGate) { p = _process; _process = null; }
        if (p is not null)
        {
            try { if (!p.HasExited) { p.Kill(); p.WaitForExit(2000); } } catch (Exception) { }
            p.Dispose();
        }
        lock (_gate) { try { _client?.Dispose(); } catch (Exception) { } _client = null; _byKey.Clear(); _connectionId++; }
    }

    static int FreePort()
    {
        using var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        return ((IPEndPoint)l.LocalEndpoint).Port;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _stop.Cancel();
        _sendSignal.Set();
        Close();
        var joinedMain = _thread is null || _thread.Join(2000);
        var joinedSender = _senderThread is null || _senderThread.Join(2000);
        _job.Dispose();
        if (joinedMain && joinedSender) { _stop.Dispose(); _sendSignal.Dispose(); }
    }
}
