using System.Text.Json;
using System.Text.Json.Serialization;

namespace HwCtrl.Core;

public enum FanMode { Auto, Fixed, Curve }

public record struct CurvePoint(double X, double Y);

public sealed class FanConfig
{
    public string? Name { get; set; }
    public FanMode Mode { get; set; } = FanMode.Auto;
    public double Fixed { get; set; } = 50;
    /// <summary>Clé logique ("cpu.temp", "gpu.load"...) ou identifiant d'une sonde précise.</summary>
    public string Source { get; set; } = "max.temp";
    public List<CurvePoint> Points { get; set; } = [new(35, 30), new(55, 45), new(70, 65), new(85, 100)];
    public double Min { get; set; } = 20;
    /// <summary>Pompe de watercooling : ignorée par les profils, jamais sous 60 %.</summary>
    public bool Pump { get; set; }
    /// <summary>A déjà tourné : le canal est donc bien utilisé.</summary>
    public bool Seen { get; set; }

    public FanConfig Clone() { var c = (FanConfig)MemberwiseClone(); c.Points = [.. Points]; return c; }

    public void Sanitize()
    {
        if (!Enum.IsDefined(Mode)) Mode = FanMode.Auto;
        Fixed = Limit(Fixed, 0, 100, 50);
        Min = Limit(Min, 0, 100, 20);
        Points = [.. (Points ?? []).Where(p => double.IsFinite(p.X) && double.IsFinite(p.Y))
            .Select(p => new CurvePoint(Math.Clamp(p.X, 0, 110), Math.Clamp(p.Y, 0, 100)))
            .OrderBy(p => p.X).Take(12)];
        if (Points.Count < 2) Points = new FanConfig().Points;
        if (string.IsNullOrWhiteSpace(Source)) Source = "max.temp";
        if (Name is { Length: > 40 }) Name = Name[..40];
    }

    internal static double Limit(double v, double lo, double hi, double fallback) =>
        double.IsFinite(v) ? Math.Clamp(v, lo, hi) : fallback;
}

public sealed class EffectConfig
{
    public string Kind { get; set; } = "rainbow";
    public List<string> Colors { get; set; } = ["#3D7BFF", "#B04DFF", "#FF5C8A"];
    /// <summary>0 à 100.</summary>
    public double Speed { get; set; } = 40;
    public bool Reverse { get; set; }
    /// <summary>Mesure suivie par les effets réactifs.</summary>
    public string Source { get; set; } = "cpu.temp";

    public void Sanitize()
    {
        if (!Catalog.HasEffect(Kind)) Kind = "rainbow";
        Colors = [.. (Colors ?? []).Where(Catalog.IsHexColor).Take(5)];
        if (Colors.Count == 0) Colors = new EffectConfig().Colors;
        Speed = FanConfig.Limit(Speed, 0, 100, 40);
        if (string.IsNullOrWhiteSpace(Source)) Source = "cpu.temp";
    }
}

public sealed class LightConfig
{
    public bool On { get; set; }
    /// <summary>Tant que l'utilisateur n'a rien choisi, aucune LED n'est modifiée.</summary>
    public bool Touched { get; set; }
    public double Brightness { get; set; } = 100;
    public EffectConfig Effect { get; set; } = new();
    public Dictionary<string, EffectConfig> Overrides { get; set; } = [];
    /// <summary>Nombre de LED par prise adressable, clé "appareil|zone".</summary>
    public Dictionary<string, int> ZoneSizes { get; set; } = [];
    /// <summary>Programmes concurrents désactivés par HWCTRL et leur réglage d'origine, pour pouvoir les rétablir.</summary>
    public Dictionary<string, int> Suspended { get; set; } = [];
}

public sealed class AppConfig
{
    public string Profile { get; set; } = "auto";
    public Dictionary<string, FanConfig> Fans { get; set; } = [];
    /// <summary>Dernier réglage manuel, conservé quand on passe sur un profil.</summary>
    public Dictionary<string, FanConfig>? CustomFans { get; set; }
    public LightConfig Light { get; set; } = new();
    public bool CloseToTray { get; set; } = true;
    public bool TrayHintShown { get; set; }

    [JsonIgnore] public object Sync { get; } = new();

    public void Sanitize()
    {
        Fans ??= []; Light ??= new(); Light.Overrides ??= []; Light.ZoneSizes ??= []; Light.Suspended ??= []; Light.Effect ??= new();
        foreach (var f in Fans.Values.Concat(CustomFans?.Values.AsEnumerable() ?? [])) f.Sanitize();
        if (!Catalog.HasProfile(Profile))
        {
            foreach (var f in Fans.Values) if (!f.Pump) f.Mode = FanMode.Auto;
            Profile = "auto";
        }
        foreach (var e in Light.Overrides.Values.Append(Light.Effect)) e.Sanitize();
        Light.Brightness = FanConfig.Limit(Light.Brightness, 0, 100, 100);
        foreach (var k in Light.ZoneSizes.Keys.ToList()) Light.ZoneSizes[k] = Math.Clamp(Light.ZoneSizes[k], 0, 500);
    }
}

public sealed class ConfigStore(string directory)
{
    public static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
        NumberHandling = JsonNumberHandling.AllowReadingFromString,
    };
    static readonly JsonSerializerOptions Pretty = new(Json) { WriteIndented = true };

    public string Directory { get; } = directory;
    string FilePath => Path.Combine(Directory, "config.json");

    public AppConfig Load()
    {
        System.IO.Directory.CreateDirectory(Directory);
        if (!File.Exists(FilePath)) return new AppConfig();
        try
        {
            var c = JsonSerializer.Deserialize<AppConfig>(File.ReadAllText(FilePath), Json) ?? new AppConfig();
            c.Sanitize();
            return c;
        }
        catch (Exception e) when (e is JsonException or IOException or NullReferenceException)
        {
            // On garde le fichier illisible de côté plutôt que de l'écraser.
            Log.Write("Configuration illisible, valeurs par défaut utilisées", e);
            try { File.Copy(FilePath, FilePath + ".bad", true); } catch (IOException) { }
            return new AppConfig();
        }
    }

    readonly object _saveLock = new();
    internal Action? BeforeSaveWrite { get; set; }

    public void Save(AppConfig config)
    {
        var tmp = FilePath + ".tmp";
        lock (_saveLock)
        {
            string text;
            lock (config.Sync) text = JsonSerializer.Serialize(config, Pretty);
            BeforeSaveWrite?.Invoke();
            File.WriteAllText(tmp, text);
            File.Move(tmp, FilePath, true);
        }
    }
}
