namespace GlassWidgets;

/// <summary>Everything a widget says in the simple look: one big value, one short line, one shape.</summary>
public sealed record Glance(string Value, string Caption, string? Unit = null, Art? Art = null, bool Alert = false);

/// <summary>The shape in a simple widget.</summary>
public abstract record Art
{
    /// <summary>0 to 1, around the value.</summary>
    public sealed record Ring(double Value) : Art;
    /// <summary>Along the bottom edge.</summary>
    public sealed record Line(IReadOnlyList<double> Values) : Art;
    public sealed record Bars(IReadOnlyList<double> Values) : Art;
    /// <summary>Up to 12.</summary>
    public sealed record Dots(int On, int Of) : Art;
    /// <summary>An icon (a name from Icons) instead of a value.</summary>
    public sealed record Icon(string Name) : Art;
    /// <summary>Colors as #RRGGBB.</summary>
    public sealed record Swatches(IReadOnlyList<string> Hex) : Art;
    /// <summary>A picture (a WPF ImageSource) that fills the widget.</summary>
    public sealed record Picture(object Source) : Art;
    /// <summary>A drawing of its own, 84 x 84: a function that makes a WPF element.</summary>
    public sealed record Drawing(Func<object> Make) : Art;
}
