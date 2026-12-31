using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using GlassWidgets.Features.Day;
using Search = GlassWidgets.Features.Day.WeatherStore.Search;

namespace GlassWidgets.Windows.Features.Day;

internal sealed class WeatherView(WeatherStore store) : FeatureView<WeatherStore>(store)
{
    protected override TimeSpan? Tick => Store.IsSample || Store.Where == null ? null : TimeSpan.FromMinutes(1);

    protected override UIElement Build()
    {
        if (Store.Where is not { } place) return Setup();
        var now = DateTime.UtcNow;
        var header = W.HeaderNamed(place.Name, "place");
        if (Store.Current(now) is not { } f)
            return W.Frame(header, Store.Failed ? W.Hint("Couldn't get the weather. Check your connection.", "Try again", Store.RefreshNow) : W.Hint("Getting the weather"));

        var (name, icon) = WeatherStore.Condition(f.Code, f.Day);
        var degrees = Ui.Text(Store.Degrees(f.Celsius), 36, null, FontWeights.Normal, Ui.Display);
        degrees.LineHeight = 44;
        degrees.LineStackingStrategy = LineStackingStrategy.BlockLineHeight;
        var sky = Icons.Make(icon, 24);
        if (name.Length > 0) { sky.ToolTip = name; System.Windows.Automation.AutomationProperties.SetName(sky, name); }
        var top = W.Split(DayUi.Shrink(degrees), sky);
        top.Height = 44;
        var words = WeatherStore.Outlook(f, now) ?? name;
        var body = W.Stack(0, top, words.Length > 0 ? DayUi.Shrink(W.Strong(words)) : null, DayUi.Shrink(W.Quiet(Detail(f, now))));
        var line = W.SparkLine(WeatherStore.Line(f, now), 1.3);
        (line.Height, line.Margin) = (24, new Thickness(0, 4, 0, 0));
        body.VerticalAlignment = VerticalAlignment.Top;
        return W.Frame(header, DayUi.Dock(null, line, body), 3);
    }

    private string Detail(WeatherStore.Forecast f, DateTime now)
    {
        if (WeatherStore.Age(f, now) is { } age) return Store.Failed ? $"No connection, {age}" : age;
        return string.Join(", ", new[] { f.High is { } h ? $"High {Store.Degrees(h)}" : null, f.Low is { } l ? $"low {Store.Degrees(l)}" : null }.OfType<string>());
    }

    private UIElement Setup()
    {
        var field = Keep("city", () =>
        {
            var f = W.Field("Your city", Store.Find);
            f.MaxLength = 100;
            f.TextChanged += (_, _) => Store.ClearSearch();
            return f;
        });
        var all = W.Stack(4, field);
        foreach (var e in WeatherCities.Results(Store, () => field.Text = "")) all.Children.Add(e);
        if (Store.Looking == Search.Idle) all.Children.Add(WeatherCities.Hint("Type a city and press Enter to see its weather."));
        return W.Frame(W.Header("weather"), all);
    }
}

/// <summary>What a search for a city found, for the widget and its options.</summary>
internal static class WeatherCities
{
    public static TextBlock Hint(string text) { var t = W.Wrapped(text, 10.5, Ui.Secondary); t.Margin = new Thickness(0, 4, 0, 0); return t; }

    public static IEnumerable<UIElement> Results(WeatherStore store, Action chosen) => store.Looking switch
    {
        Search.Searching => [Hint("Looking")],
        Search.None => [Hint("No city by that name.")],
        Search.Failed => [Hint("Couldn't search. Check your connection.")],
        Search.Found => store.Matches.Select(p => W.Row(p.Name, p.Region, onClick: () => { store.Choose(p); chosen(); }, tip: p.Region.Length > 0 ? $"{p.Name}, {p.Region}" : p.Name)),
        _ => [],
    };
}

internal static class WeatherOptions
{
    private static string _city = "";

    public static UIElement Make(WeatherStore store)
    {
        var field = O.Field("Type a city, press Enter", _city, t => { _city = t; store.ClearSearch(); }, store.Find);
        field.MaxLength = 100;
        var place = Ui.Text(store.Where is not { } w ? "Nothing yet" : w.Region.Length == 0 ? w.Name : $"{w.Name}, {w.Region}", 12.5, Ui.Secondary);
        place.MaxWidth = 230;
        return O.Stack(
            O.Setting("Showing", null, place),
            W.Stack(4, field, new LivePart(store, () => W.Stack(4, [.. WeatherCities.Results(store, () => { _city = ""; field.Text = ""; })]))),
            O.Pick("Temperature", [(WeatherStore.Unit.Auto, "Same as this PC"), (WeatherStore.Unit.Celsius, "Celsius"), (WeatherStore.Unit.Fahrenheit, "Fahrenheit")], store.Degree, store.SetUnit),
            O.Note("The city you type goes to Open-Meteo to find it. For the forecast, only a position rounded to about 1 km is sent. Rain times are most precise in North America and Central Europe, and estimated from the hourly forecast elsewhere."),
            O.Link("Weather data by Open-Meteo.com", () => OpenIn.Url(WeatherStore.Website)));
    }
}
