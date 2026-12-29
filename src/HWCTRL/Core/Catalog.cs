using System.Globalization;

namespace HwCtrl.Core;

public sealed record ProfileInfo(string Id, string Label, string TrayLabel, string Hint);
public sealed record SourceInfo(string Id, string Label);
public sealed record EffectInfo(string Id, string Label, string[] Options);

/// <summary>Catalogue unique partagé entre la logique métier, le menu système et l'interface web.</summary>
public static class Catalog
{
    public static readonly ProfileInfo[] Profiles =
    [
        new("auto", "Auto", "Auto (BIOS)", "La carte mère gère seule la ventilation."),
        new("silent", "Silence", "Silence", "Le moins de bruit possible, accélère si ça chauffe."),
        new("balanced", "Équilibré", "Équilibré", "Bon compromis pour tous les jours."),
        new("performance", "Performance", "Performance", "Le plus frais possible, plus bruyant."),
        new("custom", "Perso", "Perso", "Vos propres réglages."),
    ];

    public static readonly SourceInfo[] Sources =
    [
        new("max.temp", "Le plus chaud, CPU ou GPU"),
        new("cpu.temp", "Température CPU"),
        new("gpu.temp", "Température GPU"),
        new("max.load", "Charge la plus haute, CPU ou GPU"),
        new("cpu.load", "Charge CPU"),
        new("gpu.load", "Charge GPU"),
    ];

    public static readonly EffectInfo[] Effects =
    [
        new("static", "Fixe", ["colors"]),
        new("breathe", "Respiration", ["colors", "speed"]),
        new("cycle", "Cycle", ["speed"]),
        new("rainbow", "Arc-en-ciel", ["speed", "dir"]),
        new("gradient", "Dégradé", ["colors", "speed", "dir"]),
        new("comet", "Comète", ["colors", "speed", "dir"]),
        new("fire", "Feu", ["speed", "dir"]),
        new("stars", "Étoiles", ["colors", "speed"]),
        new("temperature", "Température", ["temp"]),
        new("load", "Charge", ["colors", "load", "dir"]),
    ];

    public static readonly string[] EffectKinds = [.. Effects.Select(e => e.Id)];

    public static bool HasProfile(string? id) => id is not null && Profiles.Any(p => p.Id == id);
    public static bool HasEffect(string? id) => id is not null && Effects.Any(e => e.Id == id);

    public static bool IsHexColor(string? s) =>
        s is { Length: 7 } && s[0] == '#' && int.TryParse(s.AsSpan(1), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out _);

    public static object ToMessage() => new
    {
        t = "catalog",
        profiles = Profiles.Select(p => new { p.Id, p.Label, p.Hint }),
        sources = Sources.Select(s => new[] { s.Id, s.Label }),
        effects = Effects.Select(e => new { e.Id, e.Label, e.Options }),
    };
}
