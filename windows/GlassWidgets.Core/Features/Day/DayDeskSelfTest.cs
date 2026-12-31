using System.Globalization;

namespace GlassWidgets.Features.Day;

/// <summary>Weather words and color math, on made-up data.</summary>
public sealed class DayDeskSelfTest : SelfTest
{
    public override Task Run() { Weather(); Colors(); return Task.CompletedTask; }

    private void Weather()
    {
        const long start = 1_798_436_700;
        var now = DateTime.UnixEpoch.AddSeconds(start + 300);
        var american = (CultureInfo)CultureInfo.GetCultureInfo("en-US").Clone();
        american.DateTimeFormat.ShortTimePattern = "h:mm tt";
        static string List<T>(IEnumerable<T> v) => string.Join(",", v.Select(x => Convert.ToString(x, CultureInfo.InvariantCulture)));
        string Reply(double[] rain, int[]? codes = null) => $$"""
            {"utc_offset_seconds":-21600,"current":{"time":{{start}},"temperature_2m":5.2,"weather_code":0,"is_day":0},
            "daily":{"time":[1798351200,1798437600],"temperature_2m_max":[17.7,18.2],"temperature_2m_min":[5.1,1.1]},
            "hourly":{"time":[{{List(Enumerable.Range(0, 13).Select(i => 1_798_434_000 + i * 3600))}}],"temperature_2m":[{{List(Enumerable.Range(0, 13))}}]},
            "minutely_15":{"time":[{{List(rain.Select((_, i) => start + i * 900))}}],"precipitation":[{{List(rain)}}],"weather_code":[{{List(codes ?? [.. rain.Select(r => r > 0 ? 61 : 0)])}}] } }
            """;
        string? Outlook(double[] rain, int[]? codes = null, double later = 0) => WeatherStore.Outlook(WeatherStore.Parse(J.Parse(Reply(rain, codes)), now)!, now.AddSeconds(later), american);

        var f = WeatherStore.Parse(J.Parse(Reply([0, 0])), now);
        Check(f is { High: 17.7, Low: 5.1, Celsius: 5.2, Day: false, Hours.Count: 13 }, "weather today");
        Equal(WeatherStore.Parse(J.Parse(Reply([0])), DateTime.UnixEpoch.AddSeconds(1_798_437_700))?.High, 18.2, "weather after midnight");
        Equal(WeatherStore.Parse(J.Parse("""{"error":true,"reason":"x"}"""), now), null, "weather error reply");
        Equal(WeatherStore.Parse(J.Parse("<html>"), now), null, "a page instead of weather");
        Check(WeatherStore.Parse(J.Parse("""{"current":{"temperature_2m":1,"weather_code":3},"hourly":{"time":[1,null],"temperature_2m":[1]},"minutely_15":{"time":[1,2]}}"""), now) is { High: null, Hours.Count: 1, Quarters.Count: 0 }, "weather with holes");
        // The amount at 900 s covers the 15 minutes before it, and "now" is 300 s in.
        Equal(Outlook([0, 0, 0, 0]), null, "dry");
        Equal(Outlook([0, 0, 0, 0.5, 0.5]), "Rain in 25 min", "rain in 25");
        Equal(Outlook([0, 0, 0.3]), "Rain in 10 min", "rain in 10");
        Equal(Outlook([0, 0, 0.3], later: 400), "Rain any minute", "rain any minute");
        Equal(Outlook([0, 0, 0.05, 0.05]), null, "drizzle ignored");
        Equal(Outlook([0.4, 0.4, 0.4, 0.4, 0, 0, 0]), "Rain stops in 40 min", "raining, stops");
        Equal(Outlook([0.4, 0.4, 0, 0.4, 0, 0]), "Rain stops in 40 min", "raining, short gap");
        Equal(Outlook([.. Enumerable.Repeat(0.5, 49)]), "Rain for hours", "raining on");
        Equal(Outlook([0, 0, 0, 0.5], [0, 0, 0, 73]), "Snow in 25 min", "snow");
        // Amounts start at 23:45 where the weather is, so the first one covers 23:30 to 23:45.
        Equal(Outlook([.. Enumerable.Repeat(0.0, 20), 1, 0, 0]), "Rain at 4:30 AM", "rain later keeps its minutes");
        Equal(Outlook([.. Enumerable.Repeat(1.0, 20), 0, 0, 0]), "Rain until 4:30 AM", "rain ends with its minutes");
        Equal(Outlook([.. Enumerable.Repeat(0.0, 18), 1]), "Rain at 4 AM", "rain on the hour has none");
        Equal(Outlook([0, 0, 0, 0.5], [0, 0, 0, 66]), "Icy rain in 25 min", "freezing rain");
        Equal(Outlook([0, 0, 0, 0.5], [0, 0, 0, 95]), "Storm in 25 min", "storm");
        Equal(Outlook([0.4, 0.4, 0.4, 0.4, 0, 0, 0], [99, 99, 99, 99, 0, 0, 0]), "Hail stops in 40 min", "hail");
        Equal(Outlook([0]), null, "nothing past the data");

        var places = WeatherStore.Places(J.Parse("""{"results":[{"name":"Austin","latitude":30.26715,"longitude":-97.74306,"admin1":"Texas","country":"United States"},{"name":"x"}]}"""));
        Check(places is [{ Latitude: 30.27, Longitude: -97.74, Region: "Texas, United States" }], "places");
        Check(WeatherStore.Places(J.Parse("""{"generationtime_ms":0.04}""")).Count == 0, "no places");
        foreach (var code in new[] { 0, 1, 2, 3, 45, 48, 51, 53, 55, 56, 57, 61, 63, 65, 66, 67, 71, 73, 75, 77, 80, 81, 82, 85, 86, 95, 96, 99 })
            Check(WeatherStore.Condition(code, true).Name.Length > 0, $"weather code {code}");
        Equal((WeatherStore.Degrees(-0.4, false), WeatherStore.Degrees(-3.6, false), WeatherStore.Degrees(20, true)), ("0°", "\u22124°", "68°"), "degrees");

        var store = new WeatherStore(true);
        Check(store.Current(DateTime.UtcNow.AddHours(7)) == null, "an old reading isn't the weather now");
        Equal(store.Glance(DateTime.UtcNow.AddHours(2)).Caption, "2h old", "an old reading says so");
        Equal(new WeatherStore(true).Glance(DateTime.UtcNow).Caption, "rain in 25 min", "sample weather");
        Check(System.Text.Json.JsonSerializer.Deserialize<WeatherStore.Place>(System.Text.Json.JsonSerializer.Serialize(places[0])) == places[0], "a place doesn't survive saving");
    }

    private void Colors()
    {
        static string Text(byte r, byte g, byte b, ColorForm f) => ColorMath.Text(new(r, g, b), f);
        Equal(Text(0x33, 0x66, 0xCC, ColorForm.Hex), "#3366CC", "hex");
        Equal(Text(0x33, 0x66, 0xCC, ColorForm.Rgb), "rgb(51, 102, 204)", "rgb");
        Equal(Text(0x33, 0x66, 0xCC, ColorForm.Hsl), "hsl(220, 60%, 50%)", "hsl");
        Equal(Text(0x33, 0x66, 0xCC, ColorForm.CSharp), "Color.FromRgb(51, 102, 204)", "C#");
        Equal(Text(255, 0, 0, ColorForm.Oklch), "oklch(62.8% 0.258 29.2)", "oklch red");
        Equal(Text(255, 255, 255, ColorForm.Oklch), "oklch(100.0% 0.000 0.0)", "oklch white");
        Equal(Text(255, 0, 1, ColorForm.Hsl), "hsl(0, 100%, 50%)", "hsl red wraps");
        Equal(Text(0, 0, 0, ColorForm.Hsl), "hsl(0, 0%, 0%)", "hsl black");
        var white = ColorMath.Contrast(new(255, 255, 255));
        Check(Math.Abs(white.White - 1) < 0.001 && Math.Abs(white.Black - 21) < 0.001, "contrast white on white");
        // #767676 is the well-known lightest gray that passes on white.
        Check(Math.Abs(ColorMath.Contrast(new(0x76, 0x76, 0x76)).White - 4.54) < 0.01, "contrast gray");
        Equal((ColorMath.Ratio(4.49), ColorMath.Ratio(21)), ("4.4", "21.0"), "ratio rounds down");
        Equal(new ColorPickerStore(true).Glance(DateTime.UtcNow).Caption, "#2F6FED", "sample color");
    }
}
