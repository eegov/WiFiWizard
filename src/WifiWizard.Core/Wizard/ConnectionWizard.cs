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

public enum CertificateImportStatus
{
    Rejected,
    ProfileUpdated,
    ProfileCurrent,
    /// <summary>Сертификат сохранён, но хотя бы один профиль не обновлён (занят Wi-Fi, отказ записи, чужой отпечаток).</summary>
    ProfilePending,
    /// <summary>Сертификат сохранён, профилей мастера в Windows нет: профиль будет создан при подключении.</summary>
    NoProfile,
}

public sealed record CertificateImportResult(
    CertificateImportStatus Status,
    string Message,
    CertificateCheck? Certificate = null,
    IReadOnlyList<string>? Notes = null);

public enum ConnectStep { ProfileReady, ConnectStarted, Authenticating, WaitingForIp }

public sealed record ConnectionModeChange(bool Saved, string Message)
{
    /// <summary>Выбор сохранён, но в Windows остались настройки, о которых нужно предупредить.</summary>
    public bool HasWarning { get; init; }
}

public sealed record ConnectProgress(ConnectStep Step, DateTimeOffset Time, string? Detail = null, bool ProfileWritten = false);

/// <summary>Сроки ожидания: пользователь вводит логин и пароль в окне Windows, поэтому общий срок большой.</summary>
public sealed record WizardTimings(TimeSpan ConnectTimeout, TimeSpan IpTimeout, TimeSpan Poll)
{
    public static readonly WizardTimings Default = new(TimeSpan.FromMinutes(3), TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(1));
}

/// <summary>
/// Сценарий мастера без интерфейса (Activity «Подключение» ЛР 2): проверка, профиль, подключение, диагностика, журнал.
/// Профиль меняется по команде пользователя. В режиме auto Windows может сама начать вход.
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
    IServerCertificateStore? certificateStore = null,
    IConnectionModeStore? connectionModeStore = null)
{
    private readonly WizardTimings _t = timings ?? WizardTimings.Default;

    private ServerCertificateSelection ReadServerCertificate() =>
        certificateStore?.ReadCurrent(clock.GetLocalNow().DateTime)
        ?? new(TrustAnchor.CheckConfirmedServer(clock.GetLocalNow().DateTime), Imported: false);

    /// <summary>
    /// Отпечатки, которые разрешено заменить в общем профиле: встроенные (текущий и прежние) и те, что
    /// этот пользователь закреплял раньше. Профиль с любым другим отпечатком мастер не перезаписывает.
    /// </summary>
    private static IReadOnlyCollection<string> ReplaceablePins(ServerCertificateSelection selection) =>
        [.. selection.ReplaceablePins, TrustAnchor.ConfirmedServerThumbprint, .. TrustAnchor.RetiredServerThumbprints];

    /// <summary>
    /// Режим подключения. Главный источник: общий профиль USTU_CORP-Auto в Windows (auto хотя бы на одном
    /// адаптере). Файл выбора используется, пока общего профиля нет или Windows недоступна.
    /// </summary>
    public bool ReadAutoConnect() => ReadSharedMode() ?? connectionModeStore?.ReadAutoConnect() ?? false;

    private bool? ReadSharedMode()
    {
        try
        {
            bool? result = null;
            foreach (var adapter in wlan.GetInterfaces())
            {
                if (profiles.ReadMode(adapter.Id, ProfileTarget.AutoProfileName) is not
                    { Scope: ProfileScope.AllUsers, Ssid: ProfileTarget.UstuSsid } mode) continue;
                if (mode.Automatic) return true;
                result = false;
            }
            return result;
        }
        catch (WlanException) { return null; }
    }

    public ConnectionModeChange SetAutoConnect(bool enabled)
    {
        if (connectionModeStore is null)
            return new(false, "Хранилище настройки подключения недоступно.");

        var changed = false;
        try
        {
            using var lease = certificateStore?.AcquireProfileUpdate();
            var adapters = wlan.GetInterfaces();
            // Включение может запустить вход Windows, поэтому ждёт завершения текущей попытки.
            // Отключение меняет только connectionMode, не вызывает Connect и не разрывает связь:
            // им можно остановить автоповторы Windows, пока они идут.
            if (enabled && adapters.Any(IsConnectionInProgress)) return new(false, WaitForConnection);
            return enabled
                ? EnableAutoConnect(adapters, ref changed)
                : DisableAutoConnect(adapters, ref changed);
        }
        catch (Exception ex) when (IsConnectionModeStorageError(ex) || ex is WlanException)
        {
            return new(false, (changed ? "Профиль изменён, но выбор не сохранён. " :
                "Не удалось изменить режим подключения. ") + ex.Message);
        }
    }

    private ConnectionModeChange EnableAutoConnect(IReadOnlyList<WlanInterfaceInfo> adapters, ref bool changed)
    {
        var selection = ReadServerCertificate();
        if (selection.Target is not { } target)
            return new(false, "Сначала проверьте сертификат сервера. Режим не изменён.");

        var automatic = target.ForMode(true);
        var replaceable = ReplaceablePins(selection);
        var journalWarnings = new List<string>();
        var warnings = new List<string>();
        var ready = false;
        var deferred = false;
        foreach (var adapter in adapters)
        {
            var shared = profiles.Inspect(adapter.Id, automatic);
            if (shared.Conflict is { } conflict) return new(false, conflict);
            // Общий профиль создаётся сразу, только если на адаптере уже есть проверенный личный
            // (в любом режиме подключения). Иначе он появится при первом подключении через мастер.
            if (shared.State == ProfileState.Absent && !profiles.Inspect(adapter.Id, target).IsUpToDate
                && !profiles.Inspect(adapter.Id, target with { AutoConnect = true }).IsUpToDate)
            {
                deferred = true;
                continue;
            }
            if (!shared.IsUpToDate)
            {
                var apply = profiles.Apply(adapter.Id, automatic, replaceable);
                changed |= apply.ProfileWasWritten;
                TryRecordProfileApply(apply, clock.GetLocalNow(), automatic, adapter.Id, journalWarnings);
                if (apply.Outcome is ApplyOutcome.NotApplied or ApplyOutcome.AppliedButRejected)
                    return new(false, $"Не удалось включить автоподключение в профиле {automatic.ProfileName}. " + apply.Error);
            }
            ready = true;
            changed |= DemotePersonalProfile(adapter.Id, warnings, journalWarnings: journalWarnings);
        }

        connectionModeStore!.SaveAutoConnect(true);
        var message = ready
            ? $"Автоподключение включено: общий профиль {ProfileTarget.AutoProfileName} сохранён в Windows."
                + (deferred ? " На остальных адаптерах он будет создан при подключении через мастер." : "")
            : ConnectionModePending;
        return WithWarnings(message, warnings, journalWarnings);
    }

    private ConnectionModeChange DisableAutoConnect(IReadOnlyList<WlanInterfaceInfo> adapters, ref bool changed)
    {
        // Отключение меняет только connectionMode и не зависит от сертификата: устаревший
        // отпечаток или старые настройки профиля не должны мешать выключить автоподключение.
        var problems = new List<string>();
        var warnings = new List<string>();
        var journalWarnings = new List<string>();
        foreach (var adapter in adapters)
        {
            var suffix = AdapterSuffix(adapters, adapter);
            var shared = profiles.MakeManual(adapter.Id, ProfileTarget.AutoProfileName, ProfileScope.AllUsers);
            changed |= shared.ProfileWasWritten;
            RecordModeChange(adapter.Id, shared, journalWarnings);
            if (shared.Outcome is ModeChangeOutcome.NotApplied or ModeChangeOutcome.ChangedButRejected)
                problems.Add($"{shared.ProfileName}{suffix}: {shared.Error}");
            else if (shared is { Outcome: ModeChangeOutcome.NotManaged, StillAutomatic: not false })
                problems.Add($"{shared.ProfileName}{suffix}: {shared.Error} " + (shared.StillAutomatic == true
                    ? "Профиль подключается автоматически."
                    : "Режим подключения этого профиля проверить не удалось."));
            changed |= DemotePersonalProfile(adapter.Id, warnings, problems, suffix, journalWarnings);
        }

        // Выбор пользователя сохраняется в любом случае. Пока общий профиль в Windows остаётся
        // в режиме auto, мастер показывает режим по Windows.
        connectionModeStore!.SaveAutoConnect(false);
        if (problems.Count > 0)
            return new(false, "Автоподключение отключено не во всех профилях. " + string.Join(" ", problems)
                + " Проверьте автоподключение в Windows.");
        var message = changed
            ? "Автоподключение отключено. Профили мастера переведены в ручной режим."
            : "Автоподключение отключено.";
        if (adapters.Any(IsConnectionInProgress))
            message += " Подключение, которое Windows уже выполняет, мастер не прерывает.";
        return WithWarnings(message, warnings, journalWarnings);
    }

    /// <summary>
    /// Личный профиль USTU_CORP (например, из v0.1.1) не должен подключаться автоматически: иначе Windows
    /// выбирает между двумя профилями одной сети. Меняется только connectionMode.
    /// </summary>
    private bool DemotePersonalProfile(Guid interfaceId, List<string> warnings, List<string>? problems = null, string suffix = "",
        List<string>? journalWarnings = null)
    {
        var personal = profiles.MakeManual(interfaceId, ProfileTarget.UstuSsid, ProfileScope.CurrentUser);
        RecordModeChange(interfaceId, personal, journalWarnings);
        switch (personal.Outcome)
        {
            case ModeChangeOutcome.NotApplied or ModeChangeOutcome.ChangedButRejected:
                var line = $"Личный профиль {ProfileTarget.UstuSsid}{suffix} не переведён в ручной режим: {personal.Error}";
                if (problems is not null) problems.Add(line);
                else warnings.Add(line + " Windows может выбирать между ним и общим профилем.");
                break;
            case ModeChangeOutcome.NotManaged when personal.StillAutomatic is null:
                // Режим чужого профиля неизвестен: считать его отключённым нельзя.
                var unknown = $"Профиль {ProfileTarget.UstuSsid}{suffix} создан не мастером, и его режим подключения проверить не удалось. "
                    + "Проверьте «Подключаться автоматически» для него в параметрах Wi-Fi.";
                if (problems is not null) problems.Add(unknown);
                else warnings.Add(unknown);
                break;
            case ModeChangeOutcome.NotManaged when personal.StillAutomatic == true:
                // При отключении такой профиль продолжит автоподключение: это не успех, а проблема.
                if (problems is not null)
                    problems.Add($"Профиль {ProfileTarget.UstuSsid}{suffix} создан не мастером и подключается автоматически. "
                        + "Мастер его не меняет: отключите для него «Подключаться автоматически» в параметрах Wi-Fi.");
                else
                    warnings.Add($"Профиль {ProfileTarget.UstuSsid}{suffix} создан не мастером и тоже подключается автоматически. "
                        + "Мастер его не меняет. Чтобы Windows не выбирала между двумя профилями, отключите для него "
                        + "«Подключаться автоматически» в параметрах Wi-Fi.");
                break;
        }
        return personal.ProfileWasWritten;
    }

    /// <summary>
    /// После перевода в ручной режим новая версия профиля становится его эталоном, но только если прежняя версия
    /// и была эталоном этого профиля на этом адаптере: смена режима мастером не должна выглядеть как внешнее
    /// изменение, а непроверенный профиль (или профиль, возвращённый к старой проверенной версии) не становится
    /// проверенным от смены режима.
    /// </summary>
    private void RecordModeChange(Guid interfaceId, ModeChangeResult change, List<string>? journalWarnings)
    {
        if (change is not { Outcome: ModeChangeOutcome.Changed, PreviousVersion: { } previous, Version: { } version }) return;
        string? reference;
        try { reference = log.LastVerifiedProfileVersion(ProfileTarget.UstuSsid, interfaceId, change.ProfileName); }
        catch (Exception ex) when (IsStorageError(ex))
        {
            AddJournalWarning(journalWarnings, JournalReadFailed + ex.Message);
            return;
        }
        if (reference != previous) return;
        TryAppendLog(new(clock.GetLocalNow(), ProfileTarget.UstuSsid, interfaceId, version, false, AttemptResult.ProfileApplied,
            null, $"Профиль {change.ProfileName} переведён в ручной режим.", ProfileName: change.ProfileName), journalWarnings);
    }

    private InstalledMode? SafeReadMode(Guid interfaceId, string profileName)
    {
        try { return profiles.ReadMode(interfaceId, profileName); }
        catch (WlanException) { return null; }
    }

    private static string AdapterSuffix(IReadOnlyList<WlanInterfaceInfo> adapters, WlanInterfaceInfo adapter) =>
        adapters.Count > 1 ? $" ({adapter.Description})" : "";

    private static ConnectionModeChange WithWarnings(string message, List<string> warnings, List<string> journalWarnings)
    {
        var parts = new List<string> { message };
        parts.AddRange(warnings);
        if (FormatJournalWarning(journalWarnings) is { } journal) parts.Add(journal);
        return new(true, string.Join(" ", parts)) { HasWarning = warnings.Count > 0 };
    }

    private const string ConnectionModePending =
        "Выбор сохранён. Общий профиль USTU_CORP-Auto будет создан при подключении через мастер.";

    private static bool IsConnectionModeStorageError(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or InvalidDataException;

    /// <summary>Только чтение: адаптер, служба, видимость сети, сертификат, УЦ на сайте, профиль.</summary>
    public async Task<SystemCheckResult> CheckAsync(CancellationToken ct = default)
    {
        var items = new List<CheckItem>();
        var notes = new List<string>();
        string? block = null;
        void Block(string reason) => block ??= reason;
        // Сверка с сайтом идёт параллельно локальным проверкам и не влияет на разрешение подключиться.
        var caCheck = CheckCaPublicationAsync(ct);

        WlanInterfaceInfo? adapter = null;
        AdapterSelection? picked = null;
        try
        {
            var adapters = wlan.GetInterfaces();
            if (FindExistingConnection(adapters, notes) is { } active)
            {
                await ObserveAsync(caCheck).ConfigureAwait(false);
                return new(active.Adapter, items, notes, null, null, active.Connection);
            }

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
        if (selection.Note is { } selectionNote) notes.Add(selectionNote);
        var target = selection.Target is { } checkedTarget ? checkedTarget.ForMode(ReadAutoConnect()) : null;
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
                if (profile.Conflict is { } conflict) Block(conflict);
                else if (target.AutoConnect && ProfileService.UnknownPins(profile, target, ReplaceablePins(selection)).Count > 0)
                    Block(ProfileService.UnknownPinMessage(target.ProfileName));
                if (target.AutoConnect && SafeReadMode(adapter.Id, ProfileTarget.UstuSsid) is
                    { Automatic: true, Ssid: ProfileTarget.UstuSsid } personal)
                    notes.Add(personal.Scope == ProfileScope.CurrentUser
                        ? "Личный профиль USTU_CORP тоже подключается автоматически. При подключении мастер переведёт его в ручной режим."
                        : "Профиль USTU_CORP создан не мастером и тоже подключается автоматически. Windows может выбирать между ним и общим профилем.");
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

        var ca = await caCheck.ConfigureAwait(false);
        items.Add(ca.Status switch
        {
            CaPublicationStatus.Match => new(CheckState.Ok, "УЦ на сайте УлГТУ", "совпадает со встроенным"),
            CaPublicationStatus.Mismatch => new(CheckState.Warning, "УЦ на сайте УлГТУ", "отличается от встроенного"),
            _ => new(CheckState.Unknown, "УЦ на сайте УлГТУ", "не проверен"),
        });
        if (ca.Status != CaPublicationStatus.Match) notes.Add(ca.Message);

        return new(adapter, items, notes, profile, block, Target: target);
    }

    private async Task<CaPublicationResult> CheckCaPublicationAsync(CancellationToken ct)
    {
        using var anchor = TrustAnchor.LoadUstuCa();
        return await CaPublicationCheck.CheckAsync(caSource, anchor, ct).ConfigureAwait(false);
    }

    /// <summary>Дождаться ненужной сверки, чтобы её исключение не осталось ненаблюдаемым.</summary>
    private static async Task ObserveAsync(Task task)
    {
        try { await task.ConfigureAwait(false); }
        catch (OperationCanceledException) { }
    }

    /// <summary>
    /// Импорт CER: файл проверяется и сохраняется, затем обновляются все существующие профили мастера
    /// (личный USTU_CORP и общий USTU_CORP-Auto) на всех адаптерах. Отсутствующие профили не создаются.
    /// Режим каждого профиля сохраняется. Результат сообщается по каждому профилю.
    /// </summary>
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
            if (selection.Target is not { } importedTarget)
                return new(CertificateImportStatus.Rejected, selection.Error ?? "Сертификат сервера не прошёл проверку.",
                    cert, cert?.Problems);

            var savedAt = clock.GetLocalNow();
            IReadOnlyList<WlanInterfaceInfo> adapters;
            try
            {
                adapters = wlan.GetInterfaces();
                if (adapters.Any(IsConnectingOrUsingUstu))
                    return new(CertificateImportStatus.ProfilePending,
                        "Сертификат сохранён. Когда Wi-Fi освободится, запустите подключение через мастер, чтобы обновить профиль.", cert);
            }
            catch (WlanException ex)
            {
                var message = ex.Code == WlanException.ServiceNotActive
                    ? "Сертификат сохранён. Запустите службу автонастройки WLAN и перезапустите мастер перед подключением."
                    : "Сертификат сохранён. Профиль обновится, когда мастер получит доступ к Wi-Fi.";
                return new(CertificateImportStatus.ProfilePending,
                    message, cert, [ex.Message]);
            }
            if (adapters.Count == 0)
                return new(CertificateImportStatus.ProfilePending,
                    "Сертификат сохранён. Профиль обновится при следующем подключении с доступным адаптером Wi-Fi.", cert);

            var replaceable = ReplaceablePins(selection);
            var journalWarnings = new List<string>();
            var updated = new List<string>();
            var current = new List<string>();
            var failed = new List<string>();
            foreach (var adapter in adapters)
            {
                var suffix = AdapterSuffix(adapters, adapter);
                InstalledMode? sharedMode, personalMode;
                try
                {
                    sharedMode = profiles.ReadMode(adapter.Id, ProfileTarget.AutoProfileName);
                    personalMode = profiles.ReadMode(adapter.Id, ProfileTarget.UstuSsid);
                }
                catch (WlanException ex)
                {
                    failed.Add($"Профили{suffix}: не прочитаны. {ex.Message}");
                    continue;
                }

                var sharedAuto = false;
                if (sharedMode is { Scope: ProfileScope.AllUsers, Ssid: ProfileTarget.UstuSsid })
                {
                    var shared = importedTarget.ForMode(true) with { AutoConnect = sharedMode.Automatic };
                    UpdateForImport(adapter.Id, shared, replaceable, savedAt, suffix, updated, current, failed, journalWarnings);
                    // Режим берётся из Windows: общий auto остаётся auto и при неудачной записи.
                    sharedAuto = sharedMode.Automatic;
                }
                if (personalMode is { Scope: ProfileScope.CurrentUser, Ssid: ProfileTarget.UstuSsid })
                {
                    // Личный профиль сохраняет свой режим, пока рядом нет общего auto.
                    var personal = importedTarget with { AutoConnect = personalMode.Automatic && !sharedAuto };
                    UpdateForImport(adapter.Id, personal, null, savedAt, suffix, updated, current, failed, journalWarnings);
                }
            }

            CertificateImportResult result;
            if (failed.Count > 0)
                result = new(CertificateImportStatus.ProfilePending,
                    "Сертификат сохранён, но обновлены не все профили Windows."
                    + (updated.Count > 0 ? " Обновлены: " + string.Join(", ", updated) + "." : ""),
                    cert, failed);
            else if (updated.Count > 0)
                result = new(CertificateImportStatus.ProfileUpdated,
                    "Сертификат сохранён. Профили записаны и прошли сверку: " + string.Join(", ", updated) + ".", cert);
            else if (current.Count > 0)
                result = new(CertificateImportStatus.ProfileCurrent,
                    "Сертификат сохранён. Профили уже содержат этот отпечаток: " + string.Join(", ", current) + ".", cert);
            else
                result = new(CertificateImportStatus.NoProfile,
                    "Сертификат сохранён. Профилей мастера в Windows пока нет: профиль будет создан при подключении через мастер.", cert);
            return journalWarnings.Count > 0
                ? result with { Notes = MergeNotes(result.Notes, journalWarnings) }
                : result;
        }
    }

    private bool UpdateForImport(Guid interfaceId, ProfileTarget target, IReadOnlyCollection<string>? replaceable,
        DateTimeOffset savedAt, string suffix, List<string> updated, List<string> current, List<string> failed,
        List<string> journalWarnings)
    {
        var apply = profiles.Apply(interfaceId, target, replaceable);
        TryRecordProfileApply(apply, savedAt, target, interfaceId, journalWarnings);
        var label = target.ProfileName + suffix;
        switch (apply.Outcome)
        {
            case ApplyOutcome.AppliedAndVerified: updated.Add(label); return true;
            case ApplyOutcome.AlreadyUpToDate: current.Add(label); return true;
            default:
                failed.Add($"{label}: {apply.Error ?? "профиль не прошёл сверку."}");
                return false;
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

    // ObjectDisposedException: журнал закрыт при выходе, пока фоновая операция ещё пишет.
    private static bool IsStorageError(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or DbException or ObjectDisposedException;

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
        // Если целевой режим не прошёл сверку, но в Windows остался проверенный ручной профиль, его версия тоже проверена.
        var version = result == AttemptResult.ProfileApplied ? apply.Status.Version : apply.VerifiedVersion;
        TryAppendLog(new(started, target.Ssid, interfaceId, version, false, result, null, apply.Error,
            ProfileName: version is null ? null : target.ProfileName), journalWarnings);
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
        if (selection.Target is not { } verifiedTarget)
            return new(WizardOutcomeKind.ProfileRejected,
                Error: selection.Error ?? "Сертификат сервера не прошёл проверку. Импортируйте действующий файл.",
                Notes: selection.Certificate?.Problems);
        ProfileTarget target;
        try { target = verifiedTarget.ForMode(ReadAutoConnect()); }
        catch (Exception ex) when (IsConnectionModeStorageError(ex))
        {
            return new(WizardOutcomeKind.ProfileRejected, Error: "Не удалось прочитать режим подключения.", Notes: [ex.Message]);
        }
        if (expectedTarget is not null && target != expectedTarget)
            return new(WizardOutcomeKind.ProfileRejected,
                Error: target.AutoConnect != expectedTarget.AutoConnect
                    ? "Режим подключения изменился после проверки. Запустите проверку компьютера снова."
                    : "Сертификат изменился после проверки. Запустите проверку компьютера снова.");

        ct.ThrowIfCancellationRequested();
        var apply = profiles.Apply(interfaceId, target, target.AutoConnect ? ReplaceablePins(selection) : null);
        TryRecordProfileApply(apply, started, target, interfaceId, journalWarnings);
        if (apply.Outcome is ApplyOutcome.NotApplied or ApplyOutcome.AppliedButRejected)
            return new(WizardOutcomeKind.ProfileRejected, Error: apply.Error ?? "Профиль не прошёл сверку.",
                Notes: MergeNotes(apply.Status.Verification?.Mismatches.Select(m => m.ToString()), journalWarnings),
                JournalWarning: FormatJournalWarning(journalWarnings));
        var version = apply.Status.Version;
        var modeWarnings = new List<string>();
        // Общий профиль готов: личный auto из v0.1.1 переводится в ручной режим, чтобы Windows
        // не выбирала между двумя автоматическими профилями одной сети.
        if (target.AutoConnect) DemotePersonalProfile(interfaceId, modeWarnings, journalWarnings: journalWarnings);
        progress?.Report(new(ConnectStep.ProfileReady, clock.GetLocalNow(), version, apply.ProfileWasWritten));

        if (ct.IsCancellationRequested)
        {
            TryAppendLog(new(started, target.Ssid, interfaceId, version, false, AttemptResult.Failed, null, Cancelled, ProfileName: target.ProfileName));
            ct.ThrowIfCancellationRequested();
        }
        try
        {
            var startExplicitly = true;
            if (target.AutoConnect)
            {
                var connection = wlan.GetCurrentConnection(interfaceId);
                startExplicitly = !MatchesTargetAttempt(connection, target);
                if (startExplicitly && wlan.GetInterfaces().Any(a => a.Id == interfaceId && IsConnectionInProgress(a)))
                {
                    if (connection is not null || !HasTargetStartEvent(interfaceId, target.Ssid, started))
                        return new(WizardOutcomeKind.ProfileRejected, ProfileVersion: version, Error: WaitForConnection,
                            JournalWarning: FormatJournalWarning(journalWarnings));
                    startExplicitly = false;
                }
            }
            if (startExplicitly) wlan.Connect(interfaceId, target.ProfileName);
        }
        catch (WlanException ex)
        {
            TryAppendLog(new(started, target.Ssid, interfaceId, version, false, AttemptResult.Failed, ex.Code.ToString(), ex.Message,
                ProfileName: target.ProfileName), journalWarnings);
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
                    // Отказ сертификата останавливает мастер сразу, даже если Windows уже начала новую попытку.
                    if (f is { Pending: false } or { Stage: FailureStage.Certificate }) { failure = f; break; }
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
                        TryAppendLog(new(started, target.Ssid, interfaceId, version, false, AttemptResult.Connected, null,
                            ProfileName: target.ProfileName), journalWarnings);
                        return new(WizardOutcomeKind.Connected, Notes: MergeNotes(modeWarnings, journalWarnings),
                            ProfileVersion: version, Target: target, JournalWarning: FormatJournalWarning(journalWarnings));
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
            TryAppendLog(new(started, target.Ssid, interfaceId, version, false, AttemptResult.Failed, null, Cancelled, ProfileName: target.ProfileName));
            throw;
        }

        var outcome = Diagnose(interfaceId, started, version is null ? null : new(target.ProfileName, version), AttemptResult.Failed, failure, target,
            failureSince: started, journalWarnings: journalWarnings);
        return modeWarnings.Count > 0 ? outcome with { Notes = MergeNotes(modeWarnings, outcome.Notes) } : outcome;
    }

    private static bool MatchesTargetAttempt(WlanConnectionInfo? connection, ProfileTarget target) =>
        connection is not null && connection.Ssid == target.Ssid
        && (connection.ProfileName is null || connection.ProfileName == target.ProfileName)
        && connection.State is WlanInterfaceState.Connected or WlanInterfaceState.Associating
            or WlanInterfaceState.Authenticating or WlanInterfaceState.Discovering;

    private bool HasTargetStartEvent(Guid interfaceId, string ssid, DateTimeOffset started)
    {
        try
        {
            return events.Read(started).LastOrDefault(e => e.Time >= started && e.InterfaceId == interfaceId
                && e.Id == WlanEventInterpreter.ConnectionStarted)?.Ssid == ssid;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException) { return false; }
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
    public WizardOutcome DiagnoseUnstable(Guid interfaceId) =>
        Diagnose(interfaceId, clock.GetLocalNow(), null, AttemptResult.Unstable, null,
            ReadServerCertificate().Target?.ForMode(ReadAutoConnect()), journalWarnings: []);

    /// <summary>Профиль, только что записанный или сверенный мастером в этой попытке, и его версия.</summary>
    private sealed record VerifiedProfile(string Name, string Version);

    public IReadOnlyList<LoggedAttempt> Journal(int count = 50, int offset = 0, long? throughId = null) =>
        log.Recent(count, offset, throughId);

    /// <param name="fresh">Профиль, который мастер сверил и через который сам запустил подключение в этой попытке.</param>
    private WizardOutcome Diagnose(Guid interfaceId, DateTimeOffset started, VerifiedProfile? fresh,
        AttemptResult result, FailureInfo? failure, ProfileTarget? target, DateTimeOffset? failureSince = null,
        List<string>? journalWarnings = null)
    {
        journalWarnings ??= [];
        // Наблюдения берутся по профилю, через который Windows действительно подключена: она может сама выбрать
        // другой профиль той же сети. Если имя не получено, профилем считается только тот, через который мастер
        // сам запустил подключение. Запасная цель по режиму не подставляется: изменение чужого профиля не утверждается.
        string? profileName = null;
        try
        {
            if (wlan.GetCurrentConnection(interfaceId) is { Ssid: ProfileTarget.UstuSsid, ProfileName: { Length: > 0 } used })
                profileName = used;
        }
        catch (WlanException) { }
        profileName ??= fresh?.Name;

        // Эталон: последняя проверенная версия этого профиля на этом адаптере.
        string? reference = null, lookupError = null;
        if (fresh is not null && fresh.Name == profileName) reference = fresh.Version;
        else if (log is UnavailableAttemptLog unavailable && profileName is not null)
            lookupError = unavailable.Reason ?? "журнал попыток не открылся";
        else if (profileName is not null)
        {
            try { reference = log.LastVerifiedProfileVersion(ProfileTarget.UstuSsid, interfaceId, profileName); }
            catch (Exception ex) when (IsStorageError(ex))
            {
                lookupError = ex.Message;
                AddJournalWarning(journalWarnings, JournalReadFailed + ex.Message);
            }
        }
        var report = collector.Collect(interfaceId, ProfileTarget.UstuSsid, new(profileName, reference, lookupError), failureSince);
        // В журнал версия попадает, только если профиль сверен: записан мастером в этой попытке или совпал с эталоном.
        // Поэтому диагностика не создаёт и не сдвигает эталон.
        var verifiedVersion = report.Observations.ProfileComparison == ProfileComparison.Matches ? report.ProfileVersion : null;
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
                failure?.Code, failure?.Description, obs, ProfileName: profileName), journalWarnings);
            return new(WizardOutcomeKind.CertificateRejected, failure, obs, null,
                MergeNotes(report.Notes, journalWarnings) ?? report.Notes, verifiedVersion, Target: target,
                JournalWarning: FormatJournalWarning(journalWarnings));
        }

        if (result == AttemptResult.Unstable && failure is null && obs.Stage is null
            && obs.HasIpConfig == true && obs.DropCount == 0)
            obs = obs with { FailureStageNotApplicable = true };

        var diagnosis = engine.Rank(obs);
        TryAppendLog(new(started, ProfileTarget.UstuSsid, interfaceId, verifiedVersion, obs.ProfileChanged, result,
            failure?.Code, failure?.Description, obs, diagnosis, profileName), journalWarnings);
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
