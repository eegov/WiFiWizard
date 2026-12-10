using System.Data.Common;
using WifiWizard.Core.Diagnosis;
using WifiWizard.Core.Journal;
using WifiWizard.Core.Profile;
using WifiWizard.Core.Trust;
using WifiWizard.Core.Wlan;

namespace WifiWizard.Core.Wizard;

public enum CheckState { Ok, Warning, Failed, Unknown }

/// <summary>Строка экрана «Проверка компьютера».</summary>
public sealed record CheckItem(CheckState State, string Label, string Value);

public sealed record ExistingConnection(int SignalQuality, bool? HasWorkingIpv4);

public sealed record SystemCheckResult(
    WlanInterfaceInfo? Adapter,
    IReadOnlyList<CheckItem> Items,
    IReadOnlyList<string> Notes,
    ProfileStatus? Profile,
    string? BlockReason,
    ExistingConnection? Connection = null,
    ProfileTarget? Target = null)
{
    /// <summary>Подключение разрешено: адаптер есть, сеть видна, закреплённый сертификат проходит проверку.</summary>
    public bool CanConnect => BlockReason is null && Connection is null && Target is not null;
}

public enum WizardOutcomeKind
{
    Connected,
    AlreadyConnected,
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
    string? Error = null,
    ExistingConnection? Connection = null,
    ProfileTarget? Target = null,
    string? JournalWarning = null);

public enum CertificateImportStatus { Rejected, ProfileUpdated, ProfileCurrent, ProfilePending }

public sealed record CertificateImportResult(
    CertificateImportStatus Status,
    string Message,
    CertificateCheck? Certificate = null,
    IReadOnlyList<string>? Notes = null);

public enum ConnectStep { ProfileReady, ConnectStarted, Authenticating, WaitingForIp }

public sealed record ConnectProgress(ConnectStep Step, DateTimeOffset Time, string? Detail = null, bool ProfileWritten = false);

/// <summary>Сроки ожидания: пользователь вводит логин и пароль в окне Windows, поэтому общий срок большой.</summary>
public sealed record WizardTimings(TimeSpan ConnectTimeout, TimeSpan IpTimeout, TimeSpan Poll)
{
    public static readonly WizardTimings Default = new(TimeSpan.FromMinutes(3), TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(1));
}

/// <summary>
/// Сценарий мастера без интерфейса (Activity «Подключение» ЛР 2): проверка, профиль, подключение, диагностика, журнал.
/// Профиль меняется по команде пользователя. Подключение запускается только в ConnectAsync.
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
    WizardTimings? timings = null,
    IServerCertificateStore? certificateStore = null)
{
    private readonly WizardTimings _t = timings ?? WizardTimings.Default;

    private ServerCertificateSelection ReadServerCertificate() =>
        certificateStore?.ReadCurrent(clock.GetLocalNow().DateTime)
        ?? new(TrustAnchor.CheckConfirmedServer(clock.GetLocalNow().DateTime), Imported: false);

    /// <summary>Только чтение: адаптер, служба, видимость сети, сертификат, УЦ на сайте, профиль.</summary>
    public async Task<SystemCheckResult> CheckAsync(CancellationToken ct = default)
    {
        var items = new List<CheckItem>();
        var notes = new List<string>();
        string? block = null;
        void Block(string reason) => block ??= reason;

        WlanInterfaceInfo? adapter = null;
        AdapterSelection? picked = null;
        try
        {
            var adapters = wlan.GetInterfaces();
            if (FindExistingConnection(adapters, notes) is { } active)
                return new(active.Adapter, items, notes, null, null, active.Connection);

            items.Add(new(CheckState.Ok, "Служба автонастройки WLAN", "работает"));
            if (adapters.Count == 0)
            {
                items.Insert(0, new(CheckState.Failed, "Адаптер Wi-Fi", "не найден"));
                Block("Адаптер Wi-Fi не найден: включите Wi-Fi на компьютере.");
            }
            else
            {
                picked = SelectAdapterForCheck(adapters);
                adapter = picked.Adapter!;
                items.Insert(0, new(CheckState.Ok, "Адаптер Wi-Fi", adapter.Description));
                if (adapters.Any(IsConnectionInProgress)) Block(WaitForConnection);
            }
        }
        catch (WlanException ex)
        {
            items.Add(new(CheckState.Failed, "Служба автонастройки WLAN", ex.Code == WlanException.ServiceNotActive ? "не запущена" : "ошибка " + ex.Code));
            Block(ex.Message);
        }

        var selection = ReadServerCertificate();
        var target = selection.Target;
        ProfileStatus? profile = null;
        if (picked is not null)
        {
            if (picked.Network is { } net)
            {
                items.Add(new(CheckState.Ok, "Сеть " + ProfileTarget.UstuSsid, $"видна, сигнал {net.SignalQuality} %"));
            }
            else if (picked.ReadableAdapters == 0)
            {
                items.Add(new(CheckState.Unknown, "Сеть " + ProfileTarget.UstuSsid, "нет доступа"));
                foreach (var err in picked.NetworkErrors.Select(e => e.Error.Message).Distinct())
                    notes.Add(err);
                Block("Windows не даёт прочитать список сетей.");
            }
            else if (picked.NetworkErrors.Count > 0)
            {
                items.Add(new(CheckState.Warning, "Сеть " + ProfileTarget.UstuSsid, "не видна"));
                foreach (var line in picked.NetworkErrors.Select(e => $"{e.Adapter.Description}: {e.Error.Message}").Distinct())
                    notes.Add(line);
                Block("Сеть USTU_CORP не видна на доступных адаптерах; на части адаптеров Windows не даёт прочитать список сетей.");
            }
            else
            {
                items.Add(new(CheckState.Warning, "Сеть " + ProfileTarget.UstuSsid, "не видна"));
                Block("Сеть USTU_CORP не видна: подключение возможно только в кампусе.");
            }
        }
        if (adapter is not null && target is not null)
        {
            try
            {
                profile = profiles.Inspect(adapter.Id, target);
                items.Add(profile.State switch
                {
                    ProfileState.UpToDate => new(CheckState.Ok, "Профиль " + target.ProfileName, "актуален"),
                    ProfileState.Absent => new(CheckState.Warning, "Профиль " + target.ProfileName, "будет создан"),
                    _ => new(CheckState.Warning, "Профиль " + target.ProfileName, "будет обновлён"),
                });
            }
            catch (WlanException ex)
            {
                items.Add(new(CheckState.Unknown, "Профиль " + target.ProfileName, "не прочитан"));
                notes.Add(ex.Message);
                Block("Windows не даёт прочитать профиль " + target.ProfileName + ".");
            }
        }

        if (target is not null)
            items.Add(new(CheckState.Ok, "Сертификат " + target.ServerName,
                selection.Imported ? "импортирован, цепочка до УЦ УлГТУ" : "встроен, цепочка до УЦ УлГТУ"));
        else
        {
            items.Add(new(CheckState.Failed, "Сертификат " + ProfileTarget.UstuServerName, "не проходит проверку"));
            if (selection.Error is { } error) notes.Add(error);
            notes.AddRange(selection.Certificate?.Problems ?? []);
            Block("Сертификат сервера не прошёл проверку. Импортируйте действующий сертификат через главное меню.");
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

        return new(adapter, items, notes, profile, block, Target: target);
    }

    public CertificateImportResult ImportCertificate(string path)
    {
        if (certificateStore is null)
            return new(CertificateImportStatus.Rejected, "Хранилище сертификатов не настроено.");

        IDisposable lease;
        try { lease = certificateStore.AcquireProfileUpdate(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new(CertificateImportStatus.Rejected, ProfileUpdateUnavailable, Notes: [ex.Message]);
        }
        using (lease)
        {
            var selection = certificateStore.Import(path, clock.GetLocalNow().DateTime);
            var cert = selection.Certificate;
            if (selection.Target is not { } target)
                return new(CertificateImportStatus.Rejected, selection.Error ?? "Сертификат сервера не прошёл проверку.",
                    cert, cert?.Problems);

            var savedAt = clock.GetLocalNow();
            WlanInterfaceInfo? adapter;
            try
            {
                var adapters = wlan.GetInterfaces();
                if (adapters.Any(IsConnectingOrUsingUstu))
                    return new(CertificateImportStatus.ProfilePending,
                        "Сертификат сохранён. Профиль обновится при следующей попытке подключения, когда Wi-Fi освободится.", cert);
                adapter = adapters.FirstOrDefault();
            }
            catch (WlanException ex)
            {
                var message = ex.Code == WlanException.ServiceNotActive
                    ? "Сертификат сохранён. Запустите службу автонастройки WLAN и перезапустите мастер перед подключением."
                    : "Сертификат сохранён. Профиль обновится, когда мастер получит доступ к Wi-Fi.";
                return new(CertificateImportStatus.ProfilePending,
                    message, cert, [ex.Message]);
            }
            if (adapter is null)
                return new(CertificateImportStatus.ProfilePending,
                    "Сертификат сохранён. Профиль обновится при следующем подключении с доступным адаптером Wi-Fi.", cert);

            var apply = profiles.Apply(adapter.Id, target);
            CertificateImportResult result = apply.Outcome switch
            {
                ApplyOutcome.AppliedAndVerified => new(CertificateImportStatus.ProfileUpdated,
                    "Сертификат сохранён. Профиль USTU_CORP записан и прошёл сверку.", cert),
                ApplyOutcome.AlreadyUpToDate => new(CertificateImportStatus.ProfileCurrent,
                    "Сертификат сохранён. Профиль USTU_CORP уже содержит этот отпечаток.", cert),
                _ => new(CertificateImportStatus.ProfilePending,
                    "Сертификат сохранён. Мастер повторит проверку профиля при следующем подключении.", cert,
                    apply.Error is { } error ? [error] : []),
            };
            var journalWarnings = new List<string>();
            TryRecordProfileApply(apply, savedAt, target, adapter.Id, journalWarnings);
            return journalWarnings.Count > 0
                ? result with { Notes = MergeNotes(result.Notes, journalWarnings) }
                : result;
        }
    }

    private bool IsConnectingOrUsingUstu(WlanInterfaceInfo adapter) => IsConnectionInProgress(adapter)
        || adapter.State == WlanInterfaceState.Connected
            && wlan.GetCurrentConnection(adapter.Id)?.Ssid == ProfileTarget.UstuSsid;

    private static bool IsConnectionInProgress(WlanInterfaceInfo adapter) =>
        adapter.State is WlanInterfaceState.Associating or WlanInterfaceState.Authenticating
            or WlanInterfaceState.Discovering or WlanInterfaceState.Disconnecting;

    private const string ProfileUpdateUnavailable =
        "Не удалось получить доступ к профилю. Если мастер выполняет операцию в другом окне, дождитесь результата и повторите.";
    private const string WaitForConnection = "Windows ещё выполняет подключение или отключение. Дождитесь завершения и повторите проверку.";
    private const string JournalWriteFailed = "Не удалось записать результат в журнал: ";
    private const string JournalReadFailed = "Не удалось прочитать журнал попыток: ";

    private static bool IsStorageError(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or DbException;

    private static void AddJournalWarning(List<string>? warnings, string warning)
    {
        if (warnings is not null && !warnings.Contains(warning, StringComparer.Ordinal))
            warnings.Add(warning);
    }

    private static string? FormatJournalWarning(IReadOnlyList<string>? warnings) =>
        warnings is { Count: > 0 } ? string.Join(" ", warnings) : null;

    private static IReadOnlyList<string>? MergeNotes(IEnumerable<string>? existing, IReadOnlyList<string>? extra)
    {
        var merged = new List<string>();
        if (existing is not null)
            foreach (var item in existing)
                if (!merged.Contains(item, StringComparer.Ordinal)) merged.Add(item);
        if (extra is not null)
            foreach (var item in extra)
                if (!merged.Contains(item, StringComparer.Ordinal)) merged.Add(item);
        return merged.Count > 0 ? merged : null;
    }

    private static string FormatUnavailableJournalWarning(string? reason) =>
        string.IsNullOrWhiteSpace(reason)
            ? "Журнал попыток недоступен: запись не сохранена."
            : "Журнал попыток недоступен, запись не сохранена: " + reason;

    private void TryAppendLog(AttemptRecord record, List<string>? journalWarnings = null)
    {
        if (log is UnavailableAttemptLog unavailable)
        {
            AddJournalWarning(journalWarnings, FormatUnavailableJournalWarning(unavailable.Reason));
            return;
        }
        try { log.Append(record); }
        catch (Exception ex) when (IsStorageError(ex))
        {
            AddJournalWarning(journalWarnings, JournalWriteFailed + ex.Message);
        }
    }

    private void TryRecordProfileApply(ProfileApplyResult apply, DateTimeOffset started, ProfileTarget target,
        Guid interfaceId, List<string>? journalWarnings = null)
    {
        if (apply.Outcome == ApplyOutcome.AlreadyUpToDate) return;
        var result = apply.Outcome switch
        {
            ApplyOutcome.AppliedAndVerified => AttemptResult.ProfileApplied,
            ApplyOutcome.AppliedButRejected => AttemptResult.ProfileWrittenButRejected,
            _ => AttemptResult.ProfileRejected,
        };
        var version = result == AttemptResult.ProfileApplied ? apply.Status.Version : null;
        TryAppendLog(new(started, target.Ssid, interfaceId, version, false, result, null, apply.Error), journalWarnings);
    }

    /// <summary>
    /// Записать профиль (если нужно), сверить, запустить подключение и дождаться результата.
    /// Меняет систему. Отмена прекращает ожидание, но не разрывает подключение.
    /// </summary>
    public async Task<WizardOutcome> ConnectAsync(Guid interfaceId, IProgress<ConnectProgress>? progress = null,
        CancellationToken ct = default, ProfileTarget? expectedTarget = null)
    {
        ct.ThrowIfCancellationRequested();
        var started = clock.GetLocalNow();
        IDisposable? lease;
        try { lease = certificateStore?.AcquireProfileUpdate(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new(WizardOutcomeKind.ProfileRejected, Error: ProfileUpdateUnavailable, Notes: [ex.Message]);
        }

        // WlanConnect запускает попытку асинхронно. Держим блокировку и во время ожидания.
        using var profileUpdate = lease;
        var journalWarnings = new List<string>();
        try
        {
            if (GetExistingConnection(interfaceId) is { } connection)
                return new(WizardOutcomeKind.AlreadyConnected, Connection: connection);
            var adapters = wlan.GetInterfaces();
            if (FindExistingConnection(adapters.Where(a => a.Id != interfaceId)) is { } active)
                return new(WizardOutcomeKind.AlreadyConnected, Connection: active.Connection);
            if (adapters.Any(IsConnectionInProgress))
                return new(WizardOutcomeKind.ProfileRejected, Error: WaitForConnection);
        }
        catch (WlanException ex)
        {
            TryAppendLog(new(started, ProfileTarget.UstuSsid, interfaceId, null, false, AttemptResult.Failed, ex.Code.ToString(), ex.Message), journalWarnings);
            return new(WizardOutcomeKind.ConnectError, Error: ex.Message,
                Notes: MergeNotes(null, journalWarnings), JournalWarning: FormatJournalWarning(journalWarnings));
        }

        var selection = ReadServerCertificate();
        if (selection.Target is not { } target)
            return new(WizardOutcomeKind.ProfileRejected,
                Error: selection.Error ?? "Сертификат сервера не прошёл проверку. Импортируйте действующий файл.",
                Notes: selection.Certificate?.Problems);
        if (expectedTarget is not null && target != expectedTarget)
            return new(WizardOutcomeKind.ProfileRejected, Error: "Сертификат изменился после проверки. Запустите проверку компьютера снова.");

        ct.ThrowIfCancellationRequested();
        var apply = profiles.Apply(interfaceId, target);
        TryRecordProfileApply(apply, started, target, interfaceId, journalWarnings);
        if (apply.Outcome is ApplyOutcome.NotApplied or ApplyOutcome.AppliedButRejected)
            return new(WizardOutcomeKind.ProfileRejected, Error: apply.Error ?? "Профиль не прошёл сверку.",
                Notes: MergeNotes(apply.Status.Verification?.Mismatches.Select(m => m.ToString()), journalWarnings),
                JournalWarning: FormatJournalWarning(journalWarnings));
        var version = apply.Status.Version;
        progress?.Report(new(ConnectStep.ProfileReady, clock.GetLocalNow(), version, apply.ProfileWasWritten));

        if (ct.IsCancellationRequested)
        {
            TryAppendLog(new(started, target.Ssid, interfaceId, version, false, AttemptResult.Failed, null, Cancelled));
            ct.ThrowIfCancellationRequested();
        }
        try { wlan.Connect(interfaceId, target.ProfileName); }
        catch (WlanException ex)
        {
            TryAppendLog(new(started, target.Ssid, interfaceId, version, false, AttemptResult.Failed, ex.Code.ToString(), ex.Message), journalWarnings);
            return new(WizardOutcomeKind.ConnectError, ProfileVersion: version, Error: ex.Message,
                Notes: MergeNotes(null, journalWarnings), JournalWarning: FormatJournalWarning(journalWarnings));
        }
        progress?.Report(new(ConnectStep.ConnectStarted, clock.GetLocalNow()));

        FailureInfo? failure = null;
        // Сроки считаются по реальному времени: опрос журнала и WLAN сам занимает время.
        var elapsed = System.Diagnostics.Stopwatch.StartNew();
        TimeSpan? connectedAt = null;
        try
        {
            while (elapsed.Elapsed < _t.ConnectTimeout)
            {
                await Task.Delay(_t.Poll, ct).ConfigureAwait(false);

                bool? attemptConnected = null; // по журналу: была ли 8001 этой попытки (null: журнал не читается)
                try
                {
                    var evs = events.Read(started.AddSeconds(-1));
                    var f = WlanEventInterpreter.LastFailure(evs, target.Ssid, interfaceId, started);
                    if (f is { Pending: false }) { failure = f; break; }
                    attemptConnected = WlanEventInterpreter.ConnectedSince(evs, target.Ssid, interfaceId, started);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException) { }

                WlanConnectionInfo? conn = null;
                try { conn = wlan.GetCurrentConnection(interfaceId); } catch (WlanException) { }
                // Успех только у связи этой попытки: событие 8001 после нажатия и наш профиль.
                // Если журнал недоступен, до запуска мы уже проверили, что связи с сетью не было.
                var ours = conn is { State: WlanInterfaceState.Connected } && conn.Ssid == target.Ssid
                    && (conn.ProfileName is null || conn.ProfileName == target.ProfileName)
                    && (attemptConnected ?? true);
                if (ours)
                {
                    if (ip.HasWorkingIpv4(interfaceId) == true)
                    {
                        TryAppendLog(new(started, target.Ssid, interfaceId, version, false, AttemptResult.Connected, null), journalWarnings);
                        return new(WizardOutcomeKind.Connected, Notes: MergeNotes(null, journalWarnings),
                            ProfileVersion: version, JournalWarning: FormatJournalWarning(journalWarnings));
                    }
                    connectedAt ??= elapsed.Elapsed;
                    progress?.Report(new(ConnectStep.WaitingForIp, clock.GetLocalNow()));
                    if (elapsed.Elapsed - connectedAt >= _t.IpTimeout) break;
                }
                else if (conn is { State: WlanInterfaceState.Authenticating or WlanInterfaceState.Associating or WlanInterfaceState.Discovering })
                    progress?.Report(new(ConnectStep.Authenticating, clock.GetLocalNow()));
            }
        }
        catch (OperationCanceledException)
        {
            TryAppendLog(new(started, target.Ssid, interfaceId, version, false, AttemptResult.Failed, null, Cancelled));
            throw;
        }

        return Diagnose(interfaceId, started, version, AttemptResult.Failed, failure, target,
            failureSince: started, journalWarnings: journalWarnings);
    }

    private ExistingConnection? GetExistingConnection(Guid interfaceId)
    {
        var current = wlan.GetCurrentConnection(interfaceId);
        return current is { State: WlanInterfaceState.Connected } && current.Ssid == ProfileTarget.UstuSsid
            ? new(current.SignalQuality, ip.HasWorkingIpv4(interfaceId))
            : null;
    }

    private (WlanInterfaceInfo Adapter, ExistingConnection Connection)? FindExistingConnection(
        IEnumerable<WlanInterfaceInfo> adapters, List<string>? notes = null)
    {
        foreach (var adapter in adapters.Where(a => a.State == WlanInterfaceState.Connected))
        {
            try
            {
                if (GetExistingConnection(adapter.Id) is { } connection) return (adapter, connection);
            }
            catch (WlanException ex) { notes?.Add(ex.Message); }
        }
        return null;
    }

    private sealed record AdapterSelection(
        WlanInterfaceInfo? Adapter,
        WlanNetworkInfo? Network,
        int ReadableAdapters,
        IReadOnlyList<(WlanInterfaceInfo Adapter, WlanException Error)> NetworkErrors);

    private AdapterSelection SelectAdapterForCheck(IReadOnlyList<WlanInterfaceInfo> adapters)
    {
        if (adapters.Count == 0) return new(null, null, 0, []);

        WlanInterfaceInfo? bestAdapter = null;
        WlanNetworkInfo? bestNetwork = null;
        WlanInterfaceInfo? firstReadable = null;
        var readableCount = 0;
        var errors = new List<(WlanInterfaceInfo, WlanException)>();

        foreach (var candidate in adapters)
        {
            try
            {
                var net = wlan.GetVisibleNetworks(candidate.Id)
                    .Where(n => n.Ssid == ProfileTarget.UstuSsid)
                    .OrderByDescending(n => n.SignalQuality)
                    .FirstOrDefault();
                readableCount++;
                firstReadable ??= candidate;
                if (net is not null && (bestNetwork is null || net.SignalQuality > bestNetwork.SignalQuality))
                {
                    bestAdapter = candidate;
                    bestNetwork = net;
                }
            }
            catch (WlanException ex)
            {
                errors.Add((candidate, ex));
            }
        }

        return new(bestAdapter ?? firstReadable ?? adapters[0], bestNetwork, readableCount, errors);
    }

    /// <summary>Описание в журнале для попытки, ожидание которой пользователь отменил.</summary>
    public const string Cancelled = "Ожидание отменено пользователем, итог попытки неизвестен.";

    public WizardOutcome DiagnoseUnstable()
    {
        var adapters = wlan.GetInterfaces();
        var adapter = FindExistingConnection(adapters)?.Adapter ?? SelectAdapterForCheck(adapters).Adapter
            ?? throw new InvalidOperationException("Адаптер Wi-Fi не найден. Включите Wi-Fi на компьютере.");
        return DiagnoseUnstable(adapter.Id);
    }

    /// <summary>«Связь есть, но рвётся»: только чтение журнала и сигнала, затем вывод и запись в журнал попыток.</summary>
    public WizardOutcome DiagnoseUnstable(Guid interfaceId)
    {
        var journalWarnings = new List<string>();
        string? lastVerified = null;
        try { lastVerified = log.LastVerifiedProfileVersion(ProfileTarget.UstuSsid, interfaceId); }
        catch (Exception ex) when (IsStorageError(ex))
        {
            AddJournalWarning(journalWarnings, JournalReadFailed + ex.Message);
        }
        return Diagnose(interfaceId, clock.GetLocalNow(), lastVerified, AttemptResult.Unstable, null,
            ReadServerCertificate().Target, journalWarnings: journalWarnings);
    }

    public IReadOnlyList<LoggedAttempt> Journal(int count = 50, int offset = 0, long? throughId = null) =>
        log.Recent(count, offset, throughId);

    private WizardOutcome Diagnose(Guid interfaceId, DateTimeOffset started, string? verifiedVersion, AttemptResult result,
        FailureInfo? failure, ProfileTarget? target, DateTimeOffset? failureSince = null, List<string>? journalWarnings = null)
    {
        journalWarnings ??= [];
        var report = collector.Collect(interfaceId, ProfileTarget.UstuSsid, ProfileTarget.UstuSsid, verifiedVersion, failureSince);
        // Отказ сертификата блокирует диагностику даже при одновременно обнаруженной проблеме IPv4.
        if (failure?.Stage != FailureStage.Certificate)
            failure = report.Failure is { Stage: FailureStage.Certificate or FailureStage.IpConfig }
                ? report.Failure
                : failure ?? report.Failure;
        var obs = report.Observations;
        if (failure?.Stage is { } stage) obs = obs with { Stage = stage };

        if (obs.Stage == FailureStage.Certificate)
        {
            TryAppendLog(new(started, ProfileTarget.UstuSsid, interfaceId, verifiedVersion, obs.ProfileChanged, AttemptResult.CertificateRejected,
                failure?.Code, failure?.Description, obs), journalWarnings);
            return new(WizardOutcomeKind.CertificateRejected, failure, obs, null,
                MergeNotes(report.Notes, journalWarnings) ?? report.Notes, verifiedVersion, Target: target,
                JournalWarning: FormatJournalWarning(journalWarnings));
        }

        if (result == AttemptResult.Unstable && failure is null && obs.Stage is null
            && obs.HasIpConfig == true && obs.DropCount == 0)
            obs = obs with { FailureStageNotApplicable = true };

        var diagnosis = engine.Rank(obs);
        TryAppendLog(new(started, ProfileTarget.UstuSsid, interfaceId, verifiedVersion, obs.ProfileChanged, result,
            failure?.Code, failure?.Description, obs, diagnosis), journalWarnings);
        var kind = diagnosis.Outcome switch
        {
            DiagnosisOutcome.Ranked => WizardOutcomeKind.Ranked,
            DiagnosisOutcome.NeedMoreData => WizardOutcomeKind.NeedMoreData,
            _ => WizardOutcomeKind.NoRecommendation,
        };
        return new(kind, failure, obs, diagnosis,
            MergeNotes(report.Notes, journalWarnings) ?? report.Notes, verifiedVersion,
            JournalWarning: FormatJournalWarning(journalWarnings));
    }
}
