namespace GlassWidgets;

public enum Category { Ai, Models, Code, School, ThisPc, Everyday, OtherComputer }

/// <summary>Something a widget needs before it can show everything, for the badge on its card.</summary>
public sealed record Need(string Id, string Title, CommandTool? NeededTool = null, ServiceKey? NeededKey = null)
{
    public static readonly Need SignIn = new("signIn", "Sign in for limits");
    public static readonly Need PairedComputer = new("paired", "Needs a paired computer");
    public static readonly Need CalendarLink = new("calendar", "Needs your calendar's link");
    public static readonly Need Place = new("place", "Choose your city");
    public static readonly Need AgentHook = new("hook", "Needs a one-time hook");
    public static readonly Need School = new("school", "Connect your school");
    public static Need Tool(CommandTool t) => new("tool." + t.Id, $"Needs {t.Title}", NeededTool: t);
    public static Need Key(ServiceKey k) => new("key." + k.Id, $"Needs {(k.Title[0] is 'O' or 'A' or 'x' ? "an" : "a")} {k.Title} key", NeededKey: k);
}

/// <summary>What the gallery, the menus and the layout need to know about a widget. The id is saved in settings, so never
/// rename one; it's the same as on the Mac.</summary>
public sealed record WidgetSpec(string Id, string Title, string Summary, Category Category, bool Wide, params Need[] Needs)
{
    public int Columns => Wide ? 2 : 1;
}

public static class WidgetCatalog
{
    public static string TitleOf(Category c) => c switch
    {
        Category.Ai => "AI agents", Category.Models => "Models and money", Category.Code => "Code and shipping", Category.School => "School",
        Category.ThisPc => "This PC", Category.Everyday => "Everyday", _ => "Your other computer",
    };

    public static readonly WidgetSpec[] All =
    [
        new("aiMonitor", "AI activity", "Claude Code and Codex sessions that are working or waiting for you", Category.Ai, true),
        new("tasks", "Tasks", "Downloads in progress and Claude Code or Codex sessions", Category.Ai, true),
        new("vitals", "System vitals", "CPU, memory and disk", Category.ThisPc, false),
        new("network", "Network", "Live download and upload speed", Category.ThisPc, false),
        new("batteries", "Batteries", "Your PC and connected Bluetooth devices", Category.ThisPc, false),
        new("clipboard", "Clipboard bridge", "Send what you copied to your other computer", Category.OtherComputer, true, Need.PairedComputer),
        new("dropShelf", "Drop shelf", "Drop files here to send them to your other computer", Category.OtherComputer, false, Need.PairedComputer),
        new("peerStatus", "Other computer", "CPU, memory and battery of your other computer", Category.OtherComputer, false, Need.PairedComputer),
        new("nowPlaying", "Now playing", "What's playing in Spotify, your browser or any other player", Category.Everyday, true),
        new("quickCapture", "Quick capture", "Type a thought and press Enter", Category.Everyday, true),
        new("aiLimits", "AI limits", "How much of your AI usage is left, and when it resets", Category.Ai, true, Need.SignIn),
        new("approvalInbox", "Approval Inbox", "Agents waiting on you, with allow and deny", Category.Ai, true, Need.Tool(CommandTool.Claude), Need.AgentHook),
        new("doneNeedsReview", "Done, Needs Review", "Finished agent work you haven't looked at yet", Category.Ai, true),
        new("agentPlan", "Agent Progress", "What step each agent is on", Category.Ai, true),
        new("contextGauge", "Context Gauge", "How full each session's context is", Category.Ai, true),
        new("cacheCountdown", "Cache Countdown", "Time left before a session's prompt cache goes cold", Category.Ai, false),
        new("aiSpend", "AI Spend Today", "What today's agent work would cost at API prices", Category.Models, true),
        new("runawayAlarm", "Runaway Alarm", "Agents that look stuck or are burning tokens", Category.Ai, false),
        new("quickLaunch", "Quick Launch Agent", "Start an agent in a recent project", Category.Ai, true, Need.Tool(CommandTool.Claude)),
        new("promptQueue", "Prompt Queue", "Prompts lined up to run one after another", Category.Ai, true, Need.Tool(CommandTool.Claude)),
        new("promptShelf", "Prompt Shelf", "Your saved prompts and slash commands", Category.Ai, true),
        new("sessionFinder", "Session Finder", "Recent agent chats, ready to resume", Category.Ai, true),
        new("agentKeepAwake", "Agent Keep-Awake", "Keeps your PC awake while agents work", Category.Ai, false),
        new("mcpHealth", "MCP Health", "Which agent tools are connected or failing", Category.Ai, false, Need.Tool(CommandTool.Claude)),
        new("agentJanitor", "Agent Janitor", "Leftover processes from closed agent sessions", Category.Ai, false),
        new("liveDiff", "Live Diff Meter", "Lines agents have added and removed", Category.Ai, true),
        new("processKiller", "Process Killer", "What's eating your CPU and memory", Category.ThisPc, true),
        new("pullRequests", "PRs That Need You", "Reviews, failed checks and PRs ready to merge", Category.Code, true, Need.Tool(CommandTool.Gh)),
        new("ciRadar", "CI Radar", "Builds running on your branches", Category.Code, true, Need.Tool(CommandTool.Gh)),
        new("nextTicket", "Next Ticket", "Your assigned issues, most important first", Category.Code, true, Need.Tool(CommandTool.Gh)),
        new("deployBoard", "Deploy Board", "Latest deploy of each project", Category.Code, true, Need.Key(ServiceKey.Vercel)),
        new("errorPulse", "Error Pulse", "New and rising errors in your live app", Category.Code, true, Need.Key(ServiceKey.Sentry)),
        new("localhost", "Localhost Board", "Dev servers running on this PC", Category.Code, true),
        new("worktrees", "Worktree Board", "Every git worktree and which are safe to delete", Category.Code, true),
        new("unpushed", "Unpushed Work", "Projects with work you haven't pushed", Category.Code, true),
        new("containers", "Container Deck", "Docker containers and their health", Category.Code, true, Need.Tool(CommandTool.Docker)),
        new("myCommand", "My Command", "The output of any command you choose", Category.Code, false),
        new("actionButtons", "Action Buttons", "Your own buttons for scripts, programs and links", Category.Everyday, true),
        new("aiStatus", "AI Status Board", "Whether Claude, OpenAI, Cursor, Grok or GitHub is down", Category.Models, false),
        new("providerBills", "Provider Bills", "What your API keys have cost this month", Category.Models, true, Need.Key(ServiceKey.OpenRouter)),
        new("creditsLeft", "Credits Left", "Prepaid balance at each AI provider", Category.Models, false, Need.Key(ServiceKey.OpenRouter)),
        new("modelBoard", "Model Board", "New AI models, prices and shutdowns", Category.Models, true),
        new("tokenCounter", "Token Counter", "Tokens and price for any text or file", Category.Models, true),
        new("localModels", "Local Models", "Which local models are in memory", Category.Models, false, Need.Tool(CommandTool.Ollama)),
        new("llmPulse", "Production LLM Pulse", "Your live AI app's last hour", Category.Models, true, Need.Key(ServiceKey.Langfuse)),
        new("nextMeeting", "Next Meeting", "A countdown to your next call, from your calendar's private link", Category.Everyday, true, Need.CalendarLink),
        new("focusSession", "Focus Session", "A timer ring for one task", Category.Everyday, false),
        new("multiTimer", "Multi Timer", "Several named countdowns at once", Category.Everyday, true),
        new("timeZones", "Team Time Zones", "Your teammates' local time", Category.Everyday, true),
        new("clock", "Clock and Calendar", "The time and a small month view", Category.Everyday, false),
        new("screenshots", "Screenshot Tray", "Recent screenshots, ready to drag", Category.Everyday, true),
        new("clipHistory", "Clipboard History", "Recent copies, with a pinned row", Category.Everyday, true),
        new("colorPicker", "Color Picker", "Pick any color on screen and copy it", Category.Everyday, false),
        new("audioSwitcher", "Audio Switcher", "Switch speaker and mic in one click", Category.ThisPc, true),
        new("onAir", "On Air", "A clear light when your mic or camera is live", Category.ThisPc, false),
        new("weather", "Weather", "Now, and when the rain starts", Category.Everyday, false, Need.Place),
        new("cloudContext", "Cloud Context", "Which cloud accounts are active", Category.Code, false),
        new("remoteBox", "Remote Box", "GPU, memory and disk on your servers", Category.Code, true),
        new("connection", "Connection Check", "Whether your internet is really OK", Category.ThisPc, false),
        new("diskRescue", "Disk Space Rescue", "Free space, and big folders you can rebuild", Category.ThisPc, true),
        new("schoolWork", "Schoolwork", "What's due, what's missing and your grades, from Home Access Center and Google Classroom", Category.School, true, Need.School),
        new("blockDeck", "BlockDeck", "The wallpaper that's on in BlockDeck, with next, rain and Hide all", Category.Everyday, true),
    ];

    private static readonly Dictionary<string, WidgetSpec> ById = All.ToDictionary(s => s.Id);
    public static WidgetSpec? Find(string id) => ById.GetValueOrDefault(id);
}
