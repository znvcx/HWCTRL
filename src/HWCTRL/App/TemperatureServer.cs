using System.Net;
using System.Text.Json;
using HwCtrl.Core;
using HwCtrl.Hardware;

namespace HwCtrl.App;

/// <summary>
/// Donne les températures du processeur et de la carte graphique aux programmes de ce PC, comme la barre de Hodag.
/// Même format que le serveur de LibreHardwareMonitor (« /Sensor?action=Get&amp;id=… »), que YASB sait lire.
/// Lecture seule, sur 127.0.0.1 uniquement : aucune commande ne passe par ici.
/// </summary>
public sealed class TemperatureServer(Func<Snapshot> readings, int port) : IDisposable
{
    /// <summary>Connu de Hodag (HWCTRL_PORT, dans src/shared/model.js).</summary>
    public const int Port = 8734;
    /// <summary>À part, pour que des mesures simulées n'arrivent jamais dans la vraie barre.</summary>
    public const int DemoPort = 8735;

    readonly HttpListener _http = new();

    public void Start()
    {
        try
        {
            _http.Prefixes.Add($"http://127.0.0.1:{port}/");
            _http.Start();
        }
        // Un confort : le port déjà pris ne doit pas empêcher de piloter les ventilateurs.
        catch (HttpListenerException e) { Log.Write("Partage des températures impossible", e); return; }
        _ = Task.Run(Listen);
    }

    async Task Listen()
    {
        while (_http.IsListening)
        {
            HttpListenerContext c;
            try { c = await _http.GetContextAsync(); }
            catch (Exception e) when (e is HttpListenerException or ObjectDisposedException or InvalidOperationException) { return; }
            try
            {
                var known = c.Request.Url?.AbsolutePath == "/Sensor" && c.Request.QueryString["action"] == "Get";
                c.Response.StatusCode = known ? 200 : 404;
                c.Response.ContentType = "application/json";
                c.Response.Headers["Cache-Control"] = "no-store";
                c.Response.Close(known ? Answer(readings(), c.Request.QueryString["id"]) : [], false);
            }
            catch (Exception e) when (e is HttpListenerException or ObjectDisposedException or InvalidOperationException) { } // le client est parti
        }
    }

    internal static byte[] Answer(Snapshot s, string? id)
    {
        var value = id is "cpu.temp" or "gpu.temp" ? s.Resolve(id) : null;
        return value is { } v && double.IsFinite(v)
            ? JsonSerializer.SerializeToUtf8Bytes(new { result = "ok", value = Math.Round(v, 1), format = "{0:F1} °" })
            : JsonSerializer.SerializeToUtf8Bytes(new { result = "fail", message = "Sonde indisponible" });
    }

    public void Dispose() => _http.Close();
}
