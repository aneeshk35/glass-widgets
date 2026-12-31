using System.Globalization;
using System.Text.Json;

namespace GlassWidgets.Features.Day;

/// <summary>
/// Now, and when the rain starts, from Open-Meteo. This free address is for non-commercial use only: a paid or
/// ad-supported release needs an Open-Meteo plan, whose address is https://customer-api.open-meteo.com with an `apikey`
/// parameter (https://open-meteo.com/en/pricing). The data is CC BY 4.0, credited in the options.
/// </summary>
public sealed class WeatherStore : WidgetStore
{
    private const string ForecastPage = "https://api.open-meteo.com/v1/forecast", CitiesPage = "https://geocoding-api.open-meteo.com/v1/search";
    public const string Website = "https://open-meteo.com/";

    /// <summary>Coordinates are kept, and sent, to two decimals (about 1 km).</summary>
    public sealed record Place
    {
        public string Name { get; init; } = "";
        public string Region { get; init; } = "";
        public double Latitude { get; init => field = Math.Round(value, 2, MidpointRounding.AwayFromZero); }
        public double Longitude { get; init => field = Math.Round(value, 2, MidpointRounding.AwayFromZero); }
    }

    public sealed record Hour(DateTime Time, double Celsius);
    /// <summary>Rain or snow in the 15 minutes that end at `End`.</summary>
    public sealed record Quarter(DateTime End, double Millimeters, int Code);
    public sealed record Forecast(DateTime Fetched, double Celsius, int Code, bool Day, double? High, double? Low, List<Hour> Hours, List<Quarter> Quarters, int UtcOffset);

    public enum Unit { Auto, Celsius, Fahrenheit }
    public enum Search { Idle, Searching, None, Failed, Found }

    public Place? Where { get; private set; }
    public Forecast? Latest { get; private set; }
    /// <summary>The last check didn't get through.</summary>
    public bool Failed { get; private set; }
    public Search Looking { get; private set; }
    public List<Place> Matches { get; private set; } = [];
    public Unit Degree { get; private set; }

    private int _search;

    public WeatherStore(bool sample) : base(sample, "weather")
    {
        if (!sample)
        {
            Where = Load<Place?>("place", null);
            Latest = Load<Forecast?>("forecast", null);
            Degree = Load("unit", Unit.Auto);
            return;
        }
        var now = DateTime.UtcNow;
        Where = new Place { Name = "Portland", Region = "Oregon, United States", Latitude = 45.52, Longitude = -122.68 };
        double[] hours = [11, 12, 13.5, 14.2, 14, 13, 11.8, 10.5, 9.6, 9, 8.6, 8.4];
        Latest = new(now, 11.4, 2, true, 14.2, 6.8, [.. hours.Select((c, i) => new Hour(now.AddHours(i), c))],
            [.. Enumerable.Range(0, 48).Select(i => new Quarter(now.AddSeconds(i * 900 + 600), i is >= 2 and <= 9 ? 0.4 : 0, 61))], (int)TimeZoneInfo.Local.GetUtcOffset(now).TotalSeconds);
    }

    public override TimeSpan Interval => TimeSpan.FromMinutes(Failed ? 3 : 15);
    public override TimeSpan GlanceInterval => TimeSpan.FromSeconds(60);

    protected override void ActiveChanged(bool active)
    {
        DaySystem.ClockChanged -= RefreshNow;
        if (!active) return;
        DaySystem.Watch();
        DaySystem.ClockChanged += RefreshNow;
        // "Rain in 25 min" is from before it was covered.
        Publish(() => { });
        // A place chosen while the widget was covered shouldn't wait for the timer.
        if (Where != null && Latest == null) RefreshNow();
    }

    private static string N(double v) => v.ToString("0.00", CultureInfo.InvariantCulture);

    public override async Task Refresh()
    {
        if (Where is not { } place) return;
        var reply = await Net.Send($"{ForecastPage}?latitude={N(place.Latitude)}&longitude={N(place.Longitude)}&current=temperature_2m,weather_code,is_day&daily=temperature_2m_max,temperature_2m_min"
            + "&hourly=temperature_2m&minutely_15=precipitation,weather_code&forecast_days=2&forecast_hours=13&forecast_minutely_15=49&timeformat=unixtime&timezone=auto", limit: 1 << 20);
        var fresh = reply is { Ok: true } ? Parse(reply.Json, DateTime.UtcNow) : null;
        Publish(() =>
        {
            if (Where != place) return;     // another city was chosen meanwhile
            if (fresh != null) { Latest = fresh; Save("forecast", fresh); }
            if (Failed == (fresh == null)) return;
            Failed = fresh == null;
            UpdateActive();
        });
    }

    // ---- Settings

    public void Choose(Place place)
    {
        if (IsSample) return;
        _search++;
        var same = place == Where;
        if (!same) { Save("place", place); Save<Forecast?>("forecast", null); }
        Publish(() =>
        {
            (Looking, Matches) = (Search.Idle, []);
            if (!same) (Where, Latest, Failed) = (place, null, false);
        });
        if (!same && Active) RefreshNow();
    }

    public void SetUnit(Unit u) { Save("unit", u); Publish(() => Degree = u); }

    /// <summary>Looks a city up by name. Only the newest search counts.</summary>
    public void Find(string city)
    {
        city = city.Trim();
        if (IsSample) return;
        var mine = ++_search;
        if (city.Length < 2) { Publish(() => (Looking, Matches) = (Search.Idle, [])); return; }
        if (city.Length > 100) city = city[..100];
        Publish(() => (Looking, Matches) = (Search.Searching, []));
        _ = Task.Run(async () =>
        {
            var language = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName is { Length: 2 } l and not "iv" ? l : "en";
            var reply = await Net.Send($"{CitiesPage}?name={Uri.EscapeDataString(city)}&count=3&language={language}&format=json", limit: 1 << 20);
            var places = reply is { Ok: true } && reply.Json.IsObject ? Places(reply.Json) : null;
            AppHost.Post(() => { if (mine == _search) Publish(() => (Looking, Matches) = (places == null ? Search.Failed : places.Count == 0 ? Search.None : Search.Found, places ?? [])); });
        });
    }

    /// <summary>The name in the field changed, so what was found for the old one goes.</summary>
    public void ClearSearch()
    {
        if (Looking is Search.Idle or Search.Searching) return;
        Publish(() => (Looking, Matches) = (Search.Idle, []));
    }

    // ---- Reading replies

    public static List<Place> Places(JsonElement reply) => [.. reply.Get("results").Items.Select(r =>
    {
        if (r.Get("name").Str is not { Length: > 0 } name || r.Get("latitude").Num is not { } lat || r.Get("longitude").Num is not { } lon || Math.Abs(lat) > 90 || Math.Abs(lon) > 180) return null;
        var region = new[] { r.Get("admin1").Str, r.Get("country").Str }.Where(p => !string.IsNullOrEmpty(p) && p != name);
        return new Place { Name = name, Region = string.Join(", ", region), Latitude = lat, Longitude = lon };
    }).OfType<Place>().Take(3)];

    public static Forecast? Parse(JsonElement reply, DateTime now)
    {
        var current = reply.Get("current");
        if (current.Get("temperature_2m").Num is not { } celsius || current.Get("weather_code").Num is not { } code) return null;
        List<double?> Column(string block, string name) => [.. reply.Get(block, name).Items.Select(v => v.Num).Take(200)];
        List<double?> days = Column("daily", "time"), highs = Column("daily", "temperature_2m_max"), lows = Column("daily", "temperature_2m_min");
        var seconds = (now - DateTime.UnixEpoch).TotalSeconds;
        var today = Math.Max(0, days.FindLastIndex(d => d <= seconds));
        var hours = Column("hourly", "time").Zip(Column("hourly", "temperature_2m")).Where(p => p.First != null && p.Second != null).Select(p => new Hour(DateTime.UnixEpoch.AddSeconds(p.First!.Value), p.Second!.Value)).ToList();
        List<double?> rain = Column("minutely_15", "precipitation"), codes = Column("minutely_15", "weather_code");
        var quarters = Column("minutely_15", "time").Select((t, i) => t is { } at && rain.ElementAtOrDefault(i) is { } mm ? new Quarter(DateTime.UnixEpoch.AddSeconds(at), mm, (int)(codes.ElementAtOrDefault(i) ?? 0)) : null).OfType<Quarter>().ToList();
        return new(now, celsius, (int)code, current.Get("is_day").Num != 0, highs.ElementAtOrDefault(today), lows.ElementAtOrDefault(today), hours, quarters, (int)(reply.Get("utc_offset_seconds").Num ?? 0));
    }

    // ---- Words

    /// <summary>The last good reading, while it still says something about now.</summary>
    public Forecast? Current(DateTime now) => Latest is { } f && Math.Abs((now - f.Fetched).TotalHours) < 6 ? f : null;

    /// <summary>"2h old", once the reading is noticeably old.</summary>
    public static string? Age(Forecast f, DateTime now) => (now - f.Fetched).TotalMinutes > 45 ? $"{DateText.Short(f.Fetched, now)} old" : null;

    /// <summary>Where people read the temperature in Fahrenheit.</summary>
    private static readonly HashSet<string> FahrenheitRegions = ["US", "PR", "GU", "VI", "AS", "MP", "UM", "BS", "BZ", "KY", "PW", "FM", "MH", "LR"];

    public string Degrees(double celsius) => Degrees(celsius, Degree == Unit.Fahrenheit || (Degree == Unit.Auto && FahrenheitRegions.Contains(RegionInfo.CurrentRegion.TwoLetterISORegionName)));
    public static string Degrees(double celsius, bool fahrenheit)
    {
        var whole = (int)Math.Round(fahrenheit ? celsius * 9 / 5 + 32 : celsius, MidpointRounding.AwayFromZero);
        return $"{(whole < 0 ? "\u2212" : "")}{Math.Abs(whole)}°";
    }

    /// <summary>"Rain in 25 min", "Rain stops in 40 min", "Snow at 4 PM", or null when it stays dry (or can't be told).</summary>
    public static string? Outlook(Forecast f, DateTime now, CultureInfo? culture = null)
    {
        var ahead = f.Quarters.Where(q => q.End > now).ToList();
        if (ahead.Count == 0) return null;
        // Less than this in 15 minutes is a few drops.
        static bool Wet(Quarter q) => q.Millimeters >= 0.1;
        // Short enough for a small widget with a time after it.
        static string Word(int code) => code switch { 56 or 57 or 66 or 67 => "Icy rain", (>= 71 and <= 77) or 85 or 86 => "Snow", 95 => "Storm", 96 or 99 => "Hail", _ => "Rain" };
        static int Rounded(double minutes) => Math.Max(5, (int)Math.Round(minutes / 5, MidpointRounding.AwayFromZero) * 5);
        // The time where the weather is, which may not be this PC's time zone.
        string At(DateTime utc) => DayClock.Hour(utc.AddSeconds(f.UtcOffset), TimeZoneInfo.Utc, culture);

        var first = ahead[0];
        if (Wet(first))
        {
            // One dry quarter is a gap, not the end.
            var stop = Enumerable.Range(0, ahead.Count).FirstOrDefault(i => !Wet(ahead[i]) && (i + 1 == ahead.Count || !Wet(ahead[i + 1])), -1);
            if (stop < 0) return $"{Word(first.Code)} for hours";
            var end = ahead[stop].End.AddMinutes(-15);
            var left = (end - now).TotalMinutes;
            return left > 120 ? $"{Word(first.Code)} until {At(end)}" : $"{Word(first.Code)} stops in {Rounded(left)} min";
        }
        if (ahead.Find(Wet) is not { } wet) return null;
        var start = wet.End.AddMinutes(-15);
        var minutes = (start - now).TotalMinutes;
        return minutes < 5 ? $"{Word(wet.Code)} any minute" : minutes <= 120 ? $"{Word(wet.Code)} in {Rounded(minutes)} min" : $"{Word(wet.Code)} at {At(start)}";
    }

    /// <summary>WMO weather codes, as listed at open-meteo.com/en/docs. The icon is a name from Icons.</summary>
    public static (string Name, string Icon) Condition(int code, bool day) => code switch
    {
        0 => ("Clear", day ? "sun" : "moon"),
        1 => ("Mostly clear", day ? "sun" : "moon"),
        2 => ("Partly cloudy", "cloudy"),
        3 => ("Cloudy", "cloud"),
        45 or 48 => ("Fog", "cloud"),
        51 or 53 or 55 => ("Drizzle", "rain"),
        56 or 57 or 66 or 67 => ("Freezing rain", "rain"),
        61 or 63 => ("Rain", "rain"),
        65 => ("Heavy rain", "rain"),
        71 or 73 or 75 or 77 => ("Snow", "snow"),
        80 or 81 => ("Showers", "rain"),
        82 => ("Heavy showers", "rain"),
        85 or 86 => ("Snow showers", "snow"),
        95 => ("Thunderstorm", "bolt"),
        96 or 99 => ("Hail", "snow"),
        _ => ("", "cloud"),
    };

    /// <summary>The next hours' temperatures, moved to sit just above the bottom of a line that starts at zero.</summary>
    public static List<double> Line(Forecast f, DateTime now)
    {
        var t = f.Hours.Where(h => h.Time > now.AddHours(-1)).Select(h => h.Celsius).ToList();
        if (t.Count < 3) return [];
        var (low, span) = (t.Min(), Math.Max(t.Max() - t.Min(), 4));
        return [.. t.Select(c => c - low + span * 0.25)];
    }

    public override Glance Glance(DateTime now)
    {
        if (Where == null) return new("", "add your city", Art: new Art.Icon("cloudy"));
        if (Current(now) is not { } f) return new("", Failed ? "no connection" : "one moment", Art: new Art.Icon("cloud"));
        var words = Outlook(f, now) ?? Condition(f.Code, f.Day).Name;
        return new(Degrees(f.Celsius), Age(f, now) ?? (words.Length > 0 ? char.ToLowerInvariant(words[0]) + words[1..] : DayText.Short(Where.Name)), Art: new Art.Line(Line(f, now)));
    }
}
