using System.Globalization;
using Microsoft.Data.Sqlite;
using WifiWizard.Core.Diagnosis;
using WifiWizard.Core.Journal;

namespace WifiWizard.Windows;

/// <summary>
/// Локальный журнал в SQLite по логической модели ER ЛР 2. Таблицы базы правил заполняются из
/// загруженной RuleBase (по версии), записи попыток ссылаются на них. Данные не покидают компьютер.
/// </summary>
public sealed class SqliteAttemptLog : IAttemptLog, IDisposable
{
    public const int DefaultTimeoutSeconds = 2;

    private readonly SqliteConnection _db;
    private readonly int _timeoutSeconds;
    private readonly string _ruleVersion;
    private readonly Dictionary<int, long> _ruleIds = new();
    private readonly object _sync = new();
    private SqliteTransaction? _tx;

    public static string DefaultPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WifiWizard", "journal.db");

    public SqliteAttemptLog(string path, RuleBase rules, int timeoutSeconds = DefaultTimeoutSeconds)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(timeoutSeconds, 1);
        _timeoutSeconds = timeoutSeconds;
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        _db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Pooling = false,
            DefaultTimeout = timeoutSeconds,
        }.ToString());
        try
        {
            _db.Open();
            _db.DefaultTimeout = timeoutSeconds;
            Exec("PRAGMA foreign_keys = ON;");
            Exec(Schema);
            MigrateAttemptColumns();
            _ruleVersion = rules.Version;
            SeedRules(rules);
        }
        catch
        {
            _db.Dispose();
            throw;
        }
    }

    private bool _disposed;

    /// <summary>Закрыть журнал. Вызовы после закрытия (фоновая операция при выходе) дают ObjectDisposedException.</summary>
    public void Dispose()
    {
        lock (_sync)
        {
            _disposed = true;
            _db.Dispose();
        }
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_disposed, this);

    private const string Schema = """
        CREATE TABLE IF NOT EXISTS LinguisticVariable (
            variableId INTEGER PRIMARY KEY, featureCode TEXT NOT NULL UNIQUE, name TEXT NOT NULL, unit TEXT NOT NULL);
        CREATE TABLE IF NOT EXISTS Term (
            termId INTEGER PRIMARY KEY, variableId INTEGER NOT NULL REFERENCES LinguisticVariable(variableId),
            name TEXT NOT NULL, functionType TEXT NOT NULL, paramA REAL NOT NULL, paramB REAL NOT NULL,
            UNIQUE (variableId, name, functionType, paramA, paramB));
        CREATE TABLE IF NOT EXISTS DiagnosticCheck (
            checkId INTEGER PRIMARY KEY, name TEXT NOT NULL, tieOrder INTEGER NOT NULL);
        CREATE TABLE IF NOT EXISTS Rule (
            ruleId INTEGER PRIMARY KEY, checkId INTEGER NOT NULL REFERENCES DiagnosticCheck(checkId),
            ruleNumber INTEGER NOT NULL, version TEXT NOT NULL, hasExplicitStage INTEGER NOT NULL,
            UNIQUE (ruleNumber, version));
        CREATE TABLE IF NOT EXISTS RulePremise (
            premiseId INTEGER PRIMARY KEY, ruleId INTEGER NOT NULL REFERENCES Rule(ruleId),
            termId INTEGER REFERENCES Term(termId), featureCode TEXT NOT NULL, expectedValue TEXT);
        CREATE TABLE IF NOT EXISTS ConnectionAttempt (
            attemptId INTEGER PRIMARY KEY, startedAt TEXT NOT NULL, ssid TEXT NOT NULL, adapterId TEXT,
            profileVersion TEXT, profileChanged INTEGER NOT NULL, result TEXT NOT NULL,
            failureCode TEXT, failureDescription TEXT, profileName TEXT, profileCheck TEXT);
        CREATE TABLE IF NOT EXISTS Observation (
            observationId INTEGER PRIMARY KEY, attemptId INTEGER NOT NULL REFERENCES ConnectionAttempt(attemptId),
            featureCode TEXT NOT NULL, value TEXT, isKnown INTEGER NOT NULL);
        CREATE TABLE IF NOT EXISTS RuleActivation (
            activationId INTEGER PRIMARY KEY, attemptId INTEGER NOT NULL REFERENCES ConnectionAttempt(attemptId),
            ruleId INTEGER NOT NULL REFERENCES Rule(ruleId), degree REAL NOT NULL);
        CREATE TABLE IF NOT EXISTS Recommendation (
            recommendationId INTEGER PRIMARY KEY, attemptId INTEGER NOT NULL REFERENCES ConnectionAttempt(attemptId),
            checkId INTEGER NOT NULL REFERENCES DiagnosticCheck(checkId), score REAL NOT NULL, rank INTEGER NOT NULL,
            explanation TEXT NOT NULL);
        """;

    /// <summary>
    /// Журнал до v0.2.0 не хранил имя профиля и итог сверки. Колонки добавляются в конец таблицы;
    /// у старых записей они пустые, и такие записи эталоном не считаются. Схема читается и меняется
    /// в одной транзакции BEGIN IMMEDIATE: второй одновременно запущенный мастер ждёт и видит уже новые колонки.
    /// </summary>
    private void MigrateAttemptColumns() => InTransaction(() =>
    {
        var columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (var c = Command("PRAGMA table_info(ConnectionAttempt)"))
        using (var r = c.ExecuteReader())
            while (r.Read()) columns.Add(r.GetString(1));
        foreach (var column in new[] { "profileName", "profileCheck" })
            if (!columns.Contains(column)) Exec($"ALTER TABLE ConnectionAttempt ADD COLUMN {column} TEXT");
    });

    private void SeedRules(RuleBase rules) => InTransaction(() =>
    {
        foreach (var check in Enum.GetValues<DiagnosticCheck>())
            Exec("INSERT OR IGNORE INTO DiagnosticCheck (checkId, name, tieOrder) VALUES ($id, $n, $o)",
                ("$id", (long)check + 1), ("$n", FuzzyInferenceEngine.Name(check)), ("$o", (long)check + 1));

        var termIds = new Dictionary<(string, string), long>();
        foreach (var v in rules.Variables)
        {
            Exec("INSERT OR IGNORE INTO LinguisticVariable (featureCode, name, unit) VALUES ($f, $n, $u)",
                ("$f", v.FeatureCode), ("$n", v.Name), ("$u", v.Unit));
            var variableId = Scalar<long>("SELECT variableId FROM LinguisticVariable WHERE featureCode = $f", ("$f", v.FeatureCode));
            foreach (var t in v.Terms)
            {
                var (type, a, b) = Describe(t.Function);
                Exec("""
                    INSERT OR IGNORE INTO Term (variableId, name, functionType, paramA, paramB) VALUES ($v, $n, $t, $a, $b)
                    """, ("$v", variableId), ("$n", t.Name), ("$t", type), ("$a", a), ("$b", b));
                termIds[(v.FeatureCode, t.Name)] = Scalar<long>("""
                    SELECT termId FROM Term WHERE variableId = $v AND name = $n AND functionType = $t AND paramA = $a AND paramB = $b
                    """, ("$v", variableId), ("$n", t.Name), ("$t", type), ("$a", a), ("$b", b));
            }
        }

        foreach (var r in rules.Rules)
        {
            var existing = ScalarOrNull("SELECT ruleId FROM Rule WHERE ruleNumber = $n AND version = $ver",
                ("$n", (long)r.Number), ("$ver", rules.Version));
            if (existing is long id) { _ruleIds[r.Number] = id; continue; }

            Exec("INSERT INTO Rule (checkId, ruleNumber, version, hasExplicitStage) VALUES ($c, $n, $ver, $e)",
                ("$c", (long)r.Conclusion + 1), ("$n", (long)r.Number), ("$ver", rules.Version), ("$e", r.HasExplicitStage ? 1L : 0L));
            var ruleId = Scalar<long>("SELECT last_insert_rowid()");
            _ruleIds[r.Number] = ruleId;
            foreach (var p in r.Premises)
            {
                object? termId = p is FuzzyPremise f ? termIds[(f.Feature, f.Term.Name)] : null;
                object? expected = p is CrispPremise c ? c.Expected.ToString() : null;
                Exec("INSERT INTO RulePremise (ruleId, termId, featureCode, expectedValue) VALUES ($r, $t, $f, $e)",
                    ("$r", ruleId), ("$t", termId), ("$f", p.Feature), ("$e", expected));
            }
        }
    });

    private static (string Type, double A, double B) Describe(MembershipFunction f) => f switch
    {
        LinearDecreasing d => ("linearDecreasing", d.A, d.B),
        LinearIncreasing i => ("linearIncreasing", i.A, i.B),
        Complement { Inner: LinearDecreasing d } => ("complementOfLinearDecreasing", d.A, d.B),
        _ => throw new NotSupportedException($"Функция {f.GetType().Name} не описана в журнале."),
    };

    public long Append(AttemptRecord a)
    {
        long id = 0;
        lock (_sync)
        {
            ThrowIfDisposed();
            InTransaction(() => id = AppendCore(a));
        }
        return id;
    }

    private long AppendCore(AttemptRecord a)
    {
        Exec("""
            INSERT INTO ConnectionAttempt (startedAt, ssid, adapterId, profileVersion, profileChanged, result, failureCode, failureDescription,
                profileName, profileCheck)
            VALUES ($t, $s, $a, $pv, $pc, $r, $fc, $fd, $pn, $pk)
            """,
            ("$t", a.StartedAt.ToString("O", CultureInfo.InvariantCulture)), ("$s", a.Ssid), ("$a", a.AdapterId?.ToString()),
            ("$pv", a.ProfileVersion), ("$pc", a.ProfileChanged ? 1L : 0L), ("$r", a.Result.ToString()),
            ("$fc", a.FailureCode), ("$fd", a.FailureDescription), ("$pn", a.ProfileName),
            ("$pk", a.Observations?.ProfileComparison?.ToString()));
        var id = Scalar<long>("SELECT last_insert_rowid()");

        if (a.Observations is { } o)
        {
            object? stage = o.Stage;
            if (stage is null && o.FailureStageNotApplicable) stage = LoggedObservation.StageNotApplicable;
            foreach (var (code, value) in new (string, object?)[]
            {
                (Features.Signal, o.SignalQuality), (Features.Drops, o.DropCount), (Features.Stage, stage),
                (Features.Ip, o.HasIpConfig), (Features.ProfileChanged, o.ProfileChangeKnown ? o.ProfileChanged : null),
            })
                Exec("INSERT INTO Observation (attemptId, featureCode, value, isKnown) VALUES ($a, $f, $v, $k)",
                    ("$a", id), ("$f", code), ("$v", value is null ? null : Convert.ToString(value, CultureInfo.InvariantCulture)), ("$k", value is null ? 0L : 1L));
        }

        if (a.Diagnosis is { } d)
        {
            foreach (var act in d.Activations)
                Exec("INSERT INTO RuleActivation (attemptId, ruleId, degree) VALUES ($a, $r, $d)",
                    ("$a", id), ("$r", _ruleIds[act.RuleNumber]), ("$d", act.Degree));
            for (var i = 0; i < d.Recommendations.Count; i++)
            {
                var r = d.Recommendations[i];
                Exec("INSERT INTO Recommendation (attemptId, checkId, score, rank, explanation) VALUES ($a, $c, $s, $k, $e)",
                    ("$a", id), ("$c", (long)r.Check + 1), ("$s", r.Score), ("$k", (long)i + 1), ("$e", r.Explanation));
            }
        }
        return id;
    }

    public IReadOnlyList<LoggedAttempt> Recent(int count, int offset = 0, long? throughId = null)
    {
        lock (_sync)
        {
            ThrowIfDisposed();
            return ReadRecent(count, offset, throughId ?? long.MaxValue);
        }
    }

    private IReadOnlyList<LoggedAttempt> ReadRecent(int count, int offset, long throughId)
    {
        var heads = new List<(long Id, DateTimeOffset T, string Ssid, Guid? A, string? Pv, bool Pc, AttemptResult R, string? Fc, string? Fd,
            string? Pn, ProfileComparison? Pk)>();
        using (var cmd = Command("""
            SELECT attemptId, startedAt, ssid, adapterId, profileVersion, profileChanged, result, failureCode, failureDescription,
                profileName, profileCheck
            FROM ConnectionAttempt WHERE attemptId <= $throughId ORDER BY attemptId DESC LIMIT $n OFFSET $offset
            """, ("$throughId", throughId), ("$n", count), ("$offset", offset)))
        using (var r = cmd.ExecuteReader())
            while (r.Read())
                heads.Add((r.GetInt64(0), DateTimeOffset.Parse(r.GetString(1), CultureInfo.InvariantCulture), r.GetString(2),
                    r.IsDBNull(3) ? null : Guid.Parse(r.GetString(3)), r.IsDBNull(4) ? null : r.GetString(4), r.GetInt64(5) != 0,
                    Enum.Parse<AttemptResult>(r.GetString(6)), r.IsDBNull(7) ? null : r.GetString(7), r.IsDBNull(8) ? null : r.GetString(8),
                    r.IsDBNull(9) ? null : r.GetString(9),
                    !r.IsDBNull(10) && Enum.TryParse<ProfileComparison>(r.GetString(10), out var pk) ? pk : null));

        return heads.Select(h => new LoggedAttempt(h.Id, h.T, h.Ssid, h.A, h.Pv, h.Pc, h.R, h.Fc, h.Fd,
            Read("SELECT featureCode, value, isKnown FROM Observation WHERE attemptId = $a ORDER BY observationId", h.Id,
                r => new LoggedObservation(r.GetString(0), r.IsDBNull(1) ? null : r.GetString(1), r.GetInt64(2) != 0)),
            Read("""
                SELECT ru.ruleNumber, ru.version, ra.degree FROM RuleActivation ra JOIN Rule ru ON ru.ruleId = ra.ruleId
                WHERE ra.attemptId = $a ORDER BY ra.activationId
                """, h.Id, r => new LoggedActivation((int)r.GetInt64(0), r.GetString(1), r.GetDouble(2))),
            Read("SELECT checkId, score, rank, explanation FROM Recommendation WHERE attemptId = $a ORDER BY rank", h.Id,
                r => new LoggedRecommendation((DiagnosticCheck)(r.GetInt64(0) - 1), r.GetDouble(1), (int)r.GetInt64(2), r.GetString(3))),
            h.Pn, h.Pk
        )).ToList();
    }

    /// <summary>Эталон: версия из последней записи со сверкой этого профиля на этом адаптере.</summary>
    public string? LastVerifiedProfileVersion(string ssid, Guid adapterId, string profileName)
    {
        lock (_sync)
        {
            ThrowIfDisposed();
            return ScalarOrNull("""
                SELECT profileVersion FROM ConnectionAttempt
                WHERE ssid = $s AND adapterId = $a AND profileName = $n AND profileVersion IS NOT NULL
                ORDER BY attemptId DESC LIMIT 1
                """, ("$s", ssid), ("$a", adapterId.ToString()), ("$n", profileName)) as string;
        }
    }

    // ---- служебное ----

    private void InTransaction(Action body)
    {
        _tx = _db.BeginTransaction();
        try { body(); _tx.Commit(); }
        catch
        {
            try { _tx.Rollback(); }
            catch (Exception ex) when (ex is SqliteException or InvalidOperationException) { }
            throw;
        }
        finally { _tx.Dispose(); _tx = null; }
    }

    private SqliteCommand Command(string sql, params (string, object?)[] args)
    {
        var cmd = _db.CreateCommand();
        cmd.CommandText = sql;
        cmd.CommandTimeout = _timeoutSeconds;
        cmd.Transaction = _tx;
        foreach (var (n, v) in args) cmd.Parameters.AddWithValue(n, v ?? DBNull.Value);
        return cmd;
    }

    private void Exec(string sql, params (string, object?)[] args) { using var c = Command(sql, args); c.ExecuteNonQuery(); }

    private object? ScalarOrNull(string sql, params (string, object?)[] args)
    {
        using var c = Command(sql, args);
        var v = c.ExecuteScalar();
        return v is DBNull ? null : v;
    }

    private T Scalar<T>(string sql, params (string, object?)[] args) => (T)ScalarOrNull(sql, args)!;

    private List<T> Read<T>(string sql, long attemptId, Func<SqliteDataReader, T> map)
    {
        using var c = Command(sql, ("$a", attemptId));
        using var r = c.ExecuteReader();
        var list = new List<T>();
        while (r.Read()) list.Add(map(r));
        return list;
    }
}
