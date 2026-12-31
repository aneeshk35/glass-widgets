using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using GlassWidgets.Features.School;

namespace GlassWidgets.Windows.Features.School;

/// <summary>Connecting a school, on the Accounts page.</summary>
internal sealed class SchoolAccountCard : IAccountCard
{
    private static SchoolWorkStore Store => (SchoolWorkStore)FeatureRegistry.Find("schoolWork")!.Shared;

    // The form's answers live here, because the page makes the card again whenever something changes.
    private bool _editing, _leaving, _useHome = true, _useClassroom = true;
    private string _address = "";

    public SchoolAccountCard() => Store.Changed += () => { if (!_editing) Changed?.Invoke(); };

    public int Order => 20;
    /// <summary>Not raised by the widget while the form is open, so nothing is replaced under someone who types.</summary>
    public event Action? Changed;

    public UIElement Build()
    {
        var store = Store;
        var c = store.Connection;
        if (c == null) _leaving = false;
        var parts = new List<UIElement?>
        {
            W.Split(W.Stack(3, O.Title("Your school"), O.Text(c == null
                ? "Shows what's due, what's missing and your grades. You sign in to Home Access Center and Google Classroom in a window of this app."
                : "Checked about every 10 minutes while the Schoolwork widget is on.")), [.. Buttons(store, c)]),
        };
        if (store.Problem is { } problem) parts.Add(O.Text(problem, 12.5, Ui.Alert));
        if (store.LeftBehind && !store.SigningOut && c == null)
            parts.Add(W.Split(O.Text("The old sign-ins or saved work couldn't all be deleted from this PC.", 12.5, Ui.Alert), O.Button("Try again", store.Disconnect)));
        if (!store.Available)
        {
            parts.Add(O.Text(SchoolWindow.MissingText, 12.5, Ui.Alert));
            if (SchoolWindow.DownloadPage is { } page) parts.Add(W.Line(8, O.Button("Get WebView2", () => OpenIn.Url(page), primary: true), O.Button("Check again", () => { store.CheckNow(); Changed?.Invoke(); })));
        }
        if (_leaving)
            parts.Add(W.Split(O.Text("This deletes the saved assignments and grades from this PC and signs you out of both sites here.", 12.5, Ui.Primary),
                O.Button("Disconnect", () => { _leaving = false; store.Disconnect(); }, primary: true), O.Button("Keep", () => Set(() => _leaving = false))));
        if (_editing) parts.Add(Form(store));
        else if (c != null)
        {
            if (c.Home != null) { parts.Add(Divider()); parts.Add(HomeRow(store, c.Home)); }
            if (c.Classroom) { parts.Add(Divider()); parts.Add(ClassroomRow(store)); }
        }
        if (!_editing && c != null) parts.Add(O.Note(Privacy(c.Home != null, c.Classroom)));
        return O.Stack([.. parts]);
    }

    private void Set(Action change) { change(); Changed?.Invoke(); }

    private static Border Divider() => new() { Height = 1, Background = O.Line };

    private IEnumerable<UIElement?> Buttons(SchoolWorkStore store, SchoolConnection? c)
    {
        if (_editing) return [O.Button("Cancel", () => Set(() => _editing = false))];
        if (c == null) return [O.Button(store.SigningOut ? "Signing out" : "Connect", Begin, primary: true, enabled: !store.SigningOut && store.Available)];
        return
        [
            O.Button(store.Checking ? "Checking" : "Check now", store.CheckNow, enabled: !store.Checking),
            O.Button("Change", Begin),
            _leaving ? null : O.Button("Disconnect", () => Set(() => _leaving = true)),
        ];
    }

    private static string Privacy(bool home, bool classroom) =>
        (home && classroom ? "Your Home Access sign-in is only sent to that site, and your Google sign-in only to Google Classroom."
            : home ? "Your Home Access sign-in is only sent to that site." : "Your Google sign-in is only sent to Google Classroom.")
        + " Schoolwork only reads: it can't turn work in or change anything at school. Assignments and grades stay on this PC, encrypted for your Windows account. Disconnect deletes them and signs you out.";

    // ---- Setting up

    private void Begin() => Set(() =>
    {
        var c = Store.Connection;
        (_editing, _leaving, _address, _useHome, _useClassroom) = (true, false, c?.Home ?? "", c == null || c.Home != null, c == null || c.Classroom);
    });

    private UIElement Form(SchoolWorkStore store)
    {
        var said = O.Note("");
        var privacy = O.Note("");
        var connect = O.Button("Connect", () =>
        {
            var home = _useHome ? HomeAccess.Base(_address) : null;
            if (_useHome ? home == null : !_useClassroom) return;
            _editing = false;
            store.Connect(new SchoolConnection { Home = home, Classroom = _useClassroom });
        }, primary: true);
        var field = O.Field("Paste any page from it, like https://hac.yourschool.org/HomeAccess", _address);
        field.MaxLength = 2000;
        field.TextChanged += (_, _) => { _address = field.Text; Update(); };

        void Update()
        {
            var home = HomeAccess.Base(_address);
            var empty = string.IsNullOrWhiteSpace(_address);
            said.Text = !_useHome || empty ? "" : home != null ? $"Will read {home}" : "That doesn't look like a web address.";
            said.Foreground = home == null ? Ui.Alert : Ui.White(0.5);
            said.Visibility = said.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            field.Visibility = _useHome ? Visibility.Visible : Visibility.Collapsed;
            connect.IsEnabled = (_useHome || _useClassroom) && (!_useHome || home != null);
            privacy.Text = _useHome || _useClassroom ? Privacy(_useHome, _useClassroom) : "";
        }

        Update();
        return O.Stack(
            Divider(),
            W.Stack(8, O.Toggle("Home Access Center", _useHome, on => { _useHome = on; Update(); }, "What's due, what's missing and your grades. Your school's own address, so only you know which one is right."), field, said),
            Divider(),
            O.Toggle("Google Classroom", _useClassroom, on => { _useClassroom = on; Update(); },
                "Shows what's due and what's missing. Google has no official way to do this for students, so it can stop working when Google changes Classroom."),
            connect,
            privacy);
    }

    // ---- Connected

    private static UIElement Row(string title, string detail, params UIElement?[] controls) => W.Split(W.Stack(2, Ui.Text(title, 13, null, FontWeights.SemiBold), O.Note(detail)), controls);

    private static UIElement HomeRow(SchoolWorkStore store, string root) => Row("Home Access Center", HomeText(store, root), Pill(store.Home), store.Home switch
    {
        SchoolStatus.SignedOut => O.Button("Sign in", store.OpenHome, primary: true, enabled: store.Available),
        SchoolStatus.OtherStudent => O.Button("Switch", store.SwitchStudent, primary: true),
        _ => O.Button("Open", store.OpenHome, enabled: store.Available),
    });

    private static UIElement ClassroomRow(SchoolWorkStore store) => Row("Google Classroom", ClassroomText(store), Pill(store.Classroom),
        store.Data.ClassroomAccounts.Any(a => a != store.Data.ClassroomEmail) ? Accounts(store) : null,
        store.Classroom == SchoolStatus.SignedOut ? O.Button("Sign in", store.OpenClassroom, primary: true, enabled: store.Available) : O.Button("Open", store.OpenClassroom, enabled: store.Available));

    /// <summary>A menu of the Google accounts signed in to in the window. Closing it changes nothing.</summary>
    private static Button Accounts(SchoolWorkStore store)
    {
        var menu = new ContextMenu();
        foreach (var email in store.Data.ClassroomAccounts)
        {
            var item = new MenuItem { Header = email == store.Data.ClassroomEmail ? email + " (this one)" : email };
            item.Click += (_, _) => store.UseAccount(email);
            menu.Items.Add(item);
        }
        Button? b = null;
        b = O.Button("Account", () => { menu.PlacementTarget = b; menu.Placement = PlacementMode.Bottom; menu.IsOpen = true; });
        return b;
    }

    private static Border Pill(SchoolStatus status) => status switch
    {
        SchoolStatus.Off => O.Pill("Not set up"),
        SchoolStatus.Unchecked => O.Pill("Not checked yet"),
        SchoolStatus.Ok => O.Pill("Connected", true),
        SchoolStatus.SignedOut => O.Pill("Signed out", false),
        SchoolStatus.Empty => O.Pill("No classes"),
        SchoolStatus.OtherStudent => O.Pill("Another student", false),
        SchoolStatus.Partly => O.Pill("Partly read", false),
        _ => O.Pill("Couldn't read", false),
    };

    private const string Offline = "Couldn't reach it. Check your connection.", Part = "Read, but some of it is in a form this version doesn't know, so check the site too.",
        NoWindow = "Couldn't look up your sign-in. Choose Check now, and if that doesn't help, restart Glass Widgets.";

    private static string? Last(DateTime? read) => read is { } at ? $"Last read {SchoolWorkView.Ago(at, DateTime.UtcNow)}." : null;
    private static string Said(params string?[] parts) => string.Join(" ", parts.Where(p => !string.IsNullOrEmpty(p)));

    private static string HomeText(SchoolWorkStore store, string root)
    {
        var data = store.Data;
        string host = new Uri(root).Host, name = data.Student?.Name ?? "";
        if (store.Home is SchoolStatus.Off or SchoolStatus.Unchecked) return host;
        if (store.Home == SchoolStatus.Ok)
            return Said(host + ".", data.Grades.Count == 1 ? "1 class." : $"{data.Grades.Count} classes.", Last(data.HomeReadAt), name.Length == 0 ? "If your sign-in has several students, this is the one chosen in Home Access." : $"Showing {name}.");
        return Said(store.Home switch
        {
            SchoolStatus.SignedOut => data.HomeReadAt == null ? $"Sign in to {host} to see your grades and what's due."
                : "It usually signs you out after about 20 quiet minutes, for example while your PC sleeps, and when Glass Widgets closes.",
            SchoolStatus.Offline => Offline,
            SchoolStatus.Changed => "Home Access Center changed its page, so this version can't read it.",
            SchoolStatus.Empty => "Home Access shows no classes right now. That's normal between terms. If you expected some, open it and look for a message.",
            SchoolStatus.Choose => "Home Access is asking for a marking period, so Schoolwork can't read it right now. Open it and choose one.",
            SchoolStatus.OtherStudent => $"Another student is open in Home Access, so this still shows {(name.Length == 0 ? "the one from before" : name)}. Switch to show the other one, or change it back there.",
            SchoolStatus.Partly => Part,
            SchoolStatus.Unreadable => NoWindow,
            _ => "The site isn't answering properly right now.",
        }, Last(data.HomeReadAt));
    }

    private static string ClassroomText(SchoolWorkStore store)
    {
        var data = store.Data;
        var email = data.ClassroomEmail ?? "";
        if (store.Classroom is SchoolStatus.Off or SchoolStatus.Unchecked) return email.Length == 0 ? "What's due and what's missing." : email;
        return Said(store.Classroom switch
        {
            SchoolStatus.Ok => email + ".",
            SchoolStatus.SignedOut when store.AccountMissing => "Your school account isn't signed in here. Sign in to it, or pick another one with Account.",
            SchoolStatus.SignedOut => data.ClassroomReadAt == null ? "Sign in with your school account to see what's due." : "Google wants a fresh sign-in.",
            SchoolStatus.Offline => Offline,
            SchoolStatus.SlowDown => "Google asked for fewer checks, so this waits an hour.",
            SchoolStatus.Changed => "Google changed Classroom, so this version can't read it.",
            SchoolStatus.Empty => $"{email} isn't in any classes. If yours are under another account, {(data.ClassroomAccounts.Count > 1 ? "pick it with Account." : "sign in to it too with Open.")}",
            SchoolStatus.Partly => Part,
            SchoolStatus.Unreadable => NoWindow,
            _ => "Classroom isn't answering properly right now. If this goes on, your school may block it.",
        }, Last(data.ClassroomReadAt));
    }
}
