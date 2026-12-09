using WifiWizard.Core.Diagnosis;
using WifiWizard.Core.Journal;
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
        log.Append(new AttemptRecord(DateTimeOffset.Now, "USTU_CORP", Adapter, "AAAA", false, AttemptResult.ProfileApplied, null));
        log.Append(new AttemptRecord(DateTimeOffset.Now, "USTU_CORP", Adapter, null, true, AttemptResult.ProfileRejected, null));
        log.Append(new AttemptRecord(DateTimeOffset.Now, "OTHER", Adapter, "CCCC", false, AttemptResult.Connected, null));
        Assert.Equal("AAAA", log.LastVerifiedProfileVersion("USTU_CORP", Adapter));
        Assert.Null(log.LastVerifiedProfileVersion("USTU_CORP", Guid.NewGuid()));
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
