using System.Text;

namespace GlassWidgets.Features.BlockDeck;

/// <summary>What BlockDeck writes, what something else could have written in its place, and its commands.</summary>
internal sealed class BlockDeckSelfTest : SelfTest
{
    private const string Good = """
        {"api":1,"version":"1.0.0","exe":"C:\\Apps\\Block Deck\\BlockDeck.exe","current":"blackhole","rain":true,"looks":[
         {"id":"blackhole","name":"Event Horizon","category":"Sci-fi","still":false,"moving":true,"rain":true,"thumb":"C:\\Looks\\blackhole\\thumb.jpg"},
         {"id":"reine","name":"Reine","category":"Scenery","still":true,"moving":false,"rain":false,"thumb":""}]}
        """;

    private static BlockDeckStatus? Parse(string s) => BlockDeckLink.Parse(Encoding.UTF8.GetBytes(s));
    private static string With(string looks, string rest = "") => $$"""{"api":1,"exe":"C:\\B\\BlockDeck.exe","current":"a","rain":false,"looks":{{looks}}{{rest}}}""";

    public override async Task Run()
    {
        Statuses();
        Paths();
        var folder = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"glass-blockdeck-{Guid.NewGuid():N}")).FullName;
        try { await Files(folder); await Commands(folder); }
        finally { Directory.Delete(folder, recursive: true); }
    }

    private void Statuses()
    {
        var s = Parse(Good);
        Check(s is { Api: 1, Current: "blackhole", Rain: true, IsNewer: false, Exe: @"C:\Apps\Block Deck\BlockDeck.exe" }, "a normal status");
        Equal(s?.Looks.Select(l => (l.Name, l.Category, l.Still, l.Thumb)).ToList(), [("Event Horizon", "Sci-fi", false, @"C:\Looks\blackhole\thumb.jpg"), ("Reine", "Scenery", true, "")], "its looks");
        Equal(s?.CurrentLook?.Name, "Event Horizon", "the one that's on");
        Check(s!.Same(Parse(Good)) && !s.Same(Parse(Good.Replace("Reine", "Rain"))) && !s.Same(Parse(Good.Replace("\"rain\":true,\"looks\"", "\"rain\":false,\"looks\""))) && !s.Same(null), "whether anything changed");
        Check(Parse("\uFEFF" + Good) != null, "with a byte order mark");
        Check(Parse(Good.Replace("\"api\":1", "\"api\":1,\"weather\":{\"deep\":[1,{}]},\"rain2\":[]")) is { Looks.Count: 2 }, "fields it doesn't know");
        Check(Parse(Good.Replace("\"api\":1", "\"api\":7")) is { IsNewer: true, Looks.Count: 2 }, "a newer one still shows what it can");
        Check(Parse("""{"api":2,"exe":"C:\\B\\BlockDeck.exe"}""") is { IsNewer: true, Looks.Count: 0, Current: "" }, "a newer one that lists nothing it knows");
        Check(Parse(Good.Replace("\"current\":\"blackhole\"", "\"current\":\"gone\"")) is { Current: "gone", CurrentLook: null }, "the look that's on was taken away");

        for (var cut = 0; cut < Good.TrimEnd().Length; cut++) if (Parse(Good[..cut]) != null) { Check(false, $"half-written, {cut} characters"); break; }
        foreach (var bad in new[] { "", "null", "7", "[]", "\"x\"", "{}", "\0\0\0\0", "{\"api\":1}", "<html>", new string('[', 5000), Good.Replace("\"api\":1", "\"api\":0"), Good.Replace("\"api\":1", "\"api\":\"1\""), Good.Replace("\"api\":1", "\"api\":-1"), Good.Replace("\"api\":1", "\"api\":1e99"), Good.Replace("\"api\":1,", "") })
            Check(Parse(bad) == null, "not a status: " + (bad.Length > 40 ? bad[..40] : bad));
        Check(BlockDeckLink.Parse([0xFF, 0xFE, 0x7B, 0, 0x7D, 0]) == null && BlockDeckLink.Parse(Encoding.UTF8.GetBytes(Good).Select(b => b == (byte)'H' ? (byte)0xFF : b).ToArray()) is null or { Looks.Count: 2 }, "bytes that aren't text");

        Equal(Parse(With("""[7,null,"x",[],{},{"id":5},{"id":""},{"id":" "},{"id":"--hide"},{"id":"-x"},{"id":"a/b"},{"id":"..\\b"},{"id":"a\"b"},{"id":"a\nb"},{"id":"\ud800"},{"id":"a"},{"id":"a","name":"twice"},{"id":"b c","name":5,"category":[],"still":"yes","thumb":{}}]"""))?.Looks.Select(l => l.Id + "=" + l.Name + "," + l.Still).ToList(),
            ["a=a,False", "b c=b c,False"], "looks that make no sense are left out");
        Check(Parse(With("{\"id\":\"a\"}")) is { Looks.Count: 0 } && Parse(With("\"none\"")) is { Looks.Count: 0 }, "a list that isn't one");
        Equal(Parse(With("[{\"id\":\"a\",\"name\":\" Two\\n\\t lines \\u202e\\u0007 \"}]"))?.Looks[0].Name, "Two lines", "a name for one line");
        Equal(Parse(With($"[{{\"id\":\"a\",\"name\":\"{new string('x', 5000)}\"}}]"))?.Looks[0].Name.Length, 80, "an endless name");
        Equal(Parse(With($"[{{\"id\":\"{new string('x', 121)}\"}}]"))?.Looks.Count, 0, "an endless id");
        Equal(Parse(With("[" + string.Join(',', Enumerable.Range(0, 5000).Select(i => $"{{\"id\":\"l{i}\"}}")) + "]"))?.Looks.Count, BlockDeckLink.MaxLooks, "an endless list");
        Equal(Parse(With("[]").Replace("\"current\":\"a\"", "\"current\":\"--hide\""))?.Current, "", "a current look that isn't one");

        Equal(Enumerable.Range(-1, 6).Select(BlockDeckLink.Meaning).ToList(), [BlockDeckAnswer.Failed, BlockDeckAnswer.Done, BlockDeckAnswer.Failed, BlockDeckAnswer.Unknown, BlockDeckAnswer.SomeLeft, BlockDeckAnswer.Failed], "exit codes");
        Check(BlockDeckLink.Say(BlockDeckAnswer.Done, "--next") == null && Enum.GetValues<BlockDeckAnswer>().Skip(1).All(a => BlockDeckLink.Say(a, "--next") is { Length: > 5 and < 60 }), "a few words for each problem");
        Check(BlockDeckLink.Say(BlockDeckAnswer.Unknown, "--apply") != BlockDeckLink.Say(BlockDeckAnswer.Unknown, "--next"), "a look that's gone is not an old BlockDeck");
    }

    private void Paths()
    {
        foreach (var ok in new[] { @"C:\BlockDeck\BlockDeck.exe", @"d:\My apps\blockdeck.EXE", "C:/x/BlockDeck.exe", @"C:\Ünï\BlockDeck.exe" }) Check(BlockDeckLink.IsBlockDeck(ok), "may run " + ok);
        foreach (var no in new[] { "", "BlockDeck.exe", @"\BlockDeck.exe", @".\BlockDeck.exe", "C:BlockDeck.exe", @"\\server\share\BlockDeck.exe", "//server/share/BlockDeck.exe", @"\\?\C:\x\BlockDeck.exe", @"\\.\C:\x\BlockDeck.exe", @"C:\x\cmd.exe", @"C:\x\BlockDeck.exe.bat",
            @"C:\x\BlockDeck.exe ", @"C:\x\BlockDeck.exe.", @"C:\x\NotBlockDeck.exe", @"C:\x\BlockDeck.exe:hidden.exe", @"C:\x:BlockDeck.exe", @"C:\x\BlockDeck.exe\", @"C:\x\..\BlockDeck.exe", @"C:\x\BlockDeck.exe"" --hide", "C:\\x\n\\BlockDeck.exe", @"file:///C:/x/BlockDeck.exe", "https://a.com/BlockDeck.exe", @"%TEMP%\BlockDeck.exe", @"C:\" + new string('x', 2000) + @"\BlockDeck.exe" })
        {
            Check(!BlockDeckLink.IsBlockDeck(no), "never runs " + no);
            Check(Parse(Good.Replace(@"C:\\Apps\\Block Deck\\BlockDeck.exe", System.Text.Json.JsonEncodedText.Encode(no).ToString())) == null, "a status that asks for it is refused: " + no);
        }
        foreach (var no in new[] { @"\\\\server\\share\\a.jpg", "//server/a.jpg", @"C:\\a.exe", "https://a.com/a.jpg", "a.jpg", @"C:\\a.jpg:b" })
            Equal(Parse(With($"[{{\"id\":\"a\",\"thumb\":\"{no}\"}}]"))?.Looks[0].Thumb, "", "a picture that isn't opened: " + no);
    }

    private async Task Files(string folder)
    {
        var path = Path.Combine(folder, "status.json");
        Equal(BlockDeckLink.Read(folder).File, BlockDeckFile.Missing, "no file");
        Equal(BlockDeckLink.Read(Path.Combine(folder, "nowhere")).File, BlockDeckFile.Missing, "no folder");
        File.WriteAllText(path, Good[..90]);
        Equal(BlockDeckLink.Read(folder).File, BlockDeckFile.Garbled, "half a file");
        File.WriteAllText(path, Good);
        Equal(BlockDeckLink.Read(folder).File, BlockDeckFile.Ready, "the whole file");
        using (File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) if (OperatingSystem.IsWindows()) Equal(BlockDeckLink.Read(folder).File, BlockDeckFile.Locked, "held by another program");
        File.WriteAllText(path, Good + new string(' ', BlockDeckLink.MaxBytes));
        Equal(BlockDeckLink.Read(folder).File, BlockDeckFile.Garbled, "a huge file isn't read");
        File.Delete(path);
        Directory.CreateDirectory(path);
        Equal(BlockDeckLink.Read(folder).File, BlockDeckFile.Missing, "a folder in its place");
        Directory.Delete(path);

        var store = new BlockDeckStore(false, folder);
        Equal(store.State, BlockDeckState.Loading, "before the first look");
        await store.Refresh();
        Equal(store.State, BlockDeckState.Missing, "not installed");
        File.WriteAllText(path, Good.Replace(@"C:\\Apps\\Block Deck", @"C:\\glass-widgets-nowhere"));
        await store.Refresh();
        Equal(store.State, BlockDeckState.Missing, "a status left behind by one that was removed");
        store.Next();
        Check(!store.Busy && store.Problem == null, "no buttons without it");

        var sample = new BlockDeckStore(true);
        sample.Next(); sample.HideAll(); sample.Open();
        Check(!sample.Busy && sample.Status?.CurrentLook != null && sample.Glance(DateTime.UtcNow).Caption == "Lantern Bay", "made-up data runs nothing");
    }

    /// <summary>A small program of Windows under BlockDeck's name: `where` answers 0, 1 or 2.</summary>
    private async Task Commands(string folder)
    {
        var over = 0;
        Task<BlockDeckAnswer> Do(string exe, params string[] args) => BlockDeckLink.Run(exe, args, TimeSpan.FromSeconds(20), () => Interlocked.Increment(ref over));
        Equal(await Do(Path.Combine(folder, "BlockDeck.exe"), "--next"), BlockDeckAnswer.NotStarted, "nothing there");
        if (!OperatingSystem.IsWindows()) return;
        var where = Path.Combine(Environment.SystemDirectory, "where.exe");
        Equal(await Do(where, "/q", "cmd.exe"), BlockDeckAnswer.NotStarted, "never another program");
        var exe = Path.Combine(folder, "BlockDeck.exe");
        File.WriteAllText(exe, "not a program");
        Equal(await Do(exe, "--next"), BlockDeckAnswer.NotStarted, "not a program");
        File.Copy(where, exe, overwrite: true);
        Equal(await Do(exe, "/q", "cmd.exe"), BlockDeckAnswer.Done, "done");
        Equal(await Do(exe, "/q", "glass-widgets-no-such-file"), BlockDeckAnswer.Failed, "failed");
        Equal(over, 5, "each says when it's over, once");

        File.WriteAllText(Path.Combine(folder, "status.json"), Good.Replace(@"C:\\Apps\\Block Deck\\BlockDeck.exe", exe.Replace("\\", "\\\\")));
        var store = new BlockDeckStore(false, folder);
        await store.Refresh();
        Check(store is { State: BlockDeckState.Ready, CanMove: true } && store.Glance(DateTime.UtcNow).Caption == "Event Horizon", "found");
        var same = store.Status;
        await store.Refresh();
        Check(ReferenceEquals(same, store.Status), "nothing new, nothing redrawn");
        File.WriteAllText(Path.Combine(folder, "status.json"), "{\"api\":1,");
        await store.Refresh();
        Equal(store.State, BlockDeckState.Missing, "a garbled file that stays garbled");
    }
}
