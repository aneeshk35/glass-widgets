using System.Reflection;
using System.Runtime.CompilerServices;

namespace GlassWidgets;

/// <summary>A group of checks on made-up data. Give it a parameterless constructor; it's found by itself.</summary>
public abstract class SelfTest
{
    public int Count { get; private set; }
    public List<string> Failures { get; } = [];
    public virtual string Name => GetType().Name.Replace("SelfTest", "");
    public abstract Task Run();

    protected void Check(bool ok, string what, [CallerLineNumber] int line = 0) { Count++; if (!ok) Failures.Add($"line {line}: {what}"); }

    protected void Equal<T>(T got, T want, string what, [CallerLineNumber] int line = 0)
    {
        var same = got is System.Collections.IEnumerable a and not string && want is System.Collections.IEnumerable b
            ? a.Cast<object?>().SequenceEqual(b.Cast<object?>()) : EqualityComparer<T>.Default.Equals(got, want);
        Check(same, $"{what}: got {Text(got)}, want {Text(want)}", line);
    }

    private static string Text(object? v) => v is System.Collections.IEnumerable e and not string ? "[" + string.Join(", ", e.Cast<object?>()) + "]" : v?.ToString() ?? "null";
}

public static class SelfTests
{
    /// <summary>Runs every group in these assemblies at the same time. Returns 0 when all pass.</summary>
    public static async Task<int> RunAll(Assembly[] assemblies, string[] only, Action<string>? print = null)
    {
        print ??= Console.WriteLine;
        var groups = assemblies.SelectMany(a => a.GetTypes()).Where(t => t.IsSubclassOf(typeof(SelfTest)) && !t.IsAbstract)
            .Select(t => (SelfTest)Activator.CreateInstance(t, true)!).Where(g => only.Length == 0 || only.Contains(g.Name)).OrderBy(g => g.Name).ToList();
        await Task.WhenAll(groups.Select(async g =>
        {
            try { await Task.Run(g.Run).WaitAsync(TimeSpan.FromSeconds(90)); }
            catch (Exception e) { g.Failures.Add($"stopped by {e.GetType().Name}: {e.Message}\n{e.StackTrace}"); }
        }));
        foreach (var g in groups)
        {
            print($"{g.Name}: {(g.Failures.Count == 0 ? "passed" : "FAILED")} ({g.Count} checks)");
            foreach (var f in g.Failures.Take(20)) print("  FAIL " + f);
        }
        var bad = groups.Count(g => g.Failures.Count > 0);
        print($"{groups.Count - bad} of {groups.Count} groups passed");
        return bad == 0 && groups.Count > 0 ? 0 : 1;
    }
}
