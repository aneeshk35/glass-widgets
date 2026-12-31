using System;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using GlassWidgets.Features.Models;

namespace GlassWidgets.Windows.Features.Models;

internal sealed class ProviderBillsView(ProviderBillsStore store) : FeatureView<ProviderBillsStore>(store)
{
    protected override TimeSpan? Tick => TimeSpan.FromMinutes(5);

    protected override UIElement Build()
    {
        var now = DateTime.UtcNow;
        // The month the numbers are about, which for a few minutes can be the one that just ended.
        var month = ModelsCalendar.Date(Store.State.Month + "-01") ?? now;
        var header = W.Header("providerBills", W.Quiet(month.ToString("MMMM", CultureInfo.CurrentCulture)));
        if (Store.Rows.Count == 0)
            return W.Frame(header, Store.Loaded ? W.Hint("Add an API key to see what this month has cost so far.", "Add a key", M.OpenAccounts) : W.Hint("Adding up this month"));
        var body = new Grid();
        foreach (var width in new[] { new GridLength(116), new GridLength(18), new GridLength(1, GridUnitType.Star) }) body.ColumnDefinitions.Add(new ColumnDefinition { Width = width });
        body.Children.Add(Summary(now));
        var rows = W.Stack(4, [.. Store.Rows.Select(r => Row(r, now))]);
        rows.Margin = new Thickness(0, 6, 0, 0);
        Grid.SetColumn(rows, 2);
        body.Children.Add(rows);
        return W.Frame(header, body);
    }

    private UIElement Summary(DateTime now)
    {
        var top = new StackPanel();
        if (Store.Total is { } total) top.Children.Add(M.Shrink(W.Number(Format.Money(total), 28, Store.OverBudget ? Ui.Alert : Ui.Primary), 116, 38));
        else
        {
            var none = W.Strong(Store.Rows.Any(r => r.Problem != null) ? "Couldn't check" : "Nothing yet");
            none.Margin = new Thickness(0, 6, 0, 6);
            top.Children.Add(none);
        }
        if (Store.BudgetUsed is { } used && Store.Budget.Amount is { } amount)
        {
            top.Children.Add(Ui.Text((used >= 1 ? "over your " : "of your ") + ProviderBillsStore.Money(amount) + " budget", 10.5, Store.OverBudget ? Ui.Alert : Ui.Secondary));
            var bar = W.MeterBar(used, 3.5, Store.OverBudget ? Ui.Alert : null);
            bar.Margin = new Thickness(0, 5, 0, 5);
            top.Children.Add(bar);
            if (Store.Gap(now) is { } gap) top.Children.Add(W.Quiet(gap));
        }
        else if (Store.Total == null) top.Children.Add(W.Wrapped(Store.Caption(now), 10.5, Ui.Secondary, 5));
        else top.Children.Add(W.Quiet(Store.Caption(now)));
        if (Store.Total == null) return top;

        var bottom = new StackPanel();
        if (ProviderBillsStore.Daily(Store.State.History, now) is { Count: > 0 } bars)
        {
            var spark = W.SparkBars(bars);
            spark.Height = Store.BudgetUsed == null ? 24 : 16;
            bottom.Children.Add(M.Tip(spark, "Spending per day, as this PC saw it"));
        }
        if (Store.Pace(now) is { } pace)
        {
            var words = W.Quiet($"on pace for {ProviderBillsStore.Money(Math.Round(pace))}");
            words.Margin = new Thickness(0, 4, 0, 0);
            bottom.Children.Add(words);
        }
        return M.Ends(top, bottom);
    }

    private static FrameworkElement Row(BillRow r, DateTime now)
    {
        var yours = r.Problem?.NeedsYou() == true;
        return W.Row(ProviderBillsStore.Title(r.Provider), ProviderBillsStore.Detail(r, now), value: ProviderBillsStore.Value(r), alert: r.Cost == null && yours,
            onClick: () => { if (yours) M.OpenAccounts(); else OpenIn.Url(ProviderBillsStore.Page(r.Provider)); }, tip: ProviderBillsStore.Help(r));
    }

    public static UIElement Options(ProviderBillsStore store)
    {
        var warn = O.Pick("Light up at", new[] { 0.5, 0.8, 0.9, 1 }.Select(v => (v, Format.Percent(v))), store.Budget.WarnAt, v => store.SetBudget(store.Budget with { WarnAt = v }));
        void Follow() { warn.IsEnabled = store.Budget.Amount != null; warn.Opacity = warn.IsEnabled ? 1 : 0.4; }
        Follow();
        var amount = O.Field("None", store.Budget.Amount is { } a ? a.ToString(a == Math.Round(a) ? "F0" : "F2", CultureInfo.InvariantCulture) : "", text =>
        {
            store.SetBudget(store.Budget with { Amount = ProviderBillsStore.ParseBudget(text) });
            // The window doesn't redraw while someone types in it.
            Follow();
        });
        amount.Width = 90;
        return O.Stack(O.Setting("Monthly budget", null, W.Line(6, O.Text("$", 13), amount)), warn,
            O.Note("Months follow UTC, as the providers' bills do. The daily history stays on this PC."));
    }
}
