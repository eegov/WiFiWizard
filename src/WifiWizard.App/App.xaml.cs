using System.IO;
using System.Windows;
using WifiWizard.Core.Diagnosis;
using WifiWizard.Core.Profile;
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
            log = new Core.Journal.UnavailableAttemptLog(ex.Message);
            journalPath = null;
        }

        var events = new WlanEventLogSource();
        var ip = new IpConfigProbe();
        var certificatePath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WifiWizard", "server.cer");
        var connectionModePath = Path.Combine(Path.GetDirectoryName(certificatePath)!, "connection-mode.txt");
        var wizard = new ConnectionWizard(wlan, new ProfileService(wlan), new ObservationCollector(wlan, events, ip, TimeProvider.System),
            events, ip, log, engine, new HttpCaPublicationSource(), TimeProvider.System,
            certificateStore: new FileServerCertificateStore(certificatePath),
            connectionModeStore: new FileConnectionModeStore(connectionModePath));

        var window = new MainWindow();
        var presenter = new WizardPresenter(window.Shell, wizard, engine.Rules, journalPath, window.Close);
        window.Closing += (_, args) =>
        {
            if (presenter.IsImportInProgress || presenter.IsConnectionModeChangeInProgress) args.Cancel = true;
            else presenter.CancelWork();
        };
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
        public InstalledProfile? GetProfile(Guid interfaceId, string profileName) => throw error;
        public void SetProfile(Guid interfaceId, string profileXml, ProfileScope scope, bool overwrite) => throw error;
        public void Connect(Guid interfaceId, string profileName) => throw error;
    }
}
