using System.IO;
using WifiWizard.Core.Diagnosis;
using WifiWizard.Core.Journal;
using WifiWizard.Core.Wizard;
using WifiWizard.Core.Wlan;

namespace WifiWizard.App;

/// <summary>Переходы мастера на реальных службах. Запись профиля и подключение только по кнопке пользователя.</summary>
public sealed class WizardPresenter(AquariumShell shell, ConnectionWizard wizard, IWlanApi wlan, RuleBase rules, string? journalPath, Action close) : INavigator
{
    private SystemCheckResult? _check;
    private CancellationTokenSource? _cts;
    private int _generation;

    public void Main() { _generation++; Show(Screens.Welcome(this)); }

    public async void Check()
    {
        var gen = ++_generation;
        Show(Screens.Checking(this));
        try
        {
            var r = await Task.Run(() => wizard.CheckAsync());
            if (gen != _generation) return;
            _check = r;
            Show(Screens.Check(r, this));
        }
        catch (Exception ex)
        {
            if (gen == _generation) Show(Screens.Error("Проверка не выполнена", ex.Message, this));
        }
    }

    public void Profile()
    {
        if (_check?.Profile is { } p) Show(Screens.Profile(p, wizard.Target, this));
        else Check();
    }

    public async void StartConnect()
    {
        if (_check is not { CanConnect: true, Adapter: { } adapter }) { Check(); return; }
        var gen = ++_generation;
        _cts = new CancellationTokenSource();
        var written = _check.Profile is not { IsUpToDate: true };
        var view = new ConnectView(written);
        Show(Screens.Connecting(view, this));
        var progress = new Progress<ConnectProgress>(p =>
        {
            if (gen != _generation) return;
            var next = p.Step switch
            {
                ConnectStep.ProfileReady => view with { ProfileVersion = p.Detail ?? "—" },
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
            var o = await Task.Run(() => wizard.ConnectAsync(adapter.Id, progress, token), token);
            if (gen != _generation) return;
            _check = null; // профиль мог измениться: перед следующей попыткой проверить заново
            Show(Screens.Outcome(o, unstable: false, wizard.Target, rules, this));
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

    public async void Diagnose()
    {
        var gen = ++_generation;
        Show(Screens.Reading(this));
        try
        {
            var o = await Task.Run(() =>
            {
                var adapter = wlan.GetInterfaces().FirstOrDefault()
                    ?? throw new InvalidOperationException("Адаптер Wi-Fi не найден: включите Wi-Fi на компьютере.");
                return wizard.DiagnoseUnstable(adapter.Id);
            });
            if (gen != _generation) return;
            Show(Screens.Outcome(o, unstable: true, wizard.Target, rules, this));
        }
        catch (Exception ex)
        {
            if (gen == _generation) Show(Screens.Error("Диагностика не выполнена", ex.Message, this));
        }
    }

    public void Journal(int selected = 0)
    {
        _generation++;
        IReadOnlyList<LoggedAttempt> items;
        try { items = wizard.Journal(); }
        catch (Exception ex) { Show(Screens.Error("Журнал недоступен", ex.Message, this)); return; }
        Show(Screens.Journal(items, selected, journalPath, this));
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
