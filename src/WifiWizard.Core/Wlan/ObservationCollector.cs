using WifiWizard.Core.Diagnosis;

namespace WifiWizard.Core.Wlan;

/// <summary>Собранные наблюдения с пояснениями, причиной отказа и версией профиля.</summary>
public sealed record ObservationReport(
    ObservationSet Observations,
    FailureInfo? Failure,
    string? ProfileVersion,
    IReadOnlyList<string> Notes);

/// <summary>Сборщик наблюдений (компонентная диаграмма ЛР 2).</summary>
public interface IObservationCollector
{
    /// <param name="lastVerifiedProfileVersion">Версия профиля при последней успешной сверке или null.</param>
    /// <param name="failureSince">С какого момента искать отказ; по умолчанию за последние 10 минут.
    /// Мастер передаёт начало своей попытки, чтобы не приписать ей отказ прошлой.</param>
    ObservationReport Collect(Guid interfaceId, string ssid, string profileName, string? lastVerifiedProfileVersion,
        DateTimeOffset? failureSince = null);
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

    public ObservationReport Collect(Guid interfaceId, string ssid, string profileName, string? lastVerifiedProfileVersion,
        DateTimeOffset? failureSince = null)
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
        if (failure is { Pending: true }) failure = null;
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

        // Изменение профиля после последней успешной сверки.
        string? version = null;
        var changed = false;
        try
        {
            var xml = wlan.GetProfileXml(interfaceId, profileName);
            version = xml is null ? null : ProfileService.Version(xml);
            changed = lastVerifiedProfileVersion is not null && version != lastVerifiedProfileVersion;
        }
        catch (WlanException ex) { notes.Add(ex.Message); }

        return new(new ObservationSet(signal, drops, stage, hasIp, changed), failure, version, notes);
    }
}
