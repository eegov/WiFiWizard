using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using WifiWizard.Core.Diagnosis;
using WifiWizard.Core.Journal;
using WifiWizard.Core.Profile;
using WifiWizard.Core.Trust;
using WifiWizard.Core.Wizard;
using WifiWizard.Core.Wlan;

namespace WifiWizard.App;

/// <summary>
/// Снимки экранов на условных данных: отрисовка в памяти (RenderTargetBitmap), без окна,
/// без захвата экрана и без вызовов Wi-Fi. Нужны для сверки с макетом.
/// </summary>
public static class Snapshots
{
    private sealed class NoNav : INavigator
    {
        public void Main() { }
        public void SetAutoConnect(bool enabled) { }
        public void Check() { }
        public void Profile() { }
        public void StartConnect() { }
        public void OpenWifiSettings() { }
        public void CancelConnect() { }
        public void StartCertificateImport() { }
        public void OpenCertificateSupport() { }
        public void ChooseServerCertificate() { }
        public void Diagnose() { }
        public void Journal(int page = 0, long? throughId = null) { }
        public void Help() { }
        public void Close() { }
    }

    public static void Render(string dir)
    {
        Directory.CreateDirectory(dir);
        var nav = new NoNav();
        var engine = new FuzzyInferenceEngine(JsonRuleRepository.Default());
        var target = ProfileTarget.UstuCorp(TrustAnchor.ConfirmedServerThumbprint);
        var automatic = target.ForMode(true);
        var day = new DateTimeOffset(2026, 12, 9, 0, 0, 0, TimeZoneInfo.Local.GetUtcOffset(DateTime.Now));
        var connecting = new ConnectView(true, "E366FC36A1B2C3D4", day.AddHours(15).AddMinutes(31).AddSeconds(24));

        var check = new SystemCheckResult(new(Guid.Empty, "Intel(R) Wi-Fi 6E AX211 160MHz", WlanInterfaceState.Disconnected),
        [
            new(CheckState.Ok, "Адаптер Wi-Fi", "Intel(R) Wi-Fi 6E AX211 160MHz"),
            new(CheckState.Ok, "Служба автонастройки WLAN", "работает"),
            new(CheckState.Ok, "Сеть USTU_CORP", "видна, сигнал 71 %"),
            new(CheckState.Warning, "Профиль USTU_CORP", "будет обновлён"),
            new(CheckState.Ok, "Сертификат wifi.ulstu.ru", "закреплён, цепочка до УЦ УлГТУ"),
            new(CheckState.Ok, "УЦ на сайте УлГТУ", "совпадает со встроенным"),
        ], [], null, null, Target: target);

        var profile = new ProfileStatus(ProfileState.Different, new([
            new("Имя сервера (ServerNames)", target.ServerName, null),
            new("Отпечаток сертификата (TrustedRootCAHash)", Thumbprint.ToProfileFormat(target.ServerThumbprint), null),
            new("Запрет диалога доверия (DisablePrompt)", "true", "false")]), "0123456789ABCDEF");

        var eap = new FailureInfo(FailureStage.EapUnspecified, "0x80420015", "Отказ аутентификации EAP без указания причины (0x80420015).");
        var tz = new ObservationSet(42, 4, FailureStage.EapUnspecified, null);
        var ranked = new WizardOutcome(WizardOutcomeKind.Ranked, eap, tz, engine.Rank(tz));
        var needObs = new ObservationSet(null, null, FailureStage.EapUnspecified, null);
        var need = new WizardOutcome(WizardOutcomeKind.NeedMoreData, eap, needObs, engine.Rank(needObs),
            ["Сеть USTU_CORP не видна: качество сигнала неизвестно."]);
        var steady = new ObservationSet(31, 0, null, true) { FailureStageNotApplicable = true };
        var noRec = new WizardOutcome(WizardOutcomeKind.NoRecommendation, null, steady, engine.Rank(steady));
        var cert = new WizardOutcome(WizardOutcomeKind.CertificateRejected,
            new(FailureStage.Certificate, "0x80090325", "Отказ проверки сертификата сервера (0x80090325)."),
            new ObservationSet(Stage: FailureStage.Certificate), Target: target);
        var importedCert = new CertificateCheck(target.ServerThumbprint, day.DateTime.AddYears(1), []);
        var importOk = new CertificateImportResult(CertificateImportStatus.ProfileUpdated,
            "Мастер перечитал профиль USTU_CORP и подтвердил новый отпечаток.", importedCert);
        var importPending = new CertificateImportResult(CertificateImportStatus.ProfilePending,
            "Связь с USTU_CORP активна. Профиль обновится при следующем подключении через мастер.", importedCert);
        var importRejected = new CertificateImportResult(CertificateImportStatus.Rejected,
            "Сертификат не прошёл проверку.", Notes: ["В сертификате нет точного имени wifi.ulstu.ru."]);

        LoggedObservation O(string f, string? v) => new(f, v, v is not null);
        var journal = new List<LoggedAttempt>
        {
            new(4, day.AddHours(16).AddMinutes(47), "USTU_CORP", null, "E366FC36A1B2C3D4", false, AttemptResult.Connected, null, null, [], [], []),
            new(3, day.AddHours(16).AddMinutes(45), "USTU_CORP", null, "E366FC36A1B2C3D4", false, AttemptResult.CertificateRejected, "0x80090325",
                "Отказ проверки сертификата сервера (0x80090325).", [], [], []),
            new(2, day.AddHours(15).AddMinutes(13), "USTU_CORP", null, "E366FC36A1B2C3D4", false, AttemptResult.Failed, "0x80420015",
                "Отказ аутентификации EAP без указания причины (0x80420015).",
                [O(Features.Signal, "42"), O(Features.Drops, "4"), O(Features.Stage, "EapUnspecified"), O(Features.Ip, null)],
                [new(1, "1.0", 0.6), new(3, "1.0", 0.6), new(4, "1.0", 0.4)],
                [new(DiagnosticCheck.Radio, 0.6, 1, ""), new(DiagnosticCheck.Account, 0.4, 2, "")]),
            new(1, day.AddHours(15).AddMinutes(11), "USTU_CORP", null, "E366FC36A1B2C3D4", false, AttemptResult.ProfileApplied, null, null, [], [], []),
        };

        var screens = new (string Name, WizardScreen Screen)[]
        {
            ("Main", Screens.Welcome(nav)),
            ("MainAutoConnect", Screens.Welcome(nav, autoConnect: true)),
            ("MainResetConnectionMode", Screens.Welcome(nav, null, "Сохранённый режим подключения повреждён.",
                modeWarning: true, resetMode: true)),
            ("CertificateImport", Screens.CertificateImport(nav)),
            ("CertificateImporting", Screens.ImportingCertificate(animate: false)),
            ("CertificateImported", Screens.CertificateImportOutcome(importOk, nav)),
            ("CertificateImportPending", Screens.CertificateImportOutcome(importPending, nav)),
            ("CertificateImportRejected", Screens.CertificateImportOutcome(importRejected, nav)),
            ("Check", Screens.Check(check, nav)),
            ("Profile", Screens.Profile(profile, target, nav)),
            ("ProfileAutoConnect", Screens.Profile(new(ProfileState.Absent, null, null), automatic, nav)),
            ("Connect", Screens.Connecting(connecting, nav, animate: false)),
            ("ConnectIp", Screens.Connecting(connecting with { SignedIn = true }, nav, animate: false)),
            ("ConnectedAutoConnect", Screens.Outcome(new(WizardOutcomeKind.Connected, Target: automatic),
                unstable: false, engine.Rules, nav)),
            ("CertFail", Screens.Outcome(cert, false, engine.Rules, nav)),
            ("NeedData", Screens.Outcome(need, false, engine.Rules, nav)),
            ("NoRec", Screens.Outcome(noRec, true, engine.Rules, nav)),
            ("AlreadyConnected", Screens.AlreadyConnected(new(31, true), nav)),
            ("Journal", Screens.Journal(journal, 2, @"C:\Users\Example\AppData\Local\WifiWizard\journal.db", nav, 1, true)),
            ("Diagnosis", Screens.Outcome(ranked, false, engine.Rules, nav)),
            ("Help", Screens.Help(nav)),
        };

        foreach (var (name, screen) in screens)
        {
            var shell = new AquariumShell();
            shell.Show(screen);
            shell.Measure(new Size(800, 600));
            shell.Arrange(new Rect(0, 0, 800, 600));
            shell.UpdateLayout();
            var bmp = new RenderTargetBitmap(800, 600, 96, 96, PixelFormats.Pbgra32);
            bmp.Render(shell);
            var png = new PngBitmapEncoder();
            png.Frames.Add(BitmapFrame.Create(bmp));
            using var f = File.Create(Path.Combine(dir, name + ".png"));
            png.Save(f);
        }
    }
}
