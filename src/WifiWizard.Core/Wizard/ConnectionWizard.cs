using WifiWizard.Core.Diagnosis;
using WifiWizard.Core.Journal;
using WifiWizard.Core.Profile;
using WifiWizard.Core.Trust;
using WifiWizard.Core.Wlan;

namespace WifiWizard.Core.Wizard;

public enum CheckState { Ok, Warning, Failed, Unknown }

/// <summary>Строка экрана «Проверка компьютера».</summary>
public sealed record CheckItem(CheckState State, string Label, string Value);

public sealed record SystemCheckResult(
    WlanInterfaceInfo? Adapter,
    IReadOnlyList<CheckItem> Items,
    IReadOnlyList<string> Notes,
    ProfileStatus? Profile,
    string? BlockReason)
{
    /// <summary>Подключение разрешено: адаптер есть, сеть видна, закреплённый сертификат проходит проверку.</summary>
    public bool CanConnect => BlockReason is null;
}

public enum WizardOutcomeKind
{
    Connected,
    /// <summary>Профиль не записан или не прошёл сверку: подключение не запускалось.</summary>
    ProfileRejected,
    /// <summary>Windows не приняла команду подключения.</summary>
    ConnectError,
    /// <summary>Отказ проверки сертификата: нечёткий вывод не выполняется.</summary>
    CertificateRejected,
    Ranked,
    NeedMoreData,
    NoRecommendation,
}

public sealed record WizardOutcome(
    WizardOutcomeKind Kind,
    FailureInfo? Failure = null,
    ObservationSet? Observations = null,
    DiagnosisResult? Diagnosis = null,
    IReadOnlyList<string>? Notes = null,
    string? ProfileVersion = null,
    string? Error = null);

public enum ConnectStep { ProfileReady, ConnectStarted, Authenticating, WaitingForIp }

public sealed record ConnectProgress(ConnectStep Step, DateTimeOffset Time, string? Detail = null);

/// <summary>Сроки ожидания: пользователь вводит логин и пароль в окне Windows, поэтому общий срок большой.</summary>
public sealed record WizardTimings(TimeSpan ConnectTimeout, TimeSpan IpTimeout, TimeSpan Poll)
{
    public static readonly WizardTimings Default = new(TimeSpan.FromMinutes(3), TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(1));
}

/// <summary>
/// Сценарий мастера без интерфейса (Activity «Подключение» ЛР 2): проверка, профиль, подключение, диагностика, журнал.
/// Запись профиля и подключение выполняются только в ConnectAsync, то есть по кнопке пользователя.
/// </summary>
public sealed class ConnectionWizard(
    IWlanApi wlan,
    IProfileService profiles,
    IObservationCollector collector,
    IWlanEventSource events,
    IIpConfigProbe ip,
    IAttemptLog log,
    IDiagnosisEngine engine,
    ICaPublicationSource caSource,
    TimeProvider clock,
    WizardTimings? timings = null)
{
    private readonly WizardTimings _t = timings ?? WizardTimings.Default;

    public ProfileTarget Target { get; } = ProfileTarget.UstuCorp(TrustAnchor.ConfirmedServerThumbprint);

    /// <summary>Только чтение: адаптер, служба, видимость сети, сертификат, УЦ на сайте, профиль.</summary>
    public async Task<SystemCheckResult> CheckAsync(CancellationToken ct = default)
    {
        var items = new List<CheckItem>();
        var notes = new List<string>();
        string? block = null;
        void Block(string reason) => block ??= reason;

        WlanInterfaceInfo? adapter = null;
        try
        {
            adapter = wlan.GetInterfaces().FirstOrDefault();
            items.Add(new(CheckState.Ok, "Служба автонастройки WLAN", "работает"));
            if (adapter is null)
            {
                items.Insert(0, new(CheckState.Failed, "Адаптер Wi-Fi", "не найден"));
                Block("Адаптер Wi-Fi не найден: включите Wi-Fi на компьютере.");
            }
            else items.Insert(0, new(CheckState.Ok, "Адаптер Wi-Fi", adapter.Description));
        }
        catch (WlanException ex)
        {
            items.Add(new(CheckState.Failed, "Служба автонастройки WLAN", ex.Code == WlanException.ServiceNotActive ? "не запущена" : "ошибка " + ex.Code));
            Block(ex.Message);
        }

        ProfileStatus? profile = null;
        if (adapter is not null)
        {
            try
            {
                var net = wlan.GetVisibleNetworks(adapter.Id)
                    .Where(n => n.Ssid == Target.Ssid).OrderByDescending(n => n.SignalQuality).FirstOrDefault();
                if (net is null)
                {
                    items.Add(new(CheckState.Warning, "Сеть " + Target.Ssid, "не видна"));
                    Block("Сеть USTU_CORP не видна: подключение возможно только в кампусе.");
                }
                else items.Add(new(CheckState.Ok, "Сеть " + Target.Ssid, $"видна, сигнал {net.SignalQuality} %"));
            }
            catch (WlanException ex)
            {
                items.Add(new(CheckState.Unknown, "Сеть " + Target.Ssid, "нет доступа"));
                notes.Add(ex.Message);
                Block("Windows не даёт прочитать список сетей.");
            }

            try
            {
                profile = profiles.Inspect(adapter.Id, Target);
                items.Add(profile.State switch
                {
                    ProfileState.UpToDate => new(CheckState.Ok, "Профиль " + Target.ProfileName, "актуален"),
                    ProfileState.Absent => new(CheckState.Warning, "Профиль " + Target.ProfileName, "будет создан"),
                    _ => new(CheckState.Warning, "Профиль " + Target.ProfileName, "будет обновлён"),
                });
            }
            catch (WlanException ex) { notes.Add(ex.Message); }
        }

        var cert = TrustAnchor.CheckConfirmedServer(clock.GetLocalNow().DateTime);
        if (cert.IsValid) items.Add(new(CheckState.Ok, "Сертификат " + Target.ServerName, "закреплён, цепочка до УЦ УлГТУ"));
        else
        {
            items.Add(new(CheckState.Failed, "Сертификат " + Target.ServerName, "не проходит проверку"));
            notes.AddRange(cert.Problems);
            Block("Закреплённый сертификат сервера не проходит проверку: обновите мастер.");
        }

        using (var anchor = TrustAnchor.LoadUstuCa())
        {
            var ca = await CaPublicationCheck.CheckAsync(caSource, anchor, ct).ConfigureAwait(false);
            items.Add(ca.Status switch
            {
                CaPublicationStatus.Match => new(CheckState.Ok, "УЦ на сайте УлГТУ", "совпадает со встроенным"),
                CaPublicationStatus.Mismatch => new(CheckState.Warning, "УЦ на сайте УлГТУ", "отличается от встроенного"),
                _ => new(CheckState.Unknown, "УЦ на сайте УлГТУ", "не проверен"),
            });
            if (ca.Status != CaPublicationStatus.Match) notes.Add(ca.Message);
        }

        return new(adapter, items, notes, profile, block);
    }

    /// <summary>
    /// Записать профиль (если нужно), сверить, запустить подключение и дождаться результата.
    /// Меняет систему. Отмена прекращает ожидание, но не разрывает подключение.
    /// </summary>
    public async Task<WizardOutcome> ConnectAsync(Guid interfaceId, IProgress<ConnectProgress>? progress = null, CancellationToken ct = default)
    {
        var started = clock.GetLocalNow();
        var apply = profiles.Apply(interfaceId, Target);
        if (apply.Outcome is ApplyOutcome.NotApplied or ApplyOutcome.AppliedButRejected)
        {
            var error = apply.Error ?? "Профиль не прошёл сверку.";
            log.Append(new(started, Target.Ssid, interfaceId, null, false, AttemptResult.ProfileRejected, null, error));
            return new(WizardOutcomeKind.ProfileRejected, Error: error,
                Notes: apply.Status.Verification?.Mismatches.Select(m => m.ToString()).ToList());
        }
        var version = apply.Status.Version;
        if (apply.Outcome == ApplyOutcome.AppliedAndVerified)
            log.Append(new(started, Target.Ssid, interfaceId, version, false, AttemptResult.ProfileApplied, null));
        progress?.Report(new(ConnectStep.ProfileReady, clock.GetLocalNow(), version));

        try { wlan.Connect(interfaceId, Target.ProfileName); }
        catch (WlanException ex)
        {
            log.Append(new(started, Target.Ssid, interfaceId, version, false, AttemptResult.Failed, ex.Code.ToString(), ex.Message));
            return new(WizardOutcomeKind.ConnectError, ProfileVersion: version, Error: ex.Message);
        }
        progress?.Report(new(ConnectStep.ConnectStarted, clock.GetLocalNow()));

        FailureInfo? failure = null;
        var polls = (int)Math.Ceiling(_t.ConnectTimeout / _t.Poll);
        int? connectedAt = null;
        var ipPolls = (int)Math.Ceiling(_t.IpTimeout / _t.Poll);
        for (var i = 0; i < polls; i++)
        {
            await Task.Delay(_t.Poll, ct).ConfigureAwait(false);

            try
            {
                var f = WlanEventInterpreter.LastFailure(events.Read(started.AddSeconds(-1)), Target.Ssid, interfaceId, started);
                // «Попытка не завершена» (без кода и этапа) означает, что Windows ещё ждёт: продолжаем.
                if (f is { Code: not null } or { Stage: not null }) { failure = f; break; }
            }
            catch (IOException) { }

            WlanConnectionInfo? conn = null;
            try { conn = wlan.GetCurrentConnection(interfaceId); } catch (WlanException) { }
            if (conn is { State: WlanInterfaceState.Connected } && conn.Ssid == Target.Ssid)
            {
                if (ip.HasWorkingIpv4(interfaceId) == true)
                {
                    log.Append(new(started, Target.Ssid, interfaceId, version, false, AttemptResult.Connected, null));
                    return new(WizardOutcomeKind.Connected, ProfileVersion: version);
                }
                connectedAt ??= i;
                progress?.Report(new(ConnectStep.WaitingForIp, clock.GetLocalNow()));
                if (i - connectedAt >= ipPolls) break;
            }
            else if (conn is { State: WlanInterfaceState.Authenticating or WlanInterfaceState.Associating or WlanInterfaceState.Discovering })
                progress?.Report(new(ConnectStep.Authenticating, clock.GetLocalNow()));
        }

        return Diagnose(interfaceId, started, version, AttemptResult.Failed, failure);
    }

    /// <summary>«Связь есть, но рвётся»: только чтение журнала и сигнала, затем вывод и запись в журнал попыток.</summary>
    public WizardOutcome DiagnoseUnstable(Guid interfaceId)
    {
        var lastVerified = log.LastVerifiedProfileVersion(Target.Ssid, interfaceId);
        return Diagnose(interfaceId, clock.GetLocalNow(), lastVerified, AttemptResult.Unstable, null);
    }

    public IReadOnlyList<LoggedAttempt> Journal(int count = 50) => log.Recent(count);

    private WizardOutcome Diagnose(Guid interfaceId, DateTimeOffset started, string? verifiedVersion, AttemptResult result, FailureInfo? failure)
    {
        var report = collector.Collect(interfaceId, Target.Ssid, Target.ProfileName, verifiedVersion);
        failure = report.Failure ?? failure;
        var obs = report.Observations;
        if (failure?.Stage is { } stage && obs.Stage is null) obs = obs with { Stage = stage };

        var diagnosis = engine.Rank(obs);
        if (diagnosis.Outcome == DiagnosisOutcome.StoppedCertificate)
        {
            log.Append(new(started, Target.Ssid, interfaceId, verifiedVersion, obs.ProfileChanged, AttemptResult.CertificateRejected,
                failure?.Code, failure?.Description, obs));
            return new(WizardOutcomeKind.CertificateRejected, failure, obs, null, report.Notes, verifiedVersion);
        }

        log.Append(new(started, Target.Ssid, interfaceId, verifiedVersion, obs.ProfileChanged, result,
            failure?.Code, failure?.Description, obs, diagnosis));
        var kind = diagnosis.Outcome switch
        {
            DiagnosisOutcome.Ranked => WizardOutcomeKind.Ranked,
            DiagnosisOutcome.NeedMoreData => WizardOutcomeKind.NeedMoreData,
            _ => WizardOutcomeKind.NoRecommendation,
        };
        return new(kind, failure, obs, diagnosis, report.Notes, verifiedVersion);
    }
}
