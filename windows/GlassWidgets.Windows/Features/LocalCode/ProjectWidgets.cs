using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using GlassWidgets.Features.LocalCode;

namespace GlassWidgets.Windows.Features.LocalCode;

internal sealed class WorktreesView(WorktreesStore store) : FeatureView<WorktreesStore>(store)
{
    private int _page;

    protected override UIElement Build()
    {
        if (Store.Scan is not { } scan) return W.Frame(W.HeaderNamed("Worktrees", "branch"), W.Hint("Looking through your projects…"), 7);
        if (scan.Missing != CodeScan.Lack.None) return W.Frame(W.HeaderNamed("Worktrees", "branch"), ProjectFolders.Missing(scan, "worktrees"), 7);
        UIElement body;
        if (Store.Linked == 0)
            body = W.Empty(scan.Caveat == null ? "branch" : "question", scan.Caveat ?? (scan.Unseen > 0 ? $"No extra worktrees in {scan.Projects}" : "No extra worktrees"),
                Store.Note.Text ?? (scan.LeftOut is { } left ? left + "." : $"Looked in {scan.Projects}."));
        else
        {
            var note = Store.Note.Text ?? scan.Caveat ?? scan.LeftOut;
            body = LocalParts.Rows(Store.Rows, _page, p => { _page = p; Rebuild(); }, Row, note, Store.Note is { Text: not null, Alert: true },
                note != null && Store.Note.Text == null ? () => LocalParts.ShowOptions("worktrees") : null);
        }
        return W.Frame(W.HeaderNamed("Worktrees", "branch", Store.Safe > 0 ? W.Quiet($"{Store.Safe} safe to delete") : null), body, 7);
    }

    private FrameworkElement Row(WorktreeRow r)
    {
        var name = CodePath.Short(r.Name, 24);
        // The verdict matters more than the project's name when there isn't room for both.
        var detail = name.Length + r.Repo.Length + r.Verdict.Text.Length <= (r.Verdict.Safe ? 36 : 46) ? r.Repo : null;
        var verdict = W.Quiet(r.Verdict.Text);
        verdict.MaxWidth = 170;
        return W.Row(name, detail, Mark.Of(r.Agent ? "robot" : r.IsMain ? "home" : r.Verdict.Safe ? "check" : "branch"), strong: !r.IsMain, onClick: () => { if (!Store.IsSample) OpenIn.Editor(r.Path); },
            tip: $"{r.Name}\n{CodePath.Tidy(r.Path, AppPaths.Home)}\n{r.Verdict.Text}",
            trailing: [verdict, Store.IsRemoving(r) ? W.Quiet("Removing") : r.Verdict.Safe ? Confirm("remove." + r.Path, "Remove", () => Store.Remove(r)) : null]);
    }
}

internal sealed class UnpushedView(UnpushedStore store) : FeatureView<UnpushedStore>(store)
{
    private int _page;
    protected override TimeSpan? Tick => TimeSpan.FromSeconds(60);

    protected override UIElement Build()
    {
        if (Store.Scan is not { } scan) return W.Frame(W.HeaderNamed("Unpushed work", "cloud"), W.Hint("Looking through your projects…"), 7);
        if (scan.Missing != CodeScan.Lack.None) return W.Frame(W.HeaderNamed("Unpushed work", "cloud"), ProjectFolders.Missing(scan, "unpushed"), 7);
        if (Store.Rows.Count == 0)
        {
            // A tick is only for when everything was looked at.
            var detail = scan.LeftOut is { } left ? left + "." : scan.Caveat == null ? $"Looked in {scan.Projects}." : scan.Repos.Count == 0 ? null : "The rest is pushed.";
            return W.Frame(W.HeaderNamed("Unpushed work", "cloud"), W.Empty(scan.Caveat != null ? "question" : scan.Unseen > 0 ? "folder" : "check", scan.Caveat ?? (scan.Unseen > 0 ? $"Nothing to push in {scan.Projects}" : "Everything is pushed"), detail), 7);
        }
        var note = scan.Caveat ?? scan.LeftOut;
        return W.Frame(W.HeaderNamed("Unpushed work", "cloud", W.Quiet($"{Store.Rows.Count} to look at")),
            LocalParts.Rows(Store.Rows, _page, p => { _page = p; Rebuild(); }, Row, note, noteAction: note == null ? null : () => LocalParts.ShowOptions("unpushed")), 7);
    }

    private FrameworkElement Row(UnpushedRow r) => W.Row(CodePath.Short(r.Title, 24), r.Detail, value: r.Since is { } since ? DateText.Short(since) : null, onClick: () => { if (!Store.IsSample) OpenIn.Editor(r.Path); },
        tip: $"{r.Title}\n{CodePath.Tidy(r.Path, AppPaths.Home)}\n{r.Detail}", trailing: LocalParts.CopyIcon("Copy the folder's path", r.Path));
}

/// <summary>Which projects both widgets look at: the hints when there are none, and the options.</summary>
internal static class ProjectFolders
{
    /// <summary>Why the last folder they picked can't be used.</summary>
    private static string? _problem;
    private static double _scrolled;

    public static UIElement Missing(CodeScan scan, string kind) => scan.Missing switch
    {
        CodeScan.Lack.Git => W.Hint("Git isn't installed on this PC.", "Get Git", () => OpenIn.Url(CommandTool.Git.Website)),
        CodeScan.Lack.Blocked => W.Hint($"Windows won't let Glass Widgets read “{CodePath.Name(scan.Blocked[0])}”.", "Choose folders", () => LocalParts.ShowOptions(kind)),
        CodeScan.Lack.Ask => W.Hint($"Your agents worked in {(scan.Skipped == 1 ? "a folder" : $"{scan.Skipped} folders")} in OneDrive. Looking there can make OneDrive download files.",
            scan.Skipped == 1 ? "Include it" : "Include them", () => LocalFolders.Change(c => c with { IncludeCloud = true })),
        _ => W.Hint("Projects you open with Claude Code or Codex show up here. You can also add a folder.", "Add a folder", () => { Add(); if (_problem != null) LocalParts.ShowOptions(kind); }),
    };

    private static void Add()
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog { Title = "Choose a project, or a folder that holds projects", Multiselect = true };
        if (dialog.ShowDialog() != true) return;
        var picked = dialog.FolderNames.Where(CodePath.IsFull).Select(CodePath.Clean).ToList();
        // Everything on a drive, or in the home folder, would take forever and isn't what anyone means.
        var fine = picked.Where(p => CodePath.Split(p).Parts.Count > 0 && !CodePath.IsInside(AppPaths.Home, p)).ToList();
        _problem = fine.Count < picked.Count ? "Pick a folder inside your home folder or a drive, not all of it." : null;
        LocalFolders.Change(c => c with { Added = [.. c.Added.Concat(fine).Distinct(StringComparer.OrdinalIgnoreCase)] });
    }

    public static UIElement Options()
    {
        var saved = LocalFolders.Saved;
        List<UIElement?> parts =
        [
            O.Note("Finds the folders Claude Code and Codex worked in, plus any you add. Used by Worktree Board and Unpushed Work. Projects you haven't used for two weeks are checked once an hour."),
            O.Toggle("Include projects in OneDrive", saved.IncludeCloud, on => LocalFolders.Change(c => c with { IncludeCloud = on }), "Looking there can make OneDrive download files. Until you turn this on, those folders aren't touched."),
            LocalParts.Line(),
            W.Split(O.Note("Folders you added"), O.Button("Add…", Add)),
        ];
        if (_problem != null) parts.Add(O.Text(_problem, 11.5, Ui.Alert));
        foreach (var path in saved.Added)
        {
            var name = Ui.Text(CodePath.Short(CodePath.Tidy(path, AppPaths.Home), 46), 12.5);
            name.ToolTip = path;
            name.VerticalAlignment = VerticalAlignment.Center;
            parts.Add(W.Split(name, LocalParts.SmallIcon("x", $"Stop looking in {path}", () => LocalFolders.Change(c => c with { Added = [.. c.Added.Where(a => a != path)] }))));
        }
        parts.Add(LocalParts.Line());
        parts.Add(O.Note("Projects"));
        if (LocalFolders.Known.Count == 0) parts.Add(O.Note("They're listed here once the widget has looked for them."));
        else
        {
            var list = W.Stack(8, [.. LocalFolders.Known.Select(p =>
            {
                var row = (FrameworkElement)O.Toggle(p.Name, !saved.Hides(p.Path), on => LocalFolders.Change(c => c with { Hidden = on ? [.. c.Hidden.Where(h => !CodePath.Same(h, p.Path))] : [.. c.Hidden, p.Path] }));
                row.ToolTip = p.Path;
                return row;
            })]);
            list.Margin = new Thickness(0, 0, 14, 0);
            // The list is made anew after every switch, so it goes back to where it was.
            var scroll = new ScrollViewer { Content = list, MaxHeight = 170, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Focusable = false };
            var old = _scrolled;
            scroll.Loaded += (_, _) => { scroll.ScrollToVerticalOffset(old); scroll.ScrollChanged += (_, e) => _scrolled = e.VerticalOffset; };
            parts.Add(scroll);
        }
        return O.Stack([.. parts]);
    }
}
