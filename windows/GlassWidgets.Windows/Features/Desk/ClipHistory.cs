using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using GlassWidgets.Features.Desk;

namespace GlassWidgets.Windows.Features.Desk;

/// <summary>
/// What was copied lately. Off until the person starts it, and wiped when the widget is taken off the desktop. Copies
/// are only in memory, unless the person asks to have them remembered; then words (never pictures) are saved encrypted.
/// </summary>
internal sealed class ClipHistoryStore : WidgetStore
{
    private readonly ClipList _list = new();
    private readonly Dictionary<Guid, ImageSource> _pictures = [];

    public IReadOnlyList<ClipItem> Items => _list.Items;
    public bool Started { get; private set; }
    public bool Paused { get; private set; }
    public bool Remembers { get; private set; }
    public ClipForget Forget { get; private set; } = ClipForget.Day;
    /// <summary>Windows wouldn't tell this app about copies.</summary>
    public bool Deaf { get; private set; }
    public string? Problem { get; private set; }

    /// <summary>A window nobody sees: Windows tells windows, not programs, that something was copied.</summary>
    private HwndSource? _ear;
    /// <summary>The clipboard as it was when we last looked or wrote to it. That copy isn't news.</summary>
    private uint _known;
    /// <summary>Goes up on every stop, pause and wipe, so a copy that was still being read is dropped.</summary>
    private int _turn;
    private bool _restored;
    /// <summary>There may be a file to remove once copies aren't to be remembered.</summary>
    private bool _filed = true;

    public ClipHistoryStore(bool sample) : base(sample, "clipHistory")
    {
        if (sample) { LoadSample(); return; }
        Started = Load("started", false);
        Paused = Load("paused", false);
        Remembers = Load("remembers", false);
        Forget = Load("forget", ClipForget.Day);
    }

    /// <summary>Copies are made in other windows, which cover this one.</summary>
    public override bool RunsWhenCovered => Started;
    /// <summary>Only for forgetting old copies: new ones are announced by Windows.</summary>
    public override TimeSpan Interval => Started ? TimeSpan.FromSeconds(60) : Never;

    // ---- Switching. UI thread.

    public void Begin()
    {
        if (IsSample) return;
        (Started, Paused) = (true, false);
        Save("started", true);
        Save("paused", false);
        UpdateActive();
        // Its options can be open without the widget: nothing is kept until it's on the desktop.
        Listen(Active);
        Publish(() => { });
        RefreshNow();
    }

    public void SetPaused(bool paused)
    {
        if (IsSample) return;
        Paused = paused;
        Save("paused", paused);
        Listen(!paused && Active);
        Publish(() => { });
    }

    public void SetForget(ClipForget forget)
    {
        Forget = forget;
        Save("forget", forget);
        Edit(() => _list.Prune(forget, DateTime.UtcNow));
    }

    public void SetRemembers(bool remembers)
    {
        Remembers = remembers;
        Save("remembers", remembers);
        if (remembers) _restored = true;    // what's here now is the truth; nothing older comes back
        Edit(() => { });
    }

    protected override void ActiveChanged(bool active)
    {
        if (active) { if (Started && !Paused) Listen(true); return; }
        Listen(false);
        // Taken off the desktop: nothing it kept stays behind.
        if (!AppHost.IsOn("clipHistory") && Started)
        {
            (Started, Paused, Remembers) = (false, false, false);
            foreach (var key in new[] { "started", "paused", "remembers" }) Save(key, false);
            Edit(() => _list.Clear(pinnedToo: true));
        }
    }

    private void Listen(bool on)
    {
        _turn++;
        // One that Windows turned away is made anew.
        if (!on || Deaf || AppPaths.IsTemporary)
        {
            if (_ear is { } old) { DeskNative.RemoveClipboardFormatListener(old.Handle); old.Dispose(); }
            (_ear, Deaf) = (null, false);
        }
        if (!on || AppPaths.IsTemporary) return;
        // Whatever was copied before now wasn't meant for this list.
        _known = DeskNative.GetClipboardSequenceNumber();
        if (_ear != null) return;
        _ear = new HwndSource(new HwndSourceParameters("Glass Widgets clipboard") { ParentWindow = new IntPtr(-3), WindowStyle = 0, Width = 0, Height = 0 });
        _ear.AddHook(Heard);
        Deaf = !DeskNative.AddClipboardFormatListener(_ear.Handle);
    }

    private IntPtr Heard(IntPtr hwnd, int msg, IntPtr w, IntPtr l, ref bool handled)
    {
        if (msg != DeskNative.WM_CLIPBOARDUPDATE) return IntPtr.Zero;
        handled = true;
        var number = DeskNative.GetClipboardSequenceNumber();
        if (number == _known || Paused || !Started) return IntPtr.Zero;
        _known = number;
        // Who made the copy has to be asked now: a moment later another window may be in front.
        uint[] programs = [ProcessOf(DeskNative.GetClipboardOwner()), ProcessOf(Native.GetForegroundWindow())];
        var turn = _turn;
        _ = Task.Run(async () =>
        {
            try
            {
                // Some programs put their formats on one by one.
                await Task.Delay(120);
                if (ClipReader.Read(number, programs) is { } item) Publish(() => { if (_turn == turn) Edit(() => _list.Add(item)); });
            }
            catch (Exception e) { Log.Error("ClipHistory", e); }
        });
        return IntPtr.Zero;
    }

    private static uint ProcessOf(IntPtr window) { uint id = 0; if (window != IntPtr.Zero) DeskNative.GetWindowThreadProcessId(window, out id); return id; }

    // ---- The list. UI thread.

    /// <summary>Changes the list, redraws, and saves it if it's to be remembered.</summary>
    private void Edit(Action change)
    {
        Publish(change);
        foreach (var gone in _pictures.Keys.Where(k => _list.Find(k) == null).ToList()) _pictures.Remove(gone);
        // Before the saved copies are back, saving would throw them away.
        if (Remembers && _restored) ClipFile.Save(_list.Items);
        else if (!Remembers && _filed) ClipFile.Save(null);
        _filed = Remembers;
    }

    public override Task Refresh()
    {
        if (Started && Remembers && !_restored)
        {
            var kept = ClipFile.Read();
            Publish(() =>
            {
                if (_restored || !Remembers) return;
                _restored = true;
                Edit(() => { _list.Restore(kept); _list.Prune(Forget, DateTime.UtcNow); });
            });
        }
        else Publish(() => { if (_list.Items.Any(i => !i.Pinned && DateTime.UtcNow - i.Date >= ClipRules.Time(Forget))) Edit(() => _list.Prune(Forget, DateTime.UtcNow)); });
        return Task.CompletedTask;
    }

    public void TogglePin(ClipItem i) { if (!IsSample) Edit(() => _list.TogglePin(i.Id)); }
    public void Remove(ClipItem i) { if (!IsSample) Edit(() => _list.Remove(i.Id)); }
    public void Clear(bool pinnedToo) { if (!IsSample) { _turn++; if (pinnedToo) _restored = true; Edit(() => _list.Clear(pinnedToo)); } }

    /// <summary>Puts an item back on the clipboard. True when that worked.</summary>
    public async Task<bool> Copy(ClipItem item)
    {
        if (IsSample) return false;
        var data = new DataObject();
        try
        {
            switch (item.Kind)
            {
                case ClipKind.Picture:
                    var png = item.Png ?? [];
                    if (await Task.Run(() => DeskImages.Read(png, 0)) is not { } image) return false;
                    data.SetImage(image);
                    // For programs that understand it, with see-through parts intact.
                    data.SetData("PNG", new MemoryStream(png));
                    break;
                case ClipKind.Files:
                    var files = item.Text.Split('\n');
                    // Looking at a drive that's gone can take a while.
                    var there = await Task.Run(() => files.Where(Path.Exists).ToArray()).WaitAsync(TimeSpan.FromSeconds(5));
                    if (there.Length == 0) { Tell(files.Length == 1 ? "That file is gone" : "Those files are gone"); return false; }
                    var list = new System.Collections.Specialized.StringCollection();
                    list.AddRange(there);
                    data.SetFileDropList(list);
                    break;
                default: data.SetText(item.Text); break;
            }
            Clipboard.SetDataObject(data, true);
        }
        catch (Exception e) when (e is System.Runtime.InteropServices.ExternalException or TimeoutException or OutOfMemoryException) { Tell("Couldn't copy it. Try again."); return false; }
        // Our own copy isn't a new one.
        _known = DeskNative.GetClipboardSequenceNumber();
        Edit(() => _list.MoveToTop(item.Id, DateTime.UtcNow));
        return true;
    }

    private void Tell(string problem)
    {
        Publish(() => Problem = problem);
        W.Later(4, () => Publish(() => { if (Problem == problem) Problem = null; }));
    }

    /// <summary>A small version of a copied picture, made once.</summary>
    public ImageSource? Picture(ClipItem i)
    {
        if (i.Png == null) return null;
        if (_pictures.TryGetValue(i.Id, out var made)) return made;
        // Already read once to get here, and at this size it's quick.
        return DeskImages.Read(i.Png, 64) is { } small ? _pictures[i.Id] = small : null;
    }

    // ---- Simple look

    public override Glance Glance(DateTime now)
    {
        if (!Started) return new("", "not started", Art: new Art.Icon("paste"));
        if (Paused) return new("", "paused", Art: new Art.Icon("pause"));
        if (Deaf) return new("", "can't see copies", Art: new Art.Icon("warning"));
        if (Items.Count == 0) return new("", "nothing copied yet", Art: new Art.Icon("paste"));
        // What was copied stays out of a widget anyone can glance at.
        return new($"{Items.Count}", Items.Count == 1 ? "copy kept" : "copies kept", Art: new Art.Dots((int)Math.Ceiling(Math.Min(Items.Count, ClipRules.Items) * 10.0 / ClipRules.Items), 10));
    }

    private void LoadSample()
    {
        Started = true;
        var now = DateTime.UtcNow;
        ClipItem Item(ClipKind kind, string text, double minutes, bool pinned = false) => new(kind, text, now.AddMinutes(-minutes)) { Pinned = pinned };
        _list.Restore(
        [
            Item(ClipKind.Text, "Thanks, Thursday at 3 works for me", 0),
            Item(ClipKind.Link, "https://learn.microsoft.com/windows/apps/design/", 6),
            Item(ClipKind.Text, "npm run build", 9),
            Item(ClipKind.Files, @"C:\Sample\Budget 2027.xlsx", 24),
            Item(ClipKind.Text, "Dear Maya, thank you for the lovely flowers", 41),
            Item(ClipKind.Text, "hello@example.com", 300, true),
            Item(ClipKind.Text, "Order 48-2210", 900, true),
        ]);
    }
}

/// <summary>The saved copies. Writing happens in the background, one at a time, and only the newest list is written.</summary>
internal static class ClipFile
{
    private static readonly Lock Gate = new(), Disk = new();
    private static int _newest;
    private static string FilePath => AppPaths.File("clipboard.bin");

    /// <summary>Null removes the file.</summary>
    public static void Save(IReadOnlyList<ClipItem>? items)
    {
        int turn;
        lock (Gate) turn = ++_newest;
        // The list is replaced, never changed, but its owner may go on editing: take what it is now.
        var copy = items?.ToList();
        _ = Task.Run(() =>
        {
            lock (Disk)
            {
                lock (Gate) if (turn != _newest) return;
                if (copy == null) { try { File.Delete(FilePath); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Log.Error("ClipHistory", e); } }
                else ClipList.Write(copy, FilePath, Secrets.Protector);
            }
        });
    }

    public static List<ClipItem> Read() { lock (Disk) return ClipList.Read(FilePath, Secrets.Protector); }
}

/// <summary>Reads the clipboard once, away from the UI thread: the program that copied may take its time to hand things over.</summary>
internal static class ClipReader
{
    private static readonly Lock OneAtATime = new();

    /// <summary>Null when the copy is private, of no kind we keep, or already replaced by another (`number` is the one meant).</summary>
    public static ClipItem? Read(uint number, uint[] programs)
    {
        lock (OneAtATime)
        {
            var names = programs.Where(p => p != 0).Distinct().SelectMany(NamesOf).ToList();
            if (!ClipRules.MayKeep(false, null, names) || !Open()) return null;
            List<string>? files = null;
            string? text = null;
            byte[]? png = null, dib = null;
            try
            {
                // With the clipboard open nobody else can change it, so this is still the copy that was announced.
                if (DeskNative.GetClipboardSequenceNumber() != number) return null;
                if (!Allowed()) return null;
                if (DeskNative.IsClipboardFormatAvailable(DeskNative.CF_HDROP)) files = DeskNative.ClipboardFiles(ClipRules.FilesAtOnce);
                else if (DeskNative.IsClipboardFormatAvailable(DeskNative.CF_UNICODETEXT))
                    text = DeskNative.ClipboardBytes(DeskNative.CF_UNICODETEXT, ClipRules.TextLength * 2L + 4096) is { } raw ? Words(raw) : null;
                else
                {
                    png = DeskNative.ClipboardBytes(DeskNative.RegisterClipboardFormatW("PNG"), ClipRules.Picture);
                    if (png == null) dib = DeskNative.ClipboardBytes(DeskNative.IsClipboardFormatAvailable(DeskNative.CF_DIB) ? DeskNative.CF_DIB : DeskNative.CF_DIBV5, ClipRules.RawPicture);
                }
            }
            finally { DeskNative.CloseClipboard(); }
            var now = DateTime.UtcNow;
            if (files != null) return new ClipItem(ClipKind.Files, string.Join('\n', files), now);
            if (text != null) return ClipRules.OfText(text, now);
            return Picture(png, dib, now);
        }
    }

    /// <summary>What the copy itself says about being kept.</summary>
    private static bool Allowed()
    {
        var marked = ClipRules.PrivateFormats.Any(f => DeskNative.IsClipboardFormatAvailable(DeskNative.RegisterClipboardFormatW(f)));
        var history = DeskNative.RegisterClipboardFormatW(ClipRules.HistoryFormat);
        uint? include = null;
        // There but unreadable counts as "no": better to lose a copy than to keep one that was private.
        if (DeskNative.IsClipboardFormatAvailable(history)) include = DeskNative.ClipboardBytes(history, 4096) is { Length: >= 4 } b ? BitConverter.ToUInt32(b) : 0;
        return ClipRules.MayKeep(marked, include, []);
    }

    private static bool Open()
    {
        // Another program often still has it open right after a copy.
        for (var i = 0; i < 12; i++) { if (DeskNative.OpenClipboard(IntPtr.Zero)) return true; Thread.Sleep(40); }
        return false;
    }

    private static string Words(byte[] raw)
    {
        var s = Encoding.Unicode.GetString(raw, 0, raw.Length & ~1);
        var end = s.IndexOf('\0');
        return end < 0 ? s : s[..end];
    }

    private static ClipItem? Picture(byte[]? png, byte[]? dib, DateTime now)
    {
        var image = png != null ? DeskImages.Read(png, 0) : dib != null && ClipRules.BmpFromDib(dib) is { } bmp ? DeskImages.Read(bmp, 0) : null;
        if (image == null) return null;
        png ??= DeskImages.Png(image);
        return png.Length > ClipRules.Picture ? null : new ClipItem(ClipKind.Picture, "", now) { Png = png, Width = image.PixelWidth, Height = image.PixelHeight };
    }

    private static IEnumerable<string> NamesOf(uint id)
    {
        try { using var p = Process.GetProcessById((int)id); return [p.ProcessName]; }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) { return []; }
    }
}

internal sealed class ClipHistoryView(ClipHistoryStore store) : FeatureView<ClipHistoryStore>(store)
{
    /// <summary>Under the header there's room for this many lines of 20.</summary>
    private const int Lines = 5, PinsShown = 3;
    private int _page;
    private bool _searching;
    private string _query = "";
    private Guid? _copied;

    protected override TimeSpan? Tick => Store.Started ? TimeSpan.FromSeconds(30) : null;

    protected override UIElement Build()
    {
        if (!Store.Started)
        {
            var forgets = Store.Remembers ? "" : ", and forgets them when you quit";
            return W.Frame(W.Header("clipHistory"), W.Hint($"Keeps your last {ClipRules.Items} copies on this PC{forgets}. Skips password managers.", "Start", Store.Begin));
        }
        if (Store.Deaf) return W.Frame(W.Header("clipHistory"), W.Hint("Windows isn't telling this app when you copy something.", "Try again", Store.Begin));
        var items = Store.Items;
        var pins = _searching ? [] : items.Where(i => i.Pinned).Take(PinsShown).ToList();
        var query = _query.Trim();
        var found = _searching && query.Length > 0
            ? items.Where(i => i.Title.Contains(query, StringComparison.CurrentCultureIgnoreCase) || i.Text.Contains(query, StringComparison.CurrentCultureIgnoreCase)).ToList()
            : items.Where(i => !pins.Contains(i)).ToList();
        var rows = Lines - (pins.Count > 0 ? 1 : 0) - (_searching ? 1 : 0);
        _page = Paging.Fix(_page, found.Count, rows);

        var lines = new List<UIElement?>();
        if (_searching) lines.Add(new Border { Height = 20, Child = Field });
        if (pins.Count > 0) lines.Add(Pins(pins));
        lines.AddRange(Paging.Slice(found, _page, rows).Select(Row));
        if (found.Count == 0) lines.Add(Quiet(pins.Count > 0));
        var body = W.Stack(2, [.. lines]);
        var all = new Grid();
        all.Children.Add(body);
        if (Store.Problem is { } problem) all.Children.Add(Note(problem));
        return W.Frame(Header(items, pins.Count > 0, Paging.Pages(found.Count, rows)), all, 6);
    }

    private FrameworkElement Header(IReadOnlyList<ClipItem> items, bool pins, int pages)
    {
        // Pinned copies stay, until they're all that's left.
        var onlyPins = items.All(i => i.Pinned);
        var clear = items.Count == 0 || _searching ? null
            : Confirm(onlyPins ? "clearPins" : "clear", "Clear", () => { Store.Clear(onlyPins); _page = 0; }, onlyPins ? "Clear pins?" : pins ? "Clear unpinned?" : "Clear all?");
        return W.Header("clipHistory", W.Line(0,
            DeskPieces.Pager(_page, pages, p => { _page = p; Rebuild(); }),
            W.IconButton(_searching ? "x" : "search", _searching ? "Close search" : "Search", Search, 10),
            W.IconButton(Store.Paused ? "play" : "pause", Store.Paused ? "Keep copies again" : "Pause", () => Store.SetPaused(!Store.Paused), 10)), clear);
    }

    private TextBox Field => Keep("search", () =>
    {
        var f = W.Field("Search your copies");
        f.TextChanged += (_, _) => { (_query, _page) = (f.Text, 0); Queue(); };
        return f;
    });

    private void Search()
    {
        _searching = !_searching;
        Field.Clear();
        (_query, _page) = ("", 0);
        Rebuild();
        if (!_searching || Window.GetWindow(this) is not GlassWindow window) return;
        window.AllowTyping(true);
        // Once it's in place.
        Dispatcher.BeginInvoke(() => Field.Focus(), System.Windows.Threading.DispatcherPriority.Input);
    }

    private TextBlock Quiet(bool pins)
    {
        var t = Ui.Text(_searching && _query.Trim().Length > 0 ? "Nothing you copied matches that." : Store.Paused ? "Paused. Nothing you copy is being kept." : pins ? "Your next copy shows up here." : "Copy something and it shows up here.", 12, Ui.Secondary);
        t.Margin = new Thickness(0, 6, 0, 0);
        return t;
    }

    private static Border Note(string text) => new()
    {
        Child = Ui.Text(text, 10.5, Ui.Alert), Background = new SolidColorBrush(Color.FromArgb(200, 0, 0, 0)), CornerRadius = new CornerRadius(10), Padding = new Thickness(10, 2, 10, 3),
        HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Bottom,
    };

    private Grid Pins(List<ClipItem> pins)
    {
        var row = new Grid { Height = 20 };
        for (var i = 0; i < PinsShown; i++)
        {
            row.ColumnDefinitions.Add(new ColumnDefinition());
            if (i >= pins.Count) continue;
            var item = pins[i];
            var inside = new DockPanel { VerticalAlignment = VerticalAlignment.Center };
            inside.Children.Add(W.IconButton("pin", "Unpin", () => Store.TogglePin(item), 8));
            var words = W.Flat(Ui.Text(_copied == item.Id ? "Copied" : item.Title, 10.5, null, FontWeights.SemiBold), () => Copy(item), "Copy again: " + item.Title);
            words.HorizontalContentAlignment = HorizontalAlignment.Left;
            words.ToolTip = "Click to copy again";
            inside.Children.Add(words);
            var chip = new Border { Child = inside, Background = Ui.Chip, CornerRadius = new CornerRadius(9), Height = 18, Padding = new Thickness(1, 0, 8, 0), Margin = new Thickness(i == 0 ? 0 : 6, 0, 0, 0) };
            Grid.SetColumn(chip, i);
            row.Children.Add(chip);
        }
        return row;
    }

    private FrameworkElement Row(ClipItem item)
    {
        Border? picture = null;
        if (item.Kind == ClipKind.Picture && Store.Picture(item) is { } image) { picture = DeskImages.Tile(image, 4, "picture", 9); (picture.Width, picture.Height) = (28, 18); }
        var tools = W.Line(0, W.IconButton("pin", item.Pinned ? "Unpin" : "Pin", () => Store.TogglePin(item), 9, item.Pinned), W.IconButton("x", "Forget this one", () => Store.Remove(item), 8.5));
        var row = W.Row(item.Title, mark: Mark.Of(item.Icon), strong: false, onClick: () => Copy(item), trailing: [picture, W.Number(_copied == item.Id ? "Copied" : DateText.Short(item.Date, DateTime.UtcNow)), tools]);
        row.ToolTip = "Click to copy again";
        return row;
    }

    private async void Copy(ClipItem item)
    {
        try
        {
            if (!await Store.Copy(item)) return;
            (_copied, _page) = (item.Id, 0);
            Queue();
            W.Later(1.5, () => { if (_copied == item.Id) { _copied = null; Queue(); } });
        }
        catch (Exception e) { Log.Error("ClipHistory", e); }
    }

    public static UIElement Options(ClipHistoryStore store)
    {
        DateTime? asked = null;
        Button? wipe = null;
        wipe = O.Button("Forget everything", () =>
        {
            var words = (TextBlock)wipe!.Content;
            if (asked is { } at && DateTime.UtcNow - at < TimeSpan.FromSeconds(4))
            {
                if (DateTime.UtcNow - at < TimeSpan.FromSeconds(0.7)) return;      // the second half of a double-click
                asked = null;
                store.Clear(pinnedToo: true);
                return;
            }
            asked = DateTime.UtcNow;
            words.Text = "Click again to forget everything";
            W.Later(4, () => words.Text = "Forget everything");
        }, enabled: store.Items.Count > 0);
        return O.Stack(
            O.Toggle("Keep what I copy", store.Started && !store.Paused, on => { if (!on) store.SetPaused(true); else if (store.Started) store.SetPaused(false); else store.Begin(); }),
            O.Pick("Forget after", Enum.GetValues<ClipForget>().Select(f => (f, ClipRules.Title(f))), store.Forget, store.SetForget),
            O.Toggle("Remember after quitting", store.Remembers, store.SetRemembers),
            O.Note(store.Remembers ? "Text, links and file names are saved in an encrypted file that only your account on this PC can open. Pictures aren't saved." : "Your copies, pinned ones too, are only in memory and are gone when Glass Widgets quits."),
            O.Note("Skipped: anything marked private, copies made in password manager apps, and pictures over 8 MB. A password copied from a browser or a web page can't be told apart, so pause first if you copy one."),
            wipe);
    }
}
