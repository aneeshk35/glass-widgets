using System.Text.Json;
using System.Text.Json.Serialization;

namespace GlassWidgets.Features.Upkeep;

/// <summary>
/// Runs queued prompts with `claude -p`, one at a time. Nothing runs until the person presses Start, and after a
/// relaunch the queue is always paused.
/// </summary>
public sealed class PromptQueueStore : WidgetStore
{
    /// <summary>NeedsOk answered, but steps were turned down, so what it was asked for may not be done.</summary>
    [JsonConverter(typeof(JsonStringEnumConverter<ItemState>))]
    public enum ItemState { Waiting, Running, Done, NeedsOk, Failed }

    /// <param name="Result">The first line of the answer, or what went wrong.</param>
    /// <param name="Refused">Tool calls Claude Code turned down because nobody was there to allow them.</param>
    /// <param name="Child">The Claude Code process, so one that outlives this app is recognized after a relaunch.</param>
    public sealed record Item(string Id, string Prompt, string Folder, ItemState State = ItemState.Waiting, string? Result = null, DateTime? Started = null, DateTime? Ended = null, int Refused = 0, string? Session = null, ProcId? Child = null)
    {
        [JsonIgnore] public bool Finished => State is not (ItemState.Waiting or ItemState.Running);
        [JsonIgnore] public bool Attention => State is ItemState.Failed or ItemState.NeedsOk;
        [JsonIgnore] public string Line => Prompt.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0) ?? Prompt;
        public static Item New(string prompt, string folder) => new(Guid.NewGuid().ToString("N"), prompt, folder);
    }

    /// <summary>What running one prompt came to.</summary>
    public sealed record Outcome(bool Ok, string? Line, int Refused = 0, string? Session = null);

    /// <summary>Runs Claude Code: program, arguments, folder, prompt. Tests bring a stand-in.</summary>
    public delegate Task<Shell.Output?> Runner(string tool, string[] arguments, string folder, string prompt);

    private const int KeepFinished = 12;
    private const string Unanswered = "Glass Widgets quit before it answered";

    private readonly Runner _run;
    private readonly string? _trustFile, _tool;
    private bool _stopping, _ours;
    private ProcId? _child;

    public PromptQueueStore(bool sample, Runner? run = null, string? tool = null, string? trustFile = null) : base(sample, "promptQueue")
    {
        (_run, _tool, _trustFile) = (run ?? Launch, tool, trustFile);
        if (sample)
        {
            var (now, folder) = (DateTime.UtcNow, @"C:\code\storefront");
            (Installed, Going, Folder) = (true, true, folder);
            Items = [new("1", "Add tests for the cart totals", folder, ItemState.Running, Started: now.AddSeconds(-260)), new("2", "Tidy up the README", folder), new("3", "Find unused CSS", folder),
                new("4", "List slow database queries", folder, ItemState.Done, "Three queries take over 200 ms.", now.AddSeconds(-900), now.AddSeconds(-300))];
            return;
        }
        Folder = Load<string?>("folder", null);
        Items = AfterRelaunch(Load<List<Item>>("items", []), Pc.Now.IsAlive);
        // Without this app nobody would read its answer.
        AppDomain.CurrentDomain.ProcessExit += (_, _) => { if (_ours && _child is { } c) Pc.Now.EndTree(c); };
    }

    // ---- What views read. UI thread.

    public List<Item> Items { get; private set; } = [];
    /// <summary>Start was pressed: the next one begins when this one ends.</summary>
    public bool Going { get; private set; }
    public string? Folder { get; private set; }
    public List<string> Recents { get; private set; } = [];
    public bool? Installed { get; private set; }
    public string? Mode { get; private set; }
    public string? Problem { get; private set; }
    /// <summary>A folder Claude Code doesn't trust yet, so nothing starts there.</summary>
    public string? Untrusted { get; private set; }

    public Item? Running => Items.FirstOrDefault(i => i.State == ItemState.Running);
    public List<Item> Waiting => [.. Items.Where(i => i.State == ItemState.Waiting)];
    public List<Item> Finished => [.. Items.Where(i => i.Finished).OrderByDescending(i => i.Ended ?? DateTime.MinValue)];
    /// <summary>The ones that need the person come right after the running one: they're why the queue stopped.</summary>
    public List<Item> Listed => [.. Items.Where(i => i.State == ItemState.Running), .. Finished.Where(i => i.Attention), .. Waiting, .. Finished.Where(i => i.State == ItemState.Done)];
    /// <summary>Left over from before a crash: still working, but its answer can't be read any more.</summary>
    public bool Outside => !_ours && Running?.Child != null;
    public bool Stopping => _stopping;

    /// <summary>Whatever ran when the app quit was cut off, unless the app crashed and its agent works on.</summary>
    public static List<Item> AfterRelaunch(List<Item> items, Func<ProcId, bool> alive) =>
        [.. items.Select(i => i.State == ItemState.Running && !(i.Child is { } c && alive(c)) ? i with { State = ItemState.Failed, Result = Unanswered, Ended = null, Child = null } : i)];

    // ---- Refreshing

    public override TimeSpan Interval => TimeSpan.FromSeconds(Outside ? 5 : 120);
    public override bool RunsWhenCovered => Going || Running != null;

    protected override void ActiveChanged(bool active)
    {
        // Removed from the desktop: finish what's running, start nothing new.
        if (!active && !Kinds.Any(AppHost.IsOn)) Publish(() => Going = false);
    }

    public override Task Refresh()
    {
        if (Outside && Running is { Child: { } child } item && !Pc.Now.IsAlive(child)) Publish(() => { if (Outside && Running?.Id == item.Id) End(item.Id, new(false, Unanswered)); });
        var found = (_tool ?? Shell.Which("claude")) != null;
        var folders = SessionIndex.Shared.RecentFolders();
        var next = Waiting.FirstOrDefault()?.Folder ?? Folder ?? folders.FirstOrDefault();
        var mode = Cli.ClaudeMode(next);
        var held = Untrusted;
        var solved = held != null && Obstacle([held], Trusted()) == null;
        Publish(() =>
        {
            if (solved && Untrusted == held) Untrusted = null;
            (Installed, Recents, Mode) = (found, folders, mode);
            Folder ??= folders.FirstOrDefault();
        });
        return Task.CompletedTask;
    }

    private HashSet<string> Trusted() => Cli.TrustedFolders(_trustFile);

    /// <summary>
    /// `claude -p` never asks whether a folder is trusted, and an untrusted project's own hooks could run with nobody
    /// watching. So nothing starts in a folder the person hasn't trusted themselves.
    /// </summary>
    public static string? Obstacle(IEnumerable<string> folders, HashSet<string> trusted) => folders.FirstOrDefault(f => Directory.Exists(f) && !Cli.IsTrusted(f, trusted));

    public override Glance Glance(DateTime now)
    {
        int waiting = Waiting.Count, done = Items.Count(i => i.State == ItemState.Done), failed = Items.Count(i => i.State == ItemState.Failed), skipped = Items.Count(i => i.State == ItemState.NeedsOk);
        if (Running != null) return new($"{waiting + 1}", $"{done} done, 1 running", Art: new Art.Dots(done, done + waiting + 1));
        if (Untrusted != null && waiting > 0) return new("", "folder not trusted yet", Art: new Art.Icon("warning"), Alert: true);
        if (failed > 0) return new("", failed == 1 ? "a prompt failed" : $"{failed} prompts failed", Art: new Art.Icon("warning"), Alert: true);
        if (skipped > 0) return new("", skipped == 1 ? "a prompt needs you" : $"{skipped} prompts need you", Art: new Art.Icon("warning"), Alert: true);
        if (waiting > 0) return new($"{waiting}", "ready to start", Art: new Art.Dots(0, waiting));
        if (done > 0) return new("", done == 1 ? "1 prompt done" : $"{done} prompts done", Art: new Art.Icon("check"));
        return new("", "queue is empty", Art: new Art.Icon("play"));
    }

    // ---- Editing. UI thread.

    public void PickFolder(string folder)
    {
        if (IsSample) return;
        Publish(() => { (Folder, Untrusted, Mode) = (folder, null, Cli.UnknownMode); Save("folder", folder); });
        RefreshNow();
        // Say so now, not once Start is pressed.
        Task.Run(() => { if (Obstacle([folder], Trusted()) != null) Publish(() => { if (Folder == folder) Untrusted = folder; }); });
    }

    public bool Add(string text)
    {
        text = text.Trim();
        if (IsSample || text.Length == 0 || Folder is not { } folder) return false;
        Set([.. Items, Item.New(text, folder)]);
        Next();
        return true;
    }

    public void Remove(Item item) { if (Items.Any(i => i.Id == item.Id && i.State != ItemState.Running)) Set([.. Items.Where(i => i.Id != item.Id)]); }
    public void ClearFinished() => Set([.. Items.Where(i => !i.Finished)]);

    /// <summary>Back into the line, at the front.</summary>
    public void Retry(Item item)
    {
        if (!Items.Any(i => i.Id == item.Id && i.State == ItemState.Failed)) return;
        List<Item> list = [.. Items.Where(i => i.Id != item.Id)];
        var at = list.FindIndex(i => i.State == ItemState.Waiting);
        list.Insert(at < 0 ? list.Count : at, Item.New(item.Prompt, item.Folder));
        Set(list);
    }

    public void Move(Item item, int step) => Set(Moved(Items, item.Id, step));

    /// <summary>Swaps a waiting prompt with the next waiting one in that direction.</summary>
    public static List<Item> Moved(List<Item> items, string id, int step)
    {
        var waiting = Enumerable.Range(0, items.Count).Where(i => items[i].State == ItemState.Waiting).ToList();
        var at = waiting.FindIndex(i => items[i].Id == id);
        if (at < 0 || at + step < 0 || at + step >= waiting.Count) return items;
        List<Item> moved = [.. items];
        (moved[waiting[at]], moved[waiting[at + step]]) = (moved[waiting[at + step]], moved[waiting[at]]);
        return moved;
    }

    private void Change(string id, Func<Item, Item> change) => Set([.. Items.Select(i => i.Id == id ? change(i) : i)]);

    private void Set(List<Item> items)
    {
        if (IsSample) return;
        Publish(() =>
        {
            Items = items;
            if (Problem != null && !Items.Any(i => i.Attention)) Problem = null;
            if (Untrusted is { } u && u != Folder && !Waiting.Any(i => i.Folder == u)) Untrusted = null;
            var old = Finished.Skip(KeepFinished).Select(i => i.Id).ToHashSet();
            if (old.Count > 0) Items = [.. Items.Where(i => !old.Contains(i.Id))];
            Save("items", Items);
        });
    }

    // ---- Running. UI thread, apart from what's in Task.Run.

    public void Begin()
    {
        if (IsSample || Running != null || Waiting.Count == 0) return;
        Publish(() => { Problem = Untrusted = null; Going = true; });
        UpdateActive();
        Next(checkAll: true);
    }

    /// <summary>The one that's running finishes; nothing new starts.</summary>
    public void Pause() { if (!IsSample && Going) { Publish(() => Going = false); UpdateActive(); } }

    /// <summary>Takes back a pause while the running one is still at it.</summary>
    public void Resume() { if (!IsSample && !Going && Running != null && !Outside && !_stopping) { Publish(() => Going = true); UpdateActive(); } }

    /// <summary>Ends the running prompt now, with the commands it started.</summary>
    public void StopNow()
    {
        if (IsSample || Running is not { } item) return;
        Publish(() => Going = false);
        Publish(() => _stopping = true);
        // Not found yet: it's ended as soon as it is.
        if ((_ours ? _child : item.Child) is { } child) EndNow(child);
    }

    private void EndNow(ProcId child) => Task.Run(() =>
    {
        if (!Pc.Now.EndTree(child)) Publish(() => { _stopping = false; Problem = "It couldn't be stopped"; });
        else RefreshNow();
    });

    private void Next(bool checkAll = false)
    {
        if (!Going || Running != null || _ours) return;
        if (Items.FirstOrDefault(i => i.State == ItemState.Waiting) is not { } item) { Publish(() => Going = false); UpdateActive(); return; }
        List<string> folders = [item.Folder, .. checkAll ? Waiting.Select(i => i.Folder) : []];
        Change(item.Id, i => i with { State = ItemState.Running, Started = DateTime.UtcNow });
        Task.Run(async () =>
        {
            try { await Run(item, folders); }
            catch (Exception e) { Log.Error("promptQueue", e); Publish(() => End(item.Id, new(false, "Claude Code didn't start"))); }
        });
    }

    /// <summary>The prompt goes in through standard input, so it can't be taken for an option or a command.</summary>
    public static string[] Arguments(string? mode) => ["-p", "--output-format", "json", .. Cli.PermissionArguments(mode)];

    private async Task Run(Item item, List<string> folders)
    {
        if ((_tool ?? Shell.Which("claude")) is not { } tool) { Publish(() => End(item.Id, new(false, "Claude Code isn't installed"))); return; }
        if (!Directory.Exists(item.Folder)) { Publish(() => End(item.Id, new(false, $"The folder {Folders.Name(item.Folder)} is gone"))); return; }
        var arguments = Arguments(Cli.ClaudeMode(item.Folder));
        // Last, so it's true at the moment the agent starts.
        var blocked = Obstacle(folders, Trusted());
        var go = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Publish(() =>
        {
            // Paused, stopped or removed while it was being prepared.
            var ready = blocked == null && Going && Running?.Id == item.Id;
            if (ready) _ours = true;
            else
            {
                if (blocked != null) (Going, Untrusted) = (false, blocked);
                // There's nothing left to stop, and it mustn't end the next one that starts.
                _stopping = false;
                Change(item.Id, i => i with { State = ItemState.Waiting, Started = null });
                UpdateActive();
            }
            go.SetResult(ready);
        });
        if (!await go.Task) return;
        var before = DateTime.UtcNow;
        var work = _run(tool, arguments, item.Folder, item.Prompt);
        // Shell.Run doesn't say which process it started, so look for it: this app's own newest agent.
        for (var i = 0; !work.IsCompleted; i++)
        {
            if (FindChild(before) is { } child)
            {
                Publish(() =>
                {
                    if (!_ours || Running?.Id != item.Id) return;
                    _child = child;
                    Change(item.Id, x => x with { Child = child });
                    if (_stopping) EndNow(child);
                });
                break;
            }
            await Task.WhenAny(work, Task.Delay(i < 40 ? 250 : 5000));
        }
        var output = await work;
        Publish(() =>
        {
            _child = null;
            _ours = false;
            End(item.Id, output == null ? new(false, "Claude Code didn't start") : OutcomeOf(output.Status, output.Out, output.Err));
        });
    }

    private static ProcId? FindChild(DateTime after)
    {
        var tree = new ProcTree(Pc.Now.Processes());
        return tree.All.FirstOrDefault(p => p.Id.Pid == Environment.ProcessId) is not { } me ? null
            : tree.Children(me).Where(c => c.Id.Started >= after.AddSeconds(-1) && c.Name.ToLowerInvariant() is "claude" or "node" or "cmd" && Pc.Now.CommandLine(c.Id).Contains("--output-format")).Select(c => (ProcId?)c.Id).LastOrDefault();
    }

    /// <summary>A prompt may work for hours. The limit only catches one that never ends.</summary>
    private static Task<Shell.Output?> Launch(string tool, string[] arguments, string folder, string prompt)
    {
        // Left over when this app itself was started from inside an agent.
        var clear = new[] { "CLAUDECODE", "CLAUDE_CODE_ENTRYPOINT", "CLAUDE_CODE_SESSION_ID" }.Where(k => Environment.GetEnvironmentVariable(k) != null).ToDictionary(k => k, _ => "");
        return Shell.Run(tool, arguments, folder, clear, prompt, timeout: 12 * 3600, limit: 8 << 20);
    }

    /// <summary>`--output-format json` prints one result object, or a list ending in one when "verbose" is on.</summary>
    public static Outcome OutcomeOf(int status, string output, string error)
    {
        var json = J.Parse(output);
        var result = json.IsObject ? json : json.Items.LastOrDefault(e => e.Get("type").Words == "result");
        var text = Words.FirstLine(result.Get("result").Words, 200);
        var session = result.Get("session_id").Words;
        var refused = result.Get("permission_denials").Items.Count();
        if (status == 0 && result.IsObject && result.Get("is_error").Bool != true && (result.Get("subtype").Words ?? "success") == "success") return new(true, text ?? "Done", refused, session);
        var why = text ?? Words.FirstLine(error, 200) ?? (result.IsObject ? null : Words.FirstLine(output.Length > 400 ? output[..400] : output, 200));
        return new(false, why ?? (status == 0 ? "No answer came back" : "Claude Code stopped with an error"), refused, session);
    }

    private void End(string id, Outcome outcome)
    {
        var stopped = _stopping && !outcome.Ok;
        _stopping = false;
        if (!outcome.Ok || outcome.Refused > 0)
        {
            // The next prompt may build on work that wasn't done, so the person decides.
            Going = false;
            if (!stopped) Problem = outcome.Ok ? "A step needs your OK" : "Stopped: a prompt failed";
        }
        Change(id, i => i with
        {
            State = !outcome.Ok ? ItemState.Failed : outcome.Refused > 0 ? ItemState.NeedsOk : ItemState.Done, Child = null, Result = stopped ? "You stopped it" : outcome.Line,
            Refused = outcome.Refused, Session = outcome.Session, Ended = DateTime.UtcNow,
        });
        Next();
        UpdateActive();
    }

    // ---- Opening

    /// <summary>Opens a terminal in the untrusted folder, where Claude Code asks its own question.</summary>
    public void OpenUntrusted()
    {
        if (IsSample || Untrusted is not { } folder) return;
        Task.Run(() => { if (Shell.Which("claude") is { } tool) Pc.Now.Terminal(folder, Cli.Direct(tool) ?? [tool]); });
    }

    /// <summary>Opens the finished chat in a terminal.</summary>
    public void Open(Item item)
    {
        if (IsSample || item.Session is not { } session) return;
        Task.Run(() =>
        {
            var why = Cli.Open(new PastChat(session, false, "", item.Folder, DateTime.UtcNow));
            Publish(() =>
            {
                if (why != null) { Problem = why; return; }
                // It's in the person's hands now.
                if (item.State == ItemState.NeedsOk) Change(item.Id, i => i with { State = ItemState.Done });
            });
        });
    }
}
