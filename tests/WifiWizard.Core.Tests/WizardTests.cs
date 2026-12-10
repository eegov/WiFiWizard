using System.Data.Common;
using WifiWizard.Core.Diagnosis;
using WifiWizard.Core.Journal;
using WifiWizard.Core.Profile;
using WifiWizard.Core.Trust;
using WifiWizard.Core.Wizard;
using WifiWizard.Core.Wlan;
using Xunit;

namespace WifiWizard.Core.Tests;

internal sealed class MemoryLog : IAttemptLog
{
    public List<AttemptRecord> Records { get; } = [];
    public string? Verified { get; set; }
    public Func<AttemptRecord, Exception?>? FailAppend { get; set; }
    public Func<Exception?>? FailLastVerified { get; set; }

    public long Append(AttemptRecord record)
    {
        if (FailAppend?.Invoke(record) is { } ex) throw ex;
        Records.Add(record);
        return Records.Count;
    }

    public IReadOnlyList<LoggedAttempt> Recent(int count, int offset = 0, long? throughId = null) => [];

    public string? LastVerifiedProfileVersion(string ssid, Guid adapterId)
    {
        if (FailLastVerified?.Invoke() is { } ex) throw ex;
        return Verified;
    }
}

internal sealed class TestDbException(string message) : DbException(message);

internal sealed class MutableEvents(DateTimeOffset oldest) : IWlanEventSource
{
    public List<WlanEvent> Events { get; } = [];
    public IReadOnlyList<WlanEvent> Read(DateTimeOffset since) => Events.Where(e => e.Time >= since).ToList();
    public DateTimeOffset? OldestEventTime() => oldest;
}

internal sealed class StaticCa(Func<byte[]> fetch) : ICaPublicationSource
{
    public Task<byte[]> FetchAsync(CancellationToken ct) => Task.FromResult(fetch());
}

public class WizardTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 10, 12, 0, 0, TimeSpan.FromHours(4));
    private static readonly Guid A = FakeWlan.Adapter;
    private static readonly WizardTimings Fast = new(TimeSpan.FromMilliseconds(40), TimeSpan.FromMilliseconds(10), TimeSpan.FromMilliseconds(1));
    private static readonly ProfileTarget DefaultTarget = ProfileTarget.UstuCorp(TrustAnchor.ConfirmedServerThumbprint);

    private sealed class Rig
    {
        public FakeWlan Wlan { get; } = new();
        public MutableEvents Events { get; } = new(Now.AddDays(-1));
        public MemoryLog Log { get; } = new();
        public bool? Ip { get; set; } = true;
        public Func<byte[]> Ca { get; set; } = () => throw new HttpRequestException("нет сети");

        public ConnectionWizard Build(IObservationCollector? collector = null, IDiagnosisEngine? engine = null,
            IServerCertificateStore? certificateStore = null, IAttemptLog? log = null, IConnectionModeStore? modeStore = null)
        {
            var clock = new FixedClock(Now);
            var ip = new DelegateIp(() => Ip);
            return new ConnectionWizard(Wlan, new ProfileService(Wlan), collector ?? new ObservationCollector(Wlan, Events, ip, clock),
                Events, ip, log ?? Log, engine ?? new FuzzyInferenceEngine(JsonRuleRepository.Default()), new StaticCa(() => Ca()),
                clock, Fast, certificateStore, modeStore);
        }

        /// <summary>Windows установила связь этой попытки: событие 8001 и состояние Connected.</summary>
        public void ConnectOk(int signal, Guid? adapterId = null)
        {
            var id = adapterId ?? A;
            Event(8001, 1, "ok", adapterId: id);
            var conn = new WlanConnectionInfo("USTU_CORP", "USTU_CORP", signal, WlanInterfaceState.Connected);
            if (id == A) Wlan.Connection = conn;
            else Wlan.AdditionalConnections[id] = conn;
        }

        public void Event(int id, int secondsAfter, string conn, long? reason = null, long? error = null, long? eap = null, Guid? adapterId = null) =>
            Events.Events.Add(new(id, Now.AddSeconds(secondsAfter), adapterId ?? A, "USTU_CORP", conn, reason, error, eap));
    }

    private sealed class DelegateIp(Func<bool?> f) : IIpConfigProbe
    {
        public bool? HasWorkingIpv4(Guid interfaceId) => f();
    }

    private sealed class MemoryCertificateStore(ServerCertificateSelection result) : IServerCertificateStore
    {
        public ServerCertificateSelection Current { get; set; } =
            new(TrustAnchor.CheckConfirmedServer(Now.LocalDateTime), Imported: false);

        public ServerCertificateSelection ReadCurrent(DateTime now) => Current;

        public ServerCertificateSelection Import(string path, DateTime now)
        {
            if (result.Target is not null) Current = result;
            return result;
        }

        public IDisposable AcquireProfileUpdate() => new MemoryStream();
    }

    private static ServerCertificateSelection NewCertificate() =>
        new(new("1234567890ABCDEF1234567890ABCDEF12345678", Now.LocalDateTime.AddYears(1), []), Imported: true);

    private sealed class MemoryConnectionMode : IConnectionModeStore
    {
        private bool _autoConnect;
        public bool ReadAutoConnect() => _autoConnect;
        public void SaveAutoConnect(bool enabled) => _autoConnect = enabled;
    }

    private static Rig Campus(int signal = 71)
    {
        var r = new Rig();
        r.Wlan.Networks.Add(new("USTU_CORP", signal, null, false));
        return r;
    }

    [Fact]
    public async Task Imported_certificate_updates_and_verifies_profile_without_connecting()
    {
        var r = Campus();
        r.Wlan.Profiles[DefaultTarget.ProfileName] = ProfileXmlBuilder.Build(DefaultTarget);
        var cert = NewCertificate();
        var store = new MemoryCertificateStore(cert);
        var w = r.Build(certificateStore: store);

        var result = w.ImportCertificate("new-server.cer");

        Assert.Equal(CertificateImportStatus.ProfileUpdated, result.Status);
        Assert.Equal(cert.Certificate, result.Certificate);
        Assert.Equal(1, r.Wlan.SetProfileCalls);
        Assert.Equal(0, r.Wlan.ConnectCalls);
        Assert.True(ProfileVerifier.Verify(r.Wlan.Profiles[DefaultTarget.ProfileName], cert.Target!).IsValid);
        Assert.Equal(AttemptResult.ProfileApplied, Assert.Single(r.Log.Records).Result);
        var check = await r.Build(certificateStore: store).CheckAsync();
        Assert.Equal(cert.Target, check.Target);
        Assert.True(check.Profile!.IsUpToDate);
    }

    [Fact]
    public async Task Mode_survives_wizard_restart_and_certificate_import_and_can_be_turned_off()
    {
        var r = Campus();
        r.Wlan.Profiles[DefaultTarget.ProfileName] = ProfileXmlBuilder.Build(DefaultTarget);
        var cert = NewCertificate();
        var store = new MemoryCertificateStore(cert);
        var preference = new MemoryConnectionMode();
        var wizard = r.Build(certificateStore: store, modeStore: preference);

        Assert.False(wizard.ReadAutoConnect());
        Assert.True(wizard.SetAutoConnect(true).Saved);
        Assert.True(ProfileVerifier.Verify(r.Wlan.Profiles[DefaultTarget.ProfileName], DefaultTarget with { AutoConnect = true }).IsValid);

        var restarted = r.Build(certificateStore: store, modeStore: preference);
        Assert.True(restarted.ReadAutoConnect());
        Assert.Equal(CertificateImportStatus.ProfileUpdated, restarted.ImportCertificate("new-server.cer").Status);
        var target = cert.Target! with { AutoConnect = true };
        var check = await restarted.CheckAsync();
        Assert.Equal(target, check.Target);
        Assert.True(check.Profile!.IsUpToDate);
        Assert.True(ProfileVerifier.Verify(r.Wlan.Profiles[target.ProfileName], target).IsValid);

        r.ConnectOk(71);
        Assert.True(restarted.SetAutoConnect(false).Saved);
        Assert.False(restarted.ReadAutoConnect());
        Assert.True(ProfileVerifier.Verify(r.Wlan.Profiles[target.ProfileName], cert.Target!).IsValid);
        Assert.Equal(WlanInterfaceState.Connected, r.Wlan.Connection?.State);
        Assert.Equal(0, r.Wlan.ConnectCalls);
        Assert.Equal(3, r.Log.Records.Count(x => x.Result == AttemptResult.ProfileApplied));
    }

    [Fact]
    public async Task Auto_profile_does_not_restart_an_attempt_windows_already_started()
    {
        var r = Campus();
        var wizard = r.Build(modeStore: new MemoryConnectionMode());

        Assert.True(wizard.SetAutoConnect(true).Saved);
        Assert.Equal(0, r.Wlan.SetProfileCalls);
        var check = await wizard.CheckAsync();
        Assert.True(check.Target!.AutoConnect);
        var progress = new SyncProgress(step =>
        {
            if (step.Step == ConnectStep.ProfileReady) r.ConnectOk(71);
        });

        var result = await wizard.ConnectAsync(A, progress, expectedTarget: check.Target);

        Assert.Equal(WizardOutcomeKind.Connected, result.Kind);
        Assert.Equal(0, r.Wlan.ConnectCalls);
        Assert.True(ProfileVerifier.Verify(r.Wlan.Profiles[DefaultTarget.ProfileName], check.Target).IsValid);
    }

    [Fact]
    public async Task Changed_mode_requires_a_fresh_check_before_connecting()
    {
        var r = Campus();
        var modes = new MemoryConnectionMode();
        var wizard = r.Build(modeStore: modes);
        var check = await wizard.CheckAsync();
        modes.SaveAutoConnect(true);

        var result = await wizard.ConnectAsync(A, expectedTarget: check.Target);

        Assert.Equal(WizardOutcomeKind.ProfileRejected, result.Kind);
        Assert.Contains("Режим подключения изменился", result.Error);
        Assert.Equal(0, r.Wlan.SetProfileCalls);
        Assert.Equal(0, r.Wlan.ConnectCalls);
    }

    [Fact]
    public async Task Other_network_association_is_not_reported_as_the_auto_attempt()
    {
        var r = Campus();
        var wizard = r.Build(modeStore: new MemoryConnectionMode());
        Assert.True(wizard.SetAutoConnect(true).Saved);
        var progress = new SyncProgress(step =>
        {
            if (step.Step == ConnectStep.ProfileReady)
                r.Wlan.Connection = new("OtherWifi", "OtherWifi", 71, WlanInterfaceState.Associating);
        });

        var result = await wizard.ConnectAsync(A, progress);

        Assert.Equal(WizardOutcomeKind.ProfileRejected, result.Kind);
        Assert.Contains("Windows ещё выполняет подключение", result.Error);
        Assert.Equal(0, r.Wlan.ConnectCalls);
    }

    [Fact]
    public void Rejected_certificate_leaves_an_existing_profile_untouched()
    {
        var r = Campus();
        var before = ProfileXmlBuilder.Build(DefaultTarget);
        r.Wlan.Profiles[DefaultTarget.ProfileName] = before;
        var store = new MemoryCertificateStore(new(null, Imported: false, Error: "Не доверен"));

        var result = r.Build(certificateStore: store).ImportCertificate("untrusted.cer");

        Assert.Equal(CertificateImportStatus.Rejected, result.Status);
        Assert.Equal(before, r.Wlan.Profiles[DefaultTarget.ProfileName]);
        Assert.Equal(DefaultTarget, store.Current.Target);
        Assert.Equal(0, r.Wlan.SetProfileCalls);
        Assert.Equal(0, r.Wlan.ConnectCalls);
        Assert.Empty(r.Log.Records);
    }

    [Fact]
    public async Task Invalid_saved_certificate_blocks_profile_writes_and_connection()
    {
        var r = Campus();
        var store = new MemoryCertificateStore(NewCertificate())
        {
            Current = new(null, Imported: true, Error: "Сохранённый сертификат повреждён"),
        };
        var w = r.Build(certificateStore: store);

        var check = await w.CheckAsync();
        var result = await w.ConnectAsync(A);

        Assert.False(check.CanConnect);
        Assert.Null(check.Target);
        Assert.Equal(WizardOutcomeKind.ProfileRejected, result.Kind);
        Assert.Contains("повреждён", result.Error);
        Assert.Equal(0, r.Wlan.SetProfileCalls);
        Assert.Equal(0, r.Wlan.ConnectCalls);
    }

    [Fact]
    public async Task Import_during_active_connection_defers_the_profile_update()
    {
        var r = Campus();
        r.Wlan.Profiles[DefaultTarget.ProfileName] = ProfileXmlBuilder.Build(DefaultTarget);
        r.Wlan.Connection = new("USTU_CORP", "USTU_CORP", 71, WlanInterfaceState.Connected);
        var cert = NewCertificate();
        var store = new MemoryCertificateStore(cert);
        var w = r.Build(certificateStore: store);

        Assert.Equal(CertificateImportStatus.ProfilePending, w.ImportCertificate("later.cer").Status);
        Assert.Equal(WizardOutcomeKind.AlreadyConnected, (await w.ConnectAsync(A)).Kind);
        Assert.Equal(0, r.Wlan.SetProfileCalls);
        Assert.Equal(0, r.Wlan.ConnectCalls);
        Assert.Empty(r.Log.Records);

        r.Wlan.Connection = null;
        r.Wlan.OnConnect = () => r.ConnectOk(71);
        var check = await w.CheckAsync();
        Assert.Equal(cert.Target, check.Target);
        Assert.Equal(ProfileState.Different, check.Profile!.State);
        Assert.Equal(WizardOutcomeKind.Connected, (await w.ConnectAsync(A, expectedTarget: check.Target)).Kind);
        Assert.True(ProfileVerifier.Verify(r.Wlan.Profiles[DefaultTarget.ProfileName], cert.Target!).IsValid);
    }

    [Fact]
    public async Task Import_keeps_verified_certificate_if_windows_rejects_profile_write()
    {
        var r = Campus();
        r.Wlan.FailWithCode = WlanException.AlreadyExists;
        var cert = NewCertificate();
        var store = new MemoryCertificateStore(cert);
        var w = r.Build(certificateStore: store);

        var pending = w.ImportCertificate("valid.cer");

        Assert.Equal(CertificateImportStatus.ProfilePending, pending.Status);
        Assert.Equal(cert.Target, store.Current.Target);
        Assert.Equal(AttemptResult.ProfileRejected, Assert.Single(r.Log.Records).Result);
        Assert.Null(r.Log.Records[0].ProfileVersion);
        Assert.Equal(0, r.Wlan.ConnectCalls);

        r.Wlan.FailWithCode = null;
        r.Wlan.OnConnect = () => r.ConnectOk(71);
        Assert.Equal(WizardOutcomeKind.Connected, (await w.ConnectAsync(A)).Kind);
        Assert.True(ProfileVerifier.Verify(r.Wlan.Profiles[DefaultTarget.ProfileName], cert.Target!).IsValid);
    }

    [Fact]
    public async Task Changed_certificate_requires_a_fresh_check_before_connecting()
    {
        var r = Campus();
        var cert = NewCertificate();
        var store = new MemoryCertificateStore(cert);
        var w = r.Build(certificateStore: store);
        var preview = await w.CheckAsync();
        store.Current = cert;

        var result = await w.ConnectAsync(A, expectedTarget: preview.Target);

        Assert.Equal(WizardOutcomeKind.ProfileRejected, result.Kind);
        Assert.Contains("Сертификат изменился", result.Error);
        Assert.Equal(0, r.Wlan.SetProfileCalls);
        Assert.Equal(0, r.Wlan.ConnectCalls);
    }

    [Fact]
    public async Task Connecting_adapter_defers_import_and_blocks_another_profile_write()
    {
        var r = Campus();
        r.Wlan.Connection = new("USTU_CORP", "USTU_CORP", 71, WlanInterfaceState.Authenticating);
        var store = new MemoryCertificateStore(NewCertificate());
        var wizard = r.Build(certificateStore: store);

        Assert.Equal(CertificateImportStatus.ProfilePending, wizard.ImportCertificate("valid.cer").Status);
        Assert.False((await wizard.CheckAsync()).CanConnect);
        var second = await wizard.ConnectAsync(A);

        Assert.Equal(WizardOutcomeKind.ProfileRejected, second.Kind);
        Assert.Contains("Windows ещё выполняет подключение", second.Error);
        Assert.Equal(0, r.Wlan.SetProfileCalls);
        Assert.Equal(0, r.Wlan.ConnectCalls);
    }

    // ---------- Проверка ----------

    [Fact]
    public async Task Campus_check_allows_connect_and_reports_items()
    {
        var r = Campus();
        var c = await r.Build().CheckAsync();
        Assert.True(c.CanConnect);
        Assert.Contains(c.Items, i => i.Label == "Сеть USTU_CORP" && i.Value == "видна, сигнал 71 %" && i.State == CheckState.Ok);
        Assert.Contains(c.Items, i => i.Label == "Сертификат wifi.ulstu.ru" && i.State == CheckState.Ok);
        Assert.Equal(ProfileState.Absent, c.Profile!.State);
        Assert.Equal(0, r.Wlan.SetProfileCalls);
    }

    [Fact]
    public async Task Network_not_visible_blocks_connect()
    {
        var c = await new Rig().Build().CheckAsync();
        Assert.False(c.CanConnect);
        Assert.Contains("только в кампусе", c.BlockReason);
    }

    [Fact]
    public async Task Access_denied_explains_geolocation_and_blocks_connect()
    {
        var r = new Rig();
        r.Wlan.DenyQuery = true;
        var c = await r.Build().CheckAsync();
        Assert.False(c.CanConnect);
        Assert.Contains(c.Notes, n => n.Contains("местоположения"));
    }

    [Fact]
    public async Task Stopped_wlan_service_blocks_connect()
    {
        var r = Campus();
        r.Wlan.InterfacesError = WlanException.ServiceNotActive;
        var c = await r.Build().CheckAsync();
        Assert.False(c.CanConnect);
        Assert.Contains(c.Items, i => i.Label == "Служба автонастройки WLAN" && i.State == CheckState.Failed);
    }

    [Fact]
    public async Task No_adapter_blocks_connect()
    {
        var r = Campus();
        r.Wlan.NoAdapter = true;
        var c = await r.Build().CheckAsync();
        Assert.False(c.CanConnect);
        Assert.Null(c.Adapter);
    }

    [Fact]
    public async Task Ca_offline_is_a_note_and_flow_continues()
    {
        var c = await Campus().Build().CheckAsync();
        Assert.True(c.CanConnect);
        Assert.Contains(c.Items, i => i.Label == "УЦ на сайте УлГТУ" && i.State == CheckState.Unknown);
        Assert.Contains(c.Notes, n => n.Contains("встроенному"));
    }

    [Fact]
    public async Task Ca_match_is_ok()
    {
        var r = Campus();
        r.Ca = () => { using var a = TrustAnchor.LoadUstuCa(); return a.RawData; };
        var c = await r.Build().CheckAsync();
        Assert.Contains(c.Items, i => i.Label == "УЦ на сайте УлГТУ" && i.State == CheckState.Ok);
    }

    [Fact]
    public async Task Ca_mismatch_warns_and_flow_continues()
    {
        var r = Campus();
        r.Ca = () => { using var s = TrustAnchor.LoadConfirmedServer(); return s.RawData; };
        var c = await r.Build().CheckAsync();
        Assert.True(c.CanConnect);
        Assert.Contains(c.Items, i => i.Label == "УЦ на сайте УлГТУ" && i.State == CheckState.Warning);
        Assert.Contains(CaPublicationCheck.MismatchWarning, c.Notes);
    }

    [Fact]
    public async Task Up_to_date_profile_is_reported_so_profile_screen_is_skipped()
    {
        var r = Campus();
        var w = r.Build();
        r.Wlan.Profiles["USTU_CORP"] = ProfileXmlBuilder.Build(DefaultTarget);
        var c = await w.CheckAsync();
        Assert.True(c.Profile!.IsUpToDate);
    }

    // ---------- Подключение ----------

    [Fact]
    public async Task Successful_connect_writes_profile_connects_and_logs()
    {
        var r = Campus();
        r.Wlan.OnConnect = () => r.ConnectOk(71);
        var steps = new List<ConnectStep>();
        var o = await r.Build().ConnectAsync(A, new SyncProgress(p => steps.Add(p.Step)));
        Assert.Equal(WizardOutcomeKind.Connected, o.Kind);
        Assert.Equal(1, r.Wlan.SetProfileCalls);
        Assert.Equal(1, r.Wlan.ConnectCalls);
        Assert.Equal([AttemptResult.ProfileApplied, AttemptResult.Connected], r.Log.Records.Select(x => x.Result));
        Assert.Equal([ConnectStep.ProfileReady, ConnectStep.ConnectStarted], steps);
    }

    [Fact]
    public async Task Up_to_date_profile_is_not_rewritten()
    {
        var r = Campus();
        var w = r.Build();
        r.Wlan.Profiles["USTU_CORP"] = ProfileXmlBuilder.Build(DefaultTarget);
        r.Wlan.OnConnect = () => r.ConnectOk(71);
        var o = await w.ConnectAsync(A);
        Assert.Equal(WizardOutcomeKind.Connected, o.Kind);
        Assert.Equal(0, r.Wlan.SetProfileCalls);
        Assert.Equal([AttemptResult.Connected], r.Log.Records.Select(x => x.Result));
    }

    [Fact]
    public async Task Written_but_rejected_profile_is_logged_without_verified_version_or_connection()
    {
        var r = Campus();
        r.Wlan.CorruptOnWrite = x => x.Replace("<DisablePrompt>true", "<DisablePrompt>false");
        var o = await r.Build().ConnectAsync(A);
        Assert.Equal(WizardOutcomeKind.ProfileRejected, o.Kind);
        Assert.Equal(1, r.Wlan.SetProfileCalls);
        Assert.Equal(0, r.Wlan.ConnectCalls);
        var entry = Assert.Single(r.Log.Records);
        Assert.Equal(AttemptResult.ProfileWrittenButRejected, entry.Result);
        Assert.Null(entry.ProfileVersion);
        Assert.Contains("Профиль записан", entry.FailureDescription);
    }

    [Fact]
    public async Task Profile_write_error_never_starts_connection()
    {
        var r = Campus();
        r.Wlan.FailWithCode = WlanException.AlreadyExists;
        var o = await r.Build().ConnectAsync(A);
        Assert.Equal(WizardOutcomeKind.ProfileRejected, o.Kind);
        Assert.Contains("для всех пользователей", o.Error);
        Assert.Equal(0, r.Wlan.ConnectCalls);
        Assert.Equal(AttemptResult.ProfileRejected, Assert.Single(r.Log.Records).Result);
    }

    [Fact]
    public async Task Certificate_failure_stops_without_ranking()
    {
        var r = Campus();
        r.Wlan.OnConnect = () =>
        {
            r.Event(12011, 1, "7");
            r.Event(12013, 2, "7", 0x50005, 0x80420300, 0x80090325);
        };
        var o = await r.Build().ConnectAsync(A);
        Assert.Equal(WizardOutcomeKind.CertificateRejected, o.Kind);
        Assert.Null(o.Diagnosis);
        var last = r.Log.Records[^1];
        Assert.Equal(AttemptResult.CertificateRejected, last.Result);
        Assert.Null(last.Diagnosis);
    }

    [Fact]
    public async Task Certificate_failure_from_polling_overrides_ipv4_failure_from_collector()
    {
        var r = Campus();
        r.Wlan.OnConnect = () =>
        {
            r.Event(12011, 1, "7");
            r.Event(12013, 2, "7", 0x50005, 0x80420300, 0x80090325);
        };
        var ipOnly = new StaticObservations(new(new(Stage: FailureStage.IpConfig, HasIpConfig: false),
            new(FailureStage.IpConfig, null, "IPv4-адрес не получен."), null, []));

        var outcome = await r.Build(ipOnly, new UnexpectedDiagnosisEngine()).ConnectAsync(A);

        AssertCertificateRejected(r, outcome);
    }

    [Fact]
    public void Collector_keeps_certificate_failure_when_ipv4_is_missing()
    {
        var r = Campus();
        r.Ip = false;
        r.Wlan.Connection = new("USTU_CORP", "USTU_CORP", 71, WlanInterfaceState.Connected);
        r.Event(12011, -2, "7");
        r.Event(12013, -1, "7", 0x50005, 0x80420300, 0x80090325);

        var outcome = r.Build(engine: new UnexpectedDiagnosisEngine()).DiagnoseUnstable(A);

        AssertCertificateRejected(r, outcome);
    }

    private static void AssertCertificateRejected(Rig r, WizardOutcome outcome)
    {
        Assert.Equal(WizardOutcomeKind.CertificateRejected, outcome.Kind);
        Assert.Equal(FailureStage.Certificate, outcome.Failure!.Stage);
        Assert.Equal("0x80090325", outcome.Failure.Code);
        Assert.Equal(FailureStage.Certificate, outcome.Observations!.Stage);
        Assert.False(outcome.Observations.HasIpConfig);
        Assert.Null(outcome.Diagnosis);
        var entry = r.Log.Records[^1];
        Assert.Equal(AttemptResult.CertificateRejected, entry.Result);
        Assert.Equal(outcome.Failure.Code, entry.FailureCode);
        Assert.Equal(outcome.Observations, entry.Observations);
        Assert.Null(entry.Diagnosis);
    }

    private sealed class StaticObservations(ObservationReport report) : IObservationCollector
    {
        public ObservationReport Collect(Guid interfaceId, string ssid, string profileName, string? lastVerifiedProfileVersion,
            DateTimeOffset? failureSince = null) => report;
    }

    private sealed class UnexpectedDiagnosisEngine : IDiagnosisEngine
    {
        public DiagnosisResult Rank(ObservationSet observations) =>
            throw new InvalidOperationException("При отказе сертификата нечёткий вывод не запускается.");
    }

    [Fact]
    public async Task Eap_failure_with_tz_observations_is_ranked()
    {
        // Пример ТЗ: сигнал 42 %, 4 обрыва за 10 минут, отказ EAP без причины.
        var r = Campus(42);
        for (var i = 0; i < 4; i++) { r.Event(8001, -540 + i * 100, $"{i}"); r.Event(8003, -500 + i * 100, $"{i}", 0); }
        r.Wlan.OnConnect = () =>
        {
            r.Event(12011, 1, "9");
            r.Event(12013, 2, "9", 0x50005, 0x80420015, 0x80420015);
        };
        var o = await r.Build().ConnectAsync(A);
        Assert.Equal(WizardOutcomeKind.Ranked, o.Kind);
        Assert.Equal(DiagnosticCheck.Radio, o.Diagnosis!.First!.Check);
        Assert.Equal("0x80420015", o.Failure!.Code);
        Assert.Equal(AttemptResult.Failed, r.Log.Records[^1].Result);
        Assert.NotNull(r.Log.Records[^1].Diagnosis);
    }

    [Fact]
    public async Task Timeout_without_events_needs_more_data()
    {
        // Сеть пропала из виду, журнал молчит: сигнал и этап неизвестны.
        var r = Campus();
        r.Wlan.OnConnect = () => r.Wlan.Networks.Clear();
        var o = await r.Build().ConnectAsync(A);
        Assert.Equal(WizardOutcomeKind.NeedMoreData, o.Kind);
        Assert.Contains(Features.Signal, o.Diagnosis!.MissingFeatures);
    }

    [Fact]
    public async Task Undetermined_stage_after_failure_needs_more_data()
    {
        // 8002 с причиной вне списка радиоотказов: этап не определён, правила 2-4 ждут этап.
        var r = Campus(80);
        r.Wlan.OnConnect = () => r.Event(8002, 1, "5", 1);
        var o = await r.Build().ConnectAsync(A);
        Assert.Equal(WizardOutcomeKind.NeedMoreData, o.Kind);
        Assert.Contains(Features.Stage, o.Diagnosis!.MissingFeatures);
    }

    [Fact]
    public void Engine_without_recommendation_maps_to_no_recommendation()
    {
        var r = Campus();
        var clock = new FixedClock(Now);
        var ip = new DelegateIp(() => true);
        var w = new ConnectionWizard(r.Wlan, new ProfileService(r.Wlan), new ObservationCollector(r.Wlan, r.Events, ip, clock),
            r.Events, ip, r.Log, new NoRecEngine(), new StaticCa(() => []), clock, Fast);
        Assert.Equal(WizardOutcomeKind.NoRecommendation, w.DiagnoseUnstable(A).Kind);
    }

    private sealed class NoRecEngine : IDiagnosisEngine
    {
        public DiagnosisResult Rank(ObservationSet observations) => new(DiagnosisOutcome.NoRecommendation, [], [], []);
    }

    [Fact]
    public async Task Connected_without_ip_is_diagnosed_as_ip_stage()
    {
        var r = Campus(80);
        r.Ip = false;
        r.Wlan.OnConnect = () => r.ConnectOk(80);
        var o = await r.Build().ConnectAsync(A);
        Assert.Equal(WizardOutcomeKind.Ranked, o.Kind);
        Assert.Equal(DiagnosticCheck.IpConfig, o.Diagnosis!.First!.Check);
    }

    [Fact]
    public async Task Connect_command_error_is_reported_and_logged()
    {
        var r = Campus();
        r.Wlan.ConnectFailCode = WlanException.AccessDenied;
        var o = await r.Build().ConnectAsync(A);
        Assert.Equal(WizardOutcomeKind.ConnectError, o.Kind);
        Assert.Equal(AttemptResult.Failed, r.Log.Records[^1].Result);
    }

    [Fact]
    public async Task Unreadable_connection_state_stops_before_changing_profile()
    {
        var r = Campus();
        r.Wlan.DenyQuery = true;

        var outcome = await r.Build().ConnectAsync(A);

        Assert.Equal(WizardOutcomeKind.ConnectError, outcome.Kind);
        Assert.Contains("нет доступа", outcome.Error);
        Assert.Equal(0, r.Wlan.SetProfileCalls);
        Assert.Equal(0, r.Wlan.ConnectCalls);
        Assert.Equal("5", Assert.Single(r.Log.Records).FailureCode);
    }

    [Fact]
    public async Task Cancel_stops_waiting_and_is_logged()
    {
        var r = Campus();
        using var cts = new CancellationTokenSource();
        r.Wlan.OnConnect = cts.Cancel;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => r.Build().ConnectAsync(A, null, cts.Token));
        Assert.Equal(ConnectionWizard.Cancelled, r.Log.Records[^1].FailureDescription);
    }

    [Fact]
    public async Task Cancel_before_start_writes_nothing()
    {
        var r = Campus();
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => r.Build().ConnectAsync(A, null, cts.Token));
        Assert.Equal(0, r.Wlan.SetProfileCalls);
        Assert.Equal(0, r.Wlan.ConnectCalls);
    }

    [Fact]
    public async Task Existing_connection_is_reported_without_reconnecting()
    {
        var r = Campus();
        r.Wlan.Connection = new("USTU_CORP", "USTU_CORP 2", 71, WlanInterfaceState.Connected);
        var w = r.Build();

        var check = await w.CheckAsync();
        Assert.False(check.CanConnect);
        Assert.Equal(new ExistingConnection(71, true), check.Connection);

        var o = await w.ConnectAsync(A);
        Assert.Equal(WizardOutcomeKind.AlreadyConnected, o.Kind);
        Assert.Equal(check.Connection, o.Connection);
        Assert.Equal(0, r.Wlan.SetProfileCalls);
        Assert.Equal(0, r.Wlan.ConnectCalls);
        Assert.Empty(r.Log.Records);
    }

    [Fact]
    public async Task Connection_on_second_adapter_is_left_active_and_diagnosed()
    {
        var r = Campus();
        var second = Guid.NewGuid();
        r.Wlan.AdditionalConnections.Add(second, new("USTU_CORP", "USTU_CORP", 31, WlanInterfaceState.Connected));
        var w = r.Build();

        Assert.Equal(second, (await w.CheckAsync()).Adapter!.Id);
        Assert.Equal(WizardOutcomeKind.AlreadyConnected, (await w.ConnectAsync(A)).Kind);
        Assert.Equal(0, r.Wlan.ConnectCalls);
        Assert.Equal(0, r.Wlan.SetProfileCalls);
        Assert.Empty(r.Log.Records);
        Assert.Equal(31, w.DiagnoseUnstable().Observations!.SignalQuality);
        Assert.Equal(second, Assert.Single(r.Log.Records).AdapterId);
    }

    [Fact]
    public async Task Old_profile_is_updated_for_windows_cache_once()
    {
        var r = Campus();
        var w = r.Build();
        r.Wlan.Profiles[DefaultTarget.ProfileName] = ProfileXmlBuilder.Build(DefaultTarget)
            .Replace("<cacheUserData>true", "<cacheUserData>false");
        r.Wlan.OnConnect = () => r.ConnectOk(71);

        Assert.Equal(WizardOutcomeKind.Connected, (await w.ConnectAsync(A)).Kind);
        Assert.True(ProfileXmlReader.Parse(r.Wlan.Profiles[DefaultTarget.ProfileName]).CacheUserData);
        r.Wlan.Connection = null;
        r.Events.Events.Clear();
        Assert.Equal(WizardOutcomeKind.Connected, (await w.ConnectAsync(A)).Kind);
        Assert.Equal(1, r.Wlan.SetProfileCalls);
        Assert.Equal(2, r.Wlan.ConnectCalls);
    }

    [Fact]
    public async Task Connection_with_other_profile_is_not_success()
    {
        var r = Campus();
        r.Wlan.OnConnect = () =>
        {
            r.Event(8001, 1, "ok");
            r.Wlan.Connection = new("USTU_CORP", "USTU_CORP 2", 71, WlanInterfaceState.Connected);
        };
        var o = await r.Build().ConnectAsync(A);
        Assert.NotEqual(WizardOutcomeKind.Connected, o.Kind);
    }

    [Fact]
    public async Task Old_failure_is_not_blamed_on_new_attempt()
    {
        // Отказ сертификата пять минут назад, до записи профиля; новая попытка не дала событий.
        var r = Campus();
        r.Event(12011, -301, "old");
        r.Event(12013, -300, "old", 0x50005, 0x80420300, 0x80090325);
        var o = await r.Build().ConnectAsync(A);
        Assert.NotEqual(WizardOutcomeKind.CertificateRejected, o.Kind);
        Assert.Null(o.Failure);
        Assert.Null(r.Log.Records[^1].FailureCode);
    }

    [Fact]
    public async Task Failure_without_reason_ends_waiting()
    {
        var r = Campus(80);
        r.Wlan.OnConnect = () => r.Event(8002, 1, "5");
        var w = new ConnectionWizard(r.Wlan, new ProfileService(r.Wlan), new ObservationCollector(r.Wlan, r.Events, new DelegateIp(() => true), new FixedClock(Now)),
            r.Events, new DelegateIp(() => true), r.Log, new FuzzyInferenceEngine(JsonRuleRepository.Default()), new StaticCa(() => []),
            new FixedClock(Now), new(TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(10), TimeSpan.FromMilliseconds(1)));
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var o = await w.ConnectAsync(A);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(10));
        Assert.Contains("не определены", o.Failure!.Description);
    }

    [Fact]
    public async Task Unreadable_profile_blocks_connect()
    {
        var r = Campus();
        r.Wlan.ProfileReadError = WlanException.AccessDenied;
        var c = await r.Build().CheckAsync();
        Assert.False(c.CanConnect);
        Assert.Contains(c.Items, i => i.Label == "Профиль USTU_CORP" && i.State == CheckState.Unknown);
    }

    // ---------- Связь рвётся ----------

    [Fact]
    public void Unstable_diagnosis_is_read_only_and_logged()
    {
        var r = Campus(42);
        r.Wlan.Connection = new("USTU_CORP", "USTU_CORP", 42, WlanInterfaceState.Connected);
        for (var i = 0; i < 4; i++) { r.Event(8001, -540 + i * 100, $"{i}"); r.Event(8003, -500 + i * 100, $"{i}", 0); }
        r.Event(8001, -60, "8");
        var o = r.Build().DiagnoseUnstable(A);
        Assert.Equal(WizardOutcomeKind.Ranked, o.Kind);
        Assert.Equal(DiagnosticCheck.Radio, o.Diagnosis!.First!.Check);
        Assert.Equal(AttemptResult.Unstable, r.Log.Records.Single().Result);
        Assert.Equal(0, r.Wlan.SetProfileCalls);
        Assert.Equal(0, r.Wlan.ConnectCalls);
    }

    [Fact]
    public void Weak_signal_without_drops_on_working_connection_needs_no_failure_stage()
    {
        var r = Campus(31);
        r.Wlan.Connection = new("USTU_CORP", "USTU_CORP", 31, WlanInterfaceState.Connected);
        r.Event(8001, -660, "steady");

        var outcome = r.Build().DiagnoseUnstable(A);

        Assert.Equal(WizardOutcomeKind.NoRecommendation, outcome.Kind);
        Assert.Equal(31, outcome.Observations!.SignalQuality);
        Assert.Equal(0, outcome.Observations.DropCount);
        Assert.True(outcome.Observations.FailureStageNotApplicable);
        Assert.Empty(outcome.Diagnosis!.MissingFeatures);
    }

    [Fact]
    public void Disconnection_without_reason_keeps_drop_count_unknown()
    {
        var r = Campus(31);
        r.Wlan.Connection = new("USTU_CORP", "USTU_CORP", 31, WlanInterfaceState.Connected);
        r.Event(8001, -660, "old");
        r.Event(8003, -120, "old");
        r.Event(8001, -60, "current");

        var outcome = r.Build().DiagnoseUnstable(A);

        Assert.Equal(WizardOutcomeKind.NeedMoreData, outcome.Kind);
        Assert.Null(outcome.Observations!.DropCount);
        Assert.Contains(Features.Drops, outcome.Diagnosis!.MissingFeatures);
    }

    [Fact]
    public async Task Journal_failure_before_connect_does_not_block_connection_and_keeps_warning()
    {
        var r = Campus();
        r.Log.FailAppend = rec => rec.Result == AttemptResult.ProfileApplied ? new TestDbException("database is locked") : null;
        r.Wlan.OnConnect = () => r.ConnectOk(71);

        var outcome = await r.Build().ConnectAsync(A);

        Assert.Equal(WizardOutcomeKind.Connected, outcome.Kind);
        Assert.NotNull(outcome.ProfileVersion);
        Assert.Equal(1, r.Wlan.SetProfileCalls);
        Assert.Equal(1, r.Wlan.ConnectCalls);
        Assert.Contains("database is locked", outcome.JournalWarning);
        Assert.Contains(outcome.Notes!, n => n.Contains("database is locked"));
        Assert.Equal(AttemptResult.Connected, Assert.Single(r.Log.Records).Result);
    }

    [Fact]
    public async Task Journal_failure_after_successful_login_keeps_connected_outcome_with_warning()
    {
        var r = Campus();
        r.Wlan.Profiles[DefaultTarget.ProfileName] = ProfileXmlBuilder.Build(DefaultTarget);
        r.Log.FailAppend = rec => rec.Result == AttemptResult.Connected ? new TestDbException("disk I/O error") : null;
        r.Wlan.OnConnect = () => r.ConnectOk(71);

        var outcome = await r.Build().ConnectAsync(A);

        Assert.Equal(WizardOutcomeKind.Connected, outcome.Kind);
        Assert.NotNull(outcome.ProfileVersion);
        Assert.Contains("disk I/O error", outcome.JournalWarning);
        Assert.Contains(outcome.Notes!, n => n.Contains("disk I/O error"));
        Assert.Empty(r.Log.Records);
    }

    [Fact]
    public async Task Repeated_identical_journal_failure_is_deduplicated_in_outcome()
    {
        var r = Campus();
        r.Log.FailAppend = _ => new TestDbException("database is locked");
        r.Wlan.OnConnect = () => r.ConnectOk(71);

        var outcome = await r.Build().ConnectAsync(A);

        Assert.Equal(WizardOutcomeKind.Connected, outcome.Kind);
        var note = Assert.Single(outcome.Notes!);
        Assert.Contains("database is locked", note);
        Assert.Equal(note, outcome.JournalWarning);
    }

    [Fact]
    public async Task Journal_failure_does_not_mask_profile_rejected_connect_error_or_diagnostics()
    {
        // 1. Отказ записи профиля
        var r1 = Campus();
        r1.Wlan.FailWithCode = WlanException.AlreadyExists;
        r1.Log.FailAppend = _ => new TestDbException("sqlite fail");
        var o1 = await r1.Build().ConnectAsync(A);
        Assert.Equal(WizardOutcomeKind.ProfileRejected, o1.Kind);
        Assert.Contains("для всех пользователей", o1.Error);
        Assert.Contains("sqlite fail", o1.JournalWarning);
        Assert.Equal(0, r1.Wlan.ConnectCalls);

        // 2. Ошибка WlanConnect
        var r2 = Campus();
        r2.Wlan.ConnectFailCode = WlanException.AccessDenied;
        r2.Log.FailAppend = _ => new TestDbException("sqlite fail");
        var o2 = await r2.Build().ConnectAsync(A);
        Assert.Equal(WizardOutcomeKind.ConnectError, o2.Kind);
        Assert.Contains("нет доступа", o2.Error);
        Assert.Contains("sqlite fail", o2.JournalWarning);

        // 3. Отказ сертификата
        var r3 = Campus();
        r3.Log.FailAppend = _ => new TestDbException("sqlite fail");
        r3.Wlan.OnConnect = () =>
        {
            r3.Event(12011, 1, "7");
            r3.Event(12013, 2, "7", 0x50005, 0x80420300, 0x80090325);
        };
        var o3 = await r3.Build().ConnectAsync(A);
        Assert.Equal(WizardOutcomeKind.CertificateRejected, o3.Kind);
        Assert.Equal(FailureStage.Certificate, o3.Failure!.Stage);
        Assert.Null(o3.Diagnosis);
        Assert.Contains("sqlite fail", o3.JournalWarning);

        // 4. Нечёткая диагностика после неудачного подключения
        var r4 = Campus(42);
        r4.Log.FailAppend = _ => new TestDbException("sqlite fail");
        for (var i = 0; i < 4; i++) { r4.Event(8001, -540 + i * 100, $"{i}"); r4.Event(8003, -500 + i * 100, $"{i}", 0); }
        r4.Wlan.OnConnect = () =>
        {
            r4.Event(12011, 1, "9");
            r4.Event(12013, 2, "9", 0x50005, 0x80420015, 0x80420015);
        };
        var o4 = await r4.Build().ConnectAsync(A);
        Assert.Equal(WizardOutcomeKind.Ranked, o4.Kind);
        Assert.Equal(DiagnosticCheck.Radio, o4.Diagnosis!.First!.Check);
        Assert.Contains("sqlite fail", o4.JournalWarning);

        // 5. Диагностика «Связь есть, но рвётся» при отказе чтения и записи журнала
        var r5 = Campus(42);
        r5.Wlan.Connection = new("USTU_CORP", "USTU_CORP", 42, WlanInterfaceState.Connected);
        for (var i = 0; i < 4; i++) { r5.Event(8001, -540 + i * 100, $"{i}"); r5.Event(8003, -500 + i * 100, $"{i}", 0); }
        r5.Event(8001, -60, "8");
        r5.Log.FailLastVerified = () => new TestDbException("read fail");
        r5.Log.FailAppend = _ => new TestDbException("write fail");
        var o5 = r5.Build().DiagnoseUnstable(A);
        Assert.Equal(WizardOutcomeKind.Ranked, o5.Kind);
        Assert.Contains("read fail", o5.JournalWarning);
        Assert.Contains("write fail", o5.JournalWarning);

        // 6. Отмена пользователем не маскируется сбоем журнала
        var r6 = Campus();
        r6.Log.FailAppend = _ => new TestDbException("sqlite fail");
        using var cts = new CancellationTokenSource();
        r6.Wlan.OnConnect = cts.Cancel;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => r6.Build().ConnectAsync(A, null, cts.Token));
    }

    [Fact]
    public async Task Unexpected_non_storage_journal_exception_is_not_swallowed()
    {
        var r = Campus();
        r.Log.FailAppend = _ => new InvalidOperationException("unexpected bug");

        await Assert.ThrowsAsync<InvalidOperationException>(() => r.Build().ConnectAsync(A));
    }

    [Fact]
    public async Task Second_adapter_seeing_network_is_selected_for_check_profile_and_connect()
    {
        var r = new Rig();
        var second = Guid.Parse("22222222-3333-4444-5555-666666666666");
        r.Wlan.AdditionalAdapters.Add(new(second, "USB Wi-Fi", WlanInterfaceState.Disconnected));
        r.Wlan.Networks.Add(new("OTHER_WIFI", 95, null, false));
        r.Wlan.NetworksByAdapter[second] = [new("USTU_CORP", 68, null, false)];
        // На первом адаптере профиль уже есть, а на втором его нет — проверка и запись должны идти по второму.
        r.Wlan.Profiles[DefaultTarget.ProfileName] = ProfileXmlBuilder.Build(DefaultTarget);
        r.Wlan.OnConnectAdapter = id => r.ConnectOk(68, id);

        var wizard = r.Build();
        var check = await wizard.CheckAsync();

        Assert.True(check.CanConnect);
        Assert.Equal(second, check.Adapter!.Id);
        Assert.Equal(ProfileState.Absent, check.Profile!.State);
        Assert.Contains(check.Items, i => i.Label == "Адаптер Wi-Fi" && i.Value == "USB Wi-Fi");
        Assert.Contains(check.Items, i => i.Label == "Сеть USTU_CORP" && i.Value == "видна, сигнал 68 %" && i.State == CheckState.Ok);
        Assert.Equal([second], r.Wlan.ProfileReadAdapters);

        var outcome = await wizard.ConnectAsync(check.Adapter.Id, expectedTarget: check.Target);

        Assert.Equal(WizardOutcomeKind.Connected, outcome.Kind);
        Assert.Equal([second], r.Wlan.SetProfileAdapters);
        Assert.Equal([second], r.Wlan.ConnectAdapters);
        Assert.All(r.Log.Records, rec => Assert.Equal(second, rec.AdapterId));
    }

    [Fact]
    public async Task Network_list_error_on_first_adapter_does_not_prevent_selecting_second_adapter()
    {
        var r = new Rig();
        var second = Guid.Parse("22222222-3333-4444-5555-666666666666");
        r.Wlan.AdditionalAdapters.Add(new(second, "USB Wi-Fi", WlanInterfaceState.Disconnected));
        r.Wlan.NetworkErrorsByAdapter[A] = WlanException.AccessDenied;
        r.Wlan.NetworksByAdapter[second] = [new("USTU_CORP", 54, null, false)];

        var check = await r.Build().CheckAsync();

        Assert.True(check.CanConnect);
        Assert.Null(check.BlockReason);
        Assert.Equal(second, check.Adapter!.Id);
        Assert.Contains(check.Items, i => i.Label == "Сеть USTU_CORP" && i.Value == "видна, сигнал 54 %" && i.State == CheckState.Ok);
    }

    [Fact]
    public async Task Active_connection_keeps_priority_over_other_adapter_with_stronger_signal()
    {
        var r = new Rig();
        var second = Guid.Parse("22222222-3333-4444-5555-666666666666");
        r.Wlan.Connection = new("USTU_CORP", "USTU_CORP", 45, WlanInterfaceState.Connected);
        r.Wlan.AdditionalAdapters.Add(new(second, "USB Wi-Fi", WlanInterfaceState.Disconnected));
        r.Wlan.NetworksByAdapter[second] = [new("USTU_CORP", 95, null, false)];

        var check = await r.Build().CheckAsync();

        Assert.Equal(A, check.Adapter!.Id);
        Assert.Equal(new ExistingConnection(45, true), check.Connection);
        Assert.False(check.CanConnect);
    }

    [Fact]
    public async Task Multiple_adapters_keep_clear_diagnostics_when_network_absent_or_unreadable()
    {
        var second = Guid.Parse("22222222-3333-4444-5555-666666666666");

        // 1. Оба читаются, но сети нигде нет
        var r1 = new Rig();
        r1.Wlan.AdditionalAdapters.Add(new(second, "USB Wi-Fi", WlanInterfaceState.Disconnected));
        var c1 = await r1.Build().CheckAsync();
        Assert.False(c1.CanConnect);
        Assert.Contains("только в кампусе", c1.BlockReason);
        Assert.Contains(c1.Items, i => i.Label == "Сеть USTU_CORP" && i.Value == "не видна" && i.State == CheckState.Warning);

        // 2. Ни один не даёт прочитать список сетей
        var r2 = new Rig();
        r2.Wlan.AdditionalAdapters.Add(new(second, "USB Wi-Fi", WlanInterfaceState.Disconnected));
        r2.Wlan.DenyQuery = true;
        var c2 = await r2.Build().CheckAsync();
        Assert.False(c2.CanConnect);
        Assert.Equal("Windows не даёт прочитать список сетей.", c2.BlockReason);
        Assert.Contains(c2.Items, i => i.Label == "Сеть USTU_CORP" && i.Value == "нет доступа" && i.State == CheckState.Unknown);
        Assert.Single(c2.Notes, n => n.Contains("местоположения"));

        // 3. Первый не даёт прочитать список, на втором сеть не видна
        var r3 = new Rig();
        r3.Wlan.AdditionalAdapters.Add(new(second, "USB Wi-Fi", WlanInterfaceState.Disconnected));
        r3.Wlan.NetworkErrorsByAdapter[A] = WlanException.AccessDenied;
        var c3 = await r3.Build().CheckAsync();
        Assert.False(c3.CanConnect);
        Assert.Equal(second, c3.Adapter!.Id);
        Assert.Contains("не видна на доступных адаптерах", c3.BlockReason);
        Assert.Contains(c3.Notes, n => n.StartsWith("Fake:") && n.Contains("местоположения"));
    }

    [Fact]
    public async Task Startup_unavailable_journal_still_connects_and_surfaces_warning_on_connected_outcome()
    {
        var r = Campus();
        r.Wlan.OnConnect = () => r.ConnectOk(71);
        var wizard = r.Build(log: new UnavailableAttemptLog("database is locked"));

        var outcome = await wizard.ConnectAsync(A);

        Assert.Equal(WizardOutcomeKind.Connected, outcome.Kind);
        Assert.NotNull(outcome.ProfileVersion);
        Assert.Equal(1, r.Wlan.SetProfileCalls);
        Assert.Equal(1, r.Wlan.ConnectCalls);
        Assert.Contains("запись не сохранена", outcome.JournalWarning);
        Assert.Contains("database is locked", outcome.JournalWarning);
        Assert.Equal([outcome.JournalWarning!], outcome.Notes);
    }

    [Fact]
    public async Task Startup_unavailable_journal_surfaces_warning_on_failure_diagnosis_and_import_and_returns_empty_journal()
    {
        var unavailable = new UnavailableAttemptLog("access denied");

        // 1. Ошибка подключения + диагностика
        var r1 = Campus(42);
        for (var i = 0; i < 4; i++) { r1.Event(8001, -540 + i * 100, $"{i}"); r1.Event(8003, -500 + i * 100, $"{i}", 0); }
        r1.Wlan.OnConnect = () =>
        {
            r1.Event(12011, 1, "9");
            r1.Event(12013, 2, "9", 0x50005, 0x80420015, 0x80420015);
        };
        var o1 = await r1.Build(log: unavailable).ConnectAsync(A);
        Assert.Equal(WizardOutcomeKind.Ranked, o1.Kind);
        Assert.Contains("запись не сохранена", o1.JournalWarning);
        Assert.Contains("access denied", o1.JournalWarning);
        Assert.Single(o1.Notes!, n => n.Contains("access denied"));

        // 2. Диагностика «Связь есть, но рвётся»
        var r2 = Campus(42);
        r2.Wlan.Connection = new("USTU_CORP", "USTU_CORP", 42, WlanInterfaceState.Connected);
        for (var i = 0; i < 4; i++) { r2.Event(8001, -540 + i * 100, $"{i}"); r2.Event(8003, -500 + i * 100, $"{i}", 0); }
        r2.Event(8001, -60, "8");
        var w2 = r2.Build(log: unavailable);
        var o2 = w2.DiagnoseUnstable(A);
        Assert.Equal(WizardOutcomeKind.Ranked, o2.Kind);
        Assert.Contains("запись не сохранена", o2.JournalWarning);
        Assert.Contains("access denied", o2.JournalWarning);
        Assert.Empty(w2.Journal());

        // 3. Импорт сертификата
        var r3 = Campus();
        r3.Wlan.Profiles[DefaultTarget.ProfileName] = ProfileXmlBuilder.Build(DefaultTarget);
        var store = new MemoryCertificateStore(NewCertificate());
        var import = r3.Build(certificateStore: store, log: unavailable).ImportCertificate("new-server.cer");
        Assert.Equal(CertificateImportStatus.ProfileUpdated, import.Status);
        Assert.Contains(import.Notes!, n => n.Contains("запись не сохранена") && n.Contains("access denied"));
    }

    private sealed class SyncProgress(Action<ConnectProgress> a) : IProgress<ConnectProgress>
    {
        public void Report(ConnectProgress value) => a(value);
    }
}

public class RuleExplainerTests
{
    private static readonly FuzzyInferenceEngine Engine = new(JsonRuleRepository.Default());

    private static string Line(int rule, ObservationSet o) =>
        RuleExplainer.Line(Engine.Rules.Rules.Single(r => r.Number == rule), o);

    [Fact]
    public void Tz_example_rule_1_and_4()
    {
        var o = new ObservationSet(42, 4, FailureStage.EapUnspecified, null);
        Assert.Equal("Правило 1. Сигнал слабый (степень 0,60) и обрывы частые (степень 0,75): радиосвязь, min(0,60; 0,75) = 0,60.", Line(1, o));
        Assert.Equal("Правило 4. Сигнал достаточный (степень 0,40) и этап отказа: EAP без указания причины: учётная запись, 0,40.", Line(4, o));
    }

    [Fact]
    public void Explain_lists_supporting_rules_of_recommendations()
    {
        var o = new ObservationSet(42, 4, FailureStage.EapUnspecified, null);
        var lines = RuleExplainer.Explain(Engine.Rules, Engine.Rank(o), o);
        Assert.Equal(3, lines.Count); // радиосвязь: правила 1 и 3; учётная запись: правило 4
        Assert.StartsWith("Правило 1.", lines[0]);
    }

    [Fact]
    public void Crisp_premises_from_json_are_named()
    {
        Assert.Equal("Правило 5. Профиль изменён после сверки: профиль EAP-TTLS, 1,00.", Line(5, new ObservationSet(ProfileChanged: true)));
        Assert.Equal("Правило 6. Этап отказа: получение IP-адреса и IP-адреса нет: получение IP-адреса, 1,00.",
            Line(6, new ObservationSet(Stage: FailureStage.IpConfig, HasIpConfig: false)));
    }
}
