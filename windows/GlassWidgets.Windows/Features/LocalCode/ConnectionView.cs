using System;
using System.Windows;
using System.Windows.Controls;
using GlassWidgets.Features.LocalCode;

namespace GlassWidgets.Windows.Features.LocalCode;

internal sealed class ConnectionView(ConnectionStore store) : FeatureView<ConnectionStore>(store)
{
    protected override TimeSpan? Tick => Store.Test == ConnectionStore.TestStep.Done ? TimeSpan.FromSeconds(60) : null;

    protected override UIElement Build()
    {
        var button = Store.Test switch
        {
            ConnectionStore.TestStep.Hidden => W.IconButton("gauge", "Speed test", Store.AskSpeedTest),
            ConnectionStore.TestStep.Running => W.IconButton("stop", "Stop the speed test", Store.StopSpeedTest, 9),
            _ => W.IconButton("x", "Close the speed test", Store.CloseSpeedTest, 9),
        };
        var most = (ConnectionProbe.MostDown + ConnectionProbe.MostUp) / 1_000_000;
        UIElement body = Store.Test switch
        {
            ConnectionStore.TestStep.Asking => W.Hint($"Uses data: up to {most} MB, with Cloudflare's servers.", "Start test", Store.RunSpeedTest),
            ConnectionStore.TestStep.Running => Running(),
            ConnectionStore.TestStep.Done when Store.Speed is { } speed => Result(speed),
            ConnectionStore.TestStep.Failed => W.Hint("The speed test couldn't finish.", "Try again", Store.RunSpeedTest),
            _ => Status(Store.State),
        };
        return W.Frame(W.HeaderNamed("Connection", "wifi", button), body, 4);
    }

    private static DockPanel Status(ConnectionState s)
    {
        var all = new DockPanel { LastChildFill = true };
        var word = LocalParts.Fit(W.Number(s.Title, 23, s.Word == ConnectionWord.Good ? Ui.Primary : s.Word == ConnectionWord.Checking ? Ui.Secondary : Ui.Alert));
        var hasLine = s.Latency != null && s.Word is not (ConnectionWord.NoDns or ConnectionWord.SignIn);
        var top = W.Stack(1, word, W.Wrapped(ConnectionStore.Detail(s), 10.5, Ui.Secondary, hasLine ? 1 : 3));
        DockPanel.SetDock(top, Dock.Top);
        all.Children.Add(top);
        if (s.Word == ConnectionWord.SignIn)
        {
            var open = W.Chip("Open sign-in page", () => OpenIn.Url(ConnectionProbe.SignInUrl), prominent: true);
            open.VerticalAlignment = VerticalAlignment.Bottom;
            all.Children.Add(open);
        }
        else if (hasLine)
        {
            var lost = Ui.Text(s.Loss is { } l ? $"{Format.Percent(l)} lost" : "", 10.5, s.Loss >= 0.1 ? Ui.Alert : Ui.Secondary);
            lost.ToolTip = $"Of the last {s.Checks} checks";
            var foot = W.Split(lost, s.Vpn ? W.Quiet("VPN on") : null);
            foot.Margin = new Thickness(0, 4, 0, 0);
            DockPanel.SetDock(foot, Dock.Bottom);
            all.Children.Add(foot);
            var line = W.SparkLine(s.History);
            line.MaxHeight = 34;
            line.Margin = new Thickness(0, 4, 0, 0);
            line.VerticalAlignment = VerticalAlignment.Stretch;
            all.Children.Add(line);
        }
        else all.Children.Add(new Border());
        return all;
    }

    private static StackPanel Running()
    {
        var s = W.Stack(6, W.Line(7, W.PulsingDot(), W.Strong("Testing")), W.Quiet("About 20 seconds"));
        s.VerticalAlignment = VerticalAlignment.Center;
        return s;
    }

    private DockPanel Result(SpeedResult speed)
    {
        static StackPanel Rate(string icon, double bits, double size, bool main)
        {
            var (value, unit) = Format.Bits(bits / 8);
            var color = main ? Ui.Primary : Ui.Secondary;
            return W.Line(5, Icons.Make(icon, size * 0.55, color), W.Number(value, size, color), W.Quiet(unit));
        }
        var foot = W.Split(W.Chip("Test again", Store.ConfirmSpeedTest), W.Quiet(DateText.Short(speed.Date)));
        foot.ToolTip = $"The last test used {Format.Size(speed.Bytes)}";
        DockPanel.SetDock(foot, Dock.Bottom);
        var rates = W.Stack(2, Rate("down", speed.Down, 22, true), Rate("up", speed.Up, 15, false));
        rates.VerticalAlignment = VerticalAlignment.Center;
        var all = new DockPanel { LastChildFill = true };
        all.Children.Add(foot);
        all.Children.Add(rates);
        return all;
    }
}
