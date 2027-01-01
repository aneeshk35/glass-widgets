using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace GlassWidgets.Windows;

/// <summary>Icons by name, from the icon font that comes with Windows (Fluent on 11, MDL2 on 10; same codes), and two drawn here that it doesn't have.</summary>
internal static class Icons
{
    public static readonly FontFamily Family = new("Segoe Fluent Icons, Segoe MDL2 Assets");

    public static readonly Dictionary<string, char> Codes = new()
    {
        ["wifi"] = '\uE701', ["bluetooth"] = '\uE702', ["plug"] = '\uE703', ["sun"] = '\uE706', ["moon"] = '\uE708', ["pin"] = '\uE718', ["unpin"] = '\uE77A',
        ["edit"] = '\uE70F', ["plus"] = '\uE710', ["x"] = '\uE711', ["more"] = '\uE712', ["gear"] = '\uE713', ["video"] = '\uE714', ["mail"] = '\uE715',
        ["people"] = '\uE716', ["phone"] = '\uE717', ["stop"] = '\uE71A', ["link"] = '\uE71B', ["filter"] = '\uE71C', ["apps"] = '\uE71D', ["zoom"] = '\uE71E',
        ["mic"] = '\uE720', ["search"] = '\uE721', ["camera"] = '\uE722', ["attach"] = '\uE723', ["send"] = '\uE724', ["refresh"] = '\uE72C', ["share"] = '\uE72D',
        ["lock"] = '\uE72E', ["unlock"] = '\uE785', ["star"] = '\uE734', ["starFill"] = '\uE735', ["minus"] = '\uE738', ["box"] = '\uE739', ["boxChecked"] = '\uE73A',
        ["check"] = '\uE73E', ["up"] = '\uE74A', ["down"] = '\uE74B', ["trash"] = '\uE74D', ["save"] = '\uE74E', ["mute"] = '\uE74F', ["cloud"] = '\uE753',
        ["terminal"] = '\uE756', ["keyboard"] = '\uE765', ["volume"] = '\uE767', ["play"] = '\uE768', ["pause"] = '\uE769', ["next"] = '\uE893', ["previous"] = '\uE892',
        ["chevronLeft"] = '\uE76B', ["chevronRight"] = '\uE76C', ["chevronDown"] = '\uE70D', ["chevronUp"] = '\uE70E', ["computer"] = '\uE770', ["devices"] = '\uE772',
        ["globe"] = '\uE774', ["person"] = '\uE77B', ["paste"] = '\uE77F', ["error"] = '\uE783', ["calendar"] = '\uE787', ["megaphone"] = '\uE789', ["palette"] = '\uE790',
        ["undo"] = '\uE7A7', ["package"] = '\uE7B8', ["warning"] = '\uE7BA', ["school"] = '\uE7BE', ["flag"] = '\uE7C1', ["page"] = '\uE7C3', ["power"] = '\uE7E8',
        ["screen"] = '\uE7F4', ["speaker"] = '\uE7F5', ["headphones"] = '\uE7F6', ["home"] = '\uE80F', ["history"] = '\uE81C', ["place"] = '\uE81D', ["clock"] = '\uE823',
        ["bank"] = '\uE825', ["folderOpen"] = '\uE838', ["ethernet"] = '\uE839', ["battery"] = '\uE83F', ["heart"] = '\uEB51', ["bulb"] = '\uEA80', ["document"] = '\uE8A5',
        ["open"] = '\uE8A7', ["folder"] = '\uE8B7', ["picture"] = '\uE8B9', ["message"] = '\uE8BD', ["card"] = '\uE8C7', ["copy"] = '\uE8C8', ["cut"] = '\uE8C6',
        ["music"] = '\uE8D6', ["file"] = '\uE8E5', ["tag"] = '\uE8EC', ["calculator"] = '\uE8EF', ["library"] = '\uE8F1', ["list"] = '\uE8FD', ["download"] = '\uE896',
        ["upload"] = '\uE898', ["eye"] = '\uE890', ["sync"] = '\uE895', ["question"] = '\uE897', ["switch"] = '\uE8AB', ["stopwatch"] = '\uE916', ["code"] = '\uE943',
        ["bolt"] = '\uE945', ["info"] = '\uE946', ["chip"] = '\uE950', ["health"] = '\uE95E', ["network"] = '\uE968', ["mouse"] = '\uE962', ["chart"] = '\uE9D2',
        ["pulse"] = '\uE9D9', ["shield"] = '\uEA18', ["puzzle"] = '\uEA86', ["bell"] = '\uEA8F', ["robot"] = '\uE99A', ["bug"] = '\uEBE8', ["gauge"] = '\uEC4A',
        ["tools"] = '\uEC7A', ["disk"] = '\uEDA2', ["server"] = '\uE977', ["checklist"] = '\uE9D5', ["eyedropper"] = '\uEF3C', ["branch"] = '\uE8AB', ["rocket"] = '\uE724',
        ["database"] = '\uE964', ["signedOut"] = '\uE8F8', ["cloudy"] = '\uE753', ["layers"] = '\uE81E', ["shuffle"] = '\uE8B1', ["hide"] = '\uED1A', ["dot"] = '\uE915', ["circle"] = '\uEA3A',
    };

    /// <summary>Drawn on a 16 by 16 square, with lines as thin as the font's.</summary>
    private static readonly Dictionary<string, Geometry> Drawn = new()
    {
        ["rain"] = Frozen(Geometry.Parse("M4.6,9.6 A3.1,3.1 0 0 1 4.3,3.5 A4,4 0 0 1 11.7,4.3 A2.7,2.7 0 0 1 11.8,9.6 Z M5.3,11.6 L4.4,14 M8.5,11.6 L7.6,14 M11.7,11.6 L10.8,14")),
        ["snow"] = Snowflake(),
    };

    public static IEnumerable<string> All => Codes.Keys.Concat(Drawn.Keys);

    private static Geometry Snowflake()
    {
        var all = new GeometryGroup();
        for (var turn = 0; turn < 360; turn += 60)
        {
            var arm = Geometry.Parse("M8,8 L8,1.4 M6.2,2.5 L8,4.3 L9.8,2.5").Clone();
            arm.Transform = new RotateTransform(turn, 8, 8);
            all.Children.Add(arm);
        }
        return Frozen(all);
    }

    private static Geometry Frozen(Geometry g) { if (g.CanFreeze) g.Freeze(); return g; }

    /// <summary>The icon each widget wears in its header, on its card and in the menus.</summary>
    public static string Of(string kind) => kind switch
    {
        "aiMonitor" => "robot", "aiLimits" => "gauge", "tasks" => "checklist", "vitals" => "chip", "network" => "network", "batteries" => "battery",
        "clipboard" => "paste", "dropShelf" => "upload", "peerStatus" => "devices", "nowPlaying" => "music", "quickCapture" => "edit",
        "approvalInbox" => "shield", "doneNeedsReview" => "eye", "agentPlan" => "list", "contextGauge" => "gauge", "cacheCountdown" => "stopwatch", "aiSpend" => "card",
        "runawayAlarm" => "warning", "quickLaunch" => "send", "promptQueue" => "play", "promptShelf" => "library", "sessionFinder" => "search", "agentKeepAwake" => "sun",
        "mcpHealth" => "plug", "agentJanitor" => "trash", "liveDiff" => "code", "processKiller" => "bolt", "pullRequests" => "branch", "ciRadar" => "sync",
        "nextTicket" => "tag", "deployBoard" => "package", "errorPulse" => "bug", "localhost" => "server", "worktrees" => "folder", "unpushed" => "cloud",
        "containers" => "package", "myCommand" => "terminal", "actionButtons" => "apps", "aiStatus" => "health", "providerBills" => "card", "creditsLeft" => "bank",
        "modelBoard" => "star", "tokenCounter" => "calculator", "localModels" => "database", "llmPulse" => "pulse", "nextMeeting" => "video", "focusSession" => "bell",
        "multiTimer" => "stopwatch", "timeZones" => "globe", "clock" => "clock", "screenshots" => "picture", "clipHistory" => "paste", "colorPicker" => "eyedropper",
        "audioSwitcher" => "speaker", "onAir" => "mic", "weather" => "cloudy", "cloudContext" => "cloud", "remoteBox" => "server", "connection" => "wifi",
        "diskRescue" => "disk", "schoolWork" => "school", "blockDeck" => "layers", _ => "apps",
    };

    public static FrameworkElement Make(string name, double size = 12, Brush? color = null) => Drawn.TryGetValue(name, out var shape) ? new Viewbox
    {
        Width = size, Height = size, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center,
        Child = new Canvas
        {
            Width = 16, Height = 16,
            Children = { new System.Windows.Shapes.Path { Data = shape, Stroke = color ?? Ui.Primary, StrokeThickness = 1, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round, StrokeLineJoin = PenLineJoin.Round } },
        },
    } : new TextBlock
    {
        Text = Codes.TryGetValue(name, out var c) ? c.ToString() : "", FontFamily = Family, FontSize = size, Foreground = color ?? Ui.Primary,
        VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center, FontWeight = FontWeights.Normal,
    };
}
