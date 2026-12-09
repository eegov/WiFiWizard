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
    public long Append(AttemptRecord record) { Records.Add(record); return Records.Count; }
    public IReadOnlyList<LoggedAttempt> Recent(int count) => [];
    public string? LastVerifiedProfileVersion(string ssid, Guid adapterId) => Verified;
}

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

    private sealed class Rig
    {
        public FakeWlan Wlan { get; } = new();
        public MutableEvents Events { get; } = new(Now.AddDays(-1));
        public MemoryLog Log { get; } = new();
        public bool? Ip { get; set; } = true;
        public Func<byte[]> Ca { get; set; } = () => throw new HttpRequestException("нет сети");

        public ConnectionWizard Build()
        {
            var clock = new FixedClock(Now);
            var ip = new DelegateIp(() => Ip);
            return new ConnectionWizard(Wlan, new ProfileService(Wlan), new ObservationCollector(Wlan, Events, ip, clock),
                Events, ip, Log, new FuzzyInferenceEngine(JsonRuleRepository.Default()), new StaticCa(() => Ca()), clock, Fast);
        }

        /// <summary>Windows установила связь этой попытки: событие 8001 и состояние Connected.</summary>
        public void ConnectOk(int signal)
        {
            Event(8001, 1, "ok");
            Wlan.Connection = new("USTU_CORP", "USTU_CORP", signal, WlanInterfaceState.Connected);
        }

        public void Event(int id, int secondsAfter, string conn, long? reason = null, long? error = null, long? eap = null) =>
            Events.Events.Add(new(id, Now.AddSeconds(secondsAfter), A, "USTU_CORP", conn, reason, error, eap));
    }

    private sealed class DelegateIp(Func<bool?> f) : IIpConfigProbe
    {
        public bool? HasWorkingIpv4(Guid interfaceId) => f();
    }

    private static Rig Campus(int signal = 71)
    {
        var r = new Rig();
        r.Wlan.Networks.Add(new("USTU_CORP", signal, null, false));
        return r;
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
        r.Wlan.Profiles["USTU_CORP"] = ProfileXmlBuilder.Build(w.Target);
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
        r.Wlan.Profiles["USTU_CORP"] = ProfileXmlBuilder.Build(w.Target);
        r.Wlan.OnConnect = () => r.ConnectOk(71);
        var o = await w.ConnectAsync(A);
        Assert.Equal(WizardOutcomeKind.Connected, o.Kind);
        Assert.Equal(0, r.Wlan.SetProfileCalls);
        Assert.Equal([AttemptResult.Connected], r.Log.Records.Select(x => x.Result));
    }

    [Fact]
    public async Task Rejected_profile_never_starts_connection()
    {
        var r = Campus();
        r.Wlan.CorruptOnWrite = x => x.Replace("<DisablePrompt>true", "<DisablePrompt>false");
        var o = await r.Build().ConnectAsync(A);
        Assert.Equal(WizardOutcomeKind.ProfileRejected, o.Kind);
        Assert.Equal(0, r.Wlan.ConnectCalls);
        Assert.Equal(AttemptResult.ProfileRejected, r.Log.Records.Single().Result);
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
    public async Task Existing_connection_is_not_taken_for_success()
    {
        // Связь со старым профилем была до нажатия; новая попытка ничем не закончилась.
        var r = Campus();
        r.Wlan.Connection = new("USTU_CORP", "USTU_CORP", 71, WlanInterfaceState.Connected);
        var o = await r.Build().ConnectAsync(A);
        Assert.NotEqual(WizardOutcomeKind.Connected, o.Kind);
        Assert.DoesNotContain(r.Log.Records, x => x.Result == AttemptResult.Connected);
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
