using System;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using GlassWidgets.Features.Day;

namespace GlassWidgets.Windows.Features.Day;

/// <summary>A list of notes: click one to copy it.</summary>
internal sealed class NoteLines
{
    private readonly QuickCaptureStore _store;
    private readonly Action _changed;
    private (Guid Id, bool Worked)? _copied;

    public NoteLines(QuickCaptureStore store, Action changed) => (_store, _changed) = (store, changed);

    public UIElement Make(Note note, int lines)
    {
        var copied = _copied is { } c && c.Id == note.Id ? c : ((Guid Id, bool Worked)?)null;
        var color = copied != null ? Ui.Primary : Ui.Secondary;
        var words = lines == 1 ? Ui.Text(note.Text.ReplaceLineEndings(" "), 12, color) : W.Wrapped(note.Text, 12, color, lines);
        var press = W.Flat(words, () => Copy(note), "Copy " + DayText.Short(note.Text, 60));
        press.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        press.ToolTip = note.Text.Length > 45 ? DayText.Short(note.Text, 600) : "Click to copy";
        var row = W.Split(press, copied is { } said ? W.Quiet(said.Worked ? "Copied" : "Try again") : null, W.IconButton("x", "Delete this note", () => _store.Remove(note), 9));
        if (lines == 1) row.Height = 20;
        return row;
    }

    private void Copy(Note note)
    {
        if (_store.IsSample) return;
        var mine = _copied = (note.Id, Clip.Copy(note.Text));
        _changed();
        W.Later(1.5, () => { if (_copied == mine) { _copied = null; _changed(); } });
    }
}

internal sealed class QuickCaptureView : FeatureView<QuickCaptureStore>
{
    private const int MaxRows = 3;
    private readonly NoteLines _lines;
    private readonly Border _top = new(), _body = new() { Margin = new Thickness(0, 6, 0, 0) };
    private readonly DockPanel _root;
    private bool _tooLong;

    public QuickCaptureView(QuickCaptureStore store) : base(store)
    {
        _lines = new NoteLines(store, Queue);
        TextBox field = null!;
        field = W.Field("Type a thought, press Enter", text => { Store.Add(text); field.Text = ""; });
        field.MaxLength = QuickCaptureStore.MostText;
        // A field of one line keeps only the first line of what's pasted, and says nothing about the rest.
        DataObject.AddPastingHandler(field, (_, e) =>
        {
            if (e.DataObject.GetData(DataFormats.UnicodeText) is not string s) return;
            // Nor does it say anything when there's more than it takes.
            if (field.Text.Length - field.SelectionLength + s.Length > QuickCaptureStore.MostText) { e.CancelCommand(); _tooLong = true; Queue(); return; }
            if (s.Contains('\n')) e.DataObject = new DataObject(DataFormats.UnicodeText, s.Trim().ReplaceLineEndings(" "));
        });
        field.TextChanged += (_, _) => { if (_tooLong) { _tooLong = false; Queue(); } };
        field.Margin = new Thickness(0, 6, 0, 0);
        _root = DayUi.Dock(_top, null, DayUi.Dock(field, null, _body));
    }

    protected override UIElement Build()
    {
        var more = Store.Notes.Count - MaxRows;
        _top.Child = W.Header("quickCapture", (Store.Problem ?? (_tooLong ? "Too long for one note" : null)) is { } problem ? Ui.Text(problem, 10.5, Ui.Alert) : null,
            Store.Deleted != null ? DayUi.InHeader(W.Chip("Undo", Store.Undo, "undo", tip: "Bring the deleted note back")) : more > 0 ? DayUi.Link($"+{more} more", () => DayUi.OpenOptions(Store), "See them all") : null);
        _body.Child = Store.Notes.Count > 0 ? W.Stack(3, [.. Store.Notes.Take(MaxRows).Select(n => _lines.Make(n, 1))])
            : W.Hint(Store.Loaded ? "Notes stay on this PC. Click one to copy it." : Store.Problem == null ? "Opening your notes" : "Your notes are still on this PC. This tries again by itself.");
        return _root;
    }
}

internal sealed class NoteList : FeatureView<QuickCaptureStore>
{
    private const int Most = 200;
    private readonly NoteLines _lines;
    private readonly ScrollViewer _scroll = new() { MaxHeight = 340, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Focusable = false };
    private readonly Border _top = new();
    private readonly UIElement _root;

    public NoteList(QuickCaptureStore store) : base(store)
    {
        _lines = new NoteLines(store, Queue);
        _root = O.Stack(_top, _scroll);
    }

    protected override UIElement Build()
    {
        var count = Store.Notes.Count;
        var title = Ui.Text(!Store.Loaded ? "Opening your notes" : count == 0 ? "No notes yet" : count > Most ? $"The newest {Most} of {count} notes" : count == 1 ? "1 note" : $"{count} notes", 13);
        title.VerticalAlignment = VerticalAlignment.Center;
        var top = W.Split(title, Store.Deleted != null ? W.Chip("Undo", Store.Undo, "undo", tip: "Bring the deleted note back") : null);
        top.Height = 18;
        _top.Child = Store.Problem == null ? top : W.Stack(6, top, O.Text(Store.Problem, 11.5, Ui.Alert));
        var rows = W.Stack(10, [.. Store.Notes.Take(Most).Select(n => _lines.Make(n, 3))]);
        rows.Margin = new Thickness(0, 0, 12, 0);
        // The same scroll view each time, so deleting one doesn't jump back to the top.
        _scroll.Content = rows;
        return _root;
    }
}

internal static class QuickCaptureOptions
{
    public static UIElement Make(QuickCaptureStore store) => O.Stack(new NoteList(store), O.Note("Click a note to copy it. Notes are saved on this PC only."));
}
