using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;

namespace WifiWizard.App.Ui;

public enum OrbKind { Ok, Bad, Warn, Info, Unknown }

/// <summary>Элементы в стиле мастеров Windows 7 (размеры и цвета из макета).</summary>
public static class Kit
{
    public static readonly FontFamily Font = new("Segoe UI");
    public static readonly Brush InstructionBlue = Hex("#1e3287");
    public static readonly Brush Grey = Hex("#555555");
    public static readonly Brush DarkGrey = Hex("#333333");
    public static readonly Brush Link = Hex("#0066cc");
    public static readonly Brush Red = Hex("#b3261e");

    public static SolidColorBrush Hex(string hex)
    {
        var b = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        b.Freeze();
        return b;
    }

    public static Color C(string hex) => (Color)ColorConverter.ConvertFromString(hex);

    public static LinearGradientBrush Vertical(params (string Color, double Offset)[] stops)
    {
        var g = new LinearGradientBrush { StartPoint = new(0, 0), EndPoint = new(0, 1) };
        foreach (var (c, o) in stops) g.GradientStops.Add(new(C(c), o));
        g.Freeze();
        return g;
    }

    // ---------- текст ----------

    /// <summary>Главная инструкция: 17 px, тёмно-синий.</summary>
    public static TextBlock Instr(string text) => new()
    {
        Text = text, FontSize = 17, Foreground = InstructionBlue, TextWrapping = TextWrapping.Wrap,
    };

    public static TextBlock P(string text, Brush? color = null) => new()
    {
        Text = text, Foreground = color ?? Brushes.Black, TextWrapping = TextWrapping.Wrap, LineHeight = 19,
    };

    public static TextBlock Subhead(string text) => new() { Text = text, FontWeight = FontWeights.SemiBold, Foreground = InstructionBlue };

    public static TextBlock HelpLink(string text, Action onClick)
    {
        var link = new Hyperlink(new Run(text)) { Foreground = Link, TextDecorations = null, Focusable = true };
        link.Click += (_, _) => onClick();
        link.MouseEnter += (_, _) => link.TextDecorations = TextDecorations.Underline;
        link.MouseLeave += (_, _) => link.TextDecorations = null;
        return new TextBlock(link) { VerticalAlignment = VerticalAlignment.Bottom };
    }

    // ---------- глянцевый шарик-статус ----------

    public static FrameworkElement Orb(OrbKind kind, double size, string? label = null)
    {
        var (light, dark, sym) = kind switch
        {
            OrbKind.Ok => ("#7ee26a", "#1f8a2a", "✓"),
            OrbKind.Bad => ("#ff8a7a", "#c0201a", "✕"),
            OrbKind.Warn => ("#ffe27a", "#d08a00", "!"),
            OrbKind.Info => ("#7cc8ff", "#1060c8", "i"),
            _ => ("#e4e8ec", "#8a96a2", "?"),
        };
        var body = new RadialGradientBrush { GradientOrigin = new(0.5, 0.7), Center = new(0.5, 0.7), RadiusX = 0.75, RadiusY = 0.75 };
        body.GradientStops.Add(new(C(light), 0));
        body.GradientStops.Add(new(C(dark), 1));
        var g = new Grid { Width = size, Height = size, VerticalAlignment = VerticalAlignment.Top };
        g.Children.Add(new Ellipse { Fill = body, Effect = new System.Windows.Media.Effects.DropShadowEffect { BlurRadius = 2, ShadowDepth = 1, Opacity = 0.35, Color = C("#00285a") } });
        g.Children.Add(new TextBlock
        {
            Text = label ?? sym, Foreground = Brushes.White, FontWeight = FontWeights.Bold, FontSize = Math.Round(size * 0.58),
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            Margin = new(0, 0, 0, size * 0.04),
        });
        g.Children.Add(new Ellipse
        {
            Width = size * 0.72, Height = size * 0.46, Margin = new(0, size * 0.05, 0, 0),
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Top,
            Fill = new LinearGradientBrush(Color.FromArgb(242, 255, 255, 255), Color.FromArgb(38, 255, 255, 255), 90),
        });
        return g;
    }

    // ---------- блоки ----------

    public static StackPanel Stack(double gap, params UIElement?[] children)
    {
        var s = new StackPanel();
        var first = true;
        foreach (var c in children)
        {
            if (c is null) continue;
            if (!first && c is FrameworkElement fe) fe.Margin = new(fe.Margin.Left, fe.Margin.Top + gap, fe.Margin.Right, fe.Margin.Bottom);
            s.Children.Add(c);
            first = false;
        }
        return s;
    }

    /// <summary>Шарик, заголовок 17 px и пояснение.</summary>
    public static FrameworkElement Head(OrbKind kind, string title, string sub)
    {
        var g = new DockPanel();
        var orb = Orb(kind, 32);
        orb.Margin = new(0, 0, 12, 0);
        DockPanel.SetDock(orb, Dock.Left);
        g.Children.Add(orb);
        g.Children.Add(Stack(0, Instr(title), P(sub, Grey)));
        return g;
    }

    public static FrameworkElement Note(OrbKind kind, string text)
    {
        var d = new DockPanel();
        var orb = Orb(kind, 16);
        orb.Margin = new(0, 2, 8, 0);
        DockPanel.SetDock(orb, Dock.Left);
        d.Children.Add(orb);
        d.Children.Add(P(text, DarkGrey));
        return d;
    }

    public record Row(OrbKind Kind, string Label, string Value);

    /// <summary>Список проверок с разделителями.</summary>
    public static FrameworkElement Items(IEnumerable<Row> rows)
    {
        var s = new StackPanel();
        var line = Hex("#ececec");
        var b = new Border { BorderBrush = line, BorderThickness = new(0, 1, 0, 0), Child = s };
        foreach (var r in rows)
        {
            var g = new Grid { Margin = new(0, 6, 0, 6) };
            g.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            g.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            var orb = Orb(r.Kind, 18);
            orb.Margin = new(0, 0, 10, 0);
            orb.VerticalAlignment = VerticalAlignment.Center;
            g.Children.Add(orb);
            var l = new TextBlock { Text = r.Label, VerticalAlignment = VerticalAlignment.Center };
            Grid.SetColumn(l, 1);
            g.Children.Add(l);
            var v = new TextBlock { Text = r.Value, Foreground = Grey, VerticalAlignment = VerticalAlignment.Center, TextAlignment = TextAlignment.Right, Margin = new(12, 0, 0, 0) };
            Grid.SetColumn(v, 2);
            g.Children.Add(v);
            s.Children.Add(new Border { BorderBrush = line, BorderThickness = new(0, 0, 0, 1), Child = g });
        }
        return b;
    }

    /// <summary>Таблица в духе списка «Установки Windows». Ячейка, начинающаяся с «!», красная.</summary>
    public static FrameworkElement Table(string[] columns, IReadOnlyList<string[]> rows, int? selected = null, Action<int>? onSelect = null, double[]? widths = null, double maxHeight = double.PositiveInfinity)
    {
        var grid = new Grid();
        for (var c = 0; c < columns.Length; c++)
            grid.ColumnDefinitions.Add(new() { Width = widths is null ? (c == columns.Length - 1 ? new(1, GridUnitType.Star) : GridLength.Auto) : (widths[c] > 0 ? new GridLength(widths[c]) : new GridLength(1, GridUnitType.Star)) });

        // Заголовок и строки в одной сетке: ширины столбцов общие.
        grid.RowDefinitions.Add(new() { Height = GridLength.Auto });
        for (var c = 0; c < columns.Length; c++)
        {
            var th = new Border
            {
                Background = Vertical(("#ffffff", 0), ("#f1f2f4", 1)),
                BorderBrush = Hex("#d5d5d5"), BorderThickness = new(0, 0, 1, 1), Padding = new(8, 4, 8, 4),
                Child = new TextBlock { Text = columns[c], Foreground = Hex("#4c607a") },
            };
            Grid.SetColumn(th, c);
            grid.Children.Add(th);
        }
        var selBg = Vertical(("#e8f3fd", 0), ("#c4defc", 1));
        var selBorder = Hex("#84acdd");
        var rowBorders = new List<Border>();
        for (var r = 0; r < rows.Count; r++)
        {
            grid.RowDefinitions.Add(new() { Height = GridLength.Auto });
            var hit = new Border
            {
                Background = r == selected ? selBg : Brushes.Transparent,
                BorderBrush = r == selected ? selBorder : Brushes.Transparent, BorderThickness = new(1),
            };
            rowBorders.Add(hit);
            FrameworkElement row = hit;
            if (onSelect is not null)
            {
                var index = r;
                var button = new Button
                {
                    Content = hit,
                    Cursor = Cursors.Hand,
                    Style = (Style)Application.Current.Resources["Bare"],
                    HorizontalContentAlignment = HorizontalAlignment.Stretch,
                    VerticalContentAlignment = VerticalAlignment.Stretch,
                };
                AutomationProperties.SetName(button, string.Join(", ", rows[r].Where(value => value.Length > 0)));
                button.IsKeyboardFocusedChanged += (_, _) =>
                    hit.BorderBrush = button.IsKeyboardFocused ? InstructionBlue : index == selected ? selBorder : Brushes.Transparent;
                button.Click += (_, _) =>
                {
                    selected = index;
                    for (var i = 0; i < rowBorders.Count; i++)
                    {
                        rowBorders[i].Background = i == index ? selBg : Brushes.Transparent;
                        rowBorders[i].BorderBrush = i == index
                            ? button.IsKeyboardFocused ? InstructionBlue : selBorder
                            : Brushes.Transparent;
                    }
                    onSelect(index);
                };
                row = button;
            }
            Grid.SetRow(row, r + 1);
            Grid.SetColumnSpan(row, columns.Length);
            grid.Children.Add(row);
            for (var c = 0; c < columns.Length; c++)
            {
                var text = rows[r][c];
                var red = text.StartsWith('!');
                var tb = new TextBlock
                {
                    Text = red ? text[1..] : text, Padding = new(8, 5, 8, 5), Foreground = red ? Red : Brushes.Black,
                    TextTrimming = TextTrimming.CharacterEllipsis, IsHitTestVisible = false,
                };
                Grid.SetRow(tb, r + 1);
                Grid.SetColumn(tb, c);
                grid.Children.Add(tb);
            }
        }
        var scroll = new ScrollViewer { Content = grid, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, MaxHeight = maxHeight, Focusable = false };
        return new Border { BorderBrush = Hex("#828790"), BorderThickness = new(1), Child = scroll, Background = Brushes.White };
    }

    /// <summary>Зелёный индикатор Windows 7, заполненный на долю value.</summary>
    public static FrameworkElement Bar(double value, double height = 14)
    {
        var track = new Border
        {
            Height = height, BorderBrush = Hex("#b2b2b2"), BorderThickness = new(1), CornerRadius = new(3),
            Background = Vertical(("#f4f4f4", 0), ("#dcdcdc", 1)), ClipToBounds = true,
        };
        var g = new Grid();
        g.ColumnDefinitions.Add(new() { Width = new(Math.Clamp(value, 0, 1), GridUnitType.Star) });
        g.ColumnDefinitions.Add(new() { Width = new(1 - Math.Clamp(value, 0, 1), GridUnitType.Star) });
        g.Children.Add(new Border { Background = Vertical(("#d6f7ba", 0), ("#7ad64a", 0.45), ("#3db12a", 0.5), ("#5fd23f", 1)), CornerRadius = new(2, 0, 0, 2) });
        track.Child = g;
        return track;
    }

    /// <summary>Бегущий индикатор (ожидание без известного срока).</summary>
    public static FrameworkElement Marquee(bool animate)
    {
        var glow = new Rectangle
        {
            Width = 120, HorizontalAlignment = HorizontalAlignment.Left,
            Fill = new LinearGradientBrush(new GradientStopCollection
            {
                new(Color.FromArgb(0, 61, 177, 42), 0), new(C("#5fd23f"), 0.3), new(C("#3db12a"), 0.5), new(C("#5fd23f"), 0.7), new(Color.FromArgb(0, 61, 177, 42), 1),
            }, 0),
        };
        var shift = new TranslateTransform(200, 0);
        glow.RenderTransform = shift;
        var track = new Border
        {
            Height = 15, BorderBrush = Hex("#b2b2b2"), BorderThickness = new(1), CornerRadius = new(3),
            Background = Vertical(("#f4f4f4", 0), ("#dcdcdc", 1)), ClipToBounds = true, Child = glow,
        };
        if (animate)
            track.Loaded += (_, _) =>
            {
                var a = new DoubleAnimation(-130, Math.Max(track.ActualWidth, 400), TimeSpan.FromSeconds(2.2)) { RepeatBehavior = RepeatBehavior.Forever };
                shift.BeginAnimation(TranslateTransform.XProperty, a);
            };
        return track;
    }

    /// <summary>Крупная командная ссылка приветствия: значок, заголовок с клавишей доступа, описание.</summary>
    public static Button BigCommand(FrameworkElement icon, string title, string description, Action onClick, bool hot = false)
    {
        var text = new StackPanel { Margin = new(14, 0, 0, 0) };
        var t = new TextBlock { FontSize = 15, Foreground = Hex("#1b4f9c") };
        t.Inlines.Add(new Underline(new Run(title[..1])));
        t.Inlines.Add(new Run(title[1..]));
        text.Children.Add(t);
        text.Children.Add(new TextBlock { Text = description, Foreground = Hex("#2f5f9e"), TextWrapping = TextWrapping.Wrap, LineHeight = 19, Margin = new(0, 2, 0, 0) });
        var row = new DockPanel();
        DockPanel.SetDock(icon, Dock.Left);
        icon.VerticalAlignment = VerticalAlignment.Top;
        row.Children.Add(icon);
        row.Children.Add(text);
        var b = new Button { Content = row, Style = (Style)Application.Current.Resources[hot ? "CommandLinkHot" : "CommandLink"] };
        b.Click += (_, _) => onClick();
        return b;
    }

    public static FrameworkElement ObservationChip(OrbKind kind, string text)
    {
        var s = new StackPanel { Orientation = Orientation.Horizontal, Margin = new(0, 2, 14, 2) };
        var o = Orb(kind, 14);
        o.VerticalAlignment = VerticalAlignment.Center;
        s.Children.Add(o);
        s.Children.Add(new TextBlock { Text = text, Margin = new(6, 0, 0, 0), FontSize = 12, Foreground = Hex("#444444"), VerticalAlignment = VerticalAlignment.Center });
        return s;
    }

    public static FrameworkElement Recommendation(int n, string label, double score)
    {
        var g = new Grid();
        g.ColumnDefinitions.Add(new() { Width = new(22) });
        g.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new() { Width = new(140) });
        g.ColumnDefinitions.Add(new() { Width = new(44) });
        var orb = Orb(OrbKind.Info, 22, n.ToString());
        orb.VerticalAlignment = VerticalAlignment.Center;
        g.Children.Add(orb);
        var l = new TextBlock { Text = label, FontSize = 14, Margin = new(10, 0, 10, 0), VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap };
        Grid.SetColumn(l, 1);
        g.Children.Add(l);
        var bar = Bar(score);
        bar.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(bar, 2);
        g.Children.Add(bar);
        var s = new TextBlock { Text = score.ToString("0.00", Ru), FontWeight = FontWeights.SemiBold, TextAlignment = TextAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(s, 3);
        g.Children.Add(s);
        return g;
    }

    public static readonly System.Globalization.CultureInfo Ru = System.Globalization.CultureInfo.GetCultureInfo("ru-RU");

    /// <summary>Раскрывающийся блок «Почему так» с кнопкой-стрелкой.</summary>
    public static FrameworkElement Expander(string title, IEnumerable<string> lines, bool open = true)
    {
        var body = new StackPanel { Margin = new(25, 6, 0, 0) };
        foreach (var l in lines) body.Children.Add(new TextBlock { Text = l, TextWrapping = TextWrapping.Wrap, Foreground = DarkGrey, Margin = new(0, 0, 0, 4), LineHeight = 19 });
        body.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        var arrow = new TextBlock { Text = open ? "▲" : "▼", FontSize = 9, Foreground = Hex("#3b5a80"), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        var circle = new Border
        {
            Width = 17, Height = 17, CornerRadius = new(8.5), BorderBrush = Hex("#8fa8c4"), BorderThickness = new(1),
            Background = Vertical(("#ffffff", 0), ("#e2ebf5", 1)), Child = arrow,
        };
        var head = new StackPanel { Orientation = Orientation.Horizontal, Cursor = Cursors.Hand, Background = Brushes.Transparent };
        head.Children.Add(circle);
        head.Children.Add(new TextBlock { Text = title, Foreground = InstructionBlue, Margin = new(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center });
        head.MouseLeftButtonUp += (_, _) =>
        {
            var show = body.Visibility != Visibility.Visible;
            body.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            arrow.Text = show ? "▲" : "▼";
        };
        return Stack(0, head, body);
    }
}
