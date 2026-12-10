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

    private static readonly IReadOnlyList<WlanEvent> Events =
    [
        Event(12011, At(14, 21), "1"),
        Event(8002, At(14, 22), "1", reason: 229377),
        Event(12013, At(15, 11), "2", error: 0x80090325),
        Event(12013, At(15, 13), "3", error: 0x80420015),
        Event(8001, At(15, 30), "4"),
        Event(12011, At(16, 5), "4"),
        Event(12012, At(16, 6), "4"),
        Event(8003, At(16, 42), "4", reason: 2),
        Event(12013, At(16, 45), "5", error: 0x80090325),
        Event(8001, At(16, 47), "6"),
    ];

    private static WlanEvent Event(int id, DateTimeOffset time, string connectionId, long? reason = null, long? error = null) =>
        new(id, time, Adapter, "USTU_CORP", connectionId, reason, error, null);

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
        // Окно 16:00-16:10 сессии 4: только 12011/12012, связь установлена раньше.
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

    public int? ProfileReadError { get; set; }
    public string? GetProfileXml(Guid interfaceId, string profileName)
    {
        ProfileReadAdapters.Add(interfaceId);
        if (ProfileReadError is { } e) throw new WlanException("WlanGetProfile", e);
        var map = interfaceId == Adapter ? Profiles : AdditionalProfiles.GetValueOrDefault(interfaceId);
        return map?.GetValueOrDefault(profileName);
    }

    public void SetProfile(Guid interfaceId, string profileXml)
    {
        SetProfileCalls++;
        SetProfileAdapters.Add(interfaceId);
        if (FailWithCode is { } c) throw new WlanException("WlanSetProfile", c);
        var name = ProfileXmlReader.Parse(profileXml).ProfileName!;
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
        var target = Target with { AutoConnect = true };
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
        var actual = wlan.Profiles[target.ProfileName];
        Assert.Equal("manual", ProfileXmlReader.Parse(actual).ConnectionMode);
        Assert.Equal(!failFirstWrite, ProfileVerifier.Verify(actual, target with { AutoConnect = false }).IsValid);
    }

    private static readonly ProfileTarget Target = ProfileTarget.UstuCorp("73D0BD937B246218D097D693B2954EE1FDB1919A");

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

    [Fact]
    public void All_users_profile_conflict_has_clear_message() =>
        Assert.Contains("для всех пользователей", new WlanException("WlanSetProfile", WlanException.AlreadyExists).Message);

    private sealed class ThrowingReadWlan : IWlanApi
    {
        public int SetProfileCalls { get; private set; }
        public IReadOnlyList<WlanInterfaceInfo> GetInterfaces() => [];
        public WlanConnectionInfo? GetCurrentConnection(Guid interfaceId) => null;
        public IReadOnlyList<WlanNetworkInfo> GetVisibleNetworks(Guid interfaceId) => [];
        public string? GetProfileXml(Guid interfaceId, string profileName) => throw new WlanException("WlanGetProfile", WlanException.ServiceNotActive);
        public void SetProfile(Guid interfaceId, string profileXml) => SetProfileCalls++;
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
            .Collect(A, "USTU_CORP", "USTU_CORP", lastVersion);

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
        Assert.Equal(new ObservationSet(42, 4, FailureStage.EapUnspecified, null, false), r.Observations);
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
        Assert.Equal(new ObservationSet(75, 0, FailureStage.IpConfig, false, false), r.Observations);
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
