namespace GlassWidgets.Features.Desk;

/// <summary>Lists longer than a widget, a page at a time.</summary>
public static class Paging
{
    public static int Pages(int count, int per) => Math.Max(1, (count + per - 1) / per);

    /// <summary>The page itself, or the nearest one when the list has become shorter.</summary>
    public static int Fix(int page, int count, int per) => Math.Clamp(page, 0, Pages(count, per) - 1);

    public static List<T> Slice<T>(IReadOnlyList<T> items, int page, int per) => [.. items.Skip(Fix(page, items.Count, per) * per).Take(per)];
}
