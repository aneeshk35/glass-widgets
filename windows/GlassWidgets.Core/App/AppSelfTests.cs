using System.Text;

namespace GlassWidgets;

/// <summary>What every widget builds on: reading JSON, redirects, quoting, files and when to refresh.</summary>
internal sealed class FoundationSelfTest : SelfTest
{
    public override async Task Run()
    {
        byte[] marked = [0xEF, 0xBB, 0xBF, .. "{\"a\":1}"u8];
        Equal(J.Parse(marked).Get("a").Int, 1L, "a file with a byte order mark");
        Check(!J.Parse([0xEF, 0xBB, 0xBF]).Exists && !J.Parse("").Exists, "nothing in it");

        bool Follows(string from, string to, bool headers = false) => Net.MayFollow(new Uri(from), new Uri(to), headers);
        Check(Follows("https://a.com/x", "https://b.com/y"), "another site without keys");
        Check(!Follows("https://a.com/x", "https://b.com/y", headers: true), "keys never go to another site");
        Check(Follows("https://a.com/x", "https://a.com/y", headers: true), "keys stay on the same site");
        Check(!Follows("https://a.com/x", "https://a.com:444/y", headers: true), "another port is another server");
        Check(!Follows("https://a.com/x", "http://a.com/x"), "never down to plain http");
        Check(!Follows("https://a.com/x", "http://localhost:3000/delete") && !Follows("https://a.com/x", "http://127.0.0.1/"), "never from the web to this PC");
        Check(!Follows("https://a.com/x", "https://localhost:8443/") && !Follows("https://a.com/x", "https://127.0.0.1/") && !Follows("https://a.com/x", "https://[::1]:8443/"), "nor with https");
        Check(Follows("http://localhost:3000/", "https://localhost:3443/"), "a local tool to its https address");
        Check(Follows("http://localhost:11434/a", "http://localhost:11434/b", headers: true), "a local tool to itself");

        Equal(Shell.Quote("plain-1.txt"), "plain-1.txt", "nothing to quote");
        Equal(Shell.Quote("it's"), "'it''s'", "a plain quote");
        foreach (var q in "'\u2018\u2019\u201A\u201B") Equal(Shell.Quote($"a{q}; calc"), $"'a{q}{q}; calc'", $"PowerShell also ends text at U+{(int)q:X4}");

        DateTime now = new(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        var every = TimeSpan.FromMinutes(5);
        Equal(WidgetStore.Due(now.AddMinutes(-2), now, every), TimeSpan.FromMinutes(3), "the rest of the wait");
        Equal(WidgetStore.Due(now.AddMinutes(-6), now, every), TimeSpan.Zero, "overdue");
        Equal(WidgetStore.Due(DateTime.MinValue, now, every), TimeSpan.Zero, "never refreshed");
        Equal(WidgetStore.Due(now.AddHours(3), now, every), TimeSpan.Zero, "the clock was three hours ahead");

        var path = AppPaths.File("foundation-test.json");
        Check(AppPaths.WriteSafely(path, "one"u8) && AppPaths.WriteSafely(path, "two"u8) && Encoding.UTF8.GetString(await File.ReadAllBytesAsync(path)) == "two", "a file is replaced");
        Check(Directory.GetFiles(AppPaths.Data, "foundation-test.json.*.tmp").Length == 0, "no temp file left");
        File.Delete(path);

        // A folder in the file's place can never be written over.
        var stuck = AppPaths.File("foundation-stuck.json");
        Directory.CreateDirectory(stuck);
        Check(!AppPaths.WriteSafely(stuck, "one"u8), "it can't be written");
        var clock = System.Diagnostics.Stopwatch.StartNew();
        for (var i = 0; i < 10; i++) AppPaths.WriteSafely(stuck, "one"u8);
        Check(clock.Elapsed < TimeSpan.FromSeconds(2), "a file that stays locked is waited for once, not at every save");
        Directory.Delete(stuck);
        Check(AppPaths.WriteSafely(stuck, "two"u8), "and it's written as soon as it can be");
        File.Delete(stuck);
    }
}
