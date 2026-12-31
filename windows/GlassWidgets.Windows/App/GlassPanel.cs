using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Effects;

namespace GlassWidgets.Windows;

/// <summary>The glass itself: a dark rounded panel whose edges dissolve into the wallpaper, a faint rim, and the content.</summary>
internal sealed class GlassPanel : Grid
{
    /// <summary>Room around the content for the soft edge.</summary>
    public const double Edge = 22;
    private readonly Border _glass;
    public Border Holder { get; }

    public GlassPanel(double width, double height, bool simple, double tint)
    {
        Width = width + Edge * 2;
        Height = height + Edge * 2;
        _glass = new Border
        {
            // Bigger than the rim, so the glass is solid up to it and fades outside.
            Margin = new Thickness(Edge - 10), CornerRadius = new CornerRadius(34), CacheMode = new BitmapCache(),
            Effect = new BlurEffect { Radius = 22, KernelType = KernelType.Gaussian, RenderingBias = RenderingBias.Quality },
        };
        Children.Add(_glass);
        // Brighter at the top left, like light catching glass.
        Children.Add(new Border
        {
            Margin = new Thickness(Edge + 1), CornerRadius = new CornerRadius(25), BorderThickness = new Thickness(1), IsHitTestVisible = false,
            BorderBrush = new LinearGradientBrush(Color.FromArgb(50, 255, 255, 255), Color.FromArgb(4, 255, 255, 255), new Point(0, 0), new Point(0.8, 1)),
        });
        // Almost clear, not clear: Windows lets clicks fall through fully clear pixels.
        Holder = new Border { Margin = new Thickness(Edge), Padding = new Thickness(simple ? 0 : 16), CornerRadius = new CornerRadius(25), Background = new SolidColorBrush(Color.FromArgb(1, 0, 0, 0)) };
        Children.Add(Holder);
        SetTint(tint);
    }

    /// <summary>How dark the glass is, 0 to 1.</summary>
    public void SetTint(double tint) => _glass.Background = new SolidColorBrush(Color.FromArgb((byte)Math.Clamp(tint * 255 + 40, 0, 245), 10, 10, 12));
}
