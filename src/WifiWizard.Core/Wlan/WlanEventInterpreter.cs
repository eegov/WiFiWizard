using System.Globalization;
using WifiWizard.Core.Diagnosis;

namespace WifiWizard.Core.Wlan;

/// <summary>Отказ последней попытки, определённый по событиям.</summary>
/// <param name="Pending">Попытка ещё не завершилась (Windows ждёт, например, ввода пароля): это не отказ.</param>
public sealed record FailureInfo(FailureStage? Stage, string? Code, string Description, bool Pending = false);

/// <summary>
/// Толкование событий WLAN-AutoConfig (ТЗ п. 4.3). Версия 1: коды проверены в кампусе
/// 8 декабря 2026 г. (12013 с 0x80090325 и 0x80420015, 8003 с причинами 0, 2, 3).
/// Отсутствие события не считается доказательством отказа на определённом этапе.
/// </summary>
public static class WlanEventInterpreter
{
    public const int ConnectionStarted = 8000;
    public const int Connected = 8001;
    public const int ConnectionFailed = 8002;
    public const int Disconnected = 8003;
    public const int OneXStarted = 12011;
    public const int OneXSucceeded = 12012;
    public const int OneXFailed = 12013;

    public static readonly TimeSpan DropWindow = TimeSpan.FromMinutes(10);

    /// <summary>Причины 8003, вызванные действием пользователя или системы: не считаются обрывом.</summary>
    private static readonly HashSet<long> PlannedDisconnectReasons =
    [
        2,  // отключено пользователем
        3,  // пользователь подключается к другой сети
        11, // запрос смены рабочего состояния интерфейса
        13, // запрос временного отключения
    ];

    /// <summary>Коды отказа проверки сертификата сервера (SEC_E_* и CERT_E_*).</summary>
    private static readonly HashSet<long> CertificateCodes =
    [
        0x80090325, // SEC_E_UNTRUSTED_ROOT, наблюдался в кампусе при неверном отпечатке
        0x80090328, // SEC_E_CERT_EXPIRED
        0x80090322, // SEC_E_WRONG_PRINCIPAL
        0x800B0109, // CERT_E_UNTRUSTEDROOT
        0x800B0101, // CERT_E_EXPIRED
        0x800B010F, // CERT_E_CN_NO_MATCH
    ];

    /// <summary>
    /// Причины 8002, указывающие на этап радиосвязи (без начала 802.1X). 163851 сюда не входит:
    /// в кампусе он шёл сразу после отказа EAP (12013), то есть сам этап не доказывает.
    /// </summary>
    private static readonly HashSet<long> RadioFailureReasons =
    [
        229378, // драйвер отключился во время ассоциации
        229396, // не видно точки доступа, к которой можно подключиться
    ];

    private static bool Matches(WlanEvent e, string ssid, Guid interfaceId) =>
        string.Equals(e.Ssid, ssid, StringComparison.Ordinal) && (e.InterfaceId is null || e.InterfaceId == interfaceId);

    /// <summary>
    /// Число незапланированных обрывов за окно [now − 10 мин, now] или null, если наблюдения
    /// не покрывают всё окно, соединение не наблюдалось или причину разрыва нельзя классифицировать.
    /// </summary>
    public static int? CountUnplannedDrops(IReadOnlyList<WlanEvent> events, string ssid, Guid interfaceId,
        DateTimeOffset now, DateTimeOffset? oldestEvent, bool connectedNow)
    {
        var start = now - DropWindow;
        if (oldestEvent is null || oldestEvent > start) return null;

        var mine = events.Where(e => Matches(e, ssid, interfaceId)).OrderBy(e => e.Time).ToList();
        var inWindow = mine.Where(e => e.Time >= start && e.Time <= now).ToList();

        var lastBefore = mine.LastOrDefault(e => e.Time < start && e.Id is Connected or Disconnected);
        // 8001 до окна доказывает связь в окне, только если она сейчас есть или оборвалась в окне:
        // без 8003 (сон, выключение) последний 8001 ничего не говорит о текущем окне.
        var establishedInWindow = connectedNow
            || inWindow.Any(e => e.Id == Connected)
            || lastBefore?.Id == Connected && inWindow.Any(e => e.Id == Disconnected);
        if (!establishedInWindow || inWindow.Any(e => e.Id == Disconnected && e.ReasonCode is null)) return null;

        return inWindow.Count(e => e.Id == Disconnected && e.ReasonCode is { } r && !PlannedDisconnectReasons.Contains(r));
    }

    /// <summary>Отказ последней попытки подключения начиная с since или null, если попыток не было.</summary>
    public static FailureInfo? LastFailure(IReadOnlyList<WlanEvent> events, string ssid, Guid interfaceId, DateTimeOffset since)
    {
        // 8000 пропускаем: в кампусе у него был свой ConnectionId, отличный от 12011/8002 той же попытки.
        var attempts = events
            .Where(e => e.Time >= since && e.ConnectionId is not null && e.Id != ConnectionStarted && Matches(e, ssid, interfaceId))
            .GroupBy(e => e.ConnectionId!)
            .Select(g => g.OrderBy(e => e.Time).ToList())
            .OrderBy(g => g[^1].Time)
            .ToList();
        if (attempts.Count == 0) return null;
        var last = attempts[^1];

        if (last.LastOrDefault(e => e.Id == OneXFailed) is { } fail)
        {
            var reason = U32(fail.EapReasonCode ?? fail.ErrorCode);
            var code = Hex(reason);
            if (reason is { } r1 && CertificateCodes.Contains(r1) || U32(fail.ErrorCode) is { } r2 && CertificateCodes.Contains(r2))
                return new(FailureStage.Certificate, code, $"Отказ проверки сертификата сервера ({code}).");
            return new(FailureStage.EapUnspecified, code, $"Отказ аутентификации EAP без указания причины ({code}).");
        }

        if (last.Any(e => e.Id == Connected))
            return null; // подключение установлено: этап IP определяется по адресу

        if (last.LastOrDefault(e => e.Id == ConnectionFailed) is { } failed)
        {
            var code = failed.ReasonCode?.ToString(CultureInfo.InvariantCulture);
            if (!last.Any(e => e.Id == OneXStarted) && failed.ReasonCode is { } r && RadioFailureReasons.Contains(r))
                return new(FailureStage.Radio, code, $"Не удалось установить радиосвязь (причина {code}).");
            return new(null, code, code is null
                ? "Подключение не выполнено, причина и этап не определены."
                : $"Подключение не выполнено (причина {code}), этап не определён.");
        }

        // Повторная аутентификация (12011/12012) или плановый 8003 уже установленной сессии: это не отказ.
        if (last.Any(e => e.Id is OneXSucceeded or Disconnected))
            return null;
        return new(null, null, "Попытка подключения не завершена, этап не определён.", Pending: true);
    }

    /// <summary>Есть ли событие 8001 (связь установлена) по этой сети и адаптеру не раньше since.</summary>
    public static bool ConnectedSince(IReadOnlyList<WlanEvent> events, string ssid, Guid interfaceId, DateTimeOffset since) =>
        events.Any(e => e.Id == Connected && e.Time >= since && Matches(e, ssid, interfaceId));

    /// <summary>Журнал может отдавать HRESULT как знаковое int32 (−2146893019 вместо 0x80090325).</summary>
    private static long? U32(long? v) => v & 0xFFFFFFFFL;

    private static string? Hex(long? v) => v is null ? null : "0x" + v.Value.ToString("X8", CultureInfo.InvariantCulture);
}
