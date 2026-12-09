using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using WifiWizard.App.Ui;

namespace WifiWizard.App;

/// <summary>Кнопка нижней полосы мастера.</summary>
public sealed record WizardButton(string Text, Action? OnClick, bool IsDefault = false, bool IsEnabled = true);

/// <summary>Экран мастера: содержимое белой области, кнопки, «Назад», текущий этап (-1: без этапа).</summary>
public sealed record WizardScreen(
    FrameworkElement Body,
    IReadOnlyList<WizardButton> Buttons,
    Action? Back = null,
    int Stage = -1,
    Action? Help = null);

/// <summary>Окно-аквариум: фон с рыбками и нарисованная на нём стеклянная панель мастера.</summary>
public partial class AquariumShell : UserControl
{
    public static readonly string[] Stages = ["Проверка", "Профиль", "Подключение", "Результат"];

    private Action? _back;

    public event EventHandler? MinimizeRequested;
    public event EventHandler? CloseRequested;
    public event EventHandler? DragRequested;

    public AquariumShell()
    {
        InitializeComponent();
        AppIcon.Content = Icons.App();
        DrawFish(Fish1, 0.8, false);
        DrawFish(Fish2, 0.5, true);
        DrawBubbles();
        BackButton.Click += (_, _) => _back?.Invoke();
        MinimizeButton.Click += (_, _) => MinimizeRequested?.Invoke(this, EventArgs.Empty);
        CloseButton.Click += (_, _) => CloseRequested?.Invoke(this, EventArgs.Empty);
        Desk.MouseLeftButtonDown += (_, e) => { if (e.ButtonState == System.Windows.Input.MouseButtonState.Pressed) DragRequested?.Invoke(this, EventArgs.Empty); };
        TitleRow.MouseLeftButtonDown += (_, e) => { if (e.OriginalSource is not DependencyObject d || !IsInside(d, BackButton)) DragRequested?.Invoke(this, EventArgs.Empty); };
        SetBack(null);
        SetStage(-1);
    }

    private static bool IsInside(DependencyObject d, DependencyObject container)
    {
        for (var x = d; x is not null; x = VisualTreeHelper.GetParent(x))
            if (x == container) return true;
        return false;
    }

    public void Show(WizardScreen s)
    {
        BodyHost.Content = s.Body;
        HelpHost.Content = s.Help is null ? null : Kit.HelpLink("Чем опасен корень УлГТУ в Windows", s.Help);
        ButtonsHost.Children.Clear();
        foreach (var b in s.Buttons)
        {
            var button = new Button
            {
                Content = b.Text, IsDefault = b.IsDefault, IsEnabled = b.IsEnabled,
                Style = (Style)FindResource("Win7Button"),
            };
            if (b.OnClick is { } click) button.Click += (_, _) => click();
            ButtonsHost.Children.Add(button);
        }
        SetBack(s.Back);
        SetStage(s.Stage);
    }

    private void SetBack(Action? back)
    {
        _back = back;
        BackButton.IsEnabled = back is not null;
        BackOrb.Children.Clear();
        var on = back is not null;
        var fill = new RadialGradientBrush { Center = new(0.5, 0.8), GradientOrigin = new(0.5, 0.8), RadiusX = 0.8, RadiusY = 0.8 };
        if (on)
        {
            fill.GradientStops.Add(new(Kit.C("#8fdcff"), 0));
            fill.GradientStops.Add(new(Kit.C("#2a7fd6"), 0.55));
            fill.GradientStops.Add(new(Kit.C("#1a4f9c"), 1));
        }
        else
        {
            fill.GradientStops.Add(new(Kit.C("#e6eef6"), 0));
            fill.GradientStops.Add(new(Kit.C("#b3c3d3"), 0.7));
        }
        BackOrb.Opacity = on ? 1 : 0.7;
        BackOrb.Children.Add(new Ellipse
        {
            Fill = fill, Stroke = Kit.Hex(on ? "#123f7e" : "#8798aa"), StrokeThickness = 1,
            Effect = on ? new DropShadowEffect { ShadowDepth = 0, BlurRadius = 4, Color = Colors.White, Opacity = 0.8 } : null,
        });
        BackOrb.Children.Add(new Path
        {
            Data = Geometry.Parse("M13.5 7 L8.5 12 L13.5 17 M9 12 H16.5"), Stroke = Brushes.White, StrokeThickness = 2.4,
            StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round, StrokeLineJoin = PenLineJoin.Round,
            Margin = new(-1, -1, 0, 0),
        });
        BackOrb.Children.Add(new Ellipse
        {
            Width = 14, Height = 9, Margin = new(4, 1, 0, 0), HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top,
            Fill = new LinearGradientBrush(Color.FromArgb(230, 255, 255, 255), Color.FromArgb(13, 255, 255, 255), 90),
        });
    }

    private static readonly Brush Done = Kit.Vertical(("#c9f5a4", 0), ("#4cc72e", 0.5), ("#2ea51f", 0.51), ("#5fd23f", 1));
    private static readonly Brush Empty = new SolidColorBrush(Color.FromArgb(64, 255, 255, 255));

    private void SetStage(int current)
    {
        StageBar.Children.Clear();
        for (var i = 0; i < Stages.Length; i++)
        {
            var on = i <= current;
            Brush fill;
            if (i < current || (i == current && current == Stages.Length - 1)) fill = Done;
            else if (i == current)
            {
                var half = new LinearGradientBrush { StartPoint = new(0, 0), EndPoint = new(1, 0) };
                half.GradientStops.Add(new(Kit.C("#4cc72e"), 0));
                half.GradientStops.Add(new(Kit.C("#4cc72e"), 0.45));
                half.GradientStops.Add(new(Color.FromArgb(64, 255, 255, 255), 0.45));
                half.GradientStops.Add(new(Color.FromArgb(64, 255, 255, 255), 1));
                fill = half;
            }
            else fill = Empty;

            var cell = new StackPanel { Margin = new(0, 0, 16, 0) };
            cell.Children.Add(new Border { Height = 5, CornerRadius = new(1), Background = fill });
            var label = new StackPanel { Orientation = Orientation.Horizontal, Margin = new(0, 4, 0, 0), Opacity = on ? 1 : 0.6 };
            var shadow = new DropShadowEffect { ShadowDepth = 1, BlurRadius = 2, Color = Color.FromRgb(0, 30, 70), Opacity = 0.6 };
            label.Children.Add(new TextBlock { Text = (i + 1).ToString(), FontSize = 26, FontWeight = FontWeights.Light, Foreground = Brushes.White, Effect = shadow, LineHeight = 26, LineStackingStrategy = LineStackingStrategy.BlockLineHeight });
            label.Children.Add(new TextBlock { Text = Stages[i], FontSize = 13, Foreground = Brushes.White, Margin = new(8, 0, 0, 2), VerticalAlignment = VerticalAlignment.Bottom, Effect = shadow });
            cell.Children.Add(label);
            StageBar.Children.Add(cell);
        }
    }

    private void DrawFish(Canvas host, double scale, bool flip)
    {
        var fill = (Brush)FindResource("FishFill");
        var g = new Canvas { RenderTransform = new ScaleTransform(flip ? -scale : scale, scale) };
        void Add(string data, Brush? f, Brush? stroke = null, double t = 0, double opacity = 1) =>
            g.Children.Add(new Path { Data = Geometry.Parse(data), Fill = f, Stroke = stroke, StrokeThickness = t, Opacity = opacity });
        Add("M-30 0 C-18 -20 14 -22 30 -4 C34 0 34 2 30 5 C14 22 -18 20 -30 0 Z", fill);
        Add("M-28 0 L-48 -16 C-44 -5 -44 5 -48 16 Z", Kit.Hex("#ff9d2e"));
        Add("M-6 -17 C2 -30 14 -28 18 -14 Z", Kit.Hex("#ffb347"));
        Add("M-8 -16 C-12 -6 -12 6 -8 16", null, Brushes.White, 5, 0.95);
        Add("M8 -17 C4 -6 4 6 8 17", null, Brushes.White, 4, 0.95);
        Add("M21 -4 m-4.2 0 a4.2 4.2 0 1 0 8.4 0 a4.2 4.2 0 1 0 -8.4 0", Brushes.White);
        Add("M22 -4 m-2.3 0 a2.3 2.3 0 1 0 4.6 0 a2.3 2.3 0 1 0 -4.6 0", Kit.Hex("#10233a"));
        Add("M-26 -2 C-8 -12 14 -12 28 -6", null, Brushes.White, 2, 0.45);
        host.Children.Add(g);
    }

    private void DrawBubbles()
    {
        var rnd = new Random(11);
        var fill = new RadialGradientBrush { Center = new(0.35, 0.3), GradientOrigin = new(0.35, 0.3), RadiusX = 0.75, RadiusY = 0.75 };
        fill.GradientStops.Add(new(Color.FromArgb(230, 255, 255, 255), 0));
        fill.GradientStops.Add(new(Color.FromArgb(31, 255, 255, 255), 0.35));
        fill.GradientStops.Add(new(Color.FromArgb(46, 191, 232, 255), 0.85));
        fill.GradientStops.Add(new(Color.FromArgb(191, 255, 255, 255), 1));
        fill.Freeze();
        for (var i = 0; i < 34; i++)
        {
            double x = rnd.NextDouble() * 800, y = rnd.NextDouble() * 560, r = 3 + rnd.NextDouble() * 10;
            var b = new Ellipse { Width = 2 * r, Height = 2 * r, Fill = fill };
            Canvas.SetLeft(b, x - r);
            Canvas.SetTop(b, y - r);
            Bubbles.Children.Add(b);
            var hl = new Ellipse { Width = 0.6 * r, Height = 0.36 * r, Fill = Brushes.White, Opacity = 0.9, RenderTransform = new RotateTransform(-30) };
            Canvas.SetLeft(hl, x - 0.65 * r);
            Canvas.SetTop(hl, y - 0.58 * r);
            Bubbles.Children.Add(hl);
        }
    }
}
