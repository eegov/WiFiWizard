using System.Globalization;
using WifiWizard.Core.Diagnosis;

namespace WifiWizard.Core.Wlan;

/// <summary>Отказ последней попытки, определённый по событиям.</summary>
/// <param name="Pending">Последняя попытка ещё не завершилась (Windows ждёт, например, ввода пароля).
/// Без Stage и Code это не отказ. Со Stage или Code это первичный отказ перед незавершённой новой попыткой:
/// причина известна, но ожидание итога новой попытки продолжается.</param>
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

    /// <summary>SEC_E_ILLEGAL_MESSAGE: ошибка протокольного обмена, не отказ сертификата и не неверный пароль.</summary>
    private const long IllegalMessage = 0x80090326;

    /// <summary>ONEX_REASON_CODE: модуль EAP вернул ошибку.</summary>
    private const long OneXEapFailureReceived = 0x50005;

    /// <summary>ONEX_REASON_CODE: аутентификатор больше не доступен («The authenticator is no longer present»).</summary>
    private const long OneXAuthenticatorGone = 0x50006;

    public const long UserCancelled = 229377;

    /// <summary>
    /// Отказ последней попытки подключения начиная с since или null, если попыток не было.
    /// Если последняя попытка отменена или ещё ждёт данных, а перед ней был отказ 802.1X,
    /// возвращается этот первичный отказ: новая попытка Windows не скрывает причину обрыва.
    /// Если новая попытка ещё идёт, у результата Pending = true: её итог ещё неизвестен.
    /// </summary>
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
        var result = Describe(last);

        var followUp = result switch
        {
            { Pending: true } => "Затем Windows начала новое подключение. Оно не завершено: возможно, Windows ждёт данных в панели Wi-Fi.",
            { Stage: null, Code: var c } when c == UserCancelled.ToString(CultureInfo.InvariantCulture) =>
                "Затем Windows начала новое подключение и отменила его (229377). Кто инициировал отмену, неизвестно. Проверьте, есть ли запрос в панели Wi-Fi.",
            _ => null,
        };
        if (followUp is not null && PrimaryFailure(attempts) is { } primary)
            return primary with { Description = primary.Description + " " + followUp, Pending = result!.Pending };
        if (result?.Stage != FailureStage.Certificate && CertificateRejection(attempts) is { } rejected)
            return rejected;
        return result;
    }

    /// <summary>
    /// Отказ сертификата сервера (ТЗ п. 4.2) важнее последующих попыток Windows: быстрый автоповтор
    /// без исхода 802.1X (229378, отмена, незавершённая попытка) не должен его скрыть. Отказ перекрывает
    /// только более поздняя попытка с собственным исходом 802.1X или подключения: 12012, 12013 или 8001.
    /// </summary>
    private static FailureInfo? CertificateRejection(List<List<WlanEvent>> attempts)
    {
        for (var i = attempts.Count - 1; i >= 0; i--)
        {
            var oneX = OneXFailure(attempts[i]);
            if (oneX is null && attempts[i].Any(e => e.Id is OneXSucceeded or OneXFailed or Connected)) return null;
            if (oneX is { Stage: not FailureStage.Certificate }) return null;
            if (oneX is { } rejected)
                return i == attempts.Count - 1
                    ? rejected
                    : rejected with { Description = rejected.Description + " Последующие попытки Windows этот результат не изменили.", Pending = false };
        }
        return null;
    }

    /// <summary>
    /// Ближайший определённый исход перед последней попыткой: отказ 802.1X возвращается,
    /// успех или другой отказ после начала 802.1X останавливают поиск. Отменённые, незавершённые
    /// и не дошедшие до 802.1X попытки (быстрые автоповторы Windows) пропускаются.
    /// </summary>
    private static FailureInfo? PrimaryFailure(List<List<WlanEvent>> attempts)
    {
        for (var i = attempts.Count - 2; i >= 0; i--)
        {
            if (OneXFailure(attempts[i]) is { } oneX) return oneX;
            if (Describe(attempts[i]) is not { } outcome) return null;
            if (!attempts[i].Any(e => e.Id == OneXStarted)) continue;
            if (!outcome.Pending && outcome.Code != UserCancelled.ToString(CultureInfo.InvariantCulture)) return null;
        }
        return null;
    }

    private static FailureInfo? Describe(List<WlanEvent> attempt)
    {
        if (OneXFailure(attempt) is { } oneX) return oneX;

        if (attempt.Any(e => e.Id == Connected))
            return null; // подключение установлено: этап IP определяется по адресу

        if (attempt.LastOrDefault(e => e.Id == ConnectionFailed) is { } failed)
        {
            var code = failed.ReasonCode?.ToString(CultureInfo.InvariantCulture);
            if (failed.ReasonCode == UserCancelled)
                return new(null, code, "Windows начала подключение и отменила его (229377). Кто инициировал отмену, неизвестно. Проверьте, есть ли запрос в панели Wi-Fi.");
            // Событие 8002 после 12011 бывает и без отказа EAP. Оно не объясняет,
            // почему драйвер разорвал связь (наблюдалось в кампусе).
            if (failed.ReasonCode == 229387)
                return new(null, code, "Драйвер Wi-Fi разорвал соединение во время подключения (229387).");
            if (!attempt.Any(e => e.Id == OneXStarted) && failed.ReasonCode is { } r && RadioFailureReasons.Contains(r))
                return new(FailureStage.Radio, code, $"Не удалось установить радиосвязь (причина {code}).");
            return new(null, code, code is null
                ? "Подключение не выполнено, причина и этап не определены."
                : $"Подключение не выполнено (причина {code}), этап не определён.");
        }

        // Повторная аутентификация (12011/12012) или плановый 8003 уже установленной сессии: это не отказ.
        if (attempt.Any(e => e.Id is OneXSucceeded or Disconnected))
            return null;
        return new(null, null, "Попытка подключения не завершена, этап не определён.", Pending: true);
    }

    /// <summary>
    /// Отказ 802.1X (12013). Коды полей не смешиваются: ErrorCode, EAPReasonCode и причина OneX
    /// сохраняются по отдельности, нулевое поле не затирает информативное.
    /// </summary>
    private static FailureInfo? OneXFailure(List<WlanEvent> attempt)
    {
        var failAt = attempt.FindLastIndex(e => e.Id == OneXFailed);
        if (failAt < 0) return null;
        var fail = attempt[failAt];
        // Повторная проверка после 12013 прошла в том же соединении: отказа больше нет.
        if (attempt.Skip(failAt + 1).Any(e => e.Id is OneXSucceeded or Connected)) return null;
        var error = NonZero(U32(fail.ErrorCode));
        var eap = NonZero(U32(fail.EapReasonCode));
        var oneX = NonZero(U32(fail.ReasonCode));
        // Отказ на уже установленном соединении. 8001 раньше 12013 в том же соединении доказывает это сразу,
        // до записи 8003. 12012 раньше 12013 считается признаком, только пока нет 8002: в новой попытке 802.1X
        // может пройти, перезапуститься и не пройти, и тогда Windows пишет 8002. До записи 8002 такой
        // журнал от повторной проверки не отличить (8000 сюда не попадает, у него свой ConnectionId).
        // Без успеха признак — 8003 после 12013 и отсутствие 8002.
        var dropped = attempt.Skip(failAt + 1).Any(e => e.Id == Disconnected);
        var failed = attempt.Any(e => e.Id == ConnectionFailed);
        var before = attempt.Take(failAt).ToList();
        var reauth = before.Any(e => e.Id == Connected)
            || !failed && before.Any(e => e.Id == OneXSucceeded)
            || dropped && !failed;
        var when = reauth ? "Во время повторной проверки подключения" : "При подключении";
        var tail = reauth && dropped ? " Соединение прервано." : "";

        if (new[] { error, eap }.FirstOrDefault(c => c is { } v && CertificateCodes.Contains(v)) is { } cert)
            return new(FailureStage.Certificate, Hex(cert), $"Отказ проверки сертификата сервера ({Hex(cert)}).");

        if (error == IllegalMessage || eap == IllegalMessage)
            // Ни сертификат, ни пароль этим кодом не доказаны: этап не назначается, совет по учётной записи не даётся.
            return new(null, Hex(IllegalMessage),
                $"{when} Windows обнаружила ошибку протокольного обмена EAP ({Hex(IllegalMessage)}).{tail} Причина ошибки не установлена. "
                + "Если сбой повторится, сообщите отделу телекоммуникаций время и код.");

        if (error is null && eap is null && oneX == OneXAuthenticatorGone)
            return new(null, Hex(oneX),
                $"{when} Windows сообщила, что аутентификатор сети больше не доступен ({Hex(oneX)}).{tail} "
                + "Причина не установлена: это может быть сбой точки доступа или сервера, смена точки доступа или радиосвязь.");

        var code = error ?? eap ?? oneX;
        var detail = string.Join(", ", new[]
        {
            error is { } e1 ? "ошибка " + Hex(e1) : null,
            eap is { } e2 && e2 != error ? "причина EAP " + Hex(e2) : null,
            oneX is { } e3 && e3 != OneXEapFailureReceived ? "причина 802.1X " + Hex(e3) : null,
        }.OfType<string>());
        return new(FailureStage.EapUnspecified, Hex(code),
            $"Отказ аутентификации EAP без указания причины ({(detail.Length > 0 ? detail : "коды не записаны")}).");
    }

    private static long? NonZero(long? v) => v is 0 ? null : v;

    /// <summary>Есть ли событие 8001 (связь установлена) по этой сети и адаптеру не раньше since.</summary>
    public static bool ConnectedSince(IReadOnlyList<WlanEvent> events, string ssid, Guid interfaceId, DateTimeOffset since) =>
        events.Any(e => e.Id == Connected && e.Time >= since && Matches(e, ssid, interfaceId));

    /// <summary>Журнал может отдавать HRESULT как знаковое int32 (−2146893019 вместо 0x80090325).</summary>
    private static long? U32(long? v) => v & 0xFFFFFFFFL;

    private static string? Hex(long? v) => v is null ? null : "0x" + v.Value.ToString("X8", CultureInfo.InvariantCulture);
}
