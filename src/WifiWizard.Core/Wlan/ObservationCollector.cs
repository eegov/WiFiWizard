using WifiWizard.Core.Diagnosis;

namespace WifiWizard.Core.Wlan;

/// <summary>
/// Что сверять: имя профиля, через который подключена Windows (null: неизвестно), его эталон (null: нет)
/// и ошибка чтения журнала мастера, если эталон узнать не удалось.
/// </summary>
public sealed record ProfileReference(string? ProfileName, string? VerifiedVersion, string? LookupError = null);

/// <summary>Собранные наблюдения с пояснениями, причиной отказа и версией профиля.</summary>
public sealed record ObservationReport(
    ObservationSet Observations,
    FailureInfo? Failure,
    string? ProfileVersion,
    IReadOnlyList<string> Notes);

/// <summary>Сборщик наблюдений (компонентная диаграмма ЛР 2).</summary>
public interface IObservationCollector
{
    /// <param name="profile">Профиль и его эталон. Изменение подтверждается, только если эталон есть.</param>
    /// <param name="failureSince">С какого момента искать отказ; по умолчанию за последние 10 минут.
    /// Мастер передаёт начало своей попытки, чтобы не приписать ей отказ прошлой.</param>
    ObservationReport Collect(Guid interfaceId, string ssid, ProfileReference profile, DateTimeOffset? failureSince = null);
}

/// <summary>
/// Сборщик наблюдений (ТЗ п. 4.3). Только чтение: сигнал из WLAN API, обрывы и этап отказа из
/// журнала WLAN-AutoConfig, рабочий IPv4 из IP Helper, изменение профиля по его версии.
/// Признак, который определить нельзя, передаётся как неизвестный (null) с пояснением.
/// </summary>
public sealed class ObservationCollector(IWlanApi wlan, IWlanEventSource events, IIpConfigProbe ip, TimeProvider clock)
    : IObservationCollector
{
    /// <summary>Сколько истории читать, чтобы узнать, было ли соединение установлено до начала окна.</summary>
    public static readonly TimeSpan History = TimeSpan.FromHours(24);

    public ObservationReport Collect(Guid interfaceId, string ssid, ProfileReference profile, DateTimeOffset? failureSince = null)
    {
        var notes = new List<string>();
        var now = clock.GetUtcNow();

        // Сигнал и состояние подключения.
        WlanConnectionInfo? connection = null;
        int? signal = null;
        try
        {
            connection = wlan.GetCurrentConnection(interfaceId);
            if (connection is not null && connection.Ssid != ssid) connection = null;
            signal = connection?.SignalQuality;
            if (signal is null)
                signal = wlan.GetVisibleNetworks(interfaceId).Where(n => n.Ssid == ssid)
                    .Select(n => (int?)n.SignalQuality).Max();
            if (signal is null) notes.Add($"Сеть {ssid} не видна: качество сигнала неизвестно.");
        }
        catch (WlanException ex) { notes.Add(ex.Message); }
        var connected = connection?.State == WlanInterfaceState.Connected;

        // Журнал событий: обрывы и этап отказа.
        IReadOnlyList<WlanEvent> log = [];
        DateTimeOffset? oldest = null;
        try
        {
            log = events.Read(now - History);
            oldest = events.OldestEventTime();
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or InvalidOperationException or IOException)
        {
            notes.Add("Журнал WLAN-AutoConfig недоступен: " + ex.Message);
        }

        var drops = WlanEventInterpreter.CountUnplannedDrops(log, ssid, interfaceId, now, oldest, connected);
        if (drops is null) notes.Add("По журналу Windows не удалось определить число незапланированных обрывов за 10 минут.");

        var failure = WlanEventInterpreter.LastFailure(log, ssid, interfaceId, failureSince ?? now - WlanEventInterpreter.DropWindow);
        // Незавершённая попытка без известного отказа — не отказ. Первичный отказ перед новой
        // незавершённой попыткой (Stage или Code заданы) сохраняется.
        if (failure is { Pending: true, Stage: null, Code: null }) failure = null;
        FailureStage? stage = failure?.Stage;

        // IP-конфигурация имеет смысл только при установленной связи.
        bool? hasIp = null;
        if (connected)
        {
            hasIp = ip.HasWorkingIpv4(interfaceId);
            if (hasIp == false && stage != FailureStage.Certificate)
            {
                stage = FailureStage.IpConfig;
                failure = new(FailureStage.IpConfig, null, "Связь установлена, рабочий IPv4-адрес не получен.");
            }
            else if (hasIp is null) notes.Add("Сетевой интерфейс не найден: наличие IP-адреса неизвестно.");
        }
        if (stage is null && failure is null && !connected) notes.Add("Этап отказа не определён: подходящих событий нет.");

        // Изменение профиля после последней успешной сверки (ТЗ п. 4.3). Подтверждается только при известном
        // эталоне этого профиля; без эталона или при ошибке чтения изменение не утверждается.
        var (version, comparison) = CompareProfile(interfaceId, profile, notes);
        var changed = comparison is ProfileComparison.Changed or ProfileComparison.Missing;

        return new(new ObservationSet(signal, drops, stage, hasIp, changed) { ProfileComparison = comparison }, failure, version, notes);
    }

    private (string? Version, ProfileComparison Comparison) CompareProfile(Guid interfaceId, ProfileReference profile, List<string> notes)
    {
        if (profile.ProfileName is not { Length: > 0 } name)
        {
            notes.Add("Не удалось определить, через какой профиль подключена Windows: изменение профиля не проверялось.");
            return (null, ProfileComparison.ActiveUnknown);
        }
        string? xml;
        try { xml = wlan.GetProfile(interfaceId, name)?.Xml; }
        catch (WlanException ex)
        {
            notes.Add($"Профиль {name} не прочитан, сверить его не удалось: {ex.Message}");
            return (null, ProfileComparison.ProfileUnreadable);
        }
        var version = xml is null ? null : ProfileService.Version(xml);
        if (profile.LookupError is not null) return (version, ProfileComparison.ReferenceUnreadable);
        if (profile.VerifiedVersion is not { } reference)
        {
            notes.Add($"Для профиля {name} на этом адаптере нет проверенной мастером версии: изменение не определяется.");
            return (version, ProfileComparison.NoReference);
        }
        if (version is null)
        {
            notes.Add($"Профиль {name} удалён после последней сверки.");
            return (null, ProfileComparison.Missing);
        }
        return (version, version == reference ? ProfileComparison.Matches : ProfileComparison.Changed);
    }
}
