using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using Microsoft.Win32;
using WifiWizard.Core.Diagnosis;
using WifiWizard.Core.Journal;
using WifiWizard.Core.Profile;
using WifiWizard.Core.Wizard;

namespace WifiWizard.App;

/// <summary>Переходы мастера на реальных службах.</summary>
public sealed class WizardPresenter(AquariumShell shell, ConnectionWizard wizard, RuleBase rules, string? journalPath, Action close) : INavigator
{
    private const int JournalPageSize = 6;
    private SystemCheckResult? _check;
    private CancellationTokenSource? _cts;
    private int _generation;

    public bool IsImportInProgress { get; private set; }
    public bool IsConnectionModeChangeInProgress { get; private set; }

    public void Main()
    {
        _generation++;
        ShowWelcome();
    }

    /// <summary>Режим читается из Windows (профиль USTU_CORP-Auto), поэтому вне UI-потока.</summary>
    private async void ShowWelcome(string? modeMessage = null, bool modeWarning = false)
    {
        var gen = _generation;
        try
        {
            var auto = await Task.Run(wizard.ReadAutoConnect);
            if (gen == _generation) Show(Screens.Welcome(this, auto, modeMessage, modeWarning));
        }
        catch (InvalidDataException ex)
        {
            if (gen == _generation) Show(Screens.Welcome(this, null, modeMessage ?? ex.Message, modeWarning: true, resetMode: true));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (gen == _generation) Show(Screens.Welcome(this, null, "Не удалось прочитать режим подключения. " + ex.Message, modeWarning: true));
        }
    }

    public async void SetAutoConnect(bool enabled)
    {
        if (IsConnectionModeChangeInProgress || IsImportInProgress) return;
        var owner = Window.GetWindow(shell);
        var question = enabled
            ? "Включить автоподключение к USTU_CORP для всех пользователей компьютера?"
            : "Отключить автоподключение к USTU_CORP для всех пользователей компьютера?";
        var details = enabled
            ? $"Профиль {ProfileTarget.AutoProfileName} будет общим. Если у вас есть личный профиль USTU_CORP, он перейдёт в ручной режим, чтобы Windows не выбирала между двумя профилями. Каждый пользователь вводит свои данные в окне Windows. Мастер пароль не получает."
            : $"Если общий профиль {ProfileTarget.AutoProfileName} уже есть, он перейдёт в ручной режим. Для подключения через мастер будет использоваться ваш личный профиль USTU_CORP.";
        if (owner is null || MessageBox.Show(owner, question + "\n\n" + details, "Автоподключение к USTU_CORP",
                MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
        {
            ShowWelcome();
            return;
        }
        IsConnectionModeChangeInProgress = true;
        _check = null;
        var gen = ++_generation;
        try
        {
            Show(Screens.SavingConnectionMode());
            var result = await Task.Run(() => wizard.SetAutoConnect(enabled));
            if (gen == _generation) ShowWelcome(result.Message, modeWarning: !result.Saved || result.HasWarning);
        }
        catch (Exception ex)
        {
            if (gen == _generation) ShowWelcome("Не удалось изменить режим подключения. " + ex.Message, modeWarning: true);
        }
        finally { IsConnectionModeChangeInProgress = false; }
    }

    public async void Check()
    {
        var gen = ++_generation;
        Show(Screens.Checking(this));
        try
        {
            var r = await Task.Run(() => wizard.CheckAsync());
            if (gen != _generation) return;
            _check = r;
            Show(r.Connection is { } connection ? Screens.AlreadyConnected(connection, this) : Screens.Check(r, this));
        }
        catch (Exception ex)
        {
            if (gen == _generation) Show(Screens.Error("Проверка не выполнена", ex.Message, this));
        }
    }

    public void Profile()
    {
        if (_check is { Profile: { } p, Target: { } target }) Show(Screens.Profile(p, target, this));
        else Check();
    }

    public async void StartConnect()
    {
        if (_check is not { CanConnect: true, Adapter: { } adapter, Target: { } target }) { Check(); return; }
        var gen = ++_generation;
        _cts = new CancellationTokenSource();
        var view = new ConnectView(false);
        Show(Screens.Connecting(view, this));
        var progress = new Progress<ConnectProgress>(p =>
        {
            if (gen != _generation) return;
            var next = p.Step switch
            {
                ConnectStep.ProfileReady => view with { ProfileVersion = p.Detail, ProfileWritten = p.ProfileWritten },
                ConnectStep.ConnectStarted => view with { StartedAt = p.Time },
                ConnectStep.WaitingForIp => view with { SignedIn = true },
                _ => view,
            };
            // Экран перестраивается только при изменении: иначе нажатие «Отмены» может потеряться.
            if (next == view) return;
            view = next;
            Show(Screens.Connecting(view, this));
        });
        try
        {
            var token = _cts.Token;
            var o = await Task.Run(() => wizard.ConnectAsync(adapter.Id, progress, token, expectedTarget: target), token);
            if (gen != _generation) return;
            _check = null; // профиль мог измениться: перед следующей попыткой проверить заново
            Show(Screens.Outcome(o, unstable: false, rules, this));
        }
        catch (OperationCanceledException) { if (gen == _generation) Main(); }
        catch (Exception ex)
        {
            if (gen == _generation) Show(Screens.Error("Подключение прервано", ex.Message, this));
        }
    }

    public void CancelConnect()
    {
        _cts?.Cancel();
        _generation++;
        Main();
    }

    public void OpenWifiSettings() => OpenLink("ms-settings:network-wifi", "Не удалось открыть параметры Wi-Fi",
        "Откройте список сетей Wi-Fi на панели задач и выберите USTU_CORP.");

    public void OpenCertificateSupport() => OpenLink("https://ctc.ulstu.ru/main/view/article/55", "Не удалось открыть сайт УлГТУ",
        "Напишите в отдел телекоммуникаций УлГТУ по адресу ctc@ulstu.ru.");

    private static void OpenLink(string address, string title, string fallback)
    {
        try { using var process = Process.Start(new ProcessStartInfo(address) { UseShellExecute = true }); }
        catch (Win32Exception) { MessageBox.Show(fallback, title, MessageBoxButton.OK, MessageBoxImage.Information); }
    }

    public void StartCertificateImport()
    {
        _generation++;
        Show(Screens.CertificateImport(this));
    }

    public async void ChooseServerCertificate()
    {
        var owner = Window.GetWindow(shell);
        if (owner is null || IsImportInProgress) return;
        var dialog = new OpenFileDialog
        {
            Title = "Выберите сертификат сервера wifi.ulstu.ru",
            Filter = "Сертификаты сервера (*.cer)|*.cer",
            DefaultExt = ".cer",
            CheckFileExists = true,
        };
        if (dialog.ShowDialog(owner) != true) return;

        var path = dialog.FileName;
        IsImportInProgress = true;
        _check = null;
        var gen = ++_generation;
        try
        {
            Show(Screens.ImportingCertificate());
            var result = await Task.Run(() => wizard.ImportCertificate(path));
            if (gen == _generation) Show(Screens.CertificateImportOutcome(result, this));
        }
        catch (Exception ex)
        {
            if (gen == _generation) Show(Screens.Error("Не удалось завершить импорт", ex.Message, this));
        }
        finally { IsImportInProgress = false; }
    }

    public async void Diagnose()
    {
        var gen = ++_generation;
        Show(Screens.Reading(this));
        try
        {
            var o = await Task.Run(wizard.DiagnoseUnstable);
            if (gen != _generation) return;
            Show(Screens.Outcome(o, unstable: true, rules, this));
        }
        catch (Exception ex)
        {
            if (gen == _generation) Show(Screens.Error("Диагностика не выполнена", ex.Message, this));
        }
    }

    public void Journal(int page = 0, long? throughId = null)
    {
        _generation++;
        IReadOnlyList<LoggedAttempt> items;
        try { items = wizard.Journal(JournalPageSize + 1, page * JournalPageSize, throughId); }
        catch (Exception ex) { Show(Screens.Error("Журнал недоступен", ex.Message, this)); return; }
        Show(Screens.Journal(items.Take(JournalPageSize).ToList(), 0, journalPath, this, page,
            items.Count > JournalPageSize, throughId ?? items.FirstOrDefault()?.Id));
    }

    public void Help() { _generation++; Show(Screens.Help(this)); }

    public void Close()
    {
        CancelWork();
        close();
    }

    /// <summary>Прекратить ожидание подключения (при закрытии окна любым способом).</summary>
    public void CancelWork() => _cts?.Cancel();

    private void Show(WizardScreen s)
    {
        if (!shell.Dispatcher.CheckAccess()) { shell.Dispatcher.Invoke(() => shell.Show(s)); return; }
        shell.Show(s);
    }
}
