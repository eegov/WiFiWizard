using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;

namespace WifiWizard.App.Ui;

/// <summary>Векторные значки из макета (SVG перенесён в WPF-геометрию).</summary>
public static class Icons
{
    private static Path P(string data, Brush? fill = null, Brush? stroke = null, double thickness = 1, double opacity = 1) => new()
    {
        Data = Geometry.Parse(data), Fill = fill, Stroke = stroke, StrokeThickness = thickness, Opacity = opacity,
        StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round, StrokeLineJoin = PenLineJoin.Round,
    };

    private static Ellipse E(double cx, double cy, double rx, double ry, Brush fill, double opacity = 1, Brush? stroke = null, double t = 0)
    {
        var e = new Ellipse { Width = rx * 2, Height = ry * 2, Fill = fill, Opacity = opacity, Stroke = stroke, StrokeThickness = t };
        Canvas.SetLeft(e, cx - rx);
        Canvas.SetTop(e, cy - ry);
        return e;
    }

    private static RadialGradientBrush Radial(double cx, double cy, double r, params (string, double)[] stops)
    {
        var g = new RadialGradientBrush { Center = new(cx, cy), GradientOrigin = new(cx, cy), RadiusX = r, RadiusY = r };
        foreach (var (c, o) in stops) g.GradientStops.Add(new(Kit.C(c), o));
        g.Freeze();
        return g;
    }

    private static Canvas Box(double size, params UIElement[] children)
    {
        var c = new Canvas { Width = size, Height = size, ClipToBounds = false };
        foreach (var ch in children) c.Children.Add(ch);
        return c;
    }

    /// <summary>Синий шар с Wi-Fi, 44 px. С молнией: «связь рвётся».</summary>
    public static FrameworkElement Network(bool bolt = false)
    {
        var c = Box(44,
            E(22, 22, 19, 19, Radial(0.45, 0.4, 0.7, ("#bfe8ff", 0), ("#1477d0", 1)), 1, Kit.Hex("#0b5cae"), 1.2),
            P("M10 22a17 17 0 0 1 24 0", null, Brushes.White, 3.2),
            P("M14.5 27a10.5 10.5 0 0 1 15 0", null, Brushes.White, 3.2),
            E(22, 32, 2.6, 2.6, Brushes.White),
            E(17, 11, 9, 4.5, Brushes.White, 0.6));
        if (bolt) c.Children.Add(P("M30 24l-5 8h5l-3 8 9-11h-5l3-5z", Kit.Hex("#ffd23f"), Kit.Hex("#a86a00"), 1));
        return c;
    }

    /// <summary>Журнал с зелёной галочкой, 44 px.</summary>
    public static FrameworkElement Log() => Box(44,
        P("M11 5h23a2 2 0 0 1 2 2v31a2 2 0 0 1 -2 2h-23a2 2 0 0 1 -2 -2v-31a2 2 0 0 1 2 -2z", Kit.Hex("#fdfdf6"), Kit.Hex("#7a8794")),
        P("M7.5 5h3a1.5 1.5 0 0 1 1.5 1.5v32a1.5 1.5 0 0 1 -1.5 1.5h-3a1.5 1.5 0 0 1 -1.5 -1.5v-32a1.5 1.5 0 0 1 1.5 -1.5z", Kit.Hex("#3d8fd8"), Kit.Hex("#1d5c9e")),
        P("M16 13h15M16 18h15M16 23h15M16 28h10", null, Kit.Hex("#9fb0c0"), 1.6),
        E(32, 33, 7, 7, Kit.Hex("#4cc72e"), 1, Kit.Hex("#1f7a1d"), 1),
        P("M28.5 33l2.4 2.4 4.4-4.6", null, Brushes.White, 2));

    /// <summary>Значок приложения в заголовке, 16 px.</summary>
    public static FrameworkElement App() => Box(16,
        E(8, 8, 7.3, 7.3, Kit.Hex("#3aa0ea"), 1, Kit.Hex("#0b5cae"), 1),
        P("M3.6 8.2a6 6 0 0 1 8.8 0", null, Brushes.White, 1.6),
        P("M5.4 10a3.4 3.4 0 0 1 5.2 0", null, Brushes.White, 1.6),
        E(8, 11.8, 1.1, 1.1, Brushes.White),
        E(6.4, 4.6, 3.6, 1.8, Brushes.White, 0.55));
}
