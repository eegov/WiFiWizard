using System.Diagnostics;
using Microsoft.Data.Sqlite;
using WifiWizard.Core.Diagnosis;
using WifiWizard.Core.Journal;
using WifiWizard.Core.Profile;
using WifiWizard.Core.Trust;
using WifiWizard.Core.Wizard;
using WifiWizard.Core.Wlan;
using WifiWizard.Windows;
using Xunit;

namespace WifiWizard.Windows.Tests;

public sealed class SqliteAttemptLogTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"wifiwizard-test-{Guid.NewGuid():N}.db");
    private static readonly RuleBase Rules = JsonRuleRepository.Default().Load();
    private static readonly Guid Adapter = Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee");

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        File.Delete(_path);
    }

    [Fact]
    public void Diagnosed_attempt_round_trips_with_observations_activations_and_recommendations()
    {
        var obs = new ObservationSet(42, 4, FailureStage.EapUnspecified, null, false);
        var diagnosis = new FuzzyInferenceEngine(JsonRuleRepository.Default()).Rank(obs);
        using var log = new SqliteAttemptLog(_path, Rules);
        var id = log.Append(new AttemptRecord(DateTimeOffset.Now, "USTU_CORP", Adapter, "0011223344556677", false,
            AttemptResult.Failed, "0x80420015", "Отказ EAP без указания причины", obs, diagnosis));

        var a = Assert.Single(log.Recent(10));
        Assert.Equal(id, a.Id);
        Assert.Equal(AttemptResult.Failed, a.Result);
        Assert.Equal("0x80420015", a.FailureCode);
        Assert.Equal(5, a.Observations.Count);
        Assert.Contains(a.Observations, o => o is { FeatureCode: "ip", IsKnown: false, Value: null });
        Assert.Contains(a.Observations, o => o is { FeatureCode: "signal", IsKnown: true, Value: "42" });
        Assert.Contains(a.Observations, o => o is { FeatureCode: "stage", Value: "EapUnspecified" });
        Assert.Equal(0.60, a.Activations.Single(x => x.RuleNumber == 1).Degree, 9);
        Assert.All(a.Activations, x => Assert.Equal(Rules.Version, x.RuleVersion));
        Assert.Equal([DiagnosticCheck.Radio, DiagnosticCheck.Account], a.Recommendations.Select(r => r.Check));
        Assert.Equal([1, 2], a.Recommendations.Select(r => r.Rank));
        Assert.Contains("0.60", a.Recommendations[0].Explanation);
    }

    [Fact]
    public void Journal_can_page_past_the_previous_fifty_record_limit()
    {
        using var log = new SqliteAttemptLog(_path, Rules);
        var now = DateTimeOffset.UtcNow;
        for (var i = 0; i < 53; i++)
            log.Append(new(now.AddMinutes(i), "USTU_CORP", Adapter, null, false, AttemptResult.Connected, null));

        var firstPage = log.Recent(3);
        Assert.Equal([53L, 52L, 51L], firstPage.Select(a => a.Id));

        log.Append(new(now.AddMinutes(54), "USTU_CORP", Adapter, null, false, AttemptResult.Connected, null));
        var lastPage = log.Recent(6, offset: 50, throughId: firstPage[0].Id);
        Assert.Equal([3L, 2L, 1L], lastPage.Select(a => a.Id));
        Assert.Empty(log.Recent(6, offset: 53, throughId: firstPage[0].Id));
    }

    [Fact]
    public void Rule_tables_are_seeded_once_per_version()
    {
        using (new SqliteAttemptLog(_path, Rules)) { }
        using (var log = new SqliteAttemptLog(_path, Rules))
            log.Append(new AttemptRecord(DateTimeOffset.Now, "USTU_CORP", Adapter, null, false, AttemptResult.Connected, null,
                Diagnosis: new FuzzyInferenceEngine(JsonRuleRepository.Default()).Rank(new ObservationSet(Stage: FailureStage.Radio))));

        using var db = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={_path};Pooling=False");
        db.Open();
        long Count(string table) { using var c = db.CreateCommand(); c.CommandText = $"SELECT COUNT(*) FROM {table}"; return (long)c.ExecuteScalar()!; }
        Assert.Equal(6, Count("Rule"));
        Assert.Equal(10, Count("RulePremise")); // 2+1+2+2+1+2 посылки таблицы 2
        Assert.Equal(3, Count("Term"));
        Assert.Equal(2, Count("LinguisticVariable"));
        Assert.Equal(4, Count("DiagnosticCheck"));
    }

    [Fact]
    public void Last_verified_profile_version_skips_attempts_without_verification()
    {
        using var log = new SqliteAttemptLog(_path, Rules);
        log.Append(new AttemptRecord(DateTimeOffset.Now, "USTU_CORP", Adapter, "AAAA", false, AttemptResult.ProfileApplied, null,
            ProfileName: "USTU_CORP"));
        log.Append(new AttemptRecord(DateTimeOffset.Now, "USTU_CORP", Adapter, null, true, AttemptResult.ProfileRejected, null,
            ProfileName: "USTU_CORP"));
        log.Append(new AttemptRecord(DateTimeOffset.Now, "USTU_CORP", Adapter, null, false,
            AttemptResult.ProfileWrittenButRejected, null, "Профиль записан, но не прошёл сверку.", ProfileName: "USTU_CORP"));
        log.Append(new AttemptRecord(DateTimeOffset.Now, "OTHER", Adapter, "CCCC", false, AttemptResult.Connected, null, ProfileName: "USTU_CORP"));

        var attempts = log.Recent(4);
        Assert.Equal(AttemptResult.ProfileWrittenButRejected, attempts[1].Result);
        Assert.Null(attempts[1].ProfileVersion);
        Assert.Equal("USTU_CORP", attempts[1].ProfileName);
        Assert.Equal(AttemptResult.ProfileRejected, attempts[2].Result);
        Assert.Equal("AAAA", log.LastVerifiedProfileVersion("USTU_CORP", Adapter, "USTU_CORP"));
        Assert.Null(log.LastVerifiedProfileVersion("USTU_CORP", Guid.NewGuid(), "USTU_CORP"));
    }

    [Fact]
    public void Reference_is_the_last_verified_version_of_that_profile_name()
    {
        using var log = new SqliteAttemptLog(_path, Rules);
        void Add(string? version, string? name, Guid? adapter = null) =>
            log.Append(new AttemptRecord(DateTimeOffset.Now, "USTU_CORP", adapter ?? Adapter, version, false, AttemptResult.Connected, null,
                ProfileName: name));

        // Общий проверен как X, затем как Y; 25 подключений через личный не вытесняют эталон общего.
        Add("X", "USTU_CORP-Auto");
        Add("Y", "USTU_CORP-Auto");
        for (var i = 0; i < 25; i++) Add("P", "USTU_CORP");
        Add("Z", "USTU_CORP-Auto", Guid.NewGuid());
        Add("NONAME", null);
        Add(null, "USTU_CORP-Auto");
        Assert.Equal("Y", log.LastVerifiedProfileVersion("USTU_CORP", Adapter, "USTU_CORP-Auto"));
        Assert.Equal("P", log.LastVerifiedProfileVersion("USTU_CORP", Adapter, "USTU_CORP"));
        Assert.Null(log.LastVerifiedProfileVersion("USTU_CORP", Adapter, "USTU_CORP-Other"));

        // Новая сверка X после Y снова делает X эталоном: важна последняя, а не любая прежняя.
        Add("X", "USTU_CORP-Auto");
        Assert.Equal("X", log.LastVerifiedProfileVersion("USTU_CORP", Adapter, "USTU_CORP-Auto"));
    }

    [Fact]
    public async Task Journal_before_v020_is_migrated_and_its_records_give_no_reference()
    {
        using (var old = new SqliteConnection($"Data Source={_path};Pooling=False"))
        {
            old.Open();
            using var cmd = old.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE ConnectionAttempt (
                    attemptId INTEGER PRIMARY KEY, startedAt TEXT NOT NULL, ssid TEXT NOT NULL, adapterId TEXT,
                    profileVersion TEXT, profileChanged INTEGER NOT NULL, result TEXT NOT NULL,
                    failureCode TEXT, failureDescription TEXT);
                INSERT INTO ConnectionAttempt (startedAt, ssid, adapterId, profileVersion, profileChanged, result)
                VALUES ('2000-01-01T14:07:26.0000000+00:00', 'USTU_CORP', 'aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee', 'FEDCBA9876543210', 0, 'Unstable');
                """;
            cmd.ExecuteNonQuery();
        }

        using (var log = new SqliteAttemptLog(_path, Rules))
        {
            Assert.Null(log.LastVerifiedProfileVersion("USTU_CORP", Adapter, "USTU_CORP"));
            var legacy = Assert.Single(log.Recent(5));
            Assert.Equal("FEDCBA9876543210", legacy.ProfileVersion);
            Assert.Null(legacy.ProfileName);
            Assert.Null(legacy.ProfileComparison);

            log.Append(new AttemptRecord(DateTimeOffset.Now, "USTU_CORP", Adapter, null, false, AttemptResult.Unstable, null,
                Observations: new ObservationSet(83, 0, null, true) { ProfileComparison = ProfileComparison.NoReference },
                ProfileName: "USTU_CORP-Auto"));
        }

        // Два одновременных запуска на старой базе: миграция в BEGIN IMMEDIATE, второй видит новые колонки.
        var paths = Enumerable.Range(0, 4).Select(_ => Path.Combine(Path.GetTempPath(), $"wifiwizard-race-{Guid.NewGuid():N}.db")).ToList();
        try
        {
            foreach (var p in paths)
            {
                File.Copy(_path, p);
                using (var drop = new SqliteConnection($"Data Source={p};Pooling=False"))
                {
                    drop.Open();
                    using var cmd = drop.CreateCommand();
                    cmd.CommandText = "ALTER TABLE ConnectionAttempt DROP COLUMN profileName; ALTER TABLE ConnectionAttempt DROP COLUMN profileCheck;";
                    cmd.ExecuteNonQuery();
                }
                using var start = new Barrier(2);
                var opens = Enumerable.Range(0, 2).Select(_ => Task.Run(() =>
                {
                    start.SignalAndWait();
                    using var l = new SqliteAttemptLog(p, Rules, timeoutSeconds: 10);
                })).ToArray();
                await Task.WhenAll(opens);
            }
        }
        finally { foreach (var p in paths) File.Delete(p); }

        // Повторное открытие не меняет схему второй раз, итог сверки читается обратно.
        using var reopened = new SqliteAttemptLog(_path, Rules);
        var latest = reopened.Recent(1)[0];
        Assert.Equal("USTU_CORP-Auto", latest.ProfileName);
        Assert.Equal(ProfileComparison.NoReference, latest.ProfileComparison);
        var changed = Assert.Single(latest.Observations, o => o.FeatureCode == Features.ProfileChanged);
        Assert.False(changed.IsKnown);
        Assert.Null(changed.Value);
    }

    [Fact]
    public void Journal_schema_has_no_credential_columns()
    {
        using (new SqliteAttemptLog(_path, Rules)) { }
        using var db = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={_path};Pooling=False");
        db.Open();
        using var c = db.CreateCommand();
        c.CommandText = "SELECT group_concat(sql, ' ') FROM sqlite_master WHERE type = 'table'";
        var schema = ((string)c.ExecuteScalar()!).ToLowerInvariant();
        foreach (var word in new[] { "identity", "login", "password", "user", "domain", "mac" })
            Assert.DoesNotContain(word, schema);
    }

    [Fact]
    public void Append_times_out_quickly_on_held_sqlite_lock_in_begin_transaction()
    {
        using var log = new SqliteAttemptLog(_path, Rules);
        using (var locker = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = _path, Pooling = false }.ToString()))
        {
            locker.Open();
            using var begin = locker.CreateCommand();
            begin.CommandText = "BEGIN IMMEDIATE;";
            begin.ExecuteNonQuery();

            var sw = Stopwatch.StartNew();
            var ex = Assert.Throws<SqliteException>(() =>
                log.Append(new AttemptRecord(DateTimeOffset.UtcNow, "USTU_CORP", Adapter, null, false, AttemptResult.Connected, null)));
            sw.Stop();

            Assert.Equal(5, ex.SqliteErrorCode); // SQLITE_BUSY
            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5), $"Тайм-аут блокировки слишком долгий: {sw.Elapsed}");

            using var rollback = locker.CreateCommand();
            rollback.CommandText = "ROLLBACK;";
            rollback.ExecuteNonQuery();
        }

        var id = log.Append(new AttemptRecord(DateTimeOffset.UtcNow, "USTU_CORP", Adapter, null, false, AttemptResult.Connected, null));
        Assert.Equal(id, Assert.Single(log.Recent(1)).Id);
    }

    [Fact]
    public void Open_and_reads_time_out_quickly_on_exclusive_lock_without_leaking_handle()
    {
        using (new SqliteAttemptLog(_path, Rules)) { }
        using var log = new SqliteAttemptLog(_path, Rules);

        using (var locker = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = _path, Pooling = false }.ToString()))
        {
            locker.Open();
            using var begin = locker.CreateCommand();
            begin.CommandText = "BEGIN EXCLUSIVE;";
            begin.ExecuteNonQuery();

            var openSw = Stopwatch.StartNew();
            var openEx = Assert.Throws<SqliteException>(() => new SqliteAttemptLog(_path, Rules));
            openSw.Stop();
            Assert.Equal(5, openEx.SqliteErrorCode);
            Assert.True(openSw.Elapsed < TimeSpan.FromSeconds(5), $"Тайм-аут открытия слишком долгий: {openSw.Elapsed}");

            var verSw = Stopwatch.StartNew();
            var verEx = Assert.Throws<SqliteException>(() => log.LastVerifiedProfileVersion("USTU_CORP", Adapter, "USTU_CORP"));
            verSw.Stop();
            Assert.Equal(5, verEx.SqliteErrorCode);
            Assert.True(verSw.Elapsed < TimeSpan.FromSeconds(5), $"Тайм-аут чтения версии слишком долгий: {verSw.Elapsed}");

            var recentSw = Stopwatch.StartNew();
            var recentEx = Assert.Throws<SqliteException>(() => log.Recent(5));
            recentSw.Stop();
            Assert.Equal(5, recentEx.SqliteErrorCode);
            Assert.True(recentSw.Elapsed < TimeSpan.FromSeconds(5), $"Тайм-аут чтения списка слишком долгий: {recentSw.Elapsed}");

            using var rollback = locker.CreateCommand();
            rollback.CommandText = "ROLLBACK;";
            rollback.ExecuteNonQuery();
        }
    }

    [Fact]
    public void Non_positive_timeout_is_rejected() =>
        Assert.Throws<ArgumentOutOfRangeException>(() => new SqliteAttemptLog(_path, Rules, timeoutSeconds: 0));

    [Fact]
    public async Task ConnectionWizard_succeeds_with_warning_when_real_sqlite_journal_is_locked()
    {
        using var log = new SqliteAttemptLog(_path, Rules);
        var now = new DateTimeOffset(2026, 12, 10, 12, 0, 0, TimeSpan.FromHours(4));
        var wlan = new StubLockedWlan();
        var events = new StubLockedEvents(now);
        wlan.OnConnect = () =>
        {
            events.Items.Add(new(8001, now.AddSeconds(1), Adapter, "USTU_CORP", "ok", null, null, null));
            wlan.Connected = new("USTU_CORP", "USTU_CORP", 74, WlanInterfaceState.Connected);
        };
        var ip = new StubLockedIp();
        var clock = new StubLockedClock(now);
        var wizard = new ConnectionWizard(
            wlan,
            new ProfileService(wlan),
            new ObservationCollector(wlan, events, ip, clock),
            events,
            ip,
            log,
            new FuzzyInferenceEngine(JsonRuleRepository.Default()),
            new StubLockedCa(),
            clock,
            new WizardTimings(TimeSpan.FromMilliseconds(200), TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(1)));

        using var locker = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = _path, Pooling = false }.ToString());
        locker.Open();
        using (var begin = locker.CreateCommand())
        {
            begin.CommandText = "BEGIN IMMEDIATE;";
            begin.ExecuteNonQuery();
        }

        var sw = Stopwatch.StartNew();
        var outcome = await wizard.ConnectAsync(Adapter);
        sw.Stop();

        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(10), $"Подключение ждало блокировку слишком долго: {sw.Elapsed}");
        Assert.Equal(1, wlan.SetProfileCalls);
        Assert.Equal(1, wlan.ConnectCalls);
        Assert.Equal(WizardOutcomeKind.Connected, outcome.Kind);
        Assert.NotNull(outcome.ProfileVersion);
        Assert.Contains("Не удалось записать результат в журнал", outcome.JournalWarning);
        Assert.Contains(outcome.Notes!, n => n.Contains("Не удалось записать результат в журнал"));
    }

    private sealed class StubLockedWlan : IWlanApi
    {
        private InstalledProfile? _profile;
        public WlanConnectionInfo? Connected { get; set; }
        public int SetProfileCalls { get; private set; }
        public int ConnectCalls { get; private set; }
        public Action? OnConnect { get; set; }

        public IReadOnlyList<WlanInterfaceInfo> GetInterfaces() =>
            [new(Adapter, "Fake", Connected?.State ?? WlanInterfaceState.Disconnected)];

        public WlanConnectionInfo? GetCurrentConnection(Guid interfaceId) => Connected;

        public IReadOnlyList<WlanNetworkInfo> GetVisibleNetworks(Guid interfaceId) =>
            [new("USTU_CORP", 74, null, false)];

        public InstalledProfile? GetProfile(Guid interfaceId, string profileName) => _profile;

        public void SetProfile(Guid interfaceId, string profileXml, ProfileScope scope, bool overwrite)
        {
            SetProfileCalls++;
            _profile = new(profileXml, scope);
        }

        public void Connect(Guid interfaceId, string profileName)
        {
            ConnectCalls++;
            OnConnect?.Invoke();
        }
    }

    private sealed class StubLockedEvents(DateTimeOffset now) : IWlanEventSource
    {
        public List<WlanEvent> Items { get; } = [];
        public IReadOnlyList<WlanEvent> Read(DateTimeOffset since) => Items.Where(e => e.Time >= since).ToList();
        public DateTimeOffset? OldestEventTime() => now.AddDays(-1);
    }

    private sealed class StubLockedIp : IIpConfigProbe
    {
        public bool? HasWorkingIpv4(Guid interfaceId) => true;
    }

    private sealed class StubLockedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now.ToUniversalTime();
    }

    private sealed class StubLockedCa : ICaPublicationSource
    {
        public Task<byte[]> FetchAsync(CancellationToken ct) => Task.FromException<byte[]>(new HttpRequestException("offline"));
    }
}

public class ProfileFlagTests
{
    // wlanapi.h: WLAN_PROFILE_GROUP_POLICY 0x1, WLAN_PROFILE_USER 0x2.
    [Theory]
    [InlineData(0u, ProfileScope.AllUsers)]
    [InlineData(2u, ProfileScope.CurrentUser)]
    [InlineData(1u, ProfileScope.GroupPolicy)]
    [InlineData(3u, ProfileScope.GroupPolicy)]
    [InlineData(4u, ProfileScope.AllUsers)] // WLAN_PROFILE_GET_PLAINTEXT_KEY не меняет область
    public void Get_profile_flags_map_to_scope(uint flags, ProfileScope expected) =>
        Assert.Equal(expected, WlanApi.ScopeFromFlags(flags));

    [Theory]
    [InlineData(ProfileScope.CurrentUser)]
    [InlineData(ProfileScope.AllUsers)]
    public void Set_profile_flags_round_trip(ProfileScope scope) =>
        Assert.Equal(scope, WlanApi.ScopeFromFlags(WlanApi.FlagsForScope(scope)));

    [Fact]
    public void Group_policy_profile_is_never_written() =>
        Assert.Throws<ArgumentOutOfRangeException>(() => WlanApi.FlagsForScope(ProfileScope.GroupPolicy));
}

public class EventValueTests
{
    [Theory]
    [InlineData(-2146893019, 0x80090325L)]
    [InlineData(2, 2L)]
    public void Int32_hresult_becomes_unsigned(int raw, long expected) => Assert.Equal(expected, WlanEventLogSource.ToLong(raw));

    [Theory]
    [InlineData("0x80420015", 0x80420015L)]
    [InlineData("163851", 163851L)]
    public void String_codes_are_parsed(string raw, long expected) => Assert.Equal(expected, WlanEventLogSource.ToLong(raw));

    [Fact]
    public void Guid_string_is_parsed() =>
        Assert.Equal(Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee"), WlanEventLogSource.ToGuid("{aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee}"));

    [Theory]
    [InlineData(new byte[] { 169, 254, 10, 1 }, true)]
    [InlineData(new byte[] { 10, 0, 0, 5 }, false)]
    [InlineData(new byte[] { 192, 168, 1, 2 }, false)]
    public void Apipa_is_link_local(byte[] ip, bool expected) => Assert.Equal(expected, IpConfigProbe.IsLinkLocal(ip));
}

/// <summary>Только чтение настоящего журнала этого компьютера: проверяет, что запрос и селектор полей работают.</summary>
public class EventLogReadOnlyTests
{
    [Fact]
    public void Real_wlan_log_can_be_read_without_admin_rights()
    {
        var src = new WlanEventLogSource();
        var oldest = src.OldestEventTime();
        Assert.NotNull(oldest);
        var events = src.Read(DateTimeOffset.Now.AddDays(-30));
        Assert.All(events, e => Assert.InRange(e.Id, 8000, 12013));
        Assert.Equal(events.OrderBy(e => e.Time), events);
    }
}
