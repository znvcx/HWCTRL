using System.Globalization;
using HwCtrl.Core;

namespace HwCtrl.Lighting;

public readonly record struct Rgb(byte R, byte G, byte B)
{
    public static bool TryParse(string? s, out Rgb c)
    {
        c = default;
        if (s is not { Length: 7 } || s[0] != '#' || !int.TryParse(s.AsSpan(1), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var v)) return false;
        c = new((byte)(v >> 16), (byte)(v >> 8), (byte)v);
        return true;
    }

    public static Rgb Lerp(Rgb a, Rgb b, double t)
    {
        t = Math.Clamp(t, 0, 1);
        return new((byte)Math.Round(a.R + (b.R - a.R) * t), (byte)Math.Round(a.G + (b.G - a.G) * t), (byte)Math.Round(a.B + (b.B - a.B) * t));
    }

    public Rgb Scale(double k) => Lerp(default, this, k);

    public static Rgb Hue(double h)
    {
        h = (h - Math.Floor(h)) * 6;
        double C(double n) { var k = (n + h) % 6; return Math.Clamp(Math.Abs(k - 3) - 1, 0, 1); }
        return new((byte)(255 * C(0)), (byte)(255 * C(4)), (byte)(255 * C(2)));
    }
}

/// <summary>
/// Effets lumineux. Chaque effet est une fonction pure du temps et de la position :
/// tous les appareils restent donc synchronisés, quel que soit leur nombre de LED.
/// </summary>
public static class Effects
{
    public static readonly string[] Kinds = Catalog.EffectKinds;

    static readonly (double At, Rgb Color)[] Heat =
        [(35, new(40, 120, 255)), (50, new(0, 220, 170)), (65, new(255, 190, 0)), (80, new(255, 60, 0)), (90, new(255, 0, 20))];

    public static void Render(EffectConfig fx, double time, double? reading, Span<Rgb> leds)
    {
        var n = leds.Length;
        if (n == 0) return;
        if (fx.Kind == "temperature") { leds.Fill(HeatColor(reading ?? 0)); return; }
        // 0 -> un tour en 20 s environ ; 100 -> un tour en 1 s.
        double SpeedT() => time * 0.05 * Math.Pow(20, fx.Speed / 100);
        if (fx.Kind == "cycle") { leds.Fill(Rgb.Hue(SpeedT())); return; }

        var count = Math.Max(1, fx.Colors.Count);
        Span<Rgb> palette = count <= 8 ? stackalloc Rgb[count] : new Rgb[count];
        for (var i = 0; i < fx.Colors.Count; i++) Rgb.TryParse(fx.Colors[i], out palette[i]);

        if (fx.Kind == "breathe")
        {
            var tBreathe = SpeedT();
            leds.Fill(Loop(palette, Math.Floor(tBreathe) / palette.Length).Scale(0.04 + 0.96 * Math.Pow(Math.Sin(Math.PI * Frac(tBreathe)), 2)));
            return;
        }

        var t = fx.Kind is "rainbow" or "gradient" or "comet" ? SpeedT() : 0;
        for (var i = 0; i < n; i++)
        {
            var u = (i + 0.5) / n;
            if (fx.Reverse) u = 1 - u;
            leds[i] = fx.Kind switch
            {
                "static" => n == 1 ? palette[0] : Blend(palette, u),
                "rainbow" => Rgb.Hue(u - t),
                "gradient" => Loop(palette, u - t),
                "comet" => Loop(palette, Math.Floor(t - u) / palette.Length).Scale(Math.Pow(1 - Frac(t - u), 5)),
                "fire" => Flame(u, time, fx.Speed),
                "stars" => Star(palette, i, time, fx.Speed),
                "load" => Gauge(palette, u, n, (reading ?? 0) / 100),
                _ => default,
            };
        }
    }

    public static Rgb HeatColor(double temp)
    {
        if (temp <= Heat[0].At) return Heat[0].Color;
        for (var i = 1; i < Heat.Length; i++)
            if (temp <= Heat[i].At) return Rgb.Lerp(Heat[i - 1].Color, Heat[i].Color, (temp - Heat[i - 1].At) / (Heat[i].At - Heat[i - 1].At));
        return Heat[^1].Color;
    }

    static double Frac(double x) => x - Math.Floor(x);

    static Rgb Blend(ReadOnlySpan<Rgb> p, double u)
    {
        var x = u * (p.Length - 1);
        var i = Math.Min((int)x, p.Length - 1);
        return Rgb.Lerp(p[i], p[Math.Min(i + 1, p.Length - 1)], x - i);
    }

    static Rgb Loop(ReadOnlySpan<Rgb> p, double u)
    {
        // Le petit décalage absorbe l'erreur d'arrondi quand u vise exactement une couleur.
        var x = Frac(u + 1e-9) * p.Length;
        var i = (int)x % p.Length;
        return Rgb.Lerp(p[i], p[(i + 1) % p.Length], x - Math.Floor(x));
    }

    static Rgb Gauge(ReadOnlySpan<Rgb> p, double u, int n, double level)
    {
        // La dernière LED s'allume progressivement, sinon une barre de 4 LED saute par paliers de 25 %.
        var lit = n == 1 ? Math.Max(0.05, level) : Math.Clamp((level - (u - 0.5 / n)) * n, 0, 1);
        return Blend(p, u).Scale(0.03 + 0.97 * lit);
    }

    static Rgb Flame(double u, double time, double speed)
    {
        var v = time * (1 + speed / 25);
        var heat = 0.65 * Noise(u * 5 - v, 1) + 0.35 * Noise(u * 13 - v * 1.9, 2);
        heat = 0.25 + 0.9 * heat;
        return new((byte)Math.Clamp(255 * heat * 1.3, 0, 255), (byte)Math.Clamp(150 * (heat - 0.3) * 1.5, 0, 255), (byte)Math.Clamp(60 * (heat - 0.85) * 3, 0, 255));
    }

    static Rgb Star(ReadOnlySpan<Rgb> p, int i, double time, double speed)
    {
        var x = time * (0.15 + speed / 100) + Hash(i, 7);
        var life = Math.Floor(x);
        var glow = Hash(i, (int)life + 11) > 0.45 ? Math.Pow(Math.Sin(Math.PI * Frac(x)), 6) : 0;
        return p[(int)(Hash(i, (int)life + 31) * p.Length) % p.Length].Scale(0.03 + 0.97 * glow);
    }

    static double Noise(double x, int seed)
    {
        var i = (int)Math.Floor(x);
        var f = Frac(x);
        f = f * f * (3 - 2 * f);
        return Hash(i, seed) * (1 - f) + Hash(i + 1, seed) * f;
    }

    static double Hash(int a, int b)
    {
        unchecked
        {
            var h = (uint)(a * 374761393 + b * 668265263);
            h = (h ^ (h >> 13)) * 1274126177;
            return ((h ^ (h >> 16)) & 0xFFFFFF) / (double)0x1000000;
        }
    }
}
