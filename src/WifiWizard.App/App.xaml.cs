using System.IO;
using System.Windows;
using WifiWizard.Core.Diagnosis;
using WifiWizard.Core.Trust;
using WifiWizard.Core.Wizard;
using WifiWizard.Core.Wlan;
using WifiWizard.Windows;

namespace WifiWizard.App;

public partial class App : Application
{
    private IDisposable? _wlan;
    private SqliteAttemptLog? _log;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        // Последний рубеж: ошибка в обработчике показывается, а не роняет мастер посреди подключения.
        DispatcherUnhandledException += (_, a) =>
        {
            MessageBox.Show(a.Exception.Message, "Мастер подключения к USTU_CORP", MessageBoxButton.OK, MessageBoxImage.Error);
            a.Handled = true;
        };
        TaskScheduler.UnobservedTaskException += (_, a) => a.SetObserved();

        // --snapshot <папка>: снять все экраны на условных данных в PNG и выйти. Система не затрагивается.
        if (e.Args is ["--snapshot", var dir])
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            Snapshots.Render(dir);
            Shutdown();
            return;
        }

        var engine = new FuzzyInferenceEngine(JsonRuleRepository.Default());
        IWlanApi wlan;
        try { var w = new WlanApi(); _wlan = w; wlan = w; }
        catch (WlanException ex) { wlan = new UnavailableWlan(ex); }

        string? journalPath = SqliteAttemptLog.DefaultPath;
        Core.Journal.IAttemptLog log;
        try { _log = new SqliteAttemptLog(journalPath, engine.Rules); log = _log; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
        {
            log = new NullLog();
            journalPath = null;
        }

        var events = new WlanEventLogSource();
        var ip = new IpConfigProbe();
        var wizard = new ConnectionWizard(wlan, new ProfileService(wlan), new ObservationCollector(wlan, events, ip, TimeProvider.System),
            events, ip, log, engine, new HttpCaPublicationSource(), TimeProvider.System);

        var window = new MainWindow();
        var presenter = new WizardPresenter(window.Shell, wizard, wlan, engine.Rules, journalPath, window.Close);
        window.Closing += (_, _) => presenter.CancelWork();
        presenter.Main();
        MainWindow = window;
        window.Show();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _log?.Dispose();
        _wlan?.Dispose();
        base.OnExit(e);
    }

    /// <summary>Служба WLAN недоступна при запуске: каждый вызов сообщает ту же ошибку, проверка покажет её.</summary>
    private sealed class UnavailableWlan(WlanException error) : IWlanApi
    {
        public IReadOnlyList<WlanInterfaceInfo> GetInterfaces() => throw error;
        public WlanConnectionInfo? GetCurrentConnection(Guid interfaceId) => throw error;
        public IReadOnlyList<WlanNetworkInfo> GetVisibleNetworks(Guid interfaceId) => throw error;
        public string? GetProfileXml(Guid interfaceId, string profileName) => throw error;
        public void SetProfile(Guid interfaceId, string profileXml) => throw error;
        public void Connect(Guid interfaceId, string profileName) => throw error;
    }

    /// <summary>Журнал не открылся: мастер работает, но попытки не сохраняются.</summary>
    private sealed class NullLog : Core.Journal.IAttemptLog
    {
        public long Append(Core.Journal.AttemptRecord record) => 0;
        public IReadOnlyList<Core.Journal.LoggedAttempt> Recent(int count) => [];
        public string? LastVerifiedProfileVersion(string ssid, Guid adapterId) => null;
    }
}
