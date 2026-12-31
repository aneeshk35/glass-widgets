using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using GlassWidgets.Features.School;

namespace GlassWidgets.Windows.Features.School;

internal sealed class SchoolGroup : IFeatureGroup
{
    public IEnumerable<Feature> Features { get; } = [Feature.Of("schoolWork", s => new SchoolWorkStore(s), s => new SchoolWorkView(s), SchoolWorkOptions.Build)];
}

/// <summary>
/// Schoolwork from Home Access Center and Google Classroom, read with the sign-ins in the app's own window. Nothing is
/// read before the person connects it on the Accounts page. Checked every 10 minutes while the widget is on, which
/// usually keeps Home Access from signing the person out (most do so after about 20 quiet minutes).
/// </summary>
internal sealed class SchoolWorkStore : WidgetStore
{
    public static readonly int[] DayChoices = [3, 7, 14, 30], BackChoices = [0, 14, 30, 90];

    private readonly ISchoolSignIn _window = new SchoolWindow();
    private readonly SchoolWork _work;
    private readonly DateTime _madeAt = DateTime.UtcNow;
    private HashSet<string> _muted;

    public SchoolWorkStore(bool sample) : base(sample, "schoolWork")
    {
        _work = new SchoolWork(sample ? null : _window);
        ShowGrades = Load("showGrades", true);
        GradesInSimple = Load("gradesInSimple", false);
        ShowingGrades = Load("showingGrades", false);
        Days = Load("days", 7) is var days && DayChoices.Contains(days) ? days : 7;
        Back = Load("back", 0) is var back && BackChoices.Contains(back) ? back : 0;
        _muted = Load("muted", new HashSet<string>());
        LeftBehind = Load("leftBehind", false);
        if (sample) { _work.LoadSample(_madeAt); return; }
        _work.Start(LeftBehind);
        // Classroom is asked less while the widget is covered, so it's looked at again when it's not.
        AppHost.Changed += () => { if (Active && AppHost.AnyVisible && _work.ClassroomIsDue(DateTime.UtcNow)) RefreshNow(); };
    }

    public SchoolConnection? Connection => _work.Connection;
    public SchoolStatus Home => _work.Home;
    public SchoolStatus Classroom => _work.Classroom;
    public SchoolSnapshot Data => _work.Data;
    public bool AccountMissing => _work.AccountMissing;
    /// <summary>The sign-in window can be used on this PC.</summary>
    public bool Available => _window.Available;
    public bool Checking { get; private set; }
    public bool SigningOut { get; private set; }
    /// <summary>Disconnect couldn't clear everything. Kept over a restart, so it's never forgotten quietly.</summary>
    public bool LeftBehind { get; private set; }
    /// <summary>What went wrong with the last click.</summary>
    public string? Problem { get; private set; }

    public bool ShowingGrades { get; private set; }
    public bool ShowGrades { get; private set; }
    public bool GradesInSimple { get; private set; }
    public int Days { get; private set; }
    /// <summary>How far back missing work is shown, in days; 0 is all of it, like Classroom's own list.</summary>
    public int Back { get; private set; }

    public override TimeSpan Interval => Connection == null ? Never : TimeSpan.FromMinutes(10);
    /// <summary>Covered or not, Home Access has to hear from us or it signs the person out.</summary>
    public override bool RunsWhenCovered => Connection?.Home != null;
    public override TimeSpan GlanceInterval => TimeSpan.FromSeconds(60);

    // ---- Checking

    public override async Task Refresh()
    {
        var planned = new TaskCompletionSource<SchoolWork.Job?>(TaskCreationOptions.RunContinuationsAsynchronously);
        AppHost.Post(() =>
        {
            try
            {
                var plan = _work.Plan(DateTime.UtcNow, AppHost.AnyVisible);
                planned.SetResult(plan);
                if (plan != null) Publish(() => Checking = true);
            }
            catch (Exception e) when (planned.TrySetException(e)) { }
        });
        if (await planned.Task is not { } job) return;
        var ran = false;
        try { await _work.Run(job); ran = true; }
        finally
        {
            Publish(() =>
            {
                Checking = false;
                if (ran && _work.Apply(job, DateTime.UtcNow)) Keep();
                // In case its last line was being written while the person clicked Disconnect.
                if (Connection == null) SchoolLog.Delete();
            });
        }
    }

    private void Keep() { if (!IsSample && _work.ToSave is { } saved) _ = SchoolFile.Save(saved); }

    /// <summary>Checks everything at once, after a click.</summary>
    public void CheckNow()
    {
        if (Problem != null) Publish(() => Problem = null);
        _work.AskSoon();
        RefreshNow();
    }

    // ---- Connecting

    public void Connect(SchoolConnection chosen)
    {
        if (IsSample || SigningOut) return;
        Publish(() =>
        {
            _work.Connect(chosen);
            Keep();
            Problem = null;
            Left(false);
        });
        UpdateActive();
        CheckNow();
    }

    /// <summary>Forgets everything: the choice, both sign-ins, and every assignment and grade on this PC.</summary>
    public async void Disconnect()
    {
        if (IsSample || SigningOut) return;
        var gone = false;
        Publish(() =>
        {
            _work.Disconnect();
            _muted = [];
            Save("muted", _muted);
            Problem = null;
            SigningOut = true;
            // Until it's known to have worked.
            Left(true);
            gone = SchoolFile.Delete();
            SchoolLog.Delete();
        });
        UpdateActive();
        var signedOut = false;
        // The web engine has no time limit of its own, and nothing can be connected until this ends.
        try { signedOut = await _window.SignOut().WaitAsync(TimeSpan.FromSeconds(60)); }
        catch (Exception e) { Log.Error("School sign-out", e); }
        Publish(() => { SigningOut = false; Left(!gone || !signedOut); });
    }

    private void Left(bool behind) { LeftBehind = behind; Save("leftBehind", behind); }

    /// <summary>Reads Classroom from another of the window's Google accounts.</summary>
    public void UseAccount(string email) => Change(() => _work.UseAccount(email));
    /// <summary>Shows the student who is open in Home Access now, instead of the one from before.</summary>
    public void SwitchStudent() => Change(_work.SwitchStudent);

    private void Change(Func<bool> change)
    {
        if (IsSample || !change()) return;
        Publish(Keep);
        CheckNow();
    }

    // ---- Opening things

    /// <summary>In the app's own window, where the person is signed in. When they're signed out it closes by itself afterwards.</summary>
    public void OpenHome() => Open(() => _work.OpenHome(closes: Home == SchoolStatus.SignedOut));
    public void OpenClassroom() => Open(() => _work.OpenClassroom(closes: Classroom == SchoolStatus.SignedOut));

    private async void Open(Func<Task> window)
    {
        if (IsSample) return;
        if (!Available) { App.ShowMain("accounts"); return; }
        try { await window(); }
        catch (Exception e)
        {
            Log.Error("School sign-in", e);
            Publish(() => Problem = "The sign-in window didn't open. Try again.");
            // Where it says so, since the click may have been on the widget.
            App.ShowMain("accounts");
            return;
        }
        // Whatever the person did there: signed in, picked a term or another student.
        CheckNow();
    }

    public void Open(SchoolItem item)
    {
        if (IsSample) return;
        // Classroom's pages open in the person's own browser, where they do their work.
        if (GoogleClassroom.ForBrowser(item.Link) is { } page && GoogleClassroom.IsClass(item.Link)) OpenIn.Url(page);
        else if (item.Source == SchoolSource.HomeAccess) OpenHome();
        else OpenClassroom();
    }

    // ---- Small choices

    public void Hide(SchoolItem item) { if (!IsSample) Publish(() => { _work.Hide(item, DateTime.UtcNow); Keep(); }); }
    public void UnhideAll() => Publish(() => { _work.UnhideAll(); Keep(); });
    public void SetShowGrades(bool on) => Publish(() => { ShowGrades = on; Save("showGrades", on); if (!on) Show(grades: false); });
    public void SetGradesInSimple(bool on) => Publish(() => { GradesInSimple = on; Save("gradesInSimple", on); });
    public void SetDays(int n) => Publish(() => { Days = n; Save("days", n); });
    public void SetBack(int n) => Publish(() => { Back = n; Save("back", n); });
    public void Show(bool grades) => Publish(() => { ShowingGrades = grades; Save("showingGrades", grades); });

    public bool IsMuted(string course) => _muted.Contains(SchoolText.Fingerprint(course));
    public void SetMuted(string course, bool on) => Publish(() =>
    {
        // Only a fingerprint is kept, so the settings file never holds the name of a class.
        var mark = SchoolText.Fingerprint(course);
        if (on) _muted.Add(mark); else _muted.Remove(mark);
        Save("muted", _muted);
    });
    public IReadOnlyList<string> Courses => _work.Courses;

    // ---- What to show

    /// <summary>Made-up data doesn't grow old while the app window is open.</summary>
    public DateTime At(DateTime now) => IsSample ? _madeAt : now;

    public SchoolBoard Board(DateTime now) => new(Home, Classroom, Data, Days, _muted, At(now), Back == 0 ? null : Back);

    public override Glance Glance(DateTime now) =>
        Connection == null ? new("", "connect your school", Art: new Art.Icon("school")) : Board(now).Glance(ShowGrades && GradesInSimple);
}

internal sealed class SchoolWorkView(SchoolWorkStore store) : FeatureView<SchoolWorkStore>(store)
{
    /// <summary>So "tomorrow" becomes "today" by itself.</summary>
    protected override TimeSpan? Tick => TimeSpan.FromSeconds(60);

    protected override UIElement Build()
    {
        if (Store.Connection is not { } c)
            return W.Frame(W.Header("schoolWork"), W.Hint("See what's due, what's missing and your grades, from Home Access Center and Google Classroom.", "Connect your school", OpenAccounts));
        var now = Store.At(DateTime.UtcNow);
        var board = Store.Board(now);
        if (board.Waiting) return W.Frame(W.Header("schoolWork"), Waiting("Reading your classes"));
        var hasGrades = Store.ShowGrades && c.Home != null;
        var grades = hasGrades && Store.ShowingGrades;
        var tabs = hasGrades ? W.Tabs([(false, "Due"), (true, "Grades")], grades, on => Store.Show(on)) : null;
        return W.Frame(W.Header("schoolWork", tabs), grades ? Grades(board) : board.AllSignedOut ? SignedOut(board, now) : DueList(board, now));
    }

    internal static void OpenAccounts() => App.ShowMain("accounts");

    private static UIElement Waiting(string title)
    {
        var line = W.Line(9, W.PulsingDot(), W.Strong(title));
        line.VerticalAlignment = VerticalAlignment.Center;
        return line;
    }

    /// <summary>`body` in the room above `under`.</summary>
    private static UIElement Over(UIElement body, UIElement? under)
    {
        if (under == null) return body;
        var d = new DockPanel { LastChildFill = true };
        DockPanel.SetDock(under, Dock.Bottom);
        d.Children.Add(under);
        d.Children.Add(body);
        return d;
    }

    // ---- Signed out, nothing to show

    private UIElement SignedOut(SchoolBoard board, DateTime now)
    {
        var rows = board.Notices.Take(2).Select(n =>
        {
            var text = W.Strong(n.Text);
            var left = new DockPanel { VerticalAlignment = VerticalAlignment.Center };
            var icon = Icons.Make("signedOut", 13, Ui.Alert);
            icon.Margin = new Thickness(0, 1, 8, 0);
            left.Children.Add(icon);
            left.Children.Add(text);
            return (UIElement)W.Split(left, Button(n, prominent: true));
        });
        var last = board.ReadAt is { } at ? $" Last read {Ago(at, now)}." : "";
        var all = W.Stack(9, [.. rows, W.Wrapped("Sign in opens a window of this app, apart from your browser." + last, 10.5, Ui.Secondary, 2)]);
        all.VerticalAlignment = VerticalAlignment.Center;
        return all;
    }

    internal static string Ago(DateTime at, DateTime now) => DateText.Short(at, now) is var s && s == "now" ? "just now" : s + " ago";

    // ---- Due

    private UIElement DueList(SchoolBoard board, DateTime now)
    {
        var notices = board.Notices.Take(2).ToList();
        var under = notices.Count == 0 ? null : W.Stack(0, [.. notices.Select(Notice)]);
        var items = SchoolPlan.Top(board.Missing, board.Due, notices.Count == 2 ? 3 : 4);
        if (items.Count == 0) return Over(board.Checking ? Waiting("Checking what's due") : Empty(board), under);
        var rest = board.Missing.Count + board.Due.Count - items.Count;
        // Four rows and a line about a source only fit close together.
        return Over(W.Stack(notices.Count == 0 ? 5 : 2, [.. items.Select((item, i) => Row(item, now, i == items.Count - 1 ? rest : 0))]), under);
    }

    private static UIElement Empty(SchoolBoard board) => board switch
    {
        { Certain: true } => W.Empty("check", "Nothing due", $"For the next {board.Days} days."),
        { Covered: { } site } => W.Empty("info", $"Nothing due in {site}", $"For the next {board.Days} days."),
        _ => W.Empty("question", "Couldn't check what's due", "It's checked again every 10 minutes."),
    };

    private FrameworkElement Row(SchoolItem item, DateTime now, int more)
    {
        var hide = W.Flat(Icons.Make("circle", 11, Ui.Tertiary), () => Store.Hide(item), $"Hide {item.Title}");
        (hide.Width, hide.Height, hide.ToolTip) = (18, 20, "Hide this here. It doesn't turn anything in.");
        hide.HorizontalContentAlignment = HorizontalAlignment.Left;
        hide.MouseEnter += (_, _) => hide.Content = Icons.Make("check", 11);
        hide.MouseLeave += (_, _) => hide.Content = Icons.Make("circle", 11, Ui.Tertiary);
        DockPanel.SetDock(hide, Dock.Left);

        var when = SchoolText.Due(item, now);
        var time = W.Number(when, 10.5, item.NeedsYou ? Ui.Alert : when.StartsWith("today", StringComparison.Ordinal) ? Ui.Primary : Ui.Secondary);
        // The title gives way only when the class would have less room than a short word needs.
        var course = item.Course.Length > 0 ? 50 : 0;
        var text = new Grid { VerticalAlignment = VerticalAlignment.Center };
        text.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        text.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var title = W.Strong(item.Title);
        text.Children.Add(title);
        if (course > 0)
        {
            var name = W.Quiet(item.Course);
            name.VerticalAlignment = VerticalAlignment.Center;
            name.Margin = new Thickness(6, 1, 0, 0);
            Grid.SetColumn(name, 1);
            text.Children.Add(name);
        }
        text.SizeChanged += (_, e) => title.MaxWidth = Math.Max(20, e.NewSize.Width - course);
        var open = W.Flat(W.Split(text, time), () => Store.Open(item), $"{item.Title}, {item.Course}, {when}");
        (open.HorizontalContentAlignment, open.ToolTip) = (HorizontalAlignment.Stretch, SchoolText.Full(item));

        var row = new DockPanel { Height = 20, LastChildFill = true };
        row.Children.Add(hide);
        if (more > 0)
        {
            var count = Ui.Text($"+{more} more", 10.5, Ui.Tertiary);
            (count.VerticalAlignment, count.Margin) = (VerticalAlignment.Center, new Thickness(6, 1, 0, 0));
            DockPanel.SetDock(count, Dock.Right);
            row.Children.Add(count);
        }
        row.Children.Add(open);
        return row;
    }

    /// <summary>What's wrong with a source, how old its list is, and one thing to do about it.</summary>
    private FrameworkElement Notice(SchoolBoard.Notice n) => Footer(W.Dot(Ui.Alert, 5), n, n.Age, null);

    private FrameworkElement Footer(FrameworkElement? mark, SchoolBoard.Notice? notice, string? age, string? name)
    {
        var left = new DockPanel { VerticalAlignment = VerticalAlignment.Center };
        void Add(FrameworkElement e, double before) { e.Margin = new Thickness(left.Children.Count == 0 ? before : 6, 0, 0, 0); left.Children.Add(e); }
        if (mark != null) Add(mark, 3);
        if (notice != null) Add(Ui.Text(notice.Text, 10.5, Ui.Alert, FontWeights.Medium), 0);
        if (age != null) Add(W.Quiet("last read " + age), 0);
        if (!string.IsNullOrEmpty(name)) Add(Ui.Text(name, 10.5, Ui.Tertiary), 0);
        var line = W.Split(left, notice == null ? null : Button(notice));
        line.Height = 20;
        return line;
    }

    private Button? Button(SchoolBoard.Notice n, bool prominent = false) => n is { Button: { } title, Action: { } act } ? W.Chip(title, () => Do(act), prominent: prominent, tip: $"{title}: {n.Text}") : null;

    private void Do(SchoolBoard.Act act)
    {
        if (Store.IsSample) return;
        switch (act)
        {
            case SchoolBoard.Act.SignInHome or SchoolBoard.Act.OpenHome: Store.OpenHome(); break;
            case SchoolBoard.Act.SignInClassroom or SchoolBoard.Act.OpenClassroom: Store.OpenClassroom(); break;
            case SchoolBoard.Act.Account: OpenAccounts(); break;
            case SchoolBoard.Act.SwitchStudent: Store.SwitchStudent(); break;
            default: Store.CheckNow(); break;
        }
    }

    // ---- Grades

    private UIElement Grades(SchoolBoard board)
    {
        // Whose grades these are, since one sign-in can hold several children.
        var name = board.HomeNotice == null ? Store.Data.Student?.Name : null;
        var under = board.HomeNotice == null && board.GradesAge == null && string.IsNullOrEmpty(name) ? null : Footer(null, board.HomeNotice, board.GradesAge, name);
        if (board.Grades.Count == 0)
        {
            var words = Ui.Text(board.GradesKnown ? "No grades yet this term." : board.Checking ? "Checking your grades." : "No grades have been read yet.", 12, Ui.Secondary);
            words.VerticalAlignment = VerticalAlignment.Center;
            return Over(words, under);
        }
        var gap = under == null ? 5 : 2;
        var cells = board.Grades.Take(board.Grades.Count > 8 ? 7 : 8).Select(g => (UIElement)Cell(g)).ToList();
        if (board.Grades.Count > cells.Count)
        {
            var more = Ui.Text($"+{board.Grades.Count - cells.Count} more", 10.5, Ui.Tertiary);
            cells.Add(new Border { Height = 20, Child = more, Padding = new Thickness(0, 3, 0, 0) });
        }
        var all = W.Flat(W.Columns(18, W.Stack(gap, [.. cells.Take(4)]), W.Stack(gap, [.. cells.Skip(4)])), Store.OpenHome, "Open Home Access");
        (all.HorizontalContentAlignment, all.VerticalAlignment) = (HorizontalAlignment.Stretch, VerticalAlignment.Top);
        return Over(all, under);
    }

    private static FrameworkElement Cell(SchoolGrade g)
    {
        var course = Ui.Text(g.Course, 12, Ui.Secondary);
        course.VerticalAlignment = VerticalAlignment.Center;
        var cell = W.Split(course, W.Number(g.Average ?? "–", 12.5, g.Average == null ? Ui.Tertiary : Ui.Primary));
        (cell.Height, cell.ToolTip) = (20, $"{g.Course}: {g.Average ?? "no average yet"}");
        AutomationProperties.SetName(cell, (string)cell.ToolTip);
        return cell;
    }
}

/// <summary>From the gear on the widget's card, and its right-click menu.</summary>
internal static class SchoolWorkOptions
{
    /// <summary>The list of classes is made again after every click, and stays where it was scrolled to.</summary>
    private static double _scrolled;

    public static UIElement Build(SchoolWorkStore store)
    {
        var simple = O.Switch(store.GradesInSimple, store.SetGradesInSimple, "Show your average in the simple look when nothing is due");
        simple.IsEnabled = store.ShowGrades;
        var parts = new List<UIElement?>
        {
            O.Pick("Look ahead", SchoolWorkStore.DayChoices.Select(n => (n, $"{n} days")), store.Days, store.SetDays),
            O.Pick("Missing work from", SchoolWorkStore.BackChoices.Select(n => (n, n == 0 ? "Any time" : $"The past {n} days")), store.Back, store.SetBack),
            O.Toggle("Show grades", store.ShowGrades, store.SetShowGrades),
            O.Setting("Show your average in the simple look when nothing is due", null, simple),
        };
        if (store.Courses.Count > 0)
        {
            var list = W.Stack(8, [.. store.Courses.Select(c => O.Toggle(c, !store.IsMuted(c), on => store.SetMuted(c, !on)))]);
            list.Margin = new Thickness(0, 0, 8, 0);
            var scroll = new ScrollViewer { Content = list, MaxHeight = 190, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Focusable = false };
            scroll.Loaded += (_, _) =>
            {
                scroll.ScrollToVerticalOffset(_scrolled);
                scroll.ScrollChanged += (_, e) => { if (e.VerticalChange != 0) _scrolled = e.VerticalOffset; };
            };
            parts.AddRange([new Border { Height = 1, Background = O.Line }, Ui.Text("Classes", 13, null, FontWeights.SemiBold), scroll]);
        }
        if (store.Data.Hidden.Count > 0) parts.Add(O.Button("Bring back everything you ticked off", store.UnhideAll));
        parts.Add(O.Link(store.Connection == null ? "Connect your school…" : "School account…", SchoolWorkView.OpenAccounts));
        return O.Stack([.. parts]);
    }
}
