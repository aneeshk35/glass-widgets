using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using GlassWidgets.Features.Models;

namespace GlassWidgets.Windows.Features.Models;

/// <summary>AI services, models, their prices and what they cost you.</summary>
internal sealed class ModelsGroup : IFeatureGroup
{
    public IEnumerable<Feature> Features { get; } =
    [
        Feature.Of("aiStatus", s => new AiStatusStore(s) { Draw = StatusDots.Ring }, s => new AiStatusView(s), AiStatusView.Options),
        Feature.Of("providerBills", s => new ProviderBillsStore(s), s => new ProviderBillsView(s), ProviderBillsView.Options),
        Feature.Of("creditsLeft", s => new CreditsLeftStore(s), s => new CreditsLeftView(s), CreditsLeftView.Options),
        Feature.Of("modelBoard", s => new ModelBoardStore(s), s => new ModelBoardView(s), ModelBoardView.Options),
        Feature.Of("tokenCounter", s => new TokenCounterStore(s), s => new TokenCounterView(s)),
        Feature.Of("localModels", s => new LocalModelsStore(s), s => new LocalModelsView(s), LocalModelsView.Options),
        Feature.Of("llmPulse", s => new LlmPulseStore(s), s => new LlmPulseView(s), LlmPulseView.Options),
    ];
}

/// <summary>Pieces shared by the widgets in this folder.</summary>
internal static class M
{
    public static void OpenAccounts() => App.ShowMain("accounts");

    /// <summary>Shrinks what's wider than `width` instead of cutting it. The height stays the same, so nothing below moves.</summary>
    public static Border Shrink(UIElement e, double width, double height) => new()
    {
        Height = height, MaxWidth = width, HorizontalAlignment = HorizontalAlignment.Left,
        Child = new Viewbox { Child = e, StretchDirection = StretchDirection.DownOnly, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center },
    };

    /// <summary>`top` from the top, `bottom` at the very bottom, and whatever is left between them.</summary>
    public static DockPanel Ends(UIElement top, FrameworkElement? bottom)
    {
        var d = new DockPanel { LastChildFill = true };
        if (bottom != null)
        {
            bottom.VerticalAlignment = VerticalAlignment.Bottom;
            DockPanel.SetDock(bottom, Dock.Bottom);
            d.Children.Add(bottom);
        }
        d.Children.Add(top);
        return d;
    }

    /// <summary>A value at the right edge of a column of its own, so the rows line up.</summary>
    public static TextBlock Cell(string text, double width, Brush? color = null, bool atLeast = false)
    {
        var t = W.Number(text, 10.5, color);
        t.TextAlignment = TextAlignment.Right;
        if (atLeast) t.MinWidth = width; else t.Width = width;
        return t;
    }

    public static T Tip<T>(T e, string? tip) where T : FrameworkElement { e.ToolTip = tip; return e; }

    /// <summary>In the middle from top to bottom.</summary>
    public static T Middle<T>(T e) where T : FrameworkElement { e.VerticalAlignment = VerticalAlignment.Center; return e; }
}
