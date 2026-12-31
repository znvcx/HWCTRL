using System.Runtime.InteropServices;
using HwCtrl.Core;
using HwCtrl.Hardware;
using HwCtrl.Lighting;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;
using Microsoft.Win32;

namespace HwCtrl.App;

sealed partial class MainForm : Form
{
    const string Host = "hwctrl.local";
    static readonly Color Background = Color.FromArgb(0x14, 0x1A, 0x2A);

    readonly WebView2 _web = new() { Dock = DockStyle.Fill, DefaultBackgroundColor = Background };
    readonly NotifyIcon _tray = new() { Text = "HWCTRL", Visible = true };
    readonly System.Windows.Forms.Timer _leds = new() { Interval = 50 };
    readonly AppConfig _config; readonly HardwareLoop _hardware; readonly ILightBackend _backend; readonly Options _options;
    readonly Bridge _bridge;
    readonly RegisteredWaitHandle _wake;
    readonly Dictionary<string, ToolStripMenuItem> _profiles = [];
    Task? _initWebTask;
    string? _sentLeds;
    bool _quit, _ready, _startHidden;

    internal Bridge Bridge => _bridge;

    public MainForm(ConfigStore store, AppConfig config, HardwareLoop hardware, ILightBackend backend, LightEngine light, Rivals rivals, Telemetry telemetry, Options options, WaitHandle wake,
        Func<bool, bool>? setAutostart = null)
    {
        (_config, _hardware, _backend, _options) = (config, hardware, backend, options);
        _bridge = new Bridge(store, config, hardware, backend, light, rivals, telemetry, options.Demo, setAutostart: setAutostart);
        _startHidden = options.Tray;

        Text = "HWCTRL";
        Icon = new Icon(Path.Combine(AppContext.BaseDirectory, "app.ico"));
        BackColor = Background;
        AutoScaleMode = AutoScaleMode.Dpi;
        ClientSize = new Size(1240, 800);
        MinimumSize = new Size(760, 560);
        StartPosition = FormStartPosition.CenterScreen;
        Controls.Add(_web);
        BuildTray();

        hardware.Updated += OnTick;
        hardware.Fans.FansDiscovered += OnFansDiscovered;
        backend.Changed += OnDevices;
        _bridge.ConfigChanged += SendConfig;
        _bridge.Ready += OnReady;
        rivals.Changed += () => { _bridge.Persist(); Post(() => Send(_bridge.RivalsMessage())); };
        rivals.Cleared += backend.Rescan;
        telemetry.Changed += () => Post(() => Send(_bridge.TelemetryMessage()));
        // Couleurs inchangées (lumière éteinte, effet fixe) : inutile de les renvoyer à la page.
        _leds.Tick += (_, _) => { if (Shown_() && _bridge.Page is "overview" or "fans" or "light" && _bridge.LedMessage() is var m && m != _sentLeds) Send(_sentLeds = m); };
        SystemEvents.PowerModeChanged += OnPower;
        SystemEvents.SessionEnding += OnSessionEnding;
        _wake = ThreadPool.RegisterWaitForSingleObject(wake, (_, _) => Post(Restore), null, -1, false);
        _ = Handle;
        if (!_startHidden) Post(() => _ = InitWeb());
    }

    void BuildTray()
    {
        var menu = new ContextMenuStrip();
        menu.Items.Add("Ouvrir HWCTRL", null, (_, _) => Restore());
        menu.Items.Add(new ToolStripSeparator());
        foreach (var p in Catalog.Profiles)
        {
            _profiles[p.Id] = new ToolStripMenuItem(p.TrayLabel, null, (_, _) => _bridge.SetProfile(p.Id));
            menu.Items.Add(_profiles[p.Id]);
        }
        menu.Items.Add(new ToolStripSeparator());
        var lights = new ToolStripMenuItem("Lumière", null, (_, _) => _bridge.ToggleLight());
        menu.Items.Add(lights);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Quitter", null, (_, _) => { _quit = true; Close(); });
        menu.Opening += (_, _) =>
        {
            lock (_config.Sync)
            {
                foreach (var (id, item) in _profiles) item.Checked = id == _config.Profile;
                _profiles["custom"].Enabled = _config.CustomFans is not null;
                lights.Checked = _config.Light.On;
            }
        };
        _tray.ContextMenuStrip = menu;
        _tray.Icon = Icon;
        _tray.MouseClick += (_, e) => { if (e.Button == MouseButtons.Left) Restore(); };
    }

    Task InitWeb() => _initWebTask ??= InitWebAsync();

    async Task InitWebAsync()
    {
        if (_web.CoreWebView2 is not null) return;
        try
        {
            try
            {
                var data = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "HWCTRL", _options.Demo ? "webview-demo" : "webview");
                await _web.EnsureCoreWebView2Async(await CoreWebView2Environment.CreateAsync(null, data));
            }
            catch (WebView2RuntimeNotFoundException)
            {
                MessageBox.Show("Il manque un composant Windows, « WebView2 Runtime ».\n\nInstallez-le depuis le site de Microsoft puis relancez HWCTRL.", "HWCTRL");
                _quit = true; Close(); return;
            }
            var core = _web.CoreWebView2!;
            core.SetVirtualHostNameToFolderMapping(Host, Path.Combine(AppContext.BaseDirectory, "web"), CoreWebView2HostResourceAccessKind.DenyCors);
            core.Settings.AreDefaultContextMenusEnabled = core.Settings.IsStatusBarEnabled = core.Settings.IsZoomControlEnabled = false;
            core.Settings.AreDevToolsEnabled = System.Diagnostics.Debugger.IsAttached;
            // Le programme tourne en administrateur : la fenêtre n'affiche que ses propres pages.
            core.NavigationStarting += (_, e) => e.Cancel = !e.Uri.StartsWith($"https://{Host}/", StringComparison.Ordinal);
            core.NewWindowRequested += (_, e) => e.Handled = true;
            core.ProcessFailed += (_, e) => { Log.Write($"Affichage interrompu : {e.ProcessFailedKind}"); if (e.ProcessFailedKind == CoreWebView2ProcessFailedKind.RenderProcessExited) Post(core.Reload); };
            core.WebMessageReceived += (_, e) =>
            {
                try { _bridge.Handle(e.WebMessageAsJson); }
                catch (Exception x) { Log.Write("Message d'interface invalide", x); }
            };
            core.Navigate($"https://{Host}/index.html");
            _leds.Start();
            if (_options.Shots is { } dir) _ = TakeShots(dir);
        }
        catch (Exception e)
        {
            _initWebTask = null;
            Log.Write("Initialisation de l'interface impossible", e);
        }
    }

    /// <summary>Outil de développement : photographie chaque page puis quitte (--shots dossier).</summary>
    async Task TakeShots(string dir)
    {
        Directory.CreateDirectory(dir);
        await Task.Delay(6000);
        foreach (var page in new[] { "overview", "fans", "light", "system" })
        {
            await _web.CoreWebView2!.ExecuteScriptAsync($"location.hash='{page}'");
            await Task.Delay(1200);
            await using var f = File.Create(Path.Combine(dir, page + ".png"));
            await _web.CoreWebView2.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, f);
        }
        _quit = true; Close();
    }

    bool Shown_() => _ready && Visible && WindowState != FormWindowState.Minimized;
    void Send(string json) { if (_ready) _web.CoreWebView2?.PostWebMessageAsJson(json); }
    void SendConfig() => Post(() => Send(_bridge.ConfigMessage()));
    void Post(Action a) { if (IsHandleCreated && !IsDisposed) try { BeginInvoke(a); } catch (InvalidOperationException) { } }

    void OnReady()
    {
        _ready = true;
        _sentLeds = null; // page neuve ou rechargée : elle n'a encore aucune couleur
        Send(_bridge.CatalogMessage());
        Send(_bridge.TelemetryMessage());
        Send(_bridge.ConfigMessage());
        Send(_bridge.DevicesMessage());
        Send(_bridge.RivalsMessage());
        if (!ReferenceEquals(_hardware.Last, Snapshot.Empty) || _hardware.Error is not null)
            Send(_bridge.TickMessage(_hardware.Last));
    }

    void OnFansDiscovered() => SendConfig();
    void OnDevices() => Post(() => Send(_bridge.DevicesMessage()));
    void OnTick(Snapshot s) => Post(() =>
    {
        _tray.Text = Clip($"HWCTRL\nCPU {Deg(s.Cpu?.Temp)}, GPU {Deg(s.Gpu?.Temp)}");
        if (Shown_()) Send(_bridge.TickMessage(s));
    });
    static string Deg(double? v) => v is null ? "?" : $"{v:0} °C";
    static string Clip(string s) => s.Length > 120 ? s[..120] : s;

    void OnPower(object? _, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Suspend) _hardware.Suspend();
        else if (e.Mode == PowerModes.Resume) { _hardware.Resume(); _backend.Rescan(); }
    }

    internal void OnSessionEnding(object? _, SessionEndingEventArgs e)
    {
        // Windows peut tuer le processus avant que Close soit traité : les ventilateurs sont rendus tout de suite.
        _hardware.Dispose();
        _bridge.SaveNow();
        _quit = true; Post(Close);
    }

    void Restore()
    {
        if (IsDisposed || _quit) return;
        _startHidden = false;
        _ = InitWeb();
        if (IsDisposed || _quit) return;
        Show();
        if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
        Activate();
        Send(_bridge.ConfigMessage()); Send(_bridge.DevicesMessage());
    }

    protected override void SetVisibleCore(bool value) => base.SetVisibleCore(value && !_startHidden);

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        int dark = 1, caption = Background.B << 16 | Background.G << 8 | Background.R;
        DwmSetWindowAttribute(Handle, 20, ref dark, 4);
        DwmSetWindowAttribute(Handle, 35, ref caption, 4);
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (!_quit && e.CloseReason == CloseReason.UserClosing && _config.CloseToTray)
        {
            e.Cancel = true;
            Hide();
            bool showHint;
            lock (_config.Sync) { showHint = !_config.TrayHintShown; _config.TrayHintShown = true; }
            if (showHint)
            {
                _bridge.Persist();
                _tray.ShowBalloonTip(5000, "HWCTRL reste actif", "Cliquez sur l'icône près de l'horloge pour rouvrir la fenêtre, ou faites un clic droit pour quitter.", ToolTipIcon.Info);
            }
            return;
        }
        base.OnFormClosing(e);
        // Une bascule du démarrage automatique demandée juste avant de quitter doit aboutir, sans figer l'interface.
        if (!e.Cancel && e.CloseReason == CloseReason.UserClosing && !_bridge.AutostartWrite.IsCompleted)
        {
            e.Cancel = true;
            _quit = true;
            _ = CloseAfterAutostartAsync();
        }
    }

    async Task CloseAfterAutostartAsync()
    {
        await _bridge.AutostartWrite;
        if (!IsDisposed) Close();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _wake.Unregister(null);
            SystemEvents.PowerModeChanged -= OnPower; SystemEvents.SessionEnding -= OnSessionEnding;
            _hardware.Updated -= OnTick; _hardware.Fans.FansDiscovered -= OnFansDiscovered; _backend.Changed -= OnDevices;
            _bridge.Ready -= OnReady; _bridge.ConfigChanged -= SendConfig; _bridge.Dispose();
            _leds.Dispose(); _tray.Visible = false; _tray.Dispose();
        }
        base.Dispose(disposing);
    }

    [LibraryImport("dwmapi.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int DwmSetWindowAttribute(nint hwnd, int attr, ref int value, int size);
}
