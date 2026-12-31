using System;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using GlassWidgets.Features.Models;

namespace GlassWidgets.Windows.Features.Models;

internal sealed class CreditsLeftView(CreditsLeftStore store) : FeatureView<CreditsLeftStore>(store)
{
    protected override TimeSpan? Tick => TimeSpan.FromMinutes(5);

    protected override UIElement Build()
    {
        var now = DateTime.UtcNow;
        var rows = Store.Rows;
        return W.Frame(W.Header("creditsLeft"), rows.Count switch
        {
            0 => Store.Loaded ? W.Hint("Add a key to see your prepaid balance.", "Add a key", M.OpenAccounts) : W.Hint("Checking"),
            1 when rows[0] is { Dollars: null, Problem: { } problem } && problem.NeedsYou() => W.Hint(problem.Sentence(CreditsLeftStore.Title(rows[0].Provider)), "Open Accounts", M.OpenAccounts),
            1 => Single(rows[0], now),
            _ => List(now),
        }, 6);
    }

    private UIElement Single(CreditRow r, DateTime now)
    {
        var words = W.Stack(3,
            r.Dollars is { } dollars ? M.Shrink(W.Number(CreditsLeftStore.Money(dollars), 30, r.Low(Store.Limit) ? Ui.Alert : Ui.Primary), 132, 40) : null,
            W.Strong(CreditsLeftStore.Title(r.Provider)),
            W.Wrapped(CreditsLeftStore.Line(r, now), 10.5, Ui.Secondary));
        var b = M.Middle(W.Flat(words, () => Open(r), CreditsLeftStore.Title(r.Provider)));
        b.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        return M.Tip(b, r.Problem?.Sentence(CreditsLeftStore.Title(r.Provider)) ?? $"Open {CreditsLeftStore.Title(r.Provider)} billing");
    }

    private UIElement List(DateTime now)
    {
        var rows = Store.Rows.Select(r => W.Row(CreditsLeftStore.Title(r.Provider), value: r.Dollars is { } d ? CreditsLeftStore.Money(d) : r.Problem?.Short() ?? "",
            alert: r.Low(Store.Limit) || (r.Dollars == null && r.Problem?.NeedsYou() == true), onClick: () => Open(r),
            tip: r.Problem?.Sentence(CreditsLeftStore.Title(r.Provider)) ?? $"{CreditsLeftStore.Title(r.Provider)}: {CreditsLeftStore.Outlook(r)}"));
        return M.Ends(W.Stack(Store.Rows.Count > 3 ? 0 : 3, [.. rows]), W.Wrapped(Store.Footer(now), 10.5, Ui.Secondary, 2));
    }

    private static void Open(CreditRow r)
    {
        if (r.Problem?.NeedsYou() == true) M.OpenAccounts(); else OpenIn.Url(CreditsLeftStore.Page(r.Provider));
    }

    public static UIElement Options(CreditsLeftStore store) => O.Stack(
        O.Pick("Light up under", CreditsLeftStore.Limits.Select(v => (v, "$" + v.ToString("F0", CultureInfo.InvariantCulture))), store.Limit, store.SetLimit),
        O.Note("It also lights up when less than 3 days are left. Your pace is learned on this PC from how the balance moves, and needs about half a day of readings."));
}
