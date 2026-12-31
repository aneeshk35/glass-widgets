using System.Globalization;

namespace GlassWidgets.Features.Day;

/// <summary>An sRGB color, 0 to 255 each.</summary>
public sealed record Swatch(byte R, byte G, byte B);

public enum ColorForm { Hex, Rgb, Hsl, Oklch, CSharp }

public static class ColorMath
{
    public static readonly (ColorForm Form, string Title)[] Forms = [(ColorForm.Hex, "HEX"), (ColorForm.Rgb, "RGB"), (ColorForm.Hsl, "HSL"), (ColorForm.Oklch, "OKLCH"), (ColorForm.CSharp, "C#")];

    private static string F(FormattableString s) => s.ToString(CultureInfo.InvariantCulture);
    private static int Whole(double v) => (int)Math.Round(v, MidpointRounding.AwayFromZero);

    public static string Text(Swatch s, ColorForm form)
    {
        switch (form)
        {
            case ColorForm.Rgb: return F($"rgb({s.R}, {s.G}, {s.B})");
            case ColorForm.Hsl:
                var (h, sat, l) = Hsl(s);
                return F($"hsl({Whole(h) % 360}, {Whole(sat * 100)}%, {Whole(l * 100)}%)");
            case ColorForm.Oklch:
                var (light, chroma, hue) = Oklch(s);
                var gray = chroma < 0.0005;
                return F($"oklch({light * 100:0.0}% {(gray ? 0 : chroma):0.000} {(gray ? 0 : hue):0.0})");
            case ColorForm.CSharp: return F($"Color.FromRgb({s.R}, {s.G}, {s.B})");
            default: return $"#{s.R:X2}{s.G:X2}{s.B:X2}";
        }
    }

    public static (double H, double S, double L) Hsl(Swatch s)
    {
        double r = s.R / 255.0, g = s.G / 255.0, b = s.B / 255.0;
        double high = Math.Max(r, Math.Max(g, b)), low = Math.Min(r, Math.Min(g, b)), d = high - low, l = (high + low) / 2;
        if (d <= 0) return (0, 0, l);
        var h = 60 * (high == r ? (g - b) / d : high == g ? (b - r) / d + 2 : (r - g) / d + 4);
        return (h < 0 ? h + 360 : h, d / (1 - Math.Abs(2 * l - 1)), l);
    }

    /// <summary>sRGB's curve undone.</summary>
    private static double Linear(byte v) { var a = v / 255.0; return a <= 0.04045 ? a / 12.92 : Math.Pow((a + 0.055) / 1.055, 2.4); }

    /// <summary>Lightness 0 to 1, chroma, hue in degrees. The matrices are Björn Ottosson's, which CSS uses.</summary>
    public static (double L, double C, double H) Oklch(Swatch s)
    {
        double r = Linear(s.R), g = Linear(s.G), b = Linear(s.B);
        var l = Math.Cbrt(0.4122214708 * r + 0.5363325363 * g + 0.0514459929 * b);
        var m = Math.Cbrt(0.2119034982 * r + 0.6806995451 * g + 0.1073969566 * b);
        var n = Math.Cbrt(0.0883024619 * r + 0.2817188376 * g + 0.6299787005 * b);
        var x = 1.9779984951 * l - 2.4285922050 * m + 0.4505937099 * n;
        var y = 0.0259040371 * l + 0.7827717662 * m - 0.8086757660 * n;
        var hue = Math.Atan2(y, x) * 180 / Math.PI;
        return (0.2104542553 * l + 0.7936177850 * m - 0.0040720468 * n, Math.Sqrt(x * x + y * y), hue < 0 ? hue + 360 : hue);
    }

    /// <summary>WCAG 2 contrast against white and against black, 1 to 21.</summary>
    public static (double White, double Black) Contrast(Swatch s)
    {
        var light = 0.2126 * Linear(s.R) + 0.7152 * Linear(s.G) + 0.0722 * Linear(s.B);
        return (1.05 / (light + 0.05), (light + 0.05) / 0.05);
    }

    /// <summary>Cut down, never rounded up, so 4.49 doesn't read as a pass.</summary>
    public static string Ratio(double v) => (Math.Floor(v * 10 + 1e-9) / 10).ToString("0.0", CultureInfo.InvariantCulture);
    public static string Advice(double v) => v >= 4.5 ? "Fine for small text." : v >= 3 ? "Only fine for large text." : "Too low for text.";
}

/// <summary>The last few colors picked from the screen.</summary>
public sealed class ColorPickerStore : WidgetStore
{
    public const int Limit = 8;

    public List<Swatch> Swatches { get; private set; } = [];
    public int Selected { get; private set; }
    public ColorForm Form { get; private set; }
    /// <summary>"Copied", or what went wrong, for a moment.</summary>
    public string? Message { get; private set; }

    private bool _picking;
    private int _messages;

    public ColorPickerStore(bool sample) : base(sample, "colorPicker")
    {
        if (sample)
        {
            Swatches = [new(0x2F, 0x6F, 0xED), new(0xF2, 0x6B, 0x4E), new(0xF6, 0xC4, 0x53), new(0x3F, 0xA7, 0x7A), new(0x7A, 0x5C, 0xC9), new(0xE9, 0xE3, 0xD5), new(0x1F, 0x2A, 0x37), new(0xD9, 0x4F, 0x8A)];
            return;
        }
        Swatches = [.. Load<List<Swatch>>("swatches", []).Take(Limit)];
        Form = Load("form", ColorForm.Hex);
    }

    public override TimeSpan Interval => Never;
    public Swatch? Current => Selected < Swatches.Count ? Swatches[Selected] : Swatches.FirstOrDefault();

    /// <summary>UI thread.</summary>
    public async Task Pick()
    {
        if (IsSample || _picking) return;
        _picking = true;
        try
        {
            if (await DaySystem.PickColor() is not var (r, g, b)) return;      // Esc
            var s = new Swatch(r, g, b);
            Swatches = [.. new[] { s }.Concat(Swatches.Where(o => o != s)).Take(Limit)];
            Save("swatches", Swatches);
            Copy(0);
        }
        catch (Exception e) { Log.Error(nameof(ColorPickerStore), e); Say("Couldn't read the screen"); }
        finally { _picking = false; }
    }

    public void Copy(int index)
    {
        if (IsSample || index < 0 || index >= Swatches.Count) return;
        Selected = index;
        Say(DaySystem.Copy(ColorMath.Text(Swatches[index], Form)) ? "Copied" : "Couldn't copy, try again");
    }

    private void Say(string message)
    {
        var mine = ++_messages;
        Publish(() => Message = message);
        _ = Task.Delay(1500).ContinueWith(_ => AppHost.Post(() => { if (_messages == mine) Publish(() => Message = null); }), TaskScheduler.Default);
    }

    public void SetForm(ColorForm form) { Save("form", form); Publish(() => Form = form); }
    public void Clear() { if (IsSample) return; Save("swatches", new List<Swatch>()); Publish(() => (Swatches, Selected) = ([], 0)); }

    public override Glance Glance(DateTime now) => Swatches.Count == 0 ? new("", "pick a color", Art: new Art.Icon("eyedropper"))
        : new("", ColorMath.Text(Swatches[0], ColorForm.Hex), Art: new Art.Swatches([.. Swatches.Select(s => ColorMath.Text(s, ColorForm.Hex))]));
}
