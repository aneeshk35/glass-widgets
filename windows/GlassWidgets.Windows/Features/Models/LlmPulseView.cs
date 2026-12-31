using System;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using GlassWidgets.Features.Models;

namespace GlassWidgets.Windows.Features.Models;

internal sealed class LlmPulseView(LlmPulseStore store) : FeatureView<LlmPulseStore>(store)
{
    protected override TimeSpan? Tick => TimeSpan.FromMinutes(1);

    protected override UIElement Build()
    {
        var age = Store.Age(DateTime.UtcNow) is { } words
            ? M.Tip(Ui.Text(words, 10.5, Store.Problem?.NeedsYou() == true ? Ui.Alert : Ui.Secondary), Store.Problem?.Sentence("Langfuse") ?? "When these numbers were read") : null;
        return W.Frame(W.Header("llmPulse", age), Body());
    }

    private UIElement Body()
    {
        if (Store.HasKey == false) return W.Hint("Connect Langfuse to see your app's last hour: requests, errors, speed and cost.", "Add keys", M.OpenAccounts);
        if (Store.Hour is { } hour) return hour.Requests == 0 ? Quiet() : Full(hour);
        return Store.Problem switch
        {
            null => W.Hint("Reading the last hour"),
            ModelsProblem.Rejected => W.Hint("Langfuse refused the keys. Each region has its own, so check the server too.", "Open Accounts", M.OpenAccounts),
            { } p when p.NeedsYou() => W.Hint(p.Sentence("Langfuse"), "Open Accounts", M.OpenAccounts),
            { } p => W.Hint(p.Sentence("Langfuse"), p == ModelsProblem.Limited ? null : "Try again", Store.RefreshNow),
        };
    }

    private static UIElement Quiet() => M.Middle(W.Stack(3, W.Number("Quiet", 26, Ui.Primary), W.Quiet("No model calls in the hour before the last check.")));

    private UIElement Full(PulseHour hour)
    {
        var line = W.SparkLine(hour.Line);
        line.Height = 40;
        line.VerticalAlignment = VerticalAlignment.Bottom;
        line.Margin = new Thickness(16, 0, 0, 0);
        var count = W.Stack(0, M.Shrink(W.Number(LlmPulseStore.Count(hour.Requests), 30, Ui.Primary), 140, 40), W.Quiet("requests in an hour"));
        var top = new DockPanel { VerticalAlignment = VerticalAlignment.Top };
        top.Children.Add(count);
        top.Children.Add(line);
        return M.Ends(top, W.Columns(4,
            Stat("errors", LlmPulseStore.Rate(hour.ErrorRate), $"{LlmPulseStore.Count(hour.Errors)} of {LlmPulseStore.Count(hour.Requests)} failed", Store.ErrorsHigh),
            Stat("typical", LlmPulseStore.Seconds(hour.P50), "Half of the replies took less than this (p50)"),
            Stat("slowest 5%", LlmPulseStore.Seconds(hour.P95), "One reply in twenty took longer than this (p95)"),
            Stat("cost", Format.Money(hour.Cost), "What Langfuse worked out for this hour")));
    }

    private static UIElement Stat(string name, string value, string tip, bool alert = false) => M.Tip(W.Stack(0, W.Number(value, 14, alert ? Ui.Alert : Ui.Primary), W.Quiet(name)), tip);

    public static UIElement Options(LlmPulseStore store) => O.Stack(
        O.Pick("Check every", LlmPulseStore.Every.Select(m => (m, m == 60 ? "hour" : $"{m} minutes")), store.Choice.Minutes, m => store.SetChoice(store.Choice with { Minutes = m })),
        O.Pick("Light up when errors reach", LlmPulseStore.Alerts.Select(a => (a, Format.Percent(a))), store.Choice.ErrorAlert, a => store.SetChoice(store.Choice with { ErrorAlert = a })),
        O.Note("Each check asks Langfuse twice. Its free plan allows 100 questions a day, so 5 minutes only suits the paid plans."));
}
