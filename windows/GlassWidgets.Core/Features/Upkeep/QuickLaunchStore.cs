namespace GlassWidgets.Features.Upkeep;

/// <summary>Starts an agent in a recent project, in a terminal or in the background.</summary>
public sealed class QuickLaunchStore : WidgetStore
{
    /// <param name="Attach">A background chat that can be opened.</param>
    public sealed record Message(string Text, bool Failed = false, string? Attach = null);

    public static string TitleOf(bool codex) => codex ? "Codex" : "Claude Code";

    public QuickLaunchStore(bool sample) : base(sample, "quickLaunch")
    {
        Codex = Load("codex", false);
        InBackground = Load("background", false);
        Folder = Load<string?>("folder", null);
        _picked = Folder != null;
        if (!sample) return;
        (HasClaude, HasCodex, CanBackground) = (true, true, true);
        (Folder, Recents) = (@"C:\code\storefront", [@"C:\code\storefront", @"C:\code\api-server"]);
        Draft = "Fix the flaky checkout test";
    }

    private bool _picked;

    // ---- What views read. UI thread.

    /// <summary>What's being typed. The view keeps this up to date.</summary>
    public string Draft { get; set; } = "";
    public bool Codex { get; private set; }
    public string? Folder { get; private set; }
    public List<string> Recents { get; private set; } = [];
    public bool InBackground { get; private set; }
    public Message? Note { get; private set; }
    public bool Starting { get; private set; }
    /// <summary>Null until looked for.</summary>
    public bool? HasClaude { get; private set; }
    public bool? HasCodex { get; private set; }
    public bool CanBackground { get; private set; }
    public string? Mode { get; private set; }

    public bool NothingInstalled => HasClaude == false && HasCodex == false;
    public bool UsesBackground => !Codex && InBackground && CanBackground;
    /// <summary>A terminal can open on an empty prompt; the background needs something to do.</summary>
    public bool CanStart => IsSample || (!Starting && Folder != null && HasClaude != null && !NothingInstalled && (!UsesBackground || Draft.Trim().Length > 0));
    public string Permission => Codex ? "Your Codex permissions" : Cli.PermissionText(Mode);

    public override TimeSpan Interval => TimeSpan.FromSeconds(120);

    public override async Task Refresh()
    {
        var (claude, codex) = (Shell.Which("claude"), Shell.Which("codex"));
        var background = claude != null && await Cli.HasBackground(claude);
        var folders = SessionIndex.Shared.RecentFolders();
        Publish(() =>
        {
            Settle(folders);
            (HasClaude, HasCodex, CanBackground, Recents) = (claude != null, codex != null, background, folders);
            if (Codex ? codex == null && claude != null : claude == null && codex != null) Codex = !Codex;
            ReadMode();
        });
    }

    /// <summary>
    /// Fills in the latest project until the person chooses one. Once shown it stays, or an agent busy elsewhere could
    /// change where the next one starts while they type.
    /// </summary>
    public void Settle(IReadOnlyList<string> folders)
    {
        if (_picked || folders.Count == 0 || (Folder != null && (Directory.Exists(Folder) || Draft.Length > 0 || Starting))) return;
        Folder = folders[0];
        Mode = Cli.UnknownMode;
    }

    private void ReadMode()
    {
        if (IsSample) return;
        var folder = Folder;
        Task.Run(() =>
        {
            var mode = Cli.ClaudeMode(folder);
            Publish(() => { if (Folder == folder) Mode = mode; });
        });
    }

    public override Glance Glance(DateTime now) => new("", NothingInstalled ? "get an agent first" : Folder is { } f ? $"start in {Words.Cut(Folders.Name(f), 13)}" : "start an agent", Art: new Art.Icon("send"));

    // ---- Choosing. UI thread.

    public void Pick(bool codex) => Publish(() => { Codex = codex; Save("codex", codex); });
    public void SetBackground(bool on) => Publish(() => { InBackground = on; Save("background", on); });

    public void PickFolder(string folder)
    {
        if (IsSample) return;
        Publish(() => { (Folder, _picked, Note, Mode) = (folder, true, null, Cli.UnknownMode); Save("folder", folder); });
        ReadMode();
    }

    // ---- Starting

    /// <summary>Only ever called from the Start button or the Enter key.</summary>
    public void Begin()
    {
        if (IsSample || !CanStart || Folder is not { } folder) return;
        var (prompt, codex, background) = (Draft, Codex, UsesBackground);
        Publish(() => { Starting = true; Note = null; });
        Task.Run(async () =>
        {
            Message note;
            try { note = await Start(prompt.Trim(), codex, background, folder); }
            catch (Exception e) { Log.Error("quickLaunch", e); note = new("It didn't start", true); }
            Publish(() =>
            {
                Starting = false;
                if (!note.Failed)
                {
                    // Starting there is as good as choosing it.
                    if (folder == Folder) { _picked = true; Save("folder", folder); }
                    // Keep anything typed since.
                    if (Draft == prompt && note.Text != PasteIt) Draft = "";
                }
                Say(note);
            });
        });
    }

    private const string PasteIt = "Opened. Paste your prompt there";

    private static async Task<Message> Start(string words, bool codex, bool background, string folder)
    {
        if (!Directory.Exists(folder)) return new("That folder is gone", true);
        if (Shell.Which(codex ? "codex" : "claude") is not { } tool) return new($"{TitleOf(codex)} isn't installed", true);
        // Read again: the setting may have changed since the widget last looked.
        var permission = codex ? [] : Cli.PermissionArguments(Cli.ClaudeMode(folder));
        // Free text never goes through cmd, which is what runs an npm shim.
        var direct = Cli.Direct(tool);
        if (background)
        {
            if (direct == null) return new("This install only starts in a terminal", true);
            var reply = await Shell.Run(direct[0], [.. direct[1..], .. permission, "--bg", Cli.Argument(words)], folder, timeout: 60);
            if (reply is not { Ok: true })
            {
                var why = reply == null ? "" : reply.Err.Length > 0 ? reply.Err : reply.Out;
                return new(why.Contains("not trusted", StringComparison.OrdinalIgnoreCase) ? "Open this folder in Claude Code once first"
                    : reply?.TimedOut == true ? "Claude Code didn't answer" : SessionIndex.Clean(why) ?? "It didn't start", true);
            }
            return new("Working in the background", Attach: Cli.BackgroundId(reply.Out));
        }
        string[] prompt = words.Length > 0 && direct != null ? [Cli.TerminalArgument(words)] : [];
        if (!Pc.Now.Terminal(folder, [.. direct ?? [tool], .. permission, .. prompt])) return new("The terminal didn't open", true);
        return new(words.Length > 0 && direct == null ? PasteIt : "Opened in a terminal");
    }

    public void Attach(string id)
    {
        if (IsSample || Folder is not { } folder) return;
        Task.Run(() => { if (Shell.Which("claude") is { } tool) Pc.Now.Terminal(folder, [.. Cli.Direct(tool) ?? [tool], "attach", id]); });
    }

    private void Say(Message note)
    {
        Note = note;
        Task.Delay(TimeSpan.FromSeconds(note.Attach != null || note.Failed || note.Text == PasteIt ? 20 : 5)).ContinueWith(_ => Publish(() => { if (Note == note) Note = null; }), TaskScheduler.Default);
    }
}
