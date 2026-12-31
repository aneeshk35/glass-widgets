using System.Diagnostics;
using System.Text;

namespace GlassWidgets.Features.LocalCode;

internal static class TestFolder
{
    /// <summary>A fresh folder, by its real name (the Mac's own temporary folder is behind a link).</summary>
    public static string Make() => CodePath.Resolve(Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"glass-localcode-{Guid.NewGuid():N}")).FullName);

    public static void Write(string path, string text = "x") { Directory.CreateDirectory(Path.GetDirectoryName(path)!); File.WriteAllText(path, text); }

    public static void Remove(string root)
    {
        try
        {
            // git's own files are read-only, which Windows won't delete.
            foreach (var f in Directory.EnumerateFiles(root, "*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint })) File.SetAttributes(f, FileAttributes.Normal);
            Directory.Delete(root, true);
        }
        catch (Exception e) when (CodePath.IsFileTrouble(e)) { }
    }
}

public sealed class LocalCodeServersSelfTest : SelfTest
{
    private const string Home = @"C:\Users\me", Node = @"C:\Program Files\nodejs\node.exe";

    public override Task Run() { Paths(); Words(); Table(); Helpers(); Names(); Servers(); Tunnels(); return Task.CompletedTask; }

    private void Paths()
    {
        Equal(CodePath.Clean("c:/Users/me/code/"), @"C:\Users\me\code", "git's slashes");
        Equal(CodePath.Clean(@"\\?\C:\x\.\y\..\z"), @"C:\x\z", "long path form");
        Equal(CodePath.Clean(@"C:\"), @"C:\", "a drive");
        Equal(CodePath.Clean("//box/share/a/"), @"\\box\share\a", "a share");
        Equal(CodePath.Clean("/a//b/../c/"), "/a/c", "a path from /");
        Equal(CodePath.Parent(@"C:\a"), @"C:\", "above a folder");
        Equal(CodePath.Parent(@"C:\"), @"C:\", "above a drive");
        Equal(CodePath.Join(@"C:\", "a/b"), @"C:\a\b", "joining");
        Check(CodePath.IsInside(@"c:\Code\Shop\api", "C:/code/shop") && CodePath.IsInside(@"C:\a", @"C:\") && CodePath.IsInside(@"C:\a\", @"C:\A"), "inside a folder, whatever the case");
        Check(!CodePath.IsInside(@"C:\code\shopping", @"C:\code\shop") && !CodePath.IsInside(@"D:\code", @"C:\") && !CodePath.IsInside("", @"C:\"), "not inside");
        Check(CodePath.IsFull(@"C:\a") && CodePath.IsFull("C:/a") && CodePath.IsFull(@"\\box\a") && !CodePath.IsFull("C:a") && !CodePath.IsFull("a/b") && !CodePath.IsFull("C:"), "full paths");
        Equal(CodePath.Project(@"C:\Users\me\code\shop", Home), "shop", "project name");
        Equal(CodePath.Project(@"C:\Users\me\code\shop\api\", Home), "shop/api", "a vague name gets its parent");
        Equal(CodePath.Project(@"C:\Users\me\api", Home), "api", "but not the person's name");
        Equal(CodePath.Project(@"D:\shop\.claude\worktrees\fix-cart", Home), "shop/fix-cart", "worktree name");
        foreach (var none in new[] { @"C:\", Home, @"C:\Users", @"C:\Windows\System32", @"C:\Program Files\nodejs", @"C:\Users\me\AppData\Local\x", "shop", "" }) Equal(CodePath.Project(none, Home), null, "no project in " + none);
        Equal(CodePath.Short("claude/fix-the-cart-total-12", 15), "claude/…otal-12", "long names");
        Equal(CodePath.Short("fix", 15), "fix", "short names");
        Equal(CodePath.Tidy(@"c:\users\me\code", Home), @"~\code", "home folder");
    }

    private void Words()
    {
        Equal(CommandLine.Words(@"""C:\Program Files\nodejs\node.exe""  ""C:\x y\a.js"" --port 3000"), [@"C:\Program Files\nodejs\node.exe", @"C:\x y\a.js", "--port", "3000"], "quoted words");
        Equal(CommandLine.Words(@"a ""b \""c\"" d"" e\\f ""g\\"" h"), ["a", @"b ""c"" d", @"e\\f", @"g\", "h"], "backslashes and quotes");
        Equal(CommandLine.Words(@"a """" b"), ["a", "", "b"], "an empty word");
        Equal(CommandLine.Words("").Count, 0, "nothing");
        Equal(CommandLine.Words(@"a ""never closed"), ["a", "never closed"], "a missing quote");
        Equal(CommandLine.Words("a b c d", 2), ["a", "b"], "only as many as asked for");
    }

    private void Table()
    {
        var v4 = new byte[4 + 24 * 3];
        v4[0] = 3;
        void Row4(int i, byte[] address, int port, int pid) { var at = 4 + i * 24; v4[at] = 2; address.CopyTo(v4, at + 4); v4[at + 8] = (byte)(port >> 8); v4[at + 9] = (byte)port; BitConverter.TryWriteBytes(v4.AsSpan(at + 20), pid); }
        Row4(0, [127, 0, 0, 1], 3000, 1234);
        Row4(1, [0, 0, 0, 0], 445, 4);
        Row4(2, [192, 168, 1, 4], 8080, 70000);
        Equal<IEnumerable<Listener>>(Listener.Parse(v4, false), [new(1234, 3000, "127.0.0.1"), new(70000, 8080, "192.168.1.4")], "the IPv4 table, without Windows itself");
        Equal(Listener.Parse(v4.AsSpan(0, 40), false).Count, 1, "a table that's cut off");
        Equal(Listener.Parse([], true).Count, 0, "no table");
        var v6 = new byte[4 + 56];
        v6[0] = 1; v6[4 + 15] = 1; v6[4 + 20] = 0x14; v6[4 + 21] = 0x35; v6[4 + 48] = 2; v6[4 + 52] = 9;
        Equal<IEnumerable<Listener>>(Listener.Parse(v6, true), [new(9, 5173, "::1")], "the IPv6 table");
        Check(new Listener(1, 1, "0.0.0.0").Address == null && new Listener(1, 1, "::1").Address == null && new Listener(1, 1, "192.168.1.4").Address == "192.168.1.4" && new Listener(1, 1, "fe80::1").Address == "[fe80::1]", "what localhost reaches");
    }

    private void Helpers()
    {
        foreach (var path in new[]
        {
            "", @"C:\Windows\System32\svchost.exe", @"C:\Program Files\WindowsApps\SpotifyAB.SpotifyMusic_1.2\Spotify.exe", @"C:\Users\me\AppData\Roaming\Spotify\Spotify.exe",
            @"C:\Program Files\Adobe\Adobe Creative Cloud Experience\libs\node.exe", @"C:\Program Files\Microsoft VS Code\Code.exe", @"C:\Users\me\AppData\Local\Programs\Microsoft VS Code\Code.exe",
            @"C:\Program Files\JetBrains\IntelliJ IDEA\jbr\bin\java.exe", @"C:\Program Files\Docker\Docker\resources\com.docker.backend.exe", @"C:\x\node_modules\electron\dist\electron.exe",
            @"C:\Users\me\.local\bin\claude.exe", @"C:\Users\me\.local\share\claude\versions\2.1.90\node.exe", @"C:\Users\me\.vscode\extensions\python\node.exe", @"C:\Program Files\Microsoft Office\root\x.exe",
            @"C:\Users\me\AppData\Local\Programs\Ollama\ollama.exe",
        }) Check(LocalServers.IsHelper(path), "hidden: " + path);
        foreach (var path in new[]
        {
            Node, @"C:\Users\me\code\shop\bin\Debug\net10.0\Shop.exe", @"C:\Program Files\PostgreSQL\17\bin\postgres.exe", @"C:\Program Files\dotnet\dotnet.exe", @"C:\Program Files\Microsoft\jdk-21\bin\java.exe",
            @"C:\Program Files\WindowsApps\PythonSoftwareFoundation.Python.3.12_3.12.2800.0_x64__q\python3.12.exe", @"C:\Users\me\AppData\Local\Programs\Python\Python313\python.exe", @"C:\Users\me\AppData\Local\Temp\go-build12\b001\exe\shop.exe",
            @"C:\Users\me\AppData\Roaming\nvm\v24.1.0\node.exe", @"C:\Ruby34-x64\bin\ruby.exe", @"C:\Users\me\scoop\apps\nodejs\current\node.exe", @"C:\Windows\System32\OpenSSH\ssh.exe", @"C:\Program Files\WSL\wslrelay.exe",
            @"C:\Program Files\Microsoft SQL Server\MSSQL16.X\MSSQL\Binn\sqlservr.exe", "postgres.exe",
        }) Check(!LocalServers.IsHelper(path), "shown: " + path);
    }

    private static RunningProgram Program(string path, string command = "", string folder = @"C:\Users\me\code\shop", int id = 1, int parent = 0, long start = 100) => new(id, parent, start, path, command, folder);

    private void Names()
    {
        static string? What(string path, string command) => LocalServers.Describe(Program(path, command))?.What;
        Equal(What(Node, @"""node""  ""C:\x\node_modules\.bin\..\vite\bin\vite.js"" --port 5173"), "Vite", "Vite through npm");
        Equal(What(Node, @"node C:\x\node_modules\next\dist\server\lib\start-server.js"), "Next.js", "Next.js");
        Equal(What(Node, @"node C:\x\node_modules\@angular\cli\bin\ng.js serve"), "Angular", "a package with a maker's name");
        Equal(What(Node, @"node C:\x\node_modules\react-scripts\scripts\start.js"), "React", "react-scripts");
        Equal(What(Node, "node server.js"), "Node", "plain Node");
        Equal(What(@"C:\Python313\python.exe", "python manage.py runserver"), "Django", "Django");
        Equal(What(@"C:\Python313\python3.13.exe", "python3 -m http.server 8000"), "Python", "http.server");
        Equal(What(@"C:\Python313\python.exe", @"""C:\x\.venv\Scripts\python.exe"" ""C:\x\.venv\Scripts\uvicorn.exe"" app:app"), "Uvicorn", "Uvicorn's starter");
        Equal(What(Node, @"node C:\x\node_modules\@anthropic-ai\claude-code\cli.js"), null, "Claude Code from npm is hidden");
        Equal(LocalServers.Describe(Program(@"C:\Program Files\PostgreSQL\17\bin\postgres.exe")), ("Postgres", true), "Postgres is a service");
        Equal(What(@"C:\Users\me\AppData\Local\Temp\go-build12\b001\exe\shop.exe", "shop"), "Go", "go run");
        Equal(What(@"C:\Users\me\code\shop\bin\Debug\net10.0\Shop.exe", "Shop.exe"), ".NET", "dotnet run");
        Equal(What(@"C:\code\shop\target\debug\shop.exe", ""), "Rust", "cargo run");
        Equal(What(@"C:\tools\Mailpit.exe", ""), "Mailpit", "anything else goes by its name");
    }

    private void Servers()
    {
        static ServerCandidate C(int id, int parent, long start, string bound, string path, string command, params int[] ports) => new(Program(path, command, id: id, parent: parent, start: start), [.. ports.Select(p => new Listener(id, p, bound))]);
        static ServerCandidate N(int id, int parent, string bound, params int[] ports) => C(id, parent, id, bound, Node, "node x.js", ports);
        static List<string> Urls(params ServerCandidate[] list) => [.. LocalServers.From(list, Home).OrderBy(s => s.Id).Select(s => s.Url)];

        var shared = LocalServers.From([N(11, 10, "0.0.0.0", 3000), N(10, 1, "0.0.0.0", 3000), N(12, 10, "0.0.0.0", 3000)], Home);
        Check(shared.Count == 1 && shared[0].Id == 10, "workers fold into their parent");
        Equal(LocalServers.From([N(10, 1, "127.0.0.1", 3000, 9229)], Home).Select(s => s.Port).ToList(), [3000], "Node's debugger is left out");
        Equal(Urls(N(1, 0, "192.168.1.4", 3000)), ["http://192.168.1.4:3000"], "one address only");
        Equal(Urls(N(1, 0, "0.0.0.0", 3000)), ["http://localhost:3000"], "every address");
        Equal(Urls(N(1, 0, "127.0.0.1", 3000), N(2, 0, "::1", 3000)), ["http://127.0.0.1:3000", "http://[::1]:3000"], "one port on two addresses");
        Equal(Urls(N(1, 0, "::", 3000), N(2, 0, "127.0.0.1", 3000)), ["http://[::1]:3000", "http://127.0.0.1:3000"], "everywhere, and one address");
        Equal(Urls(N(1, 0, "::", 3000), N(2, 0, "::", 3000)), ["http://localhost:3000"], "a shared socket is one server");

        var db = LocalServers.From([C(1, 0, 1, "127.0.0.1", @"C:\Program Files\PostgreSQL\17\bin\postgres.exe", "", 5432)], Home)[0];
        Check(db is { IsService: true, NoStop: not null, Url: "localhost:5432" } && db.Title(Home) == "Postgres", "a database can't be cut off");
        var linux = LocalServers.From([C(1, 0, 1, "127.0.0.1", @"C:\Program Files\WSL\wslrelay.exe", "", 3000)], Home)[0];
        Check(linux is { IsService: false, NoStop: not null, Folder: "", Url: "http://localhost:3000" } && linux.Title(Home) == "Linux (WSL)", "servers in Linux");
        Check(shared[0].NoStop == null && shared[0].Title(Home) == "shop" && shared[0].HideKey == @"Node c:\users\me\code\shop:3000", "a dev server");
        Equal(LocalServers.StopCommand("postgresql-x64-17"), "Stop-Service postgresql-x64-17", "how to stop a service");
        Equal(LocalServers.StopCommand("MSSQL$DEV"), "Stop-Service 'MSSQL$DEV'", "a service with an odd name");

        RunningProgram At(int id, int parent, long start, string name) => Program($@"C:\x\{name}.exe", id: id, parent: parent, start: start);
        var all = new[] { At(5, 1, 10, "python"), At(6, 5, 11, "python"), At(7, 6, 12, "Python"), At(8, 5, 11, "chrome"), At(9, 5, 3, "python") };
        Equal(LocalServers.WithWorkers(all[0], all).Select(p => p.Id).ToList(), [5, 6, 7], "workers end with their server; a browser it opened, or an id used again, doesn't");
    }

    private void Tunnels()
    {
        static string T(string line) { var (host, only) = LocalServers.Tunnel(CommandLine.Words(line)); return $"{host ?? "-"} {only}"; }
        Equal(T("ssh -fN -L 5433:db:5432 me@bastion"), "bastion True", "a tunnel");
        Equal(T("ssh -L5433:db:5432 -o SessionType=none box"), "box True", "a newer tunnel");
        foreach (var line in new[] { "ssh -p 22 box", "ssh -N box uptime", "ssh -i N box" }) Equal(T(line), "box False", "a session: " + line);
        LocalServer Ssh(string line, params int[] ports) => LocalServers.From([new(Program(@"C:\Windows\System32\OpenSSH\ssh.exe", line), [.. ports.Select(p => new Listener(1, p, "127.0.0.1"))])], Home)[0];
        Check(Ssh("ssh -N -L 5433:db:5432 box", 5433) is { NoStop: null, What: "SSH to box" }, "a tunnel can be stopped");
        Check(Ssh("ssh box", 5433).NoStop != null && Ssh("ssh -N box", 5433, 5434).NoStop != null, "a session can't");
    }
}

public sealed class LocalCodeGitSelfTest : SelfTest
{
    private static readonly char Nul = '\0';

    public override async Task Run() { Access(); Parsing(); Logs(); Verdicts(); Who(); Ignored(); Unpushed(); await Real(); }

    private void Access()
    {
        const string home = @"C:\Users\me";
        FolderAccess With(FolderChoice c) => new(c, home, [home + @"\OneDrive"], root => root switch { @"C:\" or @"D:\" => FolderAccess.Drive.Local, @"Q:\" => FolderAccess.Drive.Absent, _ => FolderAccess.Drive.Other });
        var plain = With(new());
        Equal(plain.Check(home + @"\code\x"), FolderAccess.Answer.Yes, "home folders are fine");
        Equal(plain.Check(@"D:\code"), FolderAccess.Answer.Yes, "another drive in the PC");
        Equal(plain.Check(home + @"\onedrive\Documents\x"), FolderAccess.Answer.Ask, "OneDrive needs a yes");
        Equal(plain.Check(home + @"\code\..\OneDrive\x"), FolderAccess.Answer.Ask, "no way round with ..");
        Equal(plain.Check(@"\\wsl.localhost\Ubuntu\home\me\x"), FolderAccess.Answer.No, "Linux and network folders only when added");
        Equal(plain.Check(@"Q:\x"), FolderAccess.Answer.Absent, "a drive that isn't there");
        var added = With(new() { Added = [home + @"\OneDrive\x", @"\\box\code"] });
        Check(added.Check(home + @"\OneDrive\x\y") == FolderAccess.Answer.Yes && added.Check(home + @"\OneDrive\z") == FolderAccess.Answer.Ask && added.Check(@"\\box\code\a") == FolderAccess.Answer.Yes, "only the added folder opens up");
        var all = With(new() { IncludeCloud = true });
        Check(all.Check(home + @"\OneDrive\x") == FolderAccess.Answer.Yes && all.Check(@"\\box\code") == FolderAccess.Answer.No, "the button covers OneDrive only");
        Check(new FolderChoice { Hidden = ["C:/code/Shop"] }.Hides(@"c:\code\shop"), "hidden projects");
    }

    private void Parsing()
    {
        Equal(LocalGit.CommonDir("gitdir: C:/r/.git/worktrees/a\n", @"D:\w"), @"C:\r\.git", "worktree link");
        Equal(LocalGit.CommonDir("gitdir: ../r/.git/worktrees/a", "/x/w"), "/x/r/.git", "relative worktree link");
        Equal(LocalGit.CommonDir("gitdir: ../.git/modules/a", "/x/w"), null, "submodule");
        Equal(LocalGit.CommonDir("odd", "/x/w"), null, "something else");

        var trees = LocalGit.ParseWorktrees($"worktree C:/r{Nul}HEAD aa{Nul}branch refs/heads/main{Nul}{Nul}worktree C:/w 1{Nul}HEAD bb{Nul}branch refs/heads/fix/cart{Nul}locked busy{Nul}{Nul}worktree C:/w2{Nul}HEAD cc{Nul}detached{Nul}prunable gone{Nul}{Nul}", Nul);
        Equal(trees.Select(t => t.Path).ToList(), [@"C:\r", @"C:\w 1", @"C:\w2"], "worktree paths");
        Check(trees[0].IsMain && !trees[1].IsMain && trees[1].Branch == "fix/cart" && trees[1].IsLocked && trees[2].Branch == null && trees[2].IsGone, "worktree notes");
        Equal(LocalGit.ParseWorktrees("worktree /r\r\nHEAD aa\r\nbare\r\n", '\n')[0], new CodeTree("/r") { IsMain = true, Head = "aa", IsBare = true }, "older git, with Windows line ends");

        var (paths, branch) = LocalGit.ParseStatus($"# branch.oid aa{Nul}# branch.head main{Nul}1 .M N... 100644 100644 100644 a b my file.txt{Nul}2 R. N... 100644 100644 100644 a b R100 new name{Nul}old name{Nul}u UU N... 1 2 3 4 a b c both.txt{Nul}? dir/{Nul}");
        Equal(paths, ["my file.txt", "new name", "both.txt", "dir/"], "status entries");
        Equal(branch, "main", "status branch");
        Equal(LocalGit.ParseStamps("200 aa\n100 bb\n"), (2, DateTime.UnixEpoch.AddSeconds(100)), "commit dates");
        Equal(LocalGit.ParsePulls("""[{"headRefName":"fix","headRefOid":"bb","number":7,"state":"MERGED"},{"number":8}]"""), [new CodePull(7, "MERGED", "fix", "bb")], "pull requests");
        Check(LocalGit.ParsePulls("not json") == null, "no answer isn't an empty list");

        Check(LocalGit.Sure(new(0, "", "warning: in the working copy of 'a', LF will be replaced by CRLF")), "a remark about line ends is fine");
        Check(!LocalGit.Sure(new(0, "", "warning: could not open directory 'deep/': Filename too long")) && !LocalGit.Sure(null) && !LocalGit.Sure(new(128, "", "")), "a folder git couldn't open isn't clean");
        Check(!LocalGit.Sure(new(0, new string('a', LocalGit.Most), "")) && LocalGit.Sure(new(0, "a", "")), "nor is half an answer about a huge project");
        Check(LocalGit.IsUntrusted(new(128, "", "fatal: detected dubious ownership in repository at 'C:/x'\nTo add an exception for this directory, call:\n\n\tgit config --global --add safe.directory C:/x")) && !LocalGit.IsUntrusted(new(128, "", "fatal: not a git repository")), "another account's folder");
    }

    private void Logs()
    {
        static string? In(string s) => AgentLogs.WorkingFolder(Encoding.UTF8.GetBytes(s));
        Equal(In("""{"type":"x","text":"say \"cwd\":\"/no\" ok"},{"cwd":"C:\\Users\\me\\a b","x":1}"""), @"C:\Users\me\a b", "the folder in a log, not in a chat");
        Equal(In("""{"cwd":"C:\\Users\\me\\cut"""), null, "half a line");
        Equal(In("""{"cwd":"relative"}"""), null, "not a full path");
        var root = TestFolder.Make();
        try
        {
            TestFolder.Write(Path.Combine(root, "claude", "projects", "C--code-shop", "1.jsonl"), "{\"type\":\"summary\"}\n");
            TestFolder.Write(Path.Combine(root, "claude", "projects", "C--code-shop", "2.jsonl"), "{\"cwd\":\"C:\\\\code\\\\shop\"}\n");
            TestFolder.Write(Path.Combine(root, "codex", "sessions", "2026", "03", "04", "rollout-1.jsonl"), "{\"payload\":{\"cwd\":\"C:\\\\code\\\\api\"}}\n");
            File.SetLastWriteTimeUtc(Path.Combine(root, "claude", "projects", "C--code-shop", "2.jsonl"), DateTime.UtcNow.AddHours(-1));
            var logs = new AgentLogs(Path.Combine(root, "claude"), Path.Combine(root, "codex"));
            Equal(logs.Folders(), [@"C:\code\api", @"C:\code\shop"], "folders from both agents");
            Equal(logs.Busy(DateTime.UtcNow), [@"C:\code\api"], "agents that wrote just now");
            Equal(new AgentLogs(Path.Combine(root, "none"), Path.Combine(root, "none")).Folders().Count, 0, "no agents here");
        }
        finally { TestFolder.Remove(root); }
    }

    private void Verdicts()
    {
        var repo = new CodeRepo("/r/.git", "/r") { DefaultBranch = "main", HasRemote = true };
        static CodeTree Tree(Action<CodeTree>? edit = null) { var t = new CodeTree("/w") { Head = "bb", Branch = "fix", Checked = true, Ahead = 0 }; edit?.Invoke(t); return t; }
        Verdict Of(CodeTree t, Presence? who = null) => Worktrees.Judge(t, repo, who ?? Presence.Nobody);
        static CodePull Pull(string state, string head) => new(7, state, "fix", head);

        Equal(Of(Tree(t => t.InDefault = true)), Verdict.Go("in main"), "clean and merged is safe");
        Equal(Of(Tree()), Verdict.Go("pushed, not merged"), "clean and pushed is safe");
        Equal(Of(Tree(t => t.Pull = Pull("OPEN", "bb"))), Verdict.Go("pushed · #7 open"), "an open pull request");
        Equal(Of(Tree(t => t.Ahead = 2)), Verdict.Keep("2 not pushed"), "unpushed is not safe");
        Equal(Of(Tree(t => { t.Ahead = 2; t.Pull = Pull("MERGED", "bb"); })), Verdict.Go("#7 merged"), "squash merged is safe");
        Check(!Of(Tree(t => { t.Ahead = 2; t.Pull = Pull("MERGED", "aa"); })).Safe, "commits after the merge are not safe");
        Check(!Of(Tree(t => { t.Ahead = 2; t.Pull = Pull("CLOSED", "bb"); })).Safe, "a closed pull request is not safe");
        Equal(Of(Tree(t => t.Ahead = null)), Verdict.Keep("not merged"), "no remote and not merged is not safe");
        foreach (var (name, edit) in new (string, Action<CodeTree>)[] { ("main folder", t => t.IsMain = true), ("locked", t => t.IsLocked = true), ("changed", t => t.Changes = 1), ("gone", t => t.IsGone = true),
            ("unchecked", t => t.Checked = false), ("half a rebase", t => t.Operation = "rebase"), ("no commits", t => t.Head = "0000") }) Check(!Of(Tree(edit)).Safe, name + " is not safe");
        Equal(Of(Tree(), new(["/w/src"], [])).Text, "agent working here", "an agent inside");
        Equal(Of(Tree(), new([], [("/w", "pwsh")])).Text, "open in a terminal", "a terminal inside");
        Equal(Of(Tree(), new([], [("/w/a", "node")])).Text, "in use by node", "a program inside");
        Equal(Of(Tree(), new([], [], p => p == "/w")).Text, "in use", "a folder Windows can't delete now");
        Check(Of(Tree(), new(["/r"], [("/w2", "pwsh")])).Safe, "others elsewhere don't matter");

        static string Kept(string? branch, string why) => Worktrees.Kept(new("/w", "r", "/r", "", "w", branch, "bb", false, false, Verdict.Go(why)));
        Equal(Kept("fix", "#7 merged"), "Its branch is still there.", "where the work is afterwards");
        Equal(Kept(null, "in main"), "Its commits are in main.", "without a branch");
        Equal(Kept(null, "pushed, not merged"), "Its commits are on the remote.", "on the server");

        static WorktreeRow Row(string name, Verdict v, bool main = false, bool agent = false) => new("/" + name, "r", "/r", "", name, name, "", main, agent, v);
        Equal(Worktrees.Sorted([Row("m", Verdict.Keep(""), main: true), Row("k", Verdict.Keep("")), Row("a", Verdict.Keep(""), agent: true), Row("z", Verdict.Go("")), Row("b", Verdict.Go(""))]).Select(r => r.Name).ToList(), ["b", "z", "a", "k", "m"], "safe ones first, main folders last");
    }

    private void Who()
    {
        static RunningProgram P(int id, int parent, string name, string folder, string command = "") => new(id, parent, id, $@"C:\bin\{name}.exe", command, folder);
        var who = Presence.From([P(1, 0, "GlassWidgets", @"C:\w"), P(2, 1, "git", @"C:\w"), P(3, 2, "git", @"C:\w"), P(4, 1, "pwsh", @"C:\t\"), P(5, 0, "claude", @"C:\a\src"),
            P(6, 0, "node", @"C:\n", @"node ""C:\x\node_modules\@anthropic-ai\claude-code\cli.js"""), P(7, 0, "git", @"C:\g"), P(8, 0, "cmd", "")], [@"C:\busy"], 1, null);
        Check(who.Process(@"C:\w") == null, "this app and its own git don't count");
        Equal(who.Process(@"C:\t"), "pwsh", "a terminal this app opened does");
        Equal(who.Process(@"C:\g"), "git", "and so does someone else's git");
        Check(who.Agent(@"C:\a") && who.Agent(@"C:\n") && who.Agent(@"C:\busy") && !who.Agent(@"C:\t"), "agents");
    }

    private void Ignored()
    {
        foreach (var p in new[] { "node_modules/", "app/dist/x.js", "a/b.pyc", ".claude/settings.local.json", ".vs/", "bin/Debug/net10.0/Shop.dll", "x64/Release/a.obj", "Desktop.ini" }) Check(Worktrees.IsRemade(p), "made again: " + p);
        foreach (var p in new[] { ".env", "data/", "config/settings.local.json", "out/results.csv", "logs/", "logs/train.log", "build/", "vendor/", "coverage/", ".vercel/", "bin/", "obj/", "bin/Debug/net10.0/shop.db", "tools/ffmpeg.exe" }) Check(!Worktrees.IsRemade(p), "matters: " + p);
    }

    private void Unpushed()
    {
        DateTime old = DateTime.UnixEpoch.AddSeconds(100), recent = DateTime.UnixEpoch.AddSeconds(900);
        static CodeRepo Repo(string name, CodeTree tree, bool remote = true) => new($"/{name}/.git", "/" + name) { DefaultBranch = "main", HasRemote = remote, Trees = [tree] };
        static CodeTree Tree(string name) => new("/" + name) { Head = "aa", Branch = "main", IsMain = true, Checked = true, Ahead = 0, HasUpstream = true, InDefault = true };
        CodeTree changed = Tree("a"), ahead = Tree("b"), local = Tree("d"), unchecked_ = Tree("e"), loose = Tree("f"), empty = Tree("g");
        (changed.Changes, changed.ChangedSince, ahead.Ahead, ahead.AheadSince, local.Ahead, local.HasUpstream) = (3, recent, 2, old, null, false);
        (unchecked_.Checked, unchecked_.Changes, loose.Branch, loose.HasUpstream, loose.InDefault, empty.Head) = (false, 1, "idea", false, false, "0000");
        var rows = UnpushedStore.From([Repo("a", changed), Repo("b", ahead), Repo("c", Tree("c")), Repo("d", local, false), Repo("e", unchecked_), Repo("f", loose), Repo("g", empty, false)]);
        Equal(rows.Select(r => r.Title).ToList(), ["b", "a", "d", "f", "g"], "oldest first, pushed and unchecked left out");
        Equal(rows.Select(r => r.Detail).ToList(), ["2 to push", "3 changed", "only on this PC", "no upstream", "no commits yet"], "reasons");
        var stray = Repo("h", Tree("h"));
        (stray.StrayCommits, stray.StrayBranches, stray.StraySince) = (4, 2, old);
        Equal(UnpushedStore.From([stray])[0].Detail, "4 on 2 other branches", "other branches");

        Check(new CodeScan { Failed = ["x"] } is { Missing: CodeScan.Lack.None, Caveat: "Couldn't check x" }, "a failure is said, not hidden");
        Equal(new CodeScan { Failed = ["x"], Untrusted = 1 }.Caveat, "Couldn't check x: another account's folder", "and why");
        Check(new CodeScan().Unseen == 0 && new CodeScan { Repos = [stray], Skipped = 2, Elsewhere = 1 } is { Unseen: 3, LeftOut: "3 folders not checked" }, "folders not looked at");
        Equal(new CodeScan { Repos = [stray], Elsewhere = 1 }.LeftOut, "1 folder on other drives not checked", "and where they are");
        Equal(new CodeScan { Repos = [stray], Skipped = 2 }.LeftOut, "2 folders in OneDrive not checked", "in OneDrive");
        Check(new CodeScan { Skipped = 2 }.Missing == CodeScan.Lack.Ask && new CodeScan { GitMissing = true }.Missing == CodeScan.Lack.Git && new CodeScan().Missing == CodeScan.Lack.Projects, "what's missing");
        Equal(new CodeRepo("", @"C:\code\shop.git").Name, "shop", "a bare project's name");
    }

    /// <summary>Everything together on throwaway projects, since what git says decides what gets deleted.</summary>
    private async Task Real()
    {
        if (Shell.Which("git") is not { } tool) return;
        var root = TestFolder.Make();
        var strange = false;
        async Task<Shell.Output?> Git(string folder, string[] args, double timeout)
        {
            var info = new ProcessStartInfo(tool) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = Encoding.UTF8, WorkingDirectory = root };
            foreach (var a in new[] { "-C", folder, "-c", "commit.gpgsign=false", "-c", "core.autocrlf=false" }.Concat(args)) info.ArgumentList.Add(a);
            foreach (var (k, v) in new Dictionary<string, string> { ["HOME"] = root, ["GIT_CONFIG_NOSYSTEM"] = "1", ["GIT_CONFIG_GLOBAL"] = Path.Combine(root, "none"), ["GIT_AUTHOR_NAME"] = "Test", ["GIT_AUTHOR_EMAIL"] = "test@example.com",
                ["GIT_COMMITTER_NAME"] = "Test", ["GIT_COMMITTER_EMAIL"] = "test@example.com", ["LC_ALL"] = "C" }) info.Environment[k] = v;
            if (strange) info.Environment["GIT_TEST_ASSUME_DIFFERENT_OWNER"] = "1";
            using var p = Process.Start(info)!;
            var output = p.StandardOutput.ReadToEndAsync();
            var errors = p.StandardError.ReadToEndAsync();
            await p.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
            return new(p.ExitCode, await output, await errors);
        }
        string In(string path) => Path.Combine(root, path);
        try
        {
            async Task Do(string folder, params string[] args) => Check(await Git(In(folder), args, 30) is { Ok: true }, "git " + string.Join(" ", args));
            Directory.CreateDirectory(In("shop"));
            await Do(".", "init", "-q", "--bare", "-b", "main", "server.git");
            await Do("shop", "init", "-q", "-b", "main");
            TestFolder.Write(In("shop/.gitignore"), ".env*\nout/\nlogs/\nnode_modules/\ntarget/\ndist/\nobj/\nlinked\nlinked/\n");
            await Do("shop", "add", ".");
            await Do("shop", "commit", "-q", "-m", "first");
            await Do("shop", "remote", "add", "origin", In("server.git"));
            await Do("shop", "push", "-q", "-u", "origin", "main");
            foreach (var name in new[] { "same", "ahead", "dirty", "busy" }) await Do("shop", "worktree", "add", "-q", "-b", name, In("w " + name));
            TestFolder.Write(In("w ahead/new.txt"));
            await Do("w ahead", "add", ".");
            await Do("w ahead", "commit", "-q", "-m", "second");
            TestFolder.Write(In("w dirty/new.txt"));

            var git = new LocalGit(Git);
            var access = new FolderAccess(new(), CodePath.Join(root, "home"), [], _ => FolderAccess.Drive.Local);
            var (main, gitDir) = LocalGit.Root(In("w same"), access) ?? default;
            Check(CodePath.Same(main ?? "", In("w same")) && CodePath.Same(gitDir ?? "", In("shop/.git")), "a worktree leads to its project");
            Check(LocalGit.Root(In("."), access) == null, "a folder without a project");
            var (repo, _) = await git.Inspect(gitDir!, main!, access);
            if (repo == null) { Check(false, "git answers"); return; }
            Check(repo is { Name: "shop", DefaultBranch: "main", HasRemote: true, Trees.Count: 5 }, "the project");
            CodeTree Tree(string name) => repo.Trees.First(t => CodePath.Name(t.Path) == name);
            Verdict Of(string name, Presence? who = null) => Worktrees.Judge(Tree(name), repo, who ?? Presence.Nobody);
            Equal(Of("w same"), Verdict.Go("in main"), "nothing of its own");
            Equal(Of("w ahead"), Verdict.Keep("1 not pushed"), "a commit of its own");
            Equal(Of("w dirty"), Verdict.Keep("1 file changed"), "a new file");
            Check(Tree("w dirty").ChangedSince is { } since && Math.Abs((DateTime.UtcNow - since).TotalMinutes) < 5, "since when");
            Equal(Of("w busy", new([], [(In("w busy"), "cmd")])).Text, "open in a terminal", "a terminal in it");
            Equal(UnpushedStore.From([repo]).Select(r => $"{r.Title}: {r.Detail}").Order().ToList(), ["shop/ahead: 1 to push", "shop/dirty: 1 changed"], "unpushed work");

            strange = true;
            var (refused, untrusted) = await git.Inspect(gitDir!, main!, access);
            Check(refused == null && untrusted, "a folder git doesn't trust is never called clean");
            strange = false;

            // Files git ignores
            TestFolder.Write(In("shop/.env"));
            TestFolder.Write(In("w same/target/CACHEDIR.TAG"));
            TestFolder.Write(In("w same/obj/project.assets.json"));
            async Task<string?> Kept(string path) { TestFolder.Write(In("w same/" + path)); var why = await Worktrees.OnlyHere(git, In("w same"), In("shop")); File.Delete(In("w same/" + path)); return why; }
            foreach (var p in new[] { "node_modules/a/index.js", "target/debug/app", "dist/app.js", ".env", "obj/x.txt" }) Equal(await Kept(p), null, p + " is made again or a copy");
            Equal(await Kept("out/results.csv"), "own files in out", "results are kept");
            Equal(await Kept("logs/a/train.jsonl"), "own files in logs", "logs are kept");
            Equal(await Kept("node_modules/.env.local"), "has its own .env.local", "keys in a folder that's made again");
            Equal(await Kept(".env.local"), "has its own .env.local", "keys are kept");
            foreach (var mark in new[] { "skip-worktree", "assume-unchanged" })
            {
                await Do("w same", "update-index", "--" + mark, ".gitignore");
                Equal(await Worktrees.OnlyHere(git, In("w same"), In("shop")), null, $"{mark} on a file that's the same in the main folder");
                File.AppendAllText(In("w same/.gitignore"), "mine/\n");
                Check(await git.Ask(In("w same"), ["status", "--porcelain"]) is { Ok: true, Out: "" }, "git says nothing about it");
                Equal(await Worktrees.OnlyHere(git, In("w same"), In("shop")), "has its own .gitignore", $"a change hidden by {mark}");
                await Do("w same", "update-index", "--no-" + mark, ".gitignore");
                await Do("w same", "checkout", "--", ".gitignore");
            }

            WorktreeRow Row(string name) { var t = Tree(name); return new(t.Path, "shop", repo.Main, gitDir!, name, t.Branch, t.Head, false, false, Verdict.Go("")); }
            Task<string?> Remove(string name, Presence? who = null, Func<string, string?>? unlink = null) => Worktrees.Remove(git, Row(name), access, () => who ?? Presence.Nobody, unlink ?? (_ => null));
            Equal(await Remove("w ahead"), "Kept w ahead: 1 not pushed", "checked again before removing");
            Equal(await Remove("w same", unlink: _ => "a link is in the way"), "Kept w same: a link is in the way", "links first");
            Equal(await Remove("w same", new([In("w same")], [])), "Kept w same: agent working here", "an agent that came in the meantime");
            TestFolder.Write(In("w same/out/late.csv"));
            Equal(await Remove("w same"), "Kept w same: own files in out", "results that came in the meantime");
            Check(Directory.Exists(In("w same")), "still there after all that");
            File.Delete(In("w same/out/late.csv"));
            Equal(await Remove("w same"), null, "removing");
            Check(!Directory.Exists(In("w same")) && File.Exists(In("shop/.gitignore")), "only that folder is gone");
            Equal(await Remove("w same"), "w same has changed since", "removing it twice");
        }
        finally { TestFolder.Remove(root); }
    }
}

public sealed class LocalCodeDiskSelfTest : SelfTest
{
    public override async Task Run()
    {
        var home = TestFolder.Make();
        try { await Files(home); Projects(home); Tools(); Sizes(); }
        finally { TestFolder.Remove(home); }
    }

    private static RunningProgram P(string path, string command = "", string folder = "") => new(1, 0, 1, path, command, folder);
    private static readonly RunningProgram Idle = P(@"C:\Windows\explorer.exe");

    private async Task Files(string home)
    {
        string text = new('x', 100_000);
        string In(string path) => Path.Combine(home, path);
        TestFolder.Write(In("cache/a/b/one"), text);
        TestFolder.Write(In("cache/two"), text);
        TestFolder.Write(In("precious/keep"), text);
        Directory.CreateSymbolicLink(In("cache/out"), In("precious"));
        File.CreateSymbolicLink(In("cache/a/file-out"), In("precious/keep"));
        Equal(DiskFiles.Size(home, "cache"), 2 * 102_400L, "two files, and nothing behind a link");
        Equal(DiskFiles.Size(home, "none"), null, "a missing folder");
        using (var stopped = new CancellationTokenSource()) { stopped.Cancel(); Equal(DiskFiles.Size(home, "cache", stopped.Token), null, "stopping"); }
        // The folder itself, or one above it, is a link.
        TestFolder.Write(In("elsewhere/pip/keep"));
        Directory.CreateSymbolicLink(In("linked"), In("elsewhere"));
        foreach (var bad in new[] { "linked", "linked/pip", "../elsewhere", "elsewhere//pip", "", ".", "cache/two" }) Equal(DiskFiles.Real(home, bad), null, $"\"{bad}\" is refused");
        Check(DiskFiles.Real(home, "elsewhere/pip") != null, "a plain folder is fine");

        // Clearing, with a stand-in for the Recycle Bin.
        TestFolder.Write(In(".gradle/caches/big"), text);
        List<string> recycled = [];
        IReadOnlyList<RunningProgram>? running = [Idle];
        string? trouble = null;
        var host = new DiskHost(() => running, p => { if (trouble != null) return trouble; recycled.Add(p); Directory.Move(p, In("bin" + recycled.Count)); return null; }, a => a());
        var gradle = CleanupTarget.Known(home).First(t => t.Id == "gradle");
        async Task<string?> Refused(CleanupTarget t) => (await DiskRescueStore.Clear(t, host, home)).Refused;
        // Its path is written the Windows way, so it's only a folder there; elsewhere the checks before that still count.
        running = [P(@"C:\jdk\bin\java.exe", "java -Xmx2g org.gradle.launcher.daemon.bootstrap.GradleDaemon 8.5")];
        Equal(await Refused(gradle), "Gradle is running. Quit it, then clear", "a tool that's running");
        running = null;
        Equal(await Refused(gradle), "Couldn't check what's running, so nothing was cleared", "nobody knows what's running");
        running = [Idle];
        Equal(await Refused(gradle with { Below = "precious" }), "That folder isn't on the list", "a changed path is off the list");
        Equal(await Refused(CleanupTarget.Known(home).First(t => t.Id == "ollama")), "That folder isn't on the list", "models are only listed");

        TestFolder.Write(In("code/app/package.json"), "{}");
        TestFolder.Write(In("code/app/node_modules/left-pad/index.js"), text);
        var app = CleanupTarget.Of(In("code/app"));
        running = [P("/usr/bin/node", "node server.js", In("code/app"))];
        Equal(await Refused(app), "Something is running in that project. Stop it, then clear", "a server in that project");
        running = [P("/bin/esbuild", In("code/app/node_modules/esbuild/esbuild") + " --service")];
        Equal(await Refused(app), "Something is running in that project. Stop it, then clear", "a program from its packages");
        running = [P(@"C:\x\pwsh.exe", "pwsh", In("code/app"))];
        trouble = "Windows couldn't move it";
        Equal(await Refused(app), trouble, "a terminal there is fine, but the bin said no");
        trouble = null;
        Equal(await DiskRescueStore.Clear(app, host, home), new(102_400, 0, true), "packages go to the Recycle Bin");
        Equal(recycled, [app.Path], "and nothing else does");
        Equal(await Refused(app), "That folder moved or is a link, so it was left alone", "clearing it twice");
        Directory.CreateSymbolicLink(In("code/app/node_modules"), In("precious"));
        Equal(await Refused(app), "That folder moved or is a link, so it was left alone", "a link in its place");
        File.Delete(In("code/app/package.json"));
        Equal(await Refused(app), "That project has no package.json now, so it was left alone", "no longer a project");
        Equal(await Refused(app with { Below = "src" }), "That folder isn't on the list", "only node_modules of a project");
        Check(File.Exists(In("precious/keep")) && File.Exists(In("elsewhere/pip/keep")), "nothing behind a link was touched");
    }

    private void Projects(string home)
    {
        string In(string path) => Path.Combine(home, path);
        TestFolder.Write(In("work/app/package.json"), "{}");
        TestFolder.Write(In("work/app/node_modules/a"));
        TestFolder.Write(In("work/bare/node_modules/a"));
        TestFolder.Write(In("work/fresh/package.json"), "{}");
        Directory.CreateSymbolicLink(In("work/short"), In("work/app"));
        FolderAccess Access(FolderAccess.Drive d) => new(new(), In("home"), [], _ => d);
        (string?, string?) Add(string path) => DiskFiles.Project(In(path), Access(FolderAccess.Drive.Local));
        Equal(Add("work/app"), (CodePath.Clean(In("work/app")), null), "adding a project");
        Equal(Add("work/short"), (CodePath.Clean(In("work/app")), null), "adding it through a link gives the real folder");
        Check(Add("work/bare") is (null, { } a) && a.Contains("package.json") && Add("work/fresh") is (null, { } b) && b.Contains("node_modules") && Add(".").Item1 == null, "not a project");
        Check(DiskFiles.Project(In("work/app"), Access(FolderAccess.Drive.Other)).Path == null, "not on a network drive");
    }

    private void Tools()
    {
        const string home = @"C:\Users\me";
        var known = CleanupTarget.Known(home);
        Equal(known.Select(t => t.Id).Distinct().Count(), known.Count, "ids are unique");
        foreach (var t in known) Equal(DiskFiles.IsAllowed(t, home), t.IsClearable, t.Id + " on the list");
        Equal(known[0].Path, @"C:\Users\me\AppData\Local\npm-cache\_cacache", "npm's folder");
        Check(known.Where(t => t.Kind is CleanupKind.Command or CleanupKind.CommandOnly).All(t => t.Command != null) && known.Where(t => t.Kind == CleanupKind.Recycle).All(t => t.Tool != null), "each has a way to go");

        bool Running(string id, string path, string command = "") => DiskFiles.Runs(known.First(t => t.Id == id).Tool!, P(path, command));
        const string npm = @"""node.exe"" ""C:\Program Files\nodejs\node_modules\npm\bin\npm-cli.js"" ";
        Check(Running("npm", @"C:\n\node.exe", npm + "install left-pad") && Running("npm", @"C:\n\node.exe", npm + "ci"), "npm install blocks npm");
        Check(!Running("npm", @"C:\n\node.exe", npm + "run dev") && !Running("npm", @"C:\n\node.exe", npm + "exec some-server") && !Running("npm", @"C:\n\node.exe", npm + "--silent start"), "npm run dev doesn't");
        Check(Running("go", @"C:\Program Files\Go\bin\go.exe") && !Running("go", @"C:\Google\Google.exe", "google go"), "Go");
        Check(Running("pip", @"C:\Python313\python.exe", "python -m pip install x") && Running("pip", @"C:\Python313\python.exe", @"python C:\Python313\Scripts\pip.exe install x"), "pip");
        Check(Running("cargo", @"C:\x\rustc.exe") && !Running("cargo", @"C:\x\notepad.exe", "notepad cargo"), "Cargo");
        Check(Running("nuget", @"C:\Program Files\Microsoft Visual Studio\2026\Community\Common7\IDE\devenv.exe"), "Visual Studio");

        Equal(DiskFiles.Answer("global-packages: C:\\Users\\me\\.nuget\\packages\\\r\n"), @"C:\Users\me\.nuget\packages", "where .NET keeps packages");
        Equal(DiskFiles.Answer("info : global-packages: D:\\nuget\\\r\n"), @"D:\nuget", "the way older versions say it");
        Equal(DiskFiles.Answer("undefined\n"), null, "no folder");
        Equal(DiskFiles.Answer(""), null, "no answer");
        bool Same(string id, string answer) => DiskFiles.IsSameCache(DiskFiles.Answer(answer), known.First(t => t.Id == id));
        Check(Same("npm", @"C:\Users\me\AppData\Local\npm-cache") && Same("yarn", @"C:\Users\me\AppData\Local\Yarn\Cache\v6") && Same("pnpm", @"c:\users\me\appdata\local\pnpm\store\v10"), "the folder we measured");
        Check(!Same("npm", @"D:\npm-cache") && !Same("uv", @"C:\Users\me\AppData\Local") && !Same("go", "off"), "another folder isn't cleared");
    }

    private void Sizes()
    {
        Equal(DiskFiles.DockerSize("5.214GB (80%)"), 5_214_000_000L, "Docker's sizes");
        Check(DiskFiles.DockerSize("0B") == 0 && DiskFiles.DockerSize("312kB") == 312_000 && DiskFiles.DockerSize("1.5MiB") == 1_500_000 && DiskFiles.DockerSize("lots") == null, "small and odd ones");
        Equal(DiskFiles.BuildCache("{\"Type\":\"Images\",\"Reclaimable\":\"9GB (50%)\"}\n{\"Type\":\"Build Cache\",\"Reclaimable\":\"2GB\"}\n"), 2_000_000_000L, "the build cache");
        Equal(DiskFiles.BuildCache("oops"), null, "no answer from Docker");
        Check(DiskRescueStore.Size(9L << 30) == "9 GB" && DiskRescueStore.Size((long)(31.2 * (1L << 30))) == "31.2 GB" && DiskRescueStore.Size(2L << 40) == "2 TB", "sizes in words");
        var known = CleanupTarget.Known("/h");
        CleanupItem Item(string id, long mb) => new(known.First(t => t.Id == id), mb << 20);
        Equal(DiskRescueStore.Sorted([Item("ollama", 9000), Item("npm", 100), Item("pip", 10), Item("nuget", 300)]).Select(i => i.Target.Id).ToList(), ["nuget", "npm", "ollama"], "clearable ones first, small ones left out");
        var sample = new DiskRescueStore(true, new(() => null, _ => "no", _ => { }));
        Check(sample.Glance(DateTime.UtcNow) is { Value: "86", Unit: "GB", Alert: false, Caption: "free, 25.7 GB to clear" }, "the simple look: " + sample.Glance(DateTime.UtcNow));
    }
}

public sealed class LocalCodeWidgetsSelfTest : SelfTest
{
    public override Task Run() { Containers(); Commands(); Buttons(); Connection(); return Task.CompletedTask; }

    private void Containers()
    {
        const string ps = """
            {"Command":"\"/docker-entrypoint.…\"","ID":"a762a2b37a1d","Image":"nginx","Labels":"maintainer=NGINX,com.docker.compose.project=shop","Names":"shop-web-1","Ports":"0.0.0.0:8080-\u003e80/tcp, [::]:8080-\u003e80/tcp, 443/tcp","State":"running","Status":"Up 3 hours (healthy)"}
            {"ID":"b1","Image":"worker","Labels":"","Names":"worker","Ports":"","State":"running","HealthStatus":"unhealthy","Status":"Up About a minute (unhealthy)"}
            {"ID":"c1","Image":"job","Labels":"","Names":"job","Ports":"","State":"exited","HealthStatus":"","Status":"Exited (1) 2 weeks ago"}
            {"ID":"d1","Image":"db","Labels":"","Names":"db","Ports":"","State":"exited","HealthStatus":"","Status":"Exited (137) 5 minutes ago"}
            garbage
            """;
        var list = Docker.Parse(ps);
        Check(list.Count == 4 && list[0].Ports.SequenceEqual([new(8080, 80)]) && list[0] is { Health: "healthy", Project: "shop" }, "container fields");
        Equal(list.Select(c => c.Summary).ToList(), ["up 3h", "unhealthy", "failed (1) 2w ago", "stopped 5m ago"], "container words");
        Equal(Docker.Sorted(list).Select(c => c.Name).ToList(), ["worker", "shop-web-1", "job", "db"], "trouble first");
        Check(Container.Age("Up About an hour") == "1h" && Container.Age("Up Less than a second") == "1s" && Container.Age("Created") == null, "ages");
        Equal(Docker.Ports("0.0.0.0:9000-9002->9000-9002/tcp, :::53->53/udp, 127.0.0.1:15432->5432/tcp").Select(p => p.Host).ToList(), [9000, 9001, 9002, 15432], "port ranges, pages first");
        var stats = Docker.WithStats(list[0], """{"CPUPerc":"0.03%","ID":"a762a2b37a1d","MemUsage":"2.352MiB / 982.5MiB"}""");
        Check(stats is { Cpu: "0.03%", Memory: "2.352MiB" } && Docker.WithStats(list[1], """{"CPUPerc":"1%","ID":"a7"}""").Cpu == null, "container stats");
        static (Docker.Trouble Kind, string Text) Of(string err) => Docker.Problem(new(1, "", err));
        foreach (var off in new[]
        {
            "Cannot connect to the Docker daemon at tcp://localhost:2375. Is the docker daemon running?",
            "error during connect: Get \"http://%2F%2F.%2Fpipe%2FdockerDesktopLinuxEngine/v1.47/containers/json\": open //./pipe/dockerDesktopLinuxEngine: The system cannot find the file specified.",
            "failed to connect to the docker API at npipe:////./pipe/dockerDesktopLinuxEngine; check if the path is correct and if the daemon is running: open",
        }) Equal(Of(off).Kind, Docker.Trouble.NotRunning, "Docker is off: " + off[..30]);
        Check(Of("open //./pipe/docker_engine: Access is denied.").Kind == Docker.Trouble.Failed && Of("a\nodd\r\n") == (Docker.Trouble.Failed, "odd") && Docker.Problem(new(0, "", "", true)).Text == "Docker isn't answering", "other problems");
        static string? Host(string host) => Docker.Context("""[{"Name":"x","Endpoints":{"docker":{"Host":"HOST","SkipTLSVerify":false}}}]""".Replace("HOST", host))?.Host;
        Check(Host("npipe:////./pipe/dockerDesktopLinuxEngine") == null && Host("ssh://me@box.example") == "box.example" && Host("tcp://127.0.0.1:2375") == null, "where Docker runs");
        Check(Docker.On("prod").SequenceEqual(["--context", "prod"]) && Docker.On(null).Length == 0, "commands name the context");
        Equal(new ContainersStore(true, _ => true, _ => true).Glance(DateTime.UtcNow).Caption, "orders-…rker-1 unhealthy", "the simple look names the one in trouble");
    }

    private void Commands()
    {
        var now = DateTime.UtcNow;
        CommandResult Read(int status, string o, string err = "", bool timedOut = false, string alert = "") => CommandResult.Read(new(status, o, err, timedOut), alert, now);
        var first = Read(0, "\n 42 \r\na\nb\nc\nd\n");
        Check(first is { Hero: "42", Problem: null } && first.Rest.SequenceEqual(["b", "c", "d"]), "first line and last lines");
        var failed = Read(2, "x", "a\nbad flag");
        Check(failed is { Hero: "", Problem: "Exit 2" } && failed.Rest.SequenceEqual(["a", "bad flag"]), "exit code");
        Equal(Read(-1, "", timedOut: true).Problem, "Stopped after 30 s", "timeout");
        Check(Read(0, "") is { Problem: null, Hero: "" }, "no output");
        Check(Read(0, "All DOWN", alert: "down").Alert && !Read(0, "up", alert: "down").Alert && !Read(0, "x", alert: " ").Alert, "alert text");
        Equal(UserCommand.Lines("\u001B[1;32mok\u001B[0m\n10%\r55%\r100%\n\u001B]0;title\u0007x\r\n"), ["ok", "100%", "x"], "terminal codes");
        Check(CommandResult.Read(null, "", now).Problem != null, "no PowerShell");
        CommandResult good = Read(0, "4"), bad = Read(1, "");
        Check(CommandResult.StillShown(good, bad) == good && CommandResult.StillShown(good, good) == null && CommandResult.StillShown(null, bad) == null, "a failure keeps the last value");
        Check(CommandResult.StillShown(good, Read(1, "down", alert: "down")) == null, "unless it's the news");
        const string xml = "#< CLIXML\r\n<Objs Version=\"1.1.0.1\" xmlns=\"http://schemas.microsoft.com/powershell/2004/04\"><Obj S=\"progress\" RefId=\"0\"></Obj><S S=\"Error\">Get-Foo : The term 'Get-Foo' is not_x000D__x000A_</S><S S=\"Error\">recognized &lt;here&gt;_x000D__x000A_</S><S S=\"Error\">At line:2 char:1_x000D__x000A_</S><S S=\"Error\">+ Get-Foo_x000D__x000A_</S></Objs>";
        Equal(UserCommand.Reasons(xml), ["Get-Foo : The term 'Get-Foo' is not recognized <here>"], "Windows PowerShell's errors as words");
        Equal(UserCommand.Reasons("fatal: one\nhint: two"), ["fatal: one", "hint: two"], "a program's own errors");
        Check(UserCommand.Checked("a # note").StartsWith("a # note\n", StringComparison.Ordinal), "nothing is added to the person's last line");
        Check(CommandSetup.Presets.Length == 5 && CommandSetup.Presets.All(p => !p.Setup.IsEmpty && p.Setup.Seconds >= 300), "five presets");
        var sample = new MyCommandStore(true, s => s);
        Check(sample.Glance(now) is { Value: "214", Unit: "GB", Caption: "Free disk" } && sample.Interval == TimeSpan.FromMinutes(5), "sample command");
    }

    private void Buttons()
    {
        Equal(ActionButtons.Address("example.com/a")?.AbsoluteUri, "https://example.com/a", "address without https");
        Equal(ActionButtons.Address("localhost:3000")?.AbsoluteUri, "http://localhost:3000/", "local address");
        foreach (var fine in new[] { "spotify://playlist/x", "mailto:a@example.com", "ms-settings:display", "https://example.com/?q=1" }) Check(ActionButtons.Address(fine) != null, "fine: " + fine);
        foreach (var bad in new[] { "file:///c:/x.exe", "javascript:alert(1)", "data:text/html,x", "two words", "word", "", @"C:\x.exe", @"\\box.example\x", "search-ms:query=x", "shell://x", "ms-msdt://x", "example.com:port" }) Check(ActionButtons.Address(bad) == null, "refused: " + bad);
        var now = DateTime.UtcNow;
        Check(!ActionButtons.IsAnswer(now, now.AddSeconds(0.2)) && ActionButtons.IsAnswer(now, now.AddSeconds(2)) && !ActionButtons.IsAnswer(null, now), "a double-click isn't a yes");
        Check(ActionButtons.Problem(new(0, "", "")) == null && ActionButtons.Problem(new(1, "", "a\nb\n")) == "Exit 1: b" && ActionButtons.Problem(new(3, "", "")) == "Exit 3" && ActionButtons.Problem(null) != null, "button result");
        Check(ActionButtons.Icons.Length == 24 && ActionButtons.Icons.Distinct().Count() == 24, "24 icons");
        Equal(Enumerable.Range(1, 8).Select(ActionButtons.Columns).ToList(), [1, 2, 3, 2, 3, 3, 4, 4], "how buttons are laid out");
        var item = new ActionItem { Name = "Deploy", Kind = ActionKind.Command, Value = "git push", Confirm = true };
        var text = System.Text.Json.JsonSerializer.Serialize(item);
        Check(text.Contains("\"Command\"") && System.Text.Json.JsonSerializer.Deserialize<ActionItem>(text) == item, "buttons are kept as they were");
        Check(new ActionItem { Value = " " }.Ready == false && new ActionItem { Kind = ActionKind.Link, Value = "word" }.Ready == false && item.Ready, "unfinished buttons");
        Equal(new ActionButtonsStore(true, _ => null, _ => "").Glance(now).Caption, "6 buttons", "the simple look");
    }

    private void Connection()
    {
        static ConnectionRound R(CheckTime a, CheckTime b, double? dns = 12, bool page = false) => new(a, b, dns is { } d ? CheckTime.Of(d) : CheckTime.Lost, page);
        static CheckTime T(double ms) => CheckTime.Of(ms);
        static ConnectionWord Word(bool? router, params ConnectionRound[] rounds) => ConnectionState.Judge(rounds, router, false).Word;
        ConnectionRound good = R(T(14), T(18)), dead = R(CheckTime.Lost, CheckTime.Lost);
        Equal(Word(true), ConnectionWord.Checking, "nothing checked yet");
        Equal(Word(null, good), ConnectionWord.Good, "good");
        Equal(Word(true, good, dead), ConnectionWord.RouterOnly, "router only");
        Equal(Word(false, good, dead), ConnectionWord.Offline, "offline");
        Equal(Word(null, R(CheckTime.Lost, CheckTime.Skipped, null)), ConnectionWord.Offline, "offline without a router");
        Equal(Word(null, R(T(14), CheckTime.Skipped, null)), ConnectionWord.NoDns, "no DNS");
        Equal(Word(null, R(T(14), T(14), 450)), ConnectionWord.SlowDns, "slow DNS");
        Equal(Word(null, R(CheckTime.Lost, T(5), page: true)), ConnectionWord.SignIn, "sign-in page");
        Equal(Word(null, [.. Enumerable.Repeat(R(T(300), T(280)), 3)]), ConnectionWord.Slow, "slow");
        Equal(Word(null, [.. Enumerable.Repeat(R(CheckTime.Lost, T(20)), 10)]), ConnectionWord.Good, "one host blocked by the network isn't packet loss");
        var s = ConnectionState.Judge([.. Enumerable.Repeat(good, 8), dead, R(T(1040), T(1090)), good], true, false);
        Check(s.Word == ConnectionWord.Patchy && Math.Abs(s.Loss!.Value - 2.0 / 11) < 0.001, "patchy");
        Equal(ConnectionState.Judge([R(T(9), T(9), 40), R(T(9), T(9), 0.3)], true, false).Dns, 40, "remembered lookups don't count");
        Equal(ConnectionStore.Detail(ConnectionState.Judge([good], true, false)), "14 ms, DNS 12 ms", "details");

        Check(!ConnectionProbe.IsSignInPage("HTTP/1.1 200 OK\r\nServer: x\r\n\r\nMicrosoft Connect Test"), "Microsoft's page");
        Check(ConnectionProbe.IsSignInPage("HTTP/1.1 302 Found\r\nLocation: http://login.example\r\n\r\n") && ConnectionProbe.IsSignInPage("HTTP/1.1 200 OK\r\n\r\n<html>Welcome to Hotel Wi-Fi") && ConnectionProbe.IsSignInPage("HTTP/1.1 511 Network Authentication Required\r\n\r\n"), "a network's page");
        Check(!ConnectionProbe.IsSignInPage("HTTP/1.1 503 Service Unavailable\r\n\r\n") && !ConnectionProbe.IsSignInPage("") && !ConnectionProbe.IsSignInPage("HTTP/1.1 200 OK\r\nServer") && !ConnectionProbe.IsSignInPage("SSH-2.0-x"), "no proof");
        Check(ConnectionProbe.IsTunnel(53, "WireGuard Tunnel") && ConnectionProbe.IsTunnel(6, "TAP-Windows Adapter V9") && ConnectionProbe.IsTunnel(23, "Work") && !ConnectionProbe.IsTunnel(6, "Hyper-V Virtual Ethernet Adapter") && !ConnectionProbe.IsTunnel(71, "Intel(R) Wi-Fi 6E AX211"), "VPNs");

        Equal(ConnectionProbe.Rate([(0, 0), (1, 100), (2, 1100), (4, 3100)]), 8 * 1000.0, "speed without the slow start");
        Equal(ConnectionProbe.Rate([(0, 0), (1, 125)]), 1000.0, "a short test");
        Equal(ConnectionProbe.Rate([(0, 0)]), 0.0, "nothing came");
    }
}
