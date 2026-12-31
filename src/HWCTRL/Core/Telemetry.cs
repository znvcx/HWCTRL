using System.Net.Http.Json;
using System.Text.Json;

namespace HwCtrl.Core;

/// <summary>
/// Être compté parmi les utilisateurs : avec leur accord, et seulement avec lui, le programme envoie une fois par
/// semaine au plus son nom, sa version et un numéro tiré au hasard. Rien ne part tant que la question n'a pas reçu un oui.
/// </summary>
/// <param name="url">Vide : ni question, ni envoi.</param>
public sealed class Telemetry : IDisposable
{
    public const string PublicPage = "https://ping.zrx.one/";
    const string App = "hwctrl";
    static readonly TimeSpan Week = TimeSpan.FromDays(7), Silence = TimeSpan.FromDays(30);
    static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    public static string Version { get; } = typeof(Telemetry).Assembly.GetName().Version!.ToString(3);

    /// <summary>Réponse enregistrée. Absente ou illisible : la question n'a pas encore été posée.</summary>
    sealed record State(bool Enabled, string? Instance = null, DateTime? LastSentAt = null, string? Forget = null, DateTime? ForgetUntil = null);
    public sealed record Status(bool Available, bool Ask, bool Enabled, DateTime? LastSentAt, string Version, string? Error = null);

    readonly string _directory;
    readonly string _url;
    readonly string _file;
    readonly HttpClient _http;
    readonly SemaphoreSlim _sending = new(1, 1);
    readonly object _gate = new();
    string? _writeError;
    bool _dismissed;
    System.Threading.Timer? _timer;

    public Telemetry(string directory, string url) : this(directory, url, null) { }

    internal Telemetry(string directory, string url, HttpMessageHandler? handler)
    {
        _directory = directory;
        _url = url;
        _file = Path.Combine(directory, "participation.json");
        _http = new(handler ?? new SocketsHttpHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(10) };
    }

    public event Action? Changed;

    State? Load()
    {
        lock (_gate)
            try { return File.Exists(_file) ? JsonSerializer.Deserialize<State>(File.ReadAllText(_file), Json) : null; }
            catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException) { return null; }
    }

    void Save(State state)
    {
        var tmp = Path.Combine(_directory, $".{Path.GetFileName(_file)}.{Guid.NewGuid():N}.tmp");
        lock (_gate)
        {
            Directory.CreateDirectory(_directory);
            try
            {
                File.WriteAllText(tmp, JsonSerializer.Serialize(state, Json));
                File.Move(tmp, _file, overwrite: true);
            }
            finally
            {
                if (File.Exists(tmp)) try { File.Delete(tmp); } catch { }
            }
        }
    }

    public Status Current
    {
        get
        {
            var s = Load();
            string? error;
            bool dismissed;
            lock (_gate) (error, dismissed) = (_writeError, _dismissed);
            return new(_url != "", _url != "" && s is null && !dismissed, s?.Enabled ?? false, s?.LastSentAt, Version, error);
        }
    }

    /// <summary>Ferme la question pour la session en cours sans écrire sur le disque.</summary>
    public void DismissForSession()
    {
        lock (_gate) _dismissed = true;
        Changed?.Invoke();
    }

    /// <summary>Enregistre la réponse, puis envoie ou retire en arrière-plan.</summary>
    public Task Set(bool enabled)
    {
        bool saved = false;
        lock (_gate)
        {
            try
            {
                var s = Load();
                if (enabled && s?.Enabled != true) Save(new(true, s?.Forget ?? Guid.NewGuid().ToString()));
                else if (!enabled)
                {
                    var forget = s?.Instance ?? s?.Forget;
                    Save(new(false, Forget: forget, ForgetUntil: forget is null ? null : s!.ForgetUntil ?? DateTime.UtcNow + Silence));
                }
                _writeError = null;
                saved = true;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                Log.Write("Enregistrement de la participation impossible", e);
                _writeError = "Impossible d'enregistrer votre choix sur ce PC. Vérifiez les droits du dossier de configuration, ou continuez sans l'enregistrer pour cette session.";
            }
        }
        Changed?.Invoke();
        return saved ? Task.Run(Sync) : Task.CompletedTask;
    }

    public void Start() => _timer = new(_ => _ = Sync(), null, TimeSpan.FromMinutes(1), TimeSpan.FromHours(1));

    /// <summary>Envoie ce qui doit l'être. Un échec n'a aucun effet : nouvel essai une heure plus tard.</summary>
    public async Task Sync()
    {
        if (_url == "") return;
        try
        {
            await _sending.WaitAsync();
            try { await Step(); } finally { _sending.Release(); }
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException or IOException or UnauthorizedAccessException or JsonException or ObjectDisposedException) { }
    }

    async Task Step()
    {
        var s = Load();
        if (s?.Forget is { } forget)
        {
            // Au-delà de 30 jours, le service a déjà effacé une installation silencieuse.
            if (DateTime.UtcNow < s.ForgetUntil) await Post(new { instance = forget, retirer = true });
            lock (_gate) if (Load() is { } now && now.Forget == forget) Save(now with { Forget = null, ForgetUntil = null });
            s = Load();
        }
        if (s is not { Enabled: true, Instance: { } instance } || DateTime.UtcNow - (s.LastSentAt ?? DateTime.MinValue) < Week) return;
        await Post(new { instance, app = App, version = Version });
        // Accord retiré pendant l'envoi : le passage suivant, déjà en attente, demande l'effacement.
        lock (_gate) if (Load() is { } now && now.Instance == instance) Save(now with { LastSentAt = DateTime.UtcNow });
        Changed?.Invoke();
    }

    async Task Post(object body)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, _url) { Content = JsonContent.Create(body) };
        request.Headers.UserAgent.ParseAdd($"{App}/{Version}");
        using var answer = await _http.SendAsync(request);
        answer.EnsureSuccessStatusCode();
        using var data = JsonDocument.Parse(await answer.Content.ReadAsStringAsync());
        if (!data.RootElement.TryGetProperty("ok", out var ok) || ok.ValueKind != JsonValueKind.True) throw new HttpRequestException("Réponse inattendue");
    }

    public void Dispose() { _timer?.Dispose(); _http.Dispose(); }
}
