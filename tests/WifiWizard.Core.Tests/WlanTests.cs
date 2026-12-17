using WifiWizard.Core.Diagnosis;
using WifiWizard.Core.Profile;
using WifiWizard.Core.Wlan;
using Xunit;

namespace WifiWizard.Core.Tests;

/// <summary>Толкование событий на синтетических сценариях WLAN.</summary>
public class WlanEventInterpreterTests
{
    private static readonly Guid Adapter = Guid.Parse("AAAAAAAA-BBBB-CCCC-DDDD-EEEEEEEEEEEE");

    private static DateTimeOffset At(int h, int m, int s = 0) => new(2000, 1, 1, h, m, s, TimeSpan.Zero);

    // Синтетический журнал по образцу событий Windows в кампусе: у 8000 бывает свой ConnectionId, внутри попытки
    // идут серии 12011, автовход несколько раз отменяется (229377), отказ EAP приходит как 12013 с причиной 0x50005
    // и знаковыми HRESULT, за ним 8002 163851, а установленная сессия периодически проходит повторную проверку.
    private const long EapFailed = 0x50005;
    private static readonly long Eap1xFailed = unchecked((int)0x80420300);
    private static readonly long UntrustedRoot = unchecked((int)0x80090325);
    private static readonly long EapUnspecified = unchecked((int)0x80420015);

    private static readonly IReadOnlyList<WlanEvent> Events =
    [
        Event(8000, At(14, 20, 0), "1"),
        Event(12011, At(14, 20, 1), "2"),
        Event(12011, At(14, 20, 2), "2"),
        Event(12011, At(14, 20, 12), "2"),
        Event(8002, At(14, 20, 40), "2", reason: 229377),
        Event(8000, At(14, 22, 0), "3"),
        Event(12011, At(14, 22, 0), "4"),
        Event(8002, At(14, 22, 15), "4", reason: 229377),
        Event(8000, At(14, 40, 0), "5"),
        Event(12011, At(14, 40, 0), "6"),
        Event(12011, At(14, 40, 5), "6"),
        Event(8002, At(14, 40, 10), "6", reason: 229377),
        Event(8000, At(15, 11, 40), "7"),
        Event(12011, At(15, 11, 40), "7"),
        Event(12013, At(15, 12, 0), "7", reason: EapFailed, error: Eap1xFailed, eap: UntrustedRoot),
        Event(8002, At(15, 12, 1), "7", reason: 163851),
        Event(8000, At(15, 12, 30), "8"),
        Event(12011, At(15, 12, 31), "8"),
        Event(12013, At(15, 12, 45), "8", reason: EapFailed, error: Eap1xFailed, eap: UntrustedRoot),
        Event(8002, At(15, 12, 46), "8", reason: 163851),
        Event(8000, At(15, 13, 30), "9"),
        Event(12011, At(15, 13, 30), "9"),
        Event(12013, At(15, 13, 45), "9", reason: EapFailed, error: EapUnspecified, eap: EapUnspecified),
        Event(8002, At(15, 13, 45), "9", reason: 163851),
        Event(8000, At(15, 30, 0), "10"),
        Event(12011, At(15, 30, 1), "10"),
        Event(12012, At(15, 30, 20), "10"),
        Event(8001, At(15, 30, 20), "10"),
        Event(12011, At(15, 32, 0), "10"),
        Event(12012, At(15, 32, 0), "10"),
        Event(12011, At(16, 5, 0), "10"),
        Event(12012, At(16, 5, 1), "10"),
        Event(12011, At(16, 10, 40), "10"),
        Event(12012, At(16, 10, 40), "10"),
        Event(12011, At(16, 20, 0), "10"),
        Event(12012, At(16, 20, 0), "10"),
        Event(8003, At(16, 42, 0), "10", reason: 2),
        Event(8000, At(16, 45, 0), "11"),
        Event(12011, At(16, 45, 0), "11"),
        Event(12013, At(16, 45, 20), "11", reason: EapFailed, error: Eap1xFailed, eap: UntrustedRoot),
        Event(8002, At(16, 45, 20), "11", reason: 163851),
        Event(8000, At(16, 47, 0), "12"),
        Event(12011, At(16, 47, 0), "12"),
        Event(12012, At(16, 47, 10), "12"),
        Event(8001, At(16, 47, 10), "12"),
    ];

    private static WlanEvent Event(int id, DateTimeOffset time, string connectionId, long? reason = null, long? error = null, long? eap = null) =>
        new(id, time, Adapter, "USTU_CORP", connectionId, reason, error, eap);

    private static IReadOnlyList<WlanEvent> Until(DateTimeOffset t) => Events.Where(e => e.Time <= t).ToList();

    private static FailureInfo? FailureAt(DateTimeOffset t) =>
        WlanEventInterpreter.LastFailure(Until(t), "USTU_CORP", Adapter, t - WlanEventInterpreter.DropWindow);

    [Fact]
    public void Wrong_thumbprint_attempt_is_certificate_stage()
    {
        var f = FailureAt(At(15, 12, 10))!;
        Assert.Equal(FailureStage.Certificate, f.Stage);
        Assert.Equal("0x80090325", f.Code);
    }

    [Fact]
    public void Fake_credentials_attempt_is_unspecified_eap()
    {
        var f = FailureAt(At(15, 14))!;
        Assert.Equal(FailureStage.EapUnspecified, f.Stage);
        Assert.Equal("0x80420015", f.Code);
    }

    [Fact]
    public void Second_wrong_thumbprint_after_success_is_certificate_again()
    {
        Assert.Equal(FailureStage.Certificate, FailureAt(At(16, 46))!.Stage);
    }

    [Fact]
    public void Successful_connection_is_not_a_failure() => Assert.Null(FailureAt(At(16, 48)));

    [Fact]
    public void Cancelled_attempt_after_1x_start_has_unknown_stage()
    {
        // 8002 с причиной 229377 (операция отменена) после 12011: этап не доказан.
        var f = FailureAt(At(14, 23))!;
        Assert.Null(f.Stage);
        Assert.Equal("229377", f.Code);
        Assert.Contains("отменила", f.Description);
        Assert.Contains("Кто инициировал отмену, неизвестно", f.Description);
    }

    [Fact]
    public void Driver_disconnect_after_repeated_1x_starts_is_not_an_eap_rejection()
    {
        var t = new DateTimeOffset(2000, 1, 1, 14, 8, 49, TimeSpan.Zero);
        WlanEvent Event(int id, int seconds, long? reason = null) =>
            new(id, t.AddSeconds(seconds), Adapter, "USTU_CORP", "15", reason, null, null);
        WlanEvent[] events = [Event(12011, 0), Event(12011, 33), Event(12011, 78),
            Event(12011, 112), Event(12011, 145), Event(8002, 181, 229387)];
        var failure = WlanEventInterpreter.LastFailure(events, "USTU_CORP", Adapter, t)!;
        Assert.Null(failure.Stage);
        Assert.False(failure.Pending);
        Assert.Equal("229387", failure.Code);
        Assert.Contains("Драйвер", failure.Description);
    }

    // Синтетические последовательности по образцу журнала Windows: порядок событий, интервалы и коды сохранены,
    // дата, адаптер и идентификаторы соединений условные.
    private static readonly DateTimeOffset T0 = new(2000, 1, 1, 15, 47, 0, TimeSpan.Zero);

    private static WlanEvent Ev(int id, double seconds, string conn, long? reason = null, long? error = null, long? eap = null) =>
        new(id, T0.AddSeconds(seconds), Adapter, "USTU_CORP", conn, reason, error, eap);

    /// <summary>0xa1: отказ повторной проверки (12013 с 0x80090326, затем 8003); 0xa2: новый автовход отменён.</summary>
    private static List<WlanEvent> ReauthFailure() =>
    [
        Ev(12011, -37, "0xa1"), Ev(12012, -36.5, "0xa1"),
        Ev(12011, 37.0, "0xa1"), Ev(12013, 37.2, "0xa1", 0x50005, 0x80090326), Ev(8003, 37.9, "0xa1", 0),
        Ev(8000, 38.9, "0xa2"), Ev(12011, 39.2, "0xa2"),
    ];

    [Fact]
    public void Illegal_message_during_reauthentication_is_neither_certificate_nor_password()
    {
        var events = ReauthFailure().Take(5).ToList();
        var f = WlanEventInterpreter.LastFailure(events, "USTU_CORP", Adapter, T0.AddMinutes(-2))!;
        Assert.Null(f.Stage); // правило 4 «проверьте учётную запись» не срабатывает
        Assert.Equal("0x80090326", f.Code);
        Assert.Contains("Во время повторной проверки подключения", f.Description);
        Assert.Contains("Причина ошибки не установлена", f.Description);
        Assert.DoesNotContain("сертификат", f.Description, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("пароль", f.Description, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Untrusted_root_and_illegal_message_go_to_different_branches()
    {
        List<WlanEvent> With(long error) => [Ev(12011, 0, "0x1"), Ev(12013, 1, "0x1", 0x50005, error), Ev(8002, 2, "0x1", 163851)];
        Assert.Equal(FailureStage.Certificate,
            WlanEventInterpreter.LastFailure(With(0x80090325), "USTU_CORP", Adapter, T0)!.Stage);
        var illegal = WlanEventInterpreter.LastFailure(With(0x80090326), "USTU_CORP", Adapter, T0)!;
        Assert.Null(illegal.Stage);
        Assert.StartsWith("При подключении", illegal.Description);
    }

    [Fact]
    public void New_attempt_waiting_for_input_does_not_hide_the_reauthentication_failure()
    {
        var f = WlanEventInterpreter.LastFailure(ReauthFailure(), "USTU_CORP", Adapter, T0.AddMinutes(-2))!;
        // Новая попытка ещё идёт: причина известна, но мастер продолжает ждать её итога.
        Assert.True(f.Pending);
        Assert.Equal("0x80090326", f.Code);
        Assert.Contains("Затем Windows начала новое подключение. Оно не завершено", f.Description);
    }

    [Fact]
    public void Cancelled_new_attempt_keeps_the_primary_failure_and_does_not_blame_the_user()
    {
        // 0xa2 отменён (229377), 0xa3 не дошёл до 802.1X.
        var events = ReauthFailure();
        events.AddRange([Ev(8002, 40.1, "0xa2", 229377)]);
        var f = WlanEventInterpreter.LastFailure(events, "USTU_CORP", Adapter, T0.AddMinutes(-2))!;
        Assert.Equal("0x80090326", f.Code);
        Assert.Contains("отменила его (229377). Кто инициировал отмену, неизвестно", f.Description);
        Assert.DoesNotContain("пользовател", f.Description);
    }

    [Fact]
    public void Quick_retry_without_1x_does_not_hide_the_primary_failure()
    {
        // Полная последовательность: 0xa2 отменён, 0xa3 (229378) не дошёл до 802.1X, 0xa4 ждёт ввода, затем отменён.
        var events = ReauthFailure();
        events.AddRange([Ev(8002, 40.1, "0xa2", 229377), Ev(8000, 40.9, "0xa3"), Ev(8002, 41.0, "0xa3", 229378),
            Ev(8000, 47.2, "0xa4"), Ev(12011, 47.3, "0xa4")]);
        var waiting = WlanEventInterpreter.LastFailure(events, "USTU_CORP", Adapter, T0.AddMinutes(-2))!;
        Assert.Equal("0x80090326", waiting.Code);
        Assert.True(waiting.Pending);
        Assert.Contains("Оно не завершено", waiting.Description);

        events.Add(Ev(8002, 111.4, "0xa4", 229377));
        var cancelled = WlanEventInterpreter.LastFailure(events, "USTU_CORP", Adapter, T0.AddMinutes(-2))!;
        Assert.Equal("0x80090326", cancelled.Code);
        Assert.Contains("Кто инициировал отмену, неизвестно", cancelled.Description);

        // Проверка между 0xa3 и 0xa4: быстрый автоповтор без 802.1X сам по себе остаётся отказом радиосвязи.
        var quick = events.Where(e => e.Time <= T0.AddSeconds(42)).ToList();
        Assert.Equal(FailureStage.Radio, WlanEventInterpreter.LastFailure(quick, "USTU_CORP", Adapter, T0.AddMinutes(-2))!.Stage);
    }

    [Fact]
    public void Reauthentication_failure_is_recognised_before_8003_is_written()
    {
        // Журнал прочитан между 12013 и 8003: успех 12012 раньше в том же соединении уже доказывает повторную проверку.
        var events = ReauthFailure().Take(4).ToList();
        var f = WlanEventInterpreter.LastFailure(events, "USTU_CORP", Adapter, T0.AddMinutes(-2))!;
        Assert.StartsWith("Во время повторной проверки подключения", f.Description);
        Assert.DoesNotContain("Соединение прервано", f.Description);
        Assert.Equal("0x80090326", f.Code);
        Assert.Null(f.Stage);
        Assert.False(f.Pending);

        events.Add(Ev(8003, 37.9, "0xa1", 0));
        var after = WlanEventInterpreter.LastFailure(events, "USTU_CORP", Adapter, T0.AddMinutes(-2))!;
        Assert.StartsWith("Во время повторной проверки подключения", after.Description);
        Assert.Contains("Соединение прервано", after.Description);
    }

    [Fact]
    public void Failure_of_a_fresh_attempt_before_8002_is_not_called_reauthentication()
    {
        List<WlanEvent> events = [Ev(8000, 0, "0x5"), Ev(12011, 0.2, "0x5"), Ev(12013, 1, "0x5", 0x50005, 0x80090326, 0x80090326)];
        var f = WlanEventInterpreter.LastFailure(events, "USTU_CORP", Adapter, T0)!;
        Assert.StartsWith("При подключении", f.Description);
        Assert.Equal("0x80090326", f.Code);
    }

    [Fact]
    public void Failure_after_8021x_restart_in_a_fresh_attempt_is_not_called_reauthentication()
    {
        // 802.1X прошла, перезапустилась и не прошла, подключение так и не установилось (8002, без 8001).
        List<WlanEvent> events = [Ev(8000, 0, "0x6"), Ev(12011, 0.2, "0x6"), Ev(12012, 0.8, "0x6"), Ev(12011, 1.5, "0x6"),
            Ev(12013, 2, "0x6", 0x50005, 0x80090326, 0x80090326), Ev(8002, 2.5, "0x6", 163851)];
        var f = WlanEventInterpreter.LastFailure(events, "USTU_CORP", Adapter, T0)!;
        Assert.StartsWith("При подключении", f.Description);
        Assert.Equal("0x80090326", f.Code);
        // До записи 8002 этот журнал не отличить от повторной проверки (8000 в разбор не попадает).
    }

    [Fact]
    public void Successful_retry_in_the_same_connection_clears_the_reauthentication_failure()
    {
        // После 12013 Windows повторила проверку в том же соединении, и она прошла (без 8003).
        var events = ReauthFailure().Take(4).ToList();
        events.AddRange([Ev(12011, 38.5, "0xa1"), Ev(12012, 39.0, "0xa1")]);
        Assert.Null(WlanEventInterpreter.LastFailure(events, "USTU_CORP", Adapter, T0.AddMinutes(-2)));
    }

    [Fact]
    public void Separate_new_attempt_keeps_original_codes_of_the_reauthentication_failure()
    {
        // Отказ повторной проверки с кодами в разных полях, затем отдельная новая попытка ждёт данных.
        List<WlanEvent> events = [Ev(8001, 0, "0x7"), Ev(12011, 30, "0x7"), Ev(12013, 31, "0x7", 0x50005, 0, 0x80420015),
            Ev(8003, 31.5, "0x7", 0), Ev(12011, 33, "0x8")];
        var f = WlanEventInterpreter.LastFailure(events, "USTU_CORP", Adapter, T0)!;
        Assert.Equal("0x80420015", f.Code);
        Assert.Equal(FailureStage.EapUnspecified, f.Stage);
        Assert.True(f.Pending);
        Assert.Contains("причина EAP 0x80420015", f.Description);
        Assert.Contains("Оно не завершено", f.Description);
    }

    [Fact]
    public void Primary_failure_is_not_carried_past_a_successful_connection()
    {
        var events = ReauthFailure();
        events.AddRange([Ev(8002, 40.1, "0xa2", 229377), Ev(12011, 70, "0xa6"), Ev(8001, 71, "0xa6"),
            Ev(12011, 90, "0xa7"), Ev(8002, 120, "0xa7", 229377)]);
        var f = WlanEventInterpreter.LastFailure(events, "USTU_CORP", Adapter, T0.AddMinutes(-2))!;
        Assert.Equal("229377", f.Code);
        Assert.DoesNotContain("0x80090326", f.Description);
    }

    [Fact]
    public void Failure_with_eap_error_and_cancel_in_one_attempt_keeps_the_error_code()
    {
        // 0xa5: 12013 с 0x54f, затем 8002 229377 той же попытки. Причина 8002 не затирает ErrorCode.
        List<WlanEvent> events = [Ev(12011, 111, "0xa5"), Ev(12013, 113, "0xa5", 0x50005, 0x54f), Ev(8002, 114, "0xa5", 229377)];
        var f = WlanEventInterpreter.LastFailure(events, "USTU_CORP", Adapter, T0)!;
        Assert.Equal(FailureStage.EapUnspecified, f.Stage);
        Assert.Equal("0x0000054F", f.Code);
    }

    [Fact]
    public void Zero_eap_reason_does_not_hide_a_nonzero_error_code()
    {
        // 0xa8: ErrorCode 0x80420015 при нулевом EAPReasonCode.
        List<WlanEvent> events = [Ev(12011, 246, "0xa8"), Ev(12013, 262, "0xa8", 0x50005, 0x80420015, 0), Ev(8002, 263, "0xa8", 163851)];
        var f = WlanEventInterpreter.LastFailure(events, "USTU_CORP", Adapter, T0)!;
        Assert.Equal("0x80420015", f.Code);
        Assert.Contains("ошибка 0x80420015", f.Description);
    }

    [Fact]
    public void Missing_authenticator_during_reauthentication_is_reported_without_a_cause()
    {
        // 12013 с причиной 0x50006 и нулевыми кодами, затем 8003; новый автовход 0xaa ждёт данных.
        List<WlanEvent> events = [Ev(12011, 3264, "0xa9"), Ev(12013, 3297, "0xa9", 0x50006, 0, 0), Ev(8003, 3298, "0xa9", 0),
            Ev(12011, 3301, "0xaa"), Ev(12011, 3330, "0xaa")];
        var f = WlanEventInterpreter.LastFailure(events, "USTU_CORP", Adapter, T0)!;
        Assert.Null(f.Stage);
        Assert.Equal("0x00050006", f.Code);
        Assert.Contains("аутентификатор сети больше не доступен", f.Description);
        Assert.Contains("Причина не установлена", f.Description);
        Assert.Contains("Оно не завершено", f.Description);
    }

    [Fact]
    public void No_attempts_in_window_gives_null() => Assert.Null(FailureAt(At(13, 0)));

    [Fact]
    public void User_disconnect_is_not_counted_as_drop()
    {
        // Окно 16:40-16:50: 8003 с причиной 2 (пользователь) и новое подключение 16:47.
        Assert.Equal(0, WlanEventInterpreter.CountUnplannedDrops(Until(At(16, 50)), "USTU_CORP", Adapter, At(16, 50), At(0, 0), false));
    }

    [Fact]
    public void Drops_are_known_when_connection_established_before_window()
    {
        // Окно 16:25-16:35: подключение с 15:30 ещё не разорвано, связь есть сейчас.
        Assert.Equal(0, WlanEventInterpreter.CountUnplannedDrops(Until(At(16, 35)), "USTU_CORP", Adapter, At(16, 35), At(0, 0), true));
    }

    [Fact]
    public void Stale_connect_before_window_without_disconnect_proves_nothing()
    {
        // 8001 в 15:30 без 8003 и без связи сейчас (например, ноутбук выключили): обрывы неизвестны.
        Assert.Null(WlanEventInterpreter.CountUnplannedDrops(Until(At(16, 35)), "USTU_CORP", Adapter, At(16, 35), At(0, 0), false));
    }

    [Fact]
    public void Connect_before_window_and_drop_in_window_is_counted()
    {
        var t = At(18, 0);
        var events = new[]
        {
            new WlanEvent(8001, t.AddMinutes(-30), Adapter, "USTU_CORP", "70", null, null, null),
            new WlanEvent(8003, t.AddMinutes(-3), Adapter, "USTU_CORP", "70", 0, null, null),
        };
        Assert.Equal(1, WlanEventInterpreter.CountUnplannedDrops(events, "USTU_CORP", Adapter, t, t.AddHours(-1), false));
    }

    [Fact]
    public void Reauthentication_of_established_session_is_not_a_failure()
    {
        // Окно 16:00-16:10 сессии 10: только 12011/12012, связь установлена раньше.
        Assert.Null(FailureAt(At(16, 10, 50)));
    }

    [Fact]
    public void Reason_163851_without_1x_events_does_not_prove_radio_stage()
    {
        var t = At(19, 0);
        var events = new[] { new WlanEvent(8002, t.AddSeconds(-5), Adapter, "USTU_CORP", "61", 163851, null, null) };
        Assert.Null(WlanEventInterpreter.LastFailure(events, "USTU_CORP", Adapter, t.AddMinutes(-10))!.Stage);
    }

    [Fact]
    public void Drops_unknown_without_established_connection()
    {
        // Окно 15:10-15:20: только отказы.
        Assert.Null(WlanEventInterpreter.CountUnplannedDrops(Until(At(15, 20)), "USTU_CORP", Adapter, At(15, 20), At(0, 0), false));
    }

    [Fact]
    public void Drops_unknown_when_log_does_not_cover_window() =>
        Assert.Null(WlanEventInterpreter.CountUnplannedDrops(Until(At(16, 50)), "USTU_CORP", Adapter, At(16, 50), At(16, 45), true));

    [Fact]
    public void Unplanned_disconnects_are_counted()
    {
        var t = At(18, 0);
        WlanEvent Ev(int id, int min, long? reason = null) => new(id, t.AddMinutes(-min), Adapter, "USTU_CORP", "40", reason, null, null);
        var events = new[]
        {
            Ev(8001, 9), Ev(8003, 8, 0), Ev(8001, 7), Ev(8003, 6, 0), Ev(8001, 5), Ev(8003, 4, 3), Ev(8001, 3),
            Ev(8003, 11, 0), // вне окна
            new WlanEvent(8003, t.AddMinutes(-2), Adapter, "OTHER", "41", 0, null, null), // другая сеть
        };
        Assert.Equal(2, WlanEventInterpreter.CountUnplannedDrops(events, "USTU_CORP", Adapter, t, t.AddHours(-1), true));
    }

    [Fact]
    public void Signed_hresult_from_event_log_is_recognized()
    {
        var t = At(19, 0);
        var events = new[]
        {
            new WlanEvent(12011, t.AddSeconds(-20), Adapter, "USTU_CORP", "50", null, null, null),
            new WlanEvent(12013, t.AddSeconds(-5), Adapter, "USTU_CORP", "50", 0x50005, unchecked((int)0x80420300), unchecked((int)0x800B0109)),
        };
        var f = WlanEventInterpreter.LastFailure(events, "USTU_CORP", Adapter, t.AddMinutes(-10))!;
        Assert.Equal(FailureStage.Certificate, f.Stage);
        Assert.Equal("0x800B0109", f.Code);
    }

    [Fact]
    public void Radio_failure_without_1x_start()
    {
        var t = At(19, 0);
        var events = new[] { new WlanEvent(8002, t.AddSeconds(-5), Adapter, "USTU_CORP", "60", 229396, null, null) };
        Assert.Equal(FailureStage.Radio, WlanEventInterpreter.LastFailure(events, "USTU_CORP", Adapter, t.AddMinutes(-10))!.Stage);
    }
}

/// <summary>Заглушка Native Wifi API: хранит профили в памяти, считает записи и подключения.</summary>
internal sealed class FakeWlan : IWlanApi
{
    public static readonly Guid Adapter = Guid.Parse("11111111-2222-3333-4444-555555555555");
    public Dictionary<string, string> Profiles { get; } = new();
    public Dictionary<Guid, Dictionary<string, string>> AdditionalProfiles { get; } = new();
    public WlanConnectionInfo? Connection { get; set; }
    public Dictionary<Guid, WlanConnectionInfo> AdditionalConnections { get; } = new();
    public List<WlanInterfaceInfo> AdditionalAdapters { get; } = [];
    public List<WlanNetworkInfo> Networks { get; } = [];
    public Dictionary<Guid, List<WlanNetworkInfo>> NetworksByAdapter { get; } = new();
    public Dictionary<Guid, int> NetworkErrorsByAdapter { get; } = new();
    public int SetProfileCalls { get; private set; }
    public int ConnectCalls { get; private set; }
    public List<Guid> ProfileReadAdapters { get; } = [];
    public List<(Guid Adapter, string Name)> ProfileReads { get; } = [];
    public List<Guid> SetProfileAdapters { get; } = [];
    public List<Guid> ConnectAdapters { get; } = [];
    public Func<string, string>? CorruptOnWrite { get; set; }
    public int? FailWithCode { get; set; }
    public int? ConnectFailCode { get; set; }
    public bool DenyQuery { get; set; }

    public int? InterfacesError { get; set; }
    public bool NoAdapter { get; set; }
    public Action? OnConnect { get; set; }
    public Action<Guid>? OnConnectAdapter { get; set; }

    public IReadOnlyList<WlanInterfaceInfo> GetInterfaces()
    {
        if (InterfacesError is { } e) throw new WlanException("WlanOpenHandle", e);
        if (NoAdapter) return [];
        var list = new List<WlanInterfaceInfo>
        {
            new(Adapter, "Fake", Connection?.State ?? WlanInterfaceState.Disconnected),
        };
        var seen = new HashSet<Guid> { Adapter };
        foreach (var extra in AdditionalAdapters)
        {
            if (seen.Add(extra.Id)) list.Add(extra);
        }
        foreach (var conn in AdditionalConnections)
        {
            if (seen.Add(conn.Key)) list.Add(new(conn.Key, "Fake", conn.Value.State));
        }
        return list;
    }

    public WlanConnectionInfo? GetCurrentConnection(Guid interfaceId) =>
        DenyQuery ? throw new WlanException("WlanQueryInterface", WlanException.AccessDenied)
        : interfaceId == Adapter ? Connection : AdditionalConnections.GetValueOrDefault(interfaceId);

    public IReadOnlyList<WlanNetworkInfo> GetVisibleNetworks(Guid interfaceId)
    {
        if (DenyQuery) throw new WlanException("WlanGetAvailableNetworkList", WlanException.AccessDenied);
        if (NetworkErrorsByAdapter.TryGetValue(interfaceId, out var code))
            throw new WlanException("WlanGetAvailableNetworkList", code);
        if (NetworksByAdapter.TryGetValue(interfaceId, out var byAdapter)) return byAdapter;
        return interfaceId == Adapter ? Networks : [];
    }

    public Dictionary<(Guid, string), ProfileScope> Scopes { get; } = new();
    public List<ProfileScope> Writes { get; } = [];
    public string? LastConnectedProfile { get; private set; }
    public int? ProfileReadError { get; set; }
    /// <summary>Вызывается перед чтением профиля: имя и номер чтения этого имени (с 1). Имитирует другую программу.</summary>
    public Action<string, int>? BeforeProfileRead { get; set; }

    public InstalledProfile? GetProfile(Guid interfaceId, string profileName)
    {
        ProfileReadAdapters.Add(interfaceId);
        ProfileReads.Add((interfaceId, profileName));
        BeforeProfileRead?.Invoke(profileName, ProfileReads.Count(r => r.Name == profileName));
        if (ProfileReadError is { } e) throw new WlanException("WlanGetProfile", e);
        var map = interfaceId == Adapter ? Profiles : AdditionalProfiles.GetValueOrDefault(interfaceId);
        return map?.GetValueOrDefault(profileName) is { } xml
            ? new(xml, Scopes.GetValueOrDefault((interfaceId, profileName))) : null;
    }

    /// <summary>Области, запись в которые запрещена (например, общий профиль без прав администратора).</summary>
    public HashSet<ProfileScope> DeniedScopes { get; } = [];
    /// <summary>Флаг overwrite каждой успешной записи.</summary>
    public List<bool> Overwrites { get; } = [];

    /// <summary>
    /// Поведение WlanSetProfile: имя уникально на интерфейсе для всех областей. Существующее имя
    /// без overwrite и запись в другую область дают ERROR_ALREADY_EXISTS; профиль групповой
    /// политики приложение перезаписать не может.
    /// </summary>
    public void SetProfile(Guid interfaceId, string profileXml, ProfileScope scope, bool overwrite)
    {
        SetProfileCalls++;
        SetProfileAdapters.Add(interfaceId);
        if (FailWithCode is { } c) throw new WlanException("WlanSetProfile", c);
        if (scope == ProfileScope.GroupPolicy) throw new ArgumentOutOfRangeException(nameof(scope));
        if (DeniedScopes.Contains(scope)) throw new WlanException("WlanSetProfile", WlanException.AccessDenied);
        var name = ProfileXmlReader.Parse(profileXml).ProfileName!;
        var map0 = interfaceId == Adapter ? Profiles : AdditionalProfiles.GetValueOrDefault(interfaceId);
        if (map0?.ContainsKey(name) == true)
        {
            var existing = Scopes.GetValueOrDefault((interfaceId, name));
            if (existing == ProfileScope.GroupPolicy) throw new WlanException("WlanSetProfile", WlanException.AccessDenied);
            if (!overwrite || existing != scope) throw new WlanException("WlanSetProfile", WlanException.AlreadyExists);
        }
        Overwrites.Add(overwrite);
        Writes.Add(scope);
        Scopes[(interfaceId, name)] = scope;
        var xml = CorruptOnWrite?.Invoke(profileXml) ?? profileXml;
        if (interfaceId == Adapter) Profiles[name] = xml;
        else
        {
            if (!AdditionalProfiles.TryGetValue(interfaceId, out var map))
            {
                map = new();
                AdditionalProfiles[interfaceId] = map;
            }
            map[name] = xml;
        }
    }

    public void Connect(Guid interfaceId, string profileName)
    {
        LastConnectedProfile = profileName;
        ConnectCalls++;
        ConnectAdapters.Add(interfaceId);
        if (ConnectFailCode is { } c) throw new WlanException("WlanConnect", c);
        OnConnect?.Invoke();
        OnConnectAdapter?.Invoke(interfaceId);
    }
}

public class ProfileServiceTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Auto_is_written_only_after_manual_verification_and_reverted_on_failure(bool failFirstWrite)
    {
        var target = Target.ForMode(true);
        var wlan = new FakeWlan();
        var writes = new List<string?>();
        wlan.CorruptOnWrite = xml =>
        {
            writes.Add(ProfileXmlReader.Parse(xml).ConnectionMode);
            return writes.Count == (failFirstWrite ? 1 : 2)
                ? xml.Replace("<DisablePrompt>true", "<DisablePrompt>false")
                : xml;
        };

        var result = new ProfileService(wlan).Apply(FakeWlan.Adapter, target);

        Assert.Equal(ApplyOutcome.AppliedButRejected, result.Outcome);
        string?[] expected = failFirstWrite ? ["manual"] : ["manual", "auto", "manual"];
        Assert.Equal(expected, writes);
        Assert.All(wlan.Writes, scope => Assert.Equal(ProfileScope.AllUsers, scope));
        var actual = wlan.Profiles[target.ProfileName];
        Assert.Equal("manual", ProfileXmlReader.Parse(actual).ConnectionMode);
        Assert.Equal(!failFirstWrite, ProfileVerifier.Verify(actual, target with { AutoConnect = false }).IsValid);
    }

    private static readonly ProfileTarget Target = ProfileTarget.UstuCorp("73D0BD937B246218D097D693B2954EE1FDB1919A");

    [Fact]
    public void Verified_shared_auto_profile_is_reused_without_touching_either_profile()
    {
        var wlan = new FakeWlan();
        var auto = Target.ForMode(true);
        var service = new ProfileService(wlan);
        wlan.Profiles[Target.ProfileName] = ProfileXmlBuilder.Build(Target);
        wlan.Profiles[auto.ProfileName] = ProfileXmlBuilder.Build(auto);
        wlan.Scopes[(FakeWlan.Adapter, auto.ProfileName)] = ProfileScope.AllUsers;
        Assert.Equal(ApplyOutcome.AlreadyUpToDate, service.Apply(FakeWlan.Adapter, auto).Outcome);
        Assert.Equal(0, wlan.SetProfileCalls);
        Assert.Equal(2, wlan.Profiles.Count);
    }

    [Theory]
    [InlineData(true, ProfileScope.CurrentUser)]
    [InlineData(false, ProfileScope.AllUsers)]
    [InlineData(true, ProfileScope.GroupPolicy)]
    public void Matching_xml_in_the_wrong_scope_is_never_replaced(bool automatic, ProfileScope scope)
    {
        var wlan = new FakeWlan();
        var target = Target.ForMode(automatic);
        wlan.Profiles[target.ProfileName] = ProfileXmlBuilder.Build(target);
        wlan.Scopes[(FakeWlan.Adapter, target.ProfileName)] = scope;
        var result = new ProfileService(wlan).Apply(FakeWlan.Adapter, target);
        Assert.Equal(ApplyOutcome.NotApplied, result.Outcome);
        Assert.NotNull(result.Status.Conflict);
        Assert.Equal(0, wlan.SetProfileCalls);
    }

    [Fact]
    public void Absent_profile_is_written_reread_and_verified()
    {
        var wlan = new FakeWlan();
        var r = new ProfileService(wlan).Apply(FakeWlan.Adapter, Target);
        Assert.Equal(ApplyOutcome.AppliedAndVerified, r.Outcome);
        Assert.True(r.ProfileWasWritten);
        Assert.Equal(1, wlan.SetProfileCalls);
        Assert.Equal(0, wlan.ConnectCalls);
    }

    [Fact]
    public void Second_run_with_actual_profile_does_not_write_again()
    {
        var wlan = new FakeWlan();
        var svc = new ProfileService(wlan);
        svc.Apply(FakeWlan.Adapter, Target);
        var r = svc.Apply(FakeWlan.Adapter, Target);
        Assert.Equal(ApplyOutcome.AlreadyUpToDate, r.Outcome);
        Assert.False(r.ProfileWasWritten);
        Assert.Equal(1, wlan.SetProfileCalls);
        Assert.Single(wlan.Profiles);
    }

    [Fact]
    public void Different_profile_is_replaced()
    {
        var wlan = new FakeWlan();
        wlan.Profiles["USTU_CORP"] = ProfileXmlBuilder.Build(Target).Replace("<DisablePrompt>true", "<DisablePrompt>false");
        var svc = new ProfileService(wlan);
        Assert.Equal(ProfileState.Different, svc.Inspect(FakeWlan.Adapter, Target).State);
        Assert.Equal(ApplyOutcome.AppliedAndVerified, svc.Apply(FakeWlan.Adapter, Target).Outcome);
    }

    [Fact]
    public void Profile_damaged_on_write_is_reported_as_written_but_rejected()
    {
        var wlan = new FakeWlan { CorruptOnWrite = x => x.Replace("<DisablePrompt>true", "<DisablePrompt>false") };
        var r = new ProfileService(wlan).Apply(FakeWlan.Adapter, Target);
        Assert.Equal(ApplyOutcome.AppliedButRejected, r.Outcome);
        Assert.True(r.ProfileWasWritten);
        Assert.Contains(r.Status.Verification!.Mismatches, m => m.Parameter.Contains("DisablePrompt"));
    }

    [Fact]
    public void Write_error_is_reported_as_not_applied()
    {
        var wlan = new FakeWlan { FailWithCode = WlanException.AccessDenied };
        var r = new ProfileService(wlan).Apply(FakeWlan.Adapter, Target);
        Assert.Equal(ApplyOutcome.NotApplied, r.Outcome);
        Assert.False(r.ProfileWasWritten);
        Assert.Contains("доступа", r.Error);
    }

    [Fact]
    public void Read_error_before_write_is_reported_as_not_applied()
    {
        var wlan = new ThrowingReadWlan();
        var r = new ProfileService(wlan).Apply(FakeWlan.Adapter, Target);
        Assert.Equal(ApplyOutcome.NotApplied, r.Outcome);
        Assert.False(r.ProfileWasWritten);
        Assert.Equal(0, wlan.SetProfileCalls);
    }

    private static string Auto(string name = ProfileTarget.AutoProfileName) =>
        ProfileXmlBuilder.Build(Target.ForMode(true) with { ProfileName = name });

    [Fact]
    public void Make_manual_changes_only_connection_mode_in_the_same_scope()
    {
        var wlan = new FakeWlan();
        var xml = Auto();
        wlan.Profiles[ProfileTarget.AutoProfileName] = xml;
        wlan.Scopes[(FakeWlan.Adapter, ProfileTarget.AutoProfileName)] = ProfileScope.AllUsers;

        var result = new ProfileService(wlan).MakeManual(FakeWlan.Adapter, ProfileTarget.AutoProfileName, ProfileScope.AllUsers);

        Assert.Equal(ModeChangeOutcome.Changed, result.Outcome);
        Assert.True(result.IsManualNow);
        Assert.Equal(ProfileXmlEditor.WithConnectionMode(xml, automatic: false), wlan.Profiles[ProfileTarget.AutoProfileName]);
        Assert.Equal([ProfileScope.AllUsers], wlan.Writes);
        Assert.Equal([true], wlan.Overwrites);
    }

    [Fact]
    public void Make_manual_on_manual_profile_writes_nothing()
    {
        var wlan = new FakeWlan();
        wlan.Profiles[ProfileTarget.UstuSsid] = ProfileXmlBuilder.Build(Target);
        var result = new ProfileService(wlan).MakeManual(FakeWlan.Adapter, ProfileTarget.UstuSsid, ProfileScope.CurrentUser);
        Assert.Equal(ModeChangeOutcome.AlreadyManual, result.Outcome);
        Assert.Equal(0, wlan.SetProfileCalls);
    }

    [Theory]
    [InlineData(ProfileScope.GroupPolicy)] // профиль групповой политики
    [InlineData(ProfileScope.AllUsers)]    // USTU_CORP, созданный Windows для всех пользователей
    public void Make_manual_does_not_touch_profile_in_another_scope(ProfileScope installed)
    {
        var wlan = new FakeWlan();
        var xml = Auto(ProfileTarget.UstuSsid);
        wlan.Profiles[ProfileTarget.UstuSsid] = xml;
        wlan.Scopes[(FakeWlan.Adapter, ProfileTarget.UstuSsid)] = installed;

        var result = new ProfileService(wlan).MakeManual(FakeWlan.Adapter, ProfileTarget.UstuSsid, ProfileScope.CurrentUser);

        Assert.Equal(ModeChangeOutcome.NotManaged, result.Outcome);
        Assert.Equal(0, wlan.SetProfileCalls);
        Assert.Equal(xml, wlan.Profiles[ProfileTarget.UstuSsid]);
        Assert.NotNull(result.Error);
    }

    [Fact]
    public void Make_manual_does_not_touch_profile_of_another_network()
    {
        var wlan = new FakeWlan();
        var xml = ProfileXmlBuilder.Build(Target.ForMode(true) with { Ssid = "HOME" });
        wlan.Profiles[ProfileTarget.AutoProfileName] = xml;
        wlan.Scopes[(FakeWlan.Adapter, ProfileTarget.AutoProfileName)] = ProfileScope.AllUsers;

        var result = new ProfileService(wlan).MakeManual(FakeWlan.Adapter, ProfileTarget.AutoProfileName, ProfileScope.AllUsers);

        Assert.Equal(ModeChangeOutcome.NotManaged, result.Outcome);
        Assert.Equal(xml, wlan.Profiles[ProfileTarget.AutoProfileName]);
    }

    [Fact]
    public void Make_manual_reports_denied_write()
    {
        var wlan = new FakeWlan();
        wlan.Profiles[ProfileTarget.AutoProfileName] = Auto();
        wlan.Scopes[(FakeWlan.Adapter, ProfileTarget.AutoProfileName)] = ProfileScope.AllUsers;
        wlan.DeniedScopes.Add(ProfileScope.AllUsers);
        var result = new ProfileService(wlan).MakeManual(FakeWlan.Adapter, ProfileTarget.AutoProfileName, ProfileScope.AllUsers);
        Assert.Equal(ModeChangeOutcome.NotApplied, result.Outcome);
        Assert.False(result.ProfileWasWritten);
    }

    [Fact]
    public void Make_manual_does_not_overwrite_a_change_made_between_reads()
    {
        var wlan = new FakeWlan();
        var auto = Target.ForMode(true) with { ProfileName = ProfileTarget.AutoProfileName };
        wlan.Profiles[auto.ProfileName] = ProfileXmlBuilder.Build(auto);
        wlan.Scopes[(FakeWlan.Adapter, auto.ProfileName)] = ProfileScope.AllUsers;
        var other = ProfileXmlBuilder.Build(ProfileTarget.UstuCorp("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA").ForMode(true));
        // Другая программа меняет профиль после первого чтения мастера.
        wlan.BeforeProfileRead = (name, n) => { if (name == auto.ProfileName && n == 2) wlan.Profiles[name] = other; };

        var r = new ProfileService(wlan).MakeManual(FakeWlan.Adapter, auto.ProfileName, ProfileScope.AllUsers);

        Assert.Equal(ModeChangeOutcome.NotApplied, r.Outcome);
        Assert.Contains("изменился во время операции", r.Error);
        Assert.Equal(other, wlan.Profiles[auto.ProfileName]);
        Assert.Equal(0, wlan.SetProfileCalls);
    }

    [Fact]
    public void Make_manual_reports_profile_that_differs_in_more_than_mode_after_write()
    {
        var wlan = new FakeWlan();
        wlan.Profiles["USTU_CORP"] = ProfileXmlBuilder.Build(Target with { AutoConnect = true });
        wlan.Scopes[(FakeWlan.Adapter, "USTU_CORP")] = ProfileScope.CurrentUser;
        wlan.CorruptOnWrite = xml => xml.Replace("<DisablePrompt>true", "<DisablePrompt>false");

        var r = new ProfileService(wlan).MakeManual(FakeWlan.Adapter, "USTU_CORP", ProfileScope.CurrentUser);

        Assert.Equal(ModeChangeOutcome.ChangedButRejected, r.Outcome);
        Assert.Contains("отличается не только режимом", r.Error);
        Assert.Null(r.Version);
    }

    [Fact]
    public void Rollback_does_not_overwrite_an_unknown_pin_written_before_the_control_read()
    {
        // Мастер записал auto, до контрольного чтения другая программа поставила неизвестный отпечаток.
        var wlan = new FakeWlan();
        var shared = Target.ForMode(true);
        var foreign = ProfileXmlBuilder.Build(ProfileTarget.UstuCorp("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA").ForMode(true));
        var replaced = false;
        wlan.BeforeProfileRead = (name, _) =>
        {
            if (name != shared.ProfileName || wlan.SetProfileCalls != 2 || replaced) return;
            Assert.Equal("auto", ProfileXmlReader.Parse(wlan.Profiles[name]).ConnectionMode);
            wlan.Profiles[name] = foreign;
            replaced = true;
        };

        var r = new ProfileService(wlan).Apply(FakeWlan.Adapter, shared, [Target.ServerThumbprint]);

        Assert.True(replaced);
        Assert.Equal(ApplyOutcome.AppliedButRejected, r.Outcome);
        Assert.Contains("другая программа", r.Error);
        Assert.Equal(2, wlan.SetProfileCalls);
        Assert.Equal(foreign, wlan.Profiles[shared.ProfileName]);
        Assert.Null(r.VerifiedVersion);
    }

    [Fact]
    public void Rollback_does_not_overwrite_a_profile_switched_to_another_network_after_auto_write()
    {
        var wlan = new FakeWlan();
        var shared = Target.ForMode(true);
        var other = ProfileXmlBuilder.Build(shared with { Ssid = "HOME_NET" });
        var replaced = false;
        wlan.BeforeProfileRead = (name, _) =>
        {
            if (name != shared.ProfileName || wlan.SetProfileCalls != 2 || replaced) return;
            wlan.Profiles[name] = other;
            replaced = true;
        };

        var r = new ProfileService(wlan).Apply(FakeWlan.Adapter, shared, [Target.ServerThumbprint]);

        Assert.True(replaced);
        Assert.Equal(ApplyOutcome.AppliedButRejected, r.Outcome);
        Assert.Contains("другая программа", r.Error);
        Assert.Equal(2, wlan.SetProfileCalls);
        Assert.Equal(other, wlan.Profiles[shared.ProfileName]);
    }

    [Fact]
    public void Rollback_rereads_the_profile_right_before_writing()
    {
        // Контрольное чтение показало отказ сверки без чужого отпечатка, а перед записью отката профиль снова изменился.
        var wlan = new FakeWlan();
        var shared = Target.ForMode(true);
        wlan.CorruptOnWrite = xml => wlan.SetProfileCalls == 2 ? xml.Replace("<DisablePrompt>true", "<DisablePrompt>false") : xml;
        var changed = ProfileXmlBuilder.Build(shared).Replace("<DisablePrompt>true", "<DisablePrompt>false").Replace("<autoSwitch>false", "<autoSwitch>true");
        var readsAfterAuto = 0;
        wlan.BeforeProfileRead = (name, _) =>
        {
            if (name != shared.ProfileName || wlan.SetProfileCalls != 2) return;
            if (++readsAfterAuto == 2) wlan.Profiles[name] = changed;
        };

        var r = new ProfileService(wlan).Apply(FakeWlan.Adapter, shared, [Target.ServerThumbprint]);

        Assert.Equal(2, readsAfterAuto);
        Assert.Equal(ApplyOutcome.AppliedButRejected, r.Outcome);
        Assert.Contains("изменился во время операции", r.Error);
        Assert.Equal(2, wlan.SetProfileCalls);
        Assert.Equal(changed, wlan.Profiles[shared.ProfileName]);
    }

    [Fact]
    public void Make_manual_ignores_mac_randomization_seed_changed_by_windows()
    {
        // Windows сама меняет randomizationSeed; это не повод считать профиль изменённым другой программой.
        var wlan = new FakeWlan();
        const string mac = "<MacRandomization xmlns=\"http://www.microsoft.com/networking/WLAN/profile/v3\"><enableRandomization>true</enableRandomization><randomizationSeed>{0}</randomizationSeed></MacRandomization>";
        wlan.Profiles["USTU_CORP"] = ProfileXmlBuilder.Build(Target with { AutoConnect = true })
            .Replace("</WLANProfile>", string.Format(mac, "111") + "</WLANProfile>");
        wlan.Scopes[(FakeWlan.Adapter, "USTU_CORP")] = ProfileScope.CurrentUser;
        wlan.CorruptOnWrite = xml => xml.Replace(">111<", ">222<");

        var r = new ProfileService(wlan).MakeManual(FakeWlan.Adapter, "USTU_CORP", ProfileScope.CurrentUser);

        Assert.Equal(ModeChangeOutcome.Changed, r.Outcome);
        Assert.Contains(">222<", wlan.Profiles["USTU_CORP"]);
    }

    [Fact]
    public void Personal_profile_name_taken_by_another_network_is_not_overwritten()
    {
        // Личный профиль USTU_CORP, но сеть другая.
        var wlan = new FakeWlan();
        var other = ProfileXmlBuilder.Build(Target with { Ssid = "HOME_NET" });
        wlan.Profiles[Target.ProfileName] = other;
        wlan.Scopes[(FakeWlan.Adapter, Target.ProfileName)] = ProfileScope.CurrentUser;
        var service = new ProfileService(wlan);

        var status = service.Inspect(FakeWlan.Adapter, Target);
        var r = service.Apply(FakeWlan.Adapter, Target);

        Assert.Contains("другой сети", status.Conflict);
        Assert.Equal(ApplyOutcome.NotApplied, r.Outcome);
        Assert.Equal(0, wlan.SetProfileCalls);
        Assert.Equal(other, wlan.Profiles[Target.ProfileName]);
    }

    [Fact]
    public void Make_manual_rejects_a_change_outside_eap_settings_such_as_non_broadcast()
    {
        // Поля вне разобранного снимка (nonBroadcast) тоже должны совпасть.
        var wlan = new FakeWlan();
        wlan.Profiles["USTU_CORP"] = ProfileXmlBuilder.Build(Target with { AutoConnect = true });
        wlan.Scopes[(FakeWlan.Adapter, "USTU_CORP")] = ProfileScope.CurrentUser;
        wlan.CorruptOnWrite = xml =>
        {
            Assert.Equal(1, CountOf(xml, "</SSID>"));
            return xml.Replace("</SSID>", "</SSID><nonBroadcast>true</nonBroadcast>");
        };

        var r = new ProfileService(wlan).MakeManual(FakeWlan.Adapter, "USTU_CORP", ProfileScope.CurrentUser);

        Assert.Equal(ModeChangeOutcome.ChangedButRejected, r.Outcome);
        Assert.Contains("отличается не только режимом", r.Error);
        Assert.Null(r.Version);
    }

    [Fact]
    public void Make_manual_accepts_eap_config_rewritten_by_windows()
    {
        // XML, экспортированные из Windows: после смены режима в параметрах Wi-Fi Windows переписала EAPConfig (префиксы, форматирование,
        // регистр отпечатка), остальное сохранила. Имя профиля в фикстурах заменено на USTU_CORP-Auto.
        static string Fixture(string name) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", name));
        var wlan = new FakeWlan();
        var auto = Fixture("windows-shared-auto.xml");
        var manual = Fixture("windows-shared-manual-after-ui.xml");
        wlan.Profiles[ProfileTarget.AutoProfileName] = auto;
        wlan.Scopes[(FakeWlan.Adapter, ProfileTarget.AutoProfileName)] = ProfileScope.AllUsers;
        wlan.CorruptOnWrite = _ => manual;

        var r = new ProfileService(wlan).MakeManual(FakeWlan.Adapter, ProfileTarget.AutoProfileName, ProfileScope.AllUsers);

        Assert.Equal(ModeChangeOutcome.Changed, r.Outcome);
        Assert.Equal(ProfileService.Version(manual), r.Version);
    }

    private static int CountOf(string text, string part) => (text.Length - text.Replace(part, "").Length) / part.Length;

    [Fact]
    public void Make_manual_reports_versions_and_accepts_windows_formatting_of_the_pin()
    {
        var wlan = new FakeWlan();
        var before = ProfileXmlBuilder.Build(Target with { AutoConnect = true });
        wlan.Profiles["USTU_CORP"] = before;
        wlan.Scopes[(FakeWlan.Adapter, "USTU_CORP")] = ProfileScope.CurrentUser;
        // Windows отдаёт отпечаток строчными буквами (наблюдалось после netsh).
        wlan.CorruptOnWrite = xml => xml.Replace("73 D0 BD 93 7B 24 62 18 D0 97 D6 93 B2 95 4E E1 FD B1 91 9A",
            "73 d0 bd 93 7b 24 62 18 d0 97 d6 93 b2 95 4e e1 fd b1 91 9a");

        var r = new ProfileService(wlan).MakeManual(FakeWlan.Adapter, "USTU_CORP", ProfileScope.CurrentUser);

        Assert.Equal(ModeChangeOutcome.Changed, r.Outcome);
        Assert.Equal(ProfileService.Version(before), r.PreviousVersion);
        Assert.Equal(ProfileService.Version(wlan.Profiles["USTU_CORP"]), r.Version);
        Assert.NotEqual(r.PreviousVersion, r.Version);
    }

    [Fact]
    public void Overwrite_flag_follows_profile_existence()
    {
        var wlan = new FakeWlan();
        var service = new ProfileService(wlan);
        Assert.Equal(ApplyOutcome.AppliedAndVerified, service.Apply(FakeWlan.Adapter, Target).Outcome);
        Assert.Equal(ApplyOutcome.AppliedAndVerified,
            service.Apply(FakeWlan.Adapter, ProfileTarget.UstuCorp("1234567890ABCDEF1234567890ABCDEF12345678")).Outcome);
        Assert.Equal([false, true], wlan.Overwrites);
    }

    [Fact]
    public void Apply_does_not_replace_profile_with_unknown_pin_when_pins_are_restricted()
    {
        var wlan = new FakeWlan();
        var foreign = ProfileTarget.UstuCorp("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA").ForMode(true);
        var xml = ProfileXmlBuilder.Build(foreign);
        wlan.Profiles[foreign.ProfileName] = xml;
        wlan.Scopes[(FakeWlan.Adapter, foreign.ProfileName)] = ProfileScope.AllUsers;

        var result = new ProfileService(wlan).Apply(FakeWlan.Adapter, Target.ForMode(true), [Target.ServerThumbprint]);

        Assert.Equal(ApplyOutcome.NotApplied, result.Outcome);
        Assert.Contains("не перезаписывает такой профиль", result.Error);
        Assert.Contains("снимите флажок автоподключения", result.Error);
        Assert.DoesNotContain("Импортируйте актуальный сертификат", result.Error);
        Assert.Equal(xml, wlan.Profiles[foreign.ProfileName]);
    }

    [Fact]
    public void All_users_profile_conflict_has_clear_message() =>
        Assert.Contains("для всех пользователей", new WlanException("WlanSetProfile", WlanException.AlreadyExists).Message);

    private sealed class ThrowingReadWlan : IWlanApi
    {
        public int SetProfileCalls { get; private set; }
        public IReadOnlyList<WlanInterfaceInfo> GetInterfaces() => [];
        public WlanConnectionInfo? GetCurrentConnection(Guid interfaceId) => null;
        public IReadOnlyList<WlanNetworkInfo> GetVisibleNetworks(Guid interfaceId) => [];
        public InstalledProfile? GetProfile(Guid interfaceId, string profileName) => throw new WlanException("WlanGetProfile", WlanException.ServiceNotActive);
        public void SetProfile(Guid interfaceId, string profileXml, ProfileScope scope, bool overwrite) => SetProfileCalls++;
        public void Connect(Guid interfaceId, string profileName) { }
    }

    [Fact]
    public void Profile_version_ignores_formatting()
    {
        var xml = ProfileXmlBuilder.Build(Target);
        var compact = System.Xml.Linq.XDocument.Parse(xml).Root!.ToString(System.Xml.Linq.SaveOptions.DisableFormatting);
        Assert.Equal(ProfileService.Version(xml), ProfileService.Version(compact));
        Assert.NotEqual(ProfileService.Version(xml), ProfileService.Version(xml.Replace("wifi.ulstu.ru", "wifi.ustu")));
    }
}

internal sealed class FakeEvents(IReadOnlyList<WlanEvent> events, DateTimeOffset? oldest) : IWlanEventSource
{
    public IReadOnlyList<WlanEvent> Read(DateTimeOffset since) => events.Where(e => e.Time >= since).ToList();
    public DateTimeOffset? OldestEventTime() => oldest;
}

internal sealed class FakeIp(bool? value) : IIpConfigProbe
{
    public bool? HasWorkingIpv4(Guid interfaceId) => value;
}

internal sealed class FixedClock(DateTimeOffset now) : TimeProvider
{
    public override DateTimeOffset GetUtcNow() => now.ToUniversalTime();
}

public class ObservationCollectorTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 10, 12, 0, 0, TimeSpan.FromHours(4));
    private static readonly Guid A = FakeWlan.Adapter;
    private static readonly ProfileTarget Target = ProfileTarget.UstuCorp("73D0BD937B246218D097D693B2954EE1FDB1919A");

    private static WlanEvent Ev(int id, int secondsAgo, string conn, long? reason = null, long? error = null, long? eap = null) =>
        new(id, Now.AddSeconds(-secondsAgo), A, "USTU_CORP", conn, reason, error, eap);

    private static ObservationReport Collect(FakeWlan wlan, IReadOnlyList<WlanEvent> events, bool? ip = true, string? lastVersion = null) =>
        new ObservationCollector(wlan, new FakeEvents(events, Now.AddDays(-1)), new FakeIp(ip), new FixedClock(Now))
            .Collect(A, "USTU_CORP", new ProfileReference("USTU_CORP", lastVersion));

    [Fact]
    public void Primary_failure_before_a_pending_attempt_is_kept_in_the_report()
    {
        var wlan = new FakeWlan();
        wlan.Networks.Add(new("USTU_CORP", 60, "USTU_CORP", false));
        List<WlanEvent> ev = [Ev(12011, 60, "1"), Ev(12012, 59, "1"), Ev(12011, 30, "1"),
            Ev(12013, 29, "1", 0x50005, 0x80090326, 0x80090326), Ev(8003, 28, "1", 0), Ev(12011, 20, "2")];
        var r = Collect(wlan, ev);
        Assert.Equal("0x80090326", r.Failure!.Code);
        Assert.True(r.Failure.Pending);

        // Незавершённая попытка без предшествующего отказа по-прежнему не считается отказом.
        Assert.Null(Collect(wlan, [Ev(12011, 20, "3")]).Failure);
    }

    [Fact]
    public void Tz_example_observations_are_collected()
    {
        // Сигнал 42 % из списка сетей, 4 обрыва за 10 минут, затем отказ EAP 0x80420015.
        var wlan = new FakeWlan();
        wlan.Networks.Add(new("USTU_CORP", 42, "USTU_CORP", false));
        var ev = new List<WlanEvent>();
        for (var i = 0; i < 4; i++) { ev.Add(Ev(8001, 540 - i * 100, $"{i}")); ev.Add(Ev(8003, 500 - i * 100, $"{i}", 0)); }
        ev.Add(Ev(12011, 30, "9"));
        ev.Add(Ev(12013, 20, "9", 0x50005, 0x80420015, 0x80420015));
        ev.Add(Ev(8002, 19, "9", 163851));

        var r = Collect(wlan, ev);
        Assert.Equal(new ObservationSet(42, 4, FailureStage.EapUnspecified, null, false) { ProfileComparison = ProfileComparison.NoReference }, r.Observations);
        Assert.Equal("0x80420015", r.Failure!.Code);

        var d = new FuzzyInferenceEngine(JsonRuleRepository.Default()).Rank(r.Observations);
        Assert.Equal(DiagnosticCheck.Radio, d.First!.Check);
        Assert.Equal(0.60, d.First.Score, 9);
    }

    [Fact]
    public void Connected_without_ip_gives_ip_stage()
    {
        var wlan = new FakeWlan { Connection = new("USTU_CORP", "USTU_CORP", 75, WlanInterfaceState.Connected) };
        var r = Collect(wlan, [Ev(8001, 120, "1")], ip: false);
        Assert.Equal(new ObservationSet(75, 0, FailureStage.IpConfig, false, false) { ProfileComparison = ProfileComparison.NoReference }, r.Observations);
    }

    [Fact]
    public void Connected_with_ip_has_no_failure_stage()
    {
        var wlan = new FakeWlan { Connection = new("USTU_CORP", "USTU_CORP", 75, WlanInterfaceState.Connected) };
        var r = Collect(wlan, [Ev(8001, 120, "1")], ip: true);
        Assert.Null(r.Observations.Stage);
        Assert.True(r.Observations.HasIpConfig);
    }

    [Fact]
    public void Connection_to_other_network_does_not_give_signal()
    {
        var wlan = new FakeWlan { Connection = new("HOME", "HOME", 90, WlanInterfaceState.Connected) };
        var r = Collect(wlan, []);
        Assert.Null(r.Observations.SignalQuality);
        Assert.Null(r.Observations.HasIpConfig);
        Assert.Contains(r.Notes, n => n.Contains("не видна"));
    }

    [Fact]
    public void Access_denied_leaves_signal_unknown_with_explanation()
    {
        var r = Collect(new FakeWlan { DenyQuery = true }, []);
        Assert.Null(r.Observations.SignalQuality);
        Assert.Contains(r.Notes, n => n.Contains("местоположения"));
    }

    [Fact]
    public void Verified_version_of_one_profile_does_not_mark_the_other_profile_changed()
    {
        // P2-2: обе версии проверены мастером, Windows подключена через общий профиль.
        var wlan = new FakeWlan();
        var personal = ProfileXmlBuilder.Build(Target);
        var shared = ProfileXmlBuilder.Build(Target.ForMode(true));
        wlan.Profiles[Target.ProfileName] = personal;
        wlan.Profiles[ProfileTarget.AutoProfileName] = shared;
        var collector = new ObservationCollector(wlan, new FakeEvents([], Now.AddDays(-1)), new FakeIp(true), new FixedClock(Now));
        ProfileReference Shared() => new(ProfileTarget.AutoProfileName, ProfileService.Version(shared));

        Assert.False(collector.Collect(A, "USTU_CORP", Shared()).Observations.ProfileChanged);
        Assert.False(collector.Collect(A, "USTU_CORP", new(Target.ProfileName, ProfileService.Version(personal))).Observations.ProfileChanged);

        wlan.Profiles[ProfileTarget.AutoProfileName] = shared.Replace("wifi.ulstu.ru", "evil.example");
        Assert.True(collector.Collect(A, "USTU_CORP", Shared()).Observations.ProfileChanged);
    }

    [Fact]
    public void Profile_comparison_separates_missing_reference_read_errors_and_confirmed_changes()
    {
        var wlan = new FakeWlan();
        var xml = ProfileXmlBuilder.Build(Target);
        wlan.Profiles[Target.ProfileName] = xml;
        var version = ProfileService.Version(xml);
        var collector = new ObservationCollector(wlan, new FakeEvents([], Now.AddDays(-1)), new FakeIp(true), new FixedClock(Now));
        ObservationSet Check(ProfileReference p) => collector.Collect(A, "USTU_CORP", p).Observations;

        Assert.Equal(ProfileComparison.Matches, Check(new(Target.ProfileName, version)).ProfileComparison);
        var changed = Check(new(Target.ProfileName, "0123456789ABCDEF"));
        Assert.Equal(ProfileComparison.Changed, changed.ProfileComparison);
        Assert.True(changed.ProfileChanged);

        // Без эталона, без имени и при ошибке журнала изменение не утверждается.
        foreach (var (reference, expected) in new (ProfileReference, ProfileComparison)[]
        {
            (new(Target.ProfileName, null), ProfileComparison.NoReference),
            (new(null, version), ProfileComparison.ActiveUnknown),
            (new(Target.ProfileName, null, "database is locked"), ProfileComparison.ReferenceUnreadable),
        })
        {
            var o = Check(reference);
            Assert.Equal(expected, o.ProfileComparison);
            Assert.False(o.ProfileChanged);
            Assert.False(o.ProfileChangeKnown);
        }

        // Удалённый проверенный профиль: изменение подтверждено. Без эталона удаление ничего не значит.
        var missing = Check(new(ProfileTarget.AutoProfileName, version));
        Assert.Equal(ProfileComparison.Missing, missing.ProfileComparison);
        Assert.True(missing.ProfileChanged);
        Assert.Equal(ProfileComparison.NoReference, Check(new(ProfileTarget.AutoProfileName, null)).ProfileComparison);

        // Профиль не прочитан: это не изменение и не совпадение.
        wlan.BeforeProfileRead = (_, _) => throw new WlanException("WlanGetProfile", WlanException.AccessDenied);
        var unreadable = collector.Collect(A, "USTU_CORP", new(Target.ProfileName, version));
        Assert.Equal(ProfileComparison.ProfileUnreadable, unreadable.Observations.ProfileComparison);
        Assert.False(unreadable.Observations.ProfileChanged);
        Assert.Contains(unreadable.Notes, n => n.Contains("не прочитан"));
    }

    [Fact]
    public void Profile_change_detected_against_last_verified_version()
    {
        var wlan = new FakeWlan();
        wlan.Profiles["USTU_CORP"] = ProfileXmlBuilder.Build(Target);
        var verified = ProfileService.Version(wlan.Profiles["USTU_CORP"]);
        Assert.False(Collect(wlan, [], lastVersion: verified).Observations.ProfileChanged);

        wlan.Profiles["USTU_CORP"] = wlan.Profiles["USTU_CORP"].Replace("<DisablePrompt>true", "<DisablePrompt>false");
        Assert.True(Collect(wlan, [], lastVersion: verified).Observations.ProfileChanged);
    }

    [Fact]
    public void Removed_profile_counts_as_changed()
    {
        Assert.True(Collect(new FakeWlan(), [], lastVersion: "ABCDEF0123456789").Observations.ProfileChanged);
    }

    [Fact]
    public void Collector_never_writes_to_system()
    {
        var wlan = new FakeWlan();
        Collect(wlan, []);
        Assert.Equal(0, wlan.SetProfileCalls);
        Assert.Equal(0, wlan.ConnectCalls);
    }
}
