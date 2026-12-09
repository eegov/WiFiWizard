using System.Windows;

namespace WifiWizard.App;

/// <summary>Окно без рамки Windows: прозрачные скруглённые углы, своё «свернуть» и «закрыть», перетаскивание за фон.</summary>
public partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();
        Shell.MinimizeRequested += (_, _) => WindowState = WindowState.Minimized;
        Shell.CloseRequested += (_, _) => Close();
        Shell.DragRequested += (_, _) => { try { DragMove(); } catch (InvalidOperationException) { } };
    }
}
