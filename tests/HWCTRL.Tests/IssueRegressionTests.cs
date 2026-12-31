using System.Net;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Text.Json;
using HwCtrl.App;
using HwCtrl.Core;
using HwCtrl.Hardware;
using HwCtrl.Lighting;
using Microsoft.Win32;
using Xunit;

public sealed class IssueRegressionTests
{
    [Fact]
    public void Watchdog_ignores_out_of_range_ticks()
    {
        var now = new DateTime(2026, 12, 30, 12, 0, 0, DateTimeKind.Utc);
        var recent = now.AddMinutes(-2).Ticks.ToString();
        var old = now.AddMinutes(-20).Ticks.ToString();
        var result = Watchdog.FilterRecentRestarts(["-1", long.MaxValue.ToString(), "abc", old, recent], now);
        Assert.Equal([recent], result);
    }

    [Fact]
    public void Watchdog_does_not_restart_when_running_file_is_removed()
    {
        var dir = Directory.CreateTempSubdirectory("hwctrl-wd");
        try
        {
            var running = Path.Combine(dir.FullName, "running");
            File.WriteAllText(running, "1234");
            Assert.True(Watchdog.ShouldRestart(running, 1234));
            Assert.False(Watchdog.ShouldRestart(running, 5678));
            File.Delete(running);
            Assert.False(Watchdog.ShouldRestart(running, 1234));
        }
        finally { dir.Delete(recursive: true); }
    }

    [Fact]
    public void Task_xml_is_locked_only_when_unchanged()
    {
        var file = Path.GetTempFileName();
        try
        {
            File.WriteAllText(file, "<Task/>", Encoding.Unicode);
            Assert.Null(SystemIntegration.LockIfUnchanged(file, "<Autre/>"));
            using (var locked = SystemIntegration.LockIfUnchanged(file, "<Task/>"))
            {
                Assert.NotNull(locked);
                Assert.Throws<IOException>(() => File.WriteAllText(file, "<Autre/>"));
                Assert.Equal("<Task/>", File.ReadAllText(file));
            }
        }
        finally { File.Delete(file); }
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"factory":true}""")]
    [InlineData("""{"factory":true,"zeroRpm":false}""")]
    [InlineData("""{"factory":true,"zeroRpm":false,"points":[]}""")]
    [InlineData("""{"factory":false,"zeroRpm":true,"points":[[50]]}""")]
    [InlineData("""{"factory":"true","zeroRpm":false,"points":[[50,50]]}""")]
    public void AmdFan_rejects_incomplete_or_invalid_backup_json(string json)
    {
        Assert.Null(AmdFan.ParseOriginal(json));
    }

    [Fact]
    public void AmdFan_accepts_complete_valid_backup_json()
    {
        var parsed = AmdFan.ParseOriginal("""{"factory":false,"zeroRpm":true,"points":[[40,25],[70,65]]}""");
        Assert.NotNull(parsed);
        Assert.False(parsed!.Factory);
        Assert.True(parsed.ZeroRpm);
        Assert.Equal(2, parsed.Points.Count);
        Assert.Equal([40, 25], parsed.Points[0]);
        Assert.Equal([70, 65], parsed.Points[1]);
    }

    [Fact]
    public void AmdFan_setpoint_handles_clamping_zero_rpm_rate_limit_and_urgent_max()
    {
        var t0 = new DateTime(2026, 12, 30, 12, 0, 0, DateTimeKind.Utc);

        var zero = AmdFan.DecideSetpoint(0, hasZeroRpm: true, minSpeed: 20, maxSpeed: 100, applied: -1, appliedAt: DateTime.MinValue, now: t0);
        Assert.True(zero.Apply);
        Assert.Equal(0, zero.Target);
        Assert.True(zero.ZeroRpm);

        var clampedLow = AmdFan.DecideSetpoint(5, hasZeroRpm: false, minSpeed: 25, maxSpeed: 100, applied: -1, appliedAt: DateTime.MinValue, now: t0);
        Assert.True(clampedLow.Apply);
        Assert.Equal(25, clampedLow.Target);
        Assert.Equal(25, clampedLow.Speed);

        var deadband = AmdFan.DecideSetpoint(51, hasZeroRpm: false, minSpeed: 20, maxSpeed: 100, applied: 50, appliedAt: t0, now: t0.AddSeconds(10));
        Assert.False(deadband.Apply);

        var rateLimited = AmdFan.DecideSetpoint(60, hasZeroRpm: false, minSpeed: 20, maxSpeed: 100, applied: 50, appliedAt: t0, now: t0.AddSeconds(1));
        Assert.False(rateLimited.Apply);

        var urgentMax = AmdFan.DecideSetpoint(100, hasZeroRpm: false, minSpeed: 20, maxSpeed: 100, applied: 50, appliedAt: t0, now: t0.AddMilliseconds(200));
        Assert.True(urgentMax.Apply);
        Assert.Equal(100, urgentMax.Target);
        Assert.Equal(100, urgentMax.Speed);
    }

    [Fact]
    public void Log_write_does_not_throw_when_target_path_is_a_directory()
    {
        var dir = Directory.CreateTempSubdirectory("hwctrl-log");
        try
        {
            Log.Init(dir.FullName);
            Directory.CreateDirectory(Path.Combine(dir.FullName, "hwctrl.log"));
            var ex = Record.Exception(() => Log.Write("test", new UnauthorizedAccessException("secret-path")));
            Assert.Null(ex);
        }
        finally { dir.Delete(recursive: true); }
    }

    [Fact]
    public void FanEngine_invokes_driver_without_holding_config_sync()
    {
        var config = new AppConfig { Profile = "balanced" };
        var couldEnterConfigLock = false;
        var source = new CallbackSource
        {
            OnSetDuty = (_, _) => couldEnterConfigLock = Monitor.TryEnter(config.Sync),
        };
        try
        {
            var engine = new FanEngine(source, config);
            var snap = new Snapshot("", new("CPU", 60, 20, null, null), null, null,
                [new("fan1", "Fan 1", "MB", 900, 40, false)], []);
            engine.Tick(snap, 1, DateTime.UtcNow);
            Assert.True(couldEnterConfigLock);
        }
        finally
        {
            if (couldEnterConfigLock) Monitor.Exit(config.Sync);
        }
    }

    [Fact]
    public void HardwareLoop_retries_release_after_repeated_read_failures()
    {
        var dir = Directory.CreateTempSubdirectory("hwctrl-loop");
        try
        {
            var config = new AppConfig { Profile = "performance" };
            var readCount = 0;
            var releaseCount = 0;
            var released = new ManualResetEventSlim();
            var source = new CallbackSource
            {
                OnRead = () =>
                {
                    if (++readCount == 1)
                        return new Snapshot("", new("CPU", 60, 20, null, null), null, null,
                            [new("fan1", "Fan 1", "MB", 900, 40, false)], []);
                    throw new InvalidOperationException("read failed");
                },
                OnRelease = _ =>
                {
                    if (++releaseCount == 1) throw new InvalidOperationException("transient release error");
                    released.Set();
                },
            };

            using var loop = new HardwareLoop(source, config);
            loop.Start();
            Assert.True(released.Wait(TimeSpan.FromSeconds(12)));
            Assert.True(releaseCount >= 2);
        }
        finally { dir.Delete(recursive: true); }
    }

    [Fact]
    public void HardwareLoop_notifies_the_interface_of_persistent_read_failures()
    {
        var notified = new ManualResetEventSlim();
        var source = new CallbackSource { OnRead = () => throw new InvalidOperationException("read failed") };
        using var loop = new HardwareLoop(source, new AppConfig());
        loop.Updated += _ => { if (loop.Error == "read failed") notified.Set(); };
        loop.Start();
        Assert.True(notified.Wait(TimeSpan.FromSeconds(12)));
    }

    [Fact]
    public void HardwareLoop_hands_fans_back_on_suspend_and_drives_them_again_after_resume()
    {
        var reads = 0;
        var released = 0;
        using var driven = new ManualResetEventSlim();
        var source = new CallbackSource
        {
            OnRead = () =>
            {
                Interlocked.Increment(ref reads);
                return new Snapshot("", new("CPU", 60, 20, null, null), null, null,
                    [new("fan1", "Fan 1", "MB", 900, 40, false)], []);
            },
            OnSetDuty = (_, _) => driven.Set(),
            OnRelease = _ => Interlocked.Increment(ref released),
        };
        using var loop = new HardwareLoop(source, new AppConfig { Profile = "performance" });
        loop.Start();
        Assert.True(driven.Wait(TimeSpan.FromSeconds(5)));

        loop.Suspend();
        Assert.Equal(1, Volatile.Read(ref released));
        Assert.False(loop.Fans.HasHeld);
        var readsAtSuspend = Volatile.Read(ref reads);
        driven.Reset();
        // Plus d'un cycle : en veille, le matériel n'est ni lu ni commandé.
        Assert.False(driven.Wait(TimeSpan.FromSeconds(2.5)));
        Assert.Equal(readsAtSuspend, Volatile.Read(ref reads));

        loop.Resume();
        Assert.True(driven.Wait(TimeSpan.FromSeconds(5)));

        loop.Dispose();
        Assert.Equal(2, Volatile.Read(ref released));
    }

    [Fact]
    public async Task Telemetry_handles_consent_withdrawal_during_inflight_send()
    {
        var dir = Directory.CreateTempSubdirectory("hwctrl-tel-offline");
        try
        {
            var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var bodies = new List<JsonElement>();
            var call = 0;

            var handler = new StubHandler(async request =>
            {
                var body = await request.Content!.ReadAsStringAsync();
                using var doc = JsonDocument.Parse(body);
                lock (bodies) bodies.Add(doc.RootElement.Clone());
                if (Interlocked.Increment(ref call) == 1)
                {
                    firstStarted.TrySetResult();
                    await releaseFirst.Task;
                }
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"ok":true}""", Encoding.UTF8, "application/json"),
                };
            });

            using var telemetry = new Telemetry(dir.FullName, "https://example.invalid/ping", handler);
            var enableTask = telemetry.Set(true);
            await firstStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));

            var disableTask = telemetry.Set(false);
            releaseFirst.TrySetResult();
            await Task.WhenAll(enableTask, disableTask).WaitAsync(TimeSpan.FromSeconds(3));

            Assert.False(telemetry.Current.Enabled);
            Assert.Equal(2, bodies.Count);
            var firstId = bodies[0].GetProperty("instance").GetString();
            Assert.Equal("hwctrl", bodies[0].GetProperty("app").GetString());
            Assert.Equal(firstId, bodies[1].GetProperty("instance").GetString());
            Assert.True(bodies[1].GetProperty("retirer").GetBoolean());
        }
        finally { dir.Delete(recursive: true); }
    }

    [Fact]
    public async Task Telemetry_reports_write_error_and_allows_continuing_for_session()
    {
        var dir = Directory.CreateTempSubdirectory("hwctrl-tel-err");
        try
        {
            Directory.CreateDirectory(Path.Combine(dir.FullName, "participation.json"));
            using var telemetry = new Telemetry(dir.FullName, "https://example.invalid/ping");
            var changed = 0;
            telemetry.Changed += () => changed++;

            await telemetry.Set(true);

            Assert.True(telemetry.Current.Ask);
            Assert.NotNull(telemetry.Current.Error);
            Assert.Equal(1, changed);

            telemetry.DismissForSession();

            Assert.False(telemetry.Current.Ask);
            Assert.Equal(2, changed);
        }
        finally { dir.Delete(recursive: true); }
    }

    [Fact]
    public async Task Telemetry_save_replaces_file_atomically_via_temp_file()
    {
        var dir = Directory.CreateTempSubdirectory("hwctrl-tel-atomic");
        try
        {
            var renamedFromTmp = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var watcher = new FileSystemWatcher(dir.FullName)
            {
                NotifyFilter = NotifyFilters.FileName,
                EnableRaisingEvents = true,
            };
            watcher.Renamed += (_, e) =>
            {
                if (string.Equals(e.Name, "participation.json", StringComparison.OrdinalIgnoreCase) &&
                    e.OldName is not null &&
                    e.OldName.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
                {
                    renamedFromTmp.TrySetResult(true);
                }
            };

            var handler = new StubHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"ok":true}""", Encoding.UTF8, "application/json"),
            }));
            using var telemetry = new Telemetry(dir.FullName, "https://example.invalid/ping", handler);
            await telemetry.Set(true);

            var completed = await Task.WhenAny(renamedFromTmp.Task, Task.Delay(2000));
            Assert.Same(renamedFromTmp.Task, completed);
            Assert.True(await renamedFromTmp.Task);
            Assert.Empty(Directory.GetFiles(dir.FullName, "*.tmp"));
        }
        finally { dir.Delete(recursive: true); }
    }

    [Fact]
    public async Task Telemetry_two_instances_concurrent_set_and_sync_do_not_collide_on_temp_file()
    {
        var dir = Directory.CreateTempSubdirectory("hwctrl-tel-two");
        try
        {
            var file = Path.Combine(dir.FullName, "participation.json");
            File.WriteAllText(file, """{"enabled":true,"instance":"inst-1"}""");

            var pingStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releasePing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var forgetBodies = new System.Collections.Concurrent.ConcurrentBag<string>();

            var slowPingHandler = new StubHandler(async req =>
            {
                var body = req.Content is null ? "" : await req.Content.ReadAsStringAsync();
                if (body.Contains("retirer", StringComparison.Ordinal)) forgetBodies.Add(body);
                else
                {
                    pingStarted.TrySetResult();
                    await releasePing.Task;
                }
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"ok":true}""", Encoding.UTF8, "application/json"),
                };
            });

            var fastHandler = new StubHandler(async req =>
            {
                var body = req.Content is null ? "" : await req.Content.ReadAsStringAsync();
                if (body.Contains("retirer", StringComparison.Ordinal)) forgetBodies.Add(body);
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"ok":true}""", Encoding.UTF8, "application/json"),
                };
            });

            using var instanceA = new Telemetry(dir.FullName, "https://example.invalid/ping", fastHandler);
            using var instanceB = new Telemetry(dir.FullName, "https://example.invalid/ping", slowPingHandler);

            var syncB = instanceB.Sync();
            await pingStarted.Task;

            var setA = instanceA.Set(false);
            releasePing.SetResult();
            await Task.WhenAll(setA, syncB);

            Assert.Null(instanceA.Current.Error);
            Assert.False(instanceA.Current.Enabled);
            Assert.Contains(forgetBodies, b => b.Contains("inst-1", StringComparison.Ordinal));
            Assert.Empty(Directory.GetFiles(dir.FullName, "*.tmp"));

            using var reloaded = new Telemetry(dir.FullName, "https://example.invalid/ping", fastHandler);
            Assert.False(reloaded.Current.Enabled);
            Assert.False(reloaded.Current.Ask);
        }
        finally { dir.Delete(recursive: true); }
    }

    [Fact]
    public void Diagnostic_reports_already_running_error()
    {
        var dir = Directory.CreateTempSubdirectory("hwctrl-diag");
        try
        {
            Log.Init(dir.FullName);
            var report = Path.Combine(dir.FullName, "rapport.txt");
            var code = Diagnostic.ReportAlreadyRunning(report);
            Assert.Equal(1, code);
            var text = File.ReadAllText(report);
            Assert.Contains("ERREUR", text);
            Assert.Contains("Quittez HWCTRL", text);
            Assert.Contains("FIN", text);
        }
        finally { dir.Delete(recursive: true); }
    }

    [Fact]
    public void FanEngine_throttles_and_labels_repeated_release_failures()
    {
        var dir = Directory.CreateTempSubdirectory("hwctrl-rel-log");
        try
        {
            Log.Init(dir.FullName);
            var config = new AppConfig { Profile = "performance" };
            var releaseAttempts = 0;
            var source = new CallbackSource
            {
                OnRelease = _ =>
                {
                    releaseAttempts++;
                    throw new InvalidOperationException("release blocked");
                },
            };
            var engine = new FanEngine(source, config);
            var snap = new Snapshot("", new("CPU", 60, 20, null, null), null, null,
                [new("fan1", "Fan 1", "MB", 900, 40, false)], []);

            // Prend la main sur le ventilateur puis demande la restitution.
            engine.Tick(snap, 1, DateTime.UtcNow);
            config.Fans["fan1"].Mode = FanMode.Auto;
            for (var i = 0; i < 65; i++)
                engine.Tick(snap, 1, DateTime.UtcNow);

            Assert.Equal(65, releaseAttempts);
            var logText = File.ReadAllText(Path.Combine(dir.FullName, "hwctrl.log"));
            var releaseEntries = logText.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Where(l => l.Contains("Restitution refusée", StringComparison.Ordinal))
                .ToList();
            Assert.Equal(4, releaseEntries.Count); // tentatives 1, 2, 3 et 60
            Assert.DoesNotContain("Commande refusée", logText);
        }
        finally { dir.Delete(recursive: true); }
    }

    [Fact]
    public void MainForm_OnSessionEnding_saves_pending_config_immediately()
    {
        var dir = Directory.CreateTempSubdirectory("hwctrl-session");
        try
        {
            var store = new ConfigStore(dir.FullName);
            var config = new AppConfig();
            store.Save(config);

            Exception? error = null;
            var thread = new Thread(() =>
            {
                try
                {
                    using var hardware = new HardwareLoop(new DemoSource(), config);
                    using var backend = new DemoBackend();
                    using var rivals = new Rivals(config, demo: true);
                    using var light = new LightEngine(backend, config, () => hardware.Last);
                    using var telemetry = new Telemetry(dir.FullName, "http://127.0.0.1:9/");
                    using var wake = new AutoResetEvent(false);
                    var options = Options.Parse(["--demo", "--tray"]);
                    using var form = new MainForm(store, config, hardware, backend, light, rivals, telemetry, options, wake);

                    form.Bridge.Handle("""{"t":"profile","name":"silent"}""");
                    form.OnSessionEnding(null, new SessionEndingEventArgs(SessionEndReasons.SystemShutdown));
                }
                catch (Exception ex)
                {
                    error = ex;
                }
            });
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            thread.Join();
            if (error is not null) ExceptionDispatchInfo.Capture(error).Throw();

            var reloaded = new ConfigStore(dir.FullName).Load();
            Assert.Equal("silent", reloaded.Profile);
        }
        finally
        {
            for (var attempt = 0; ; attempt++)
                try { dir.Delete(recursive: true); break; }
                catch (IOException) when (attempt < 50) { Thread.Sleep(20); }
        }
    }

    [Fact]
    public void MainForm_OnSessionEnding_does_not_get_overwritten_by_inflight_save()
    {
        var dir = Directory.CreateTempSubdirectory("hwctrl-session-race");
        try
        {
            var store = new ConfigStore(dir.FullName);
            var config = new AppConfig();
            store.Save(config);

            using var serialized = new ManualResetEventSlim(false);
            using var releaseWrite = new ManualResetEventSlim(false);
            var pausedFirst = 0;
            store.BeforeSaveWrite = () =>
            {
                if (Interlocked.Exchange(ref pausedFirst, 1) == 0)
                {
                    serialized.Set();
                    releaseWrite.Wait();
                }
            };

            Exception? error = null;
            var thread = new Thread(() =>
            {
                try
                {
                    using var hardware = new HardwareLoop(new DemoSource(), config);
                    using var backend = new DemoBackend();
                    using var rivals = new Rivals(config, demo: true);
                    using var light = new LightEngine(backend, config, () => hardware.Last);
                    using var telemetry = new Telemetry(dir.FullName, "http://127.0.0.1:9/");
                    using var wake = new AutoResetEvent(false);
                    var options = Options.Parse(["--demo", "--tray"]);
                    using var form = new MainForm(store, config, hardware, backend, light, rivals, telemetry, options, wake);

                    var inflightSave = new Thread(() => store.Save(config));
                    inflightSave.Start();
                    Assert.True(serialized.Wait(TimeSpan.FromSeconds(5)));

                    form.Bridge.Handle("""{"t":"profile","name":"silent"}""");

                    using var endingStarted = new ManualResetEventSlim(false);
                    var endingThread = new Thread(() =>
                    {
                        endingStarted.Set();
                        form.OnSessionEnding(null, new SessionEndingEventArgs(SessionEndReasons.SystemShutdown));
                    });
                    endingThread.Start();
                    Assert.True(endingStarted.Wait(TimeSpan.FromSeconds(5)));
                    endingThread.Join(200);

                    releaseWrite.Set();
                    endingThread.Join();
                    inflightSave.Join();
                }
                catch (Exception ex)
                {
                    releaseWrite.Set();
                    error = ex;
                }
            });
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            thread.Join();
            if (error is not null) ExceptionDispatchInfo.Capture(error).Throw();

            var reloaded = new ConfigStore(dir.FullName).Load();
            Assert.Equal("silent", reloaded.Profile);
        }
        finally
        {
            for (var attempt = 0; ; attempt++)
                try { dir.Delete(recursive: true); break; }
                catch (IOException) when (attempt < 50) { Thread.Sleep(20); }
        }
    }

    [Fact]
    public void MainForm_close_stays_responsive_while_autostart_is_being_written()
    {
        var dir = Directory.CreateTempSubdirectory("hwctrl-autostart-close");
        try
        {
            var config = new AppConfig { CloseToTray = false };
            using var release = new ManualResetEventSlim(false);
            var responsive = false;
            var written = false;

            Exception? error = null;
            var thread = new Thread(() =>
            {
                try
                {
                    using var hardware = new HardwareLoop(new DemoSource(), config);
                    using var backend = new DemoBackend();
                    using var rivals = new Rivals(config, demo: true);
                    using var light = new LightEngine(backend, config, () => hardware.Last);
                    using var telemetry = new Telemetry(dir.FullName, "http://127.0.0.1:9/");
                    using var wake = new AutoResetEvent(false);
                    // Hors démonstration pour que la bascule soit prise en compte ; l'écriture est simulée.
                    using var form = new MainForm(new ConfigStore(dir.FullName), config, hardware, backend, light, rivals, telemetry,
                        Options.Parse(["--tray"]), wake, _ => { release.Wait(TimeSpan.FromSeconds(3)); written = true; return true; });

                    form.Bridge.Handle("""{"t":"autostart","on":true}""");
                    form.BeginInvoke(form.Close);
                    form.BeginInvoke(() => { responsive = !written; release.Set(); });
                    Application.Run(form);
                }
                catch (Exception ex)
                {
                    error = ex;
                }
            });
            thread.SetApartmentState(ApartmentState.STA);
            thread.IsBackground = true;
            thread.Start();
            Assert.True(thread.Join(TimeSpan.FromSeconds(15)));
            if (error is not null) ExceptionDispatchInfo.Capture(error).Throw();

            Assert.True(responsive);
            Assert.True(written); // la fermeture a bien attendu la fin de l'écriture
        }
        finally { dir.Delete(recursive: true); }
    }

    sealed class StubHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => send(request);
    }

    sealed class CallbackSource : IHardwareSource
    {
        public Func<Snapshot>? OnRead { get; init; }
        public Action<string, double>? OnSetDuty { get; init; }
        public Action<string>? OnRelease { get; init; }
        public void Open() { }
        public Snapshot Read() => OnRead?.Invoke() ?? Snapshot.Empty;
        public void SetDuty(string fanId, double percent) => OnSetDuty?.Invoke(fanId, percent);
        public void Release(string fanId) => OnRelease?.Invoke(fanId);
        public void Dispose() { }
    }

    sealed class BlockingTakeOverBackend : ILightBackend
    {
        public readonly ManualResetEventSlim TakeOverStarted = new(false);
        public readonly ManualResetEventSlim ReleaseTakeOver = new(false);
        public int TakeOverCalls;

        public BackendState State => BackendState.Ready;
        public IReadOnlyList<LightDevice> Devices { get; } =
        [
            new(0, "Dram|RAM", "RAM", "Dram", true, [new(0, "1", 2, 2, 2)]),
        ];
        public event Action? Changed { add { } remove { } }
        public void Start() { }
        public void Rescan() { }
        public void Push(LightDevice device, ReadOnlySpan<Rgb> leds) { }
        public void Resize(LightDevice device, LightZone zone, int leds) { }
        public void Hold(LightDevice device) { }
        public void TakeOver()
        {
            Interlocked.Increment(ref TakeOverCalls);
            TakeOverStarted.Set();
            ReleaseTakeOver.Wait();
        }
        public void Dispose()
        {
            ReleaseTakeOver.Set();
            TakeOverStarted.Dispose();
            ReleaseTakeOver.Dispose();
        }
    }

    [Fact]
    public void Bridge_first_light_touch_does_not_block_ui_when_takeover_waits()
    {
        var dir = Directory.CreateTempSubdirectory("hwctrl-touch");
        try
        {
            var config = new AppConfig();
            using var hardware = new HardwareLoop(new DemoSource(), config);
            using var backend = new BlockingTakeOverBackend();
            using var light = new LightEngine(backend, config, () => hardware.Last);
            using var rivals = new Rivals(config, demo: true);
            using var telemetry = new Telemetry(dir.FullName, "http://127.0.0.1:9/");
            using var bridge = new Bridge(new ConfigStore(dir.FullName), config, hardware, backend, light, rivals, telemetry, demo: true);

            try
            {
                using var done = new ManualResetEventSlim(false);
                var uiThread = new Thread(() => { bridge.ToggleLight(); done.Set(); }) { IsBackground = true };
                uiThread.Start();
                Assert.True(done.Wait(TimeSpan.FromSeconds(1)), "ToggleLight() ne doit pas bloquer en attendant TakeOver().");
                Assert.True(config.Light.Touched);
                Assert.True(config.Light.On);
                Assert.True(backend.TakeOverStarted.Wait(TimeSpan.FromSeconds(2)));
                Assert.Equal(1, Volatile.Read(ref backend.TakeOverCalls));
            }
            finally
            {
                backend.ReleaseTakeOver.Set();
            }
        }
        finally
        {
            for (var attempt = 0; ; attempt++)
                try { dir.Delete(recursive: true); break; }
                catch (IOException) when (attempt < 50) { Thread.Sleep(20); }
        }
    }

    [Fact]
    public void OpenRgbBackend_partial_takeover_failure_does_not_retry_on_every_frame()
    {
        var dir = Directory.CreateTempSubdirectory("hwctrl-takeover-partial");
        try
        {
            var config = new AppConfig();
            using var backend = new OpenRgbBackend(Path.Combine(dir.FullName, "missing.exe"), dir.FullName, config);
            var devA = new LightDevice(0, "Motherboard|A", "A", "Motherboard", true, [new(0, "1", 2, 2, 2)]);
            var devB = new LightDevice(1, "Dram|B", "B", "Dram", true, [new(0, "1", 2, 2, 2)]);

            var customModeCallsA = 0;
            var customModeCallsB = 0;
            var updateLedsA = 0;
            using var frameSent = new SemaphoreSlim(0);

            backend.SeedDevicesForTest(
                [devA, devB],
                index =>
                {
                    if (index == 0) Interlocked.Increment(ref customModeCallsA);
                    else if (index == 1)
                    {
                        Interlocked.Increment(ref customModeCallsB);
                        throw new IOException("Échec simulé SetCustomMode sur B");
                    }
                },
                (index, _) =>
                {
                    if (index == 0)
                    {
                        Interlocked.Increment(ref updateLedsA);
                        frameSent.Release();
                    }
                });

            lock (config.Sync) config.Light.Touched = true;
            backend.TakeOver();

            Rgb[] colors = [new(255, 0, 0), new(0, 255, 0)];
            for (var i = 0; i < 3; i++)
            {
                backend.Push(devA, colors);
                Assert.True(frameSent.Wait(TimeSpan.FromSeconds(2)), $"La trame {i + 1} de A doit être envoyée.");
            }

            Assert.Equal(3, Volatile.Read(ref updateLedsA));
            Assert.Equal(1, Volatile.Read(ref customModeCallsA));
            Assert.Equal(1, Volatile.Read(ref customModeCallsB));
        }
        finally
        {
            for (var attempt = 0; ; attempt++)
                try { dir.Delete(recursive: true); break; }
                catch (IOException) when (attempt < 50) { Thread.Sleep(20); }
        }
    }
}
