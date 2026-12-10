using WifiWizard.Core.Diagnosis;

namespace WifiWizard.Core.Journal;

public enum AttemptResult
{
    /// <summary>Профиль записан и прошёл сверку.</summary>
    ProfileApplied,
    /// <summary>Профиль отклонён. Ранее этот результат включал и отклонения после записи.</summary>
    ProfileRejected,
    Connected,
    /// <summary>Отказ подключения (кроме отказа сертификата).</summary>
    Failed,
    /// <summary>Отказ проверки сертификата: обязательная остановка.</summary>
    CertificateRejected,
    /// <summary>Подключение есть, но нестабильно: выполнена диагностика.</summary>
    Unstable,
    /// <summary>Профиль записан, но последующая сверка не подтвердила его.</summary>
    ProfileWrittenButRejected,
}

/// <summary>
/// Запись попытки (ER: ConnectionAttempt с Observation, RuleActivation, Recommendation).
/// Логины, пароли и содержимое обмена PAP сюда не попадают (ТЗ п. 4.5).
/// ProfileVersion задаётся, только если профиль прошёл сверку перед попыткой: по нему
/// определяется «профиль изменён после последней сверки».
/// </summary>
public sealed record AttemptRecord(
    DateTimeOffset StartedAt,
    string Ssid,
    Guid? AdapterId,
    string? ProfileVersion,
    bool ProfileChanged,
    AttemptResult Result,
    string? FailureCode,
    string? FailureDescription = null,
    ObservationSet? Observations = null,
    DiagnosisResult? Diagnosis = null);

public sealed record LoggedObservation(string FeatureCode, string? Value, bool IsKnown)
{
    public const string StageNotApplicable = "notApplicable";
}
public sealed record LoggedActivation(int RuleNumber, string RuleVersion, double Degree);
public sealed record LoggedRecommendation(DiagnosticCheck Check, double Score, int Rank, string Explanation);

public sealed record LoggedAttempt(
    long Id,
    DateTimeOffset StartedAt,
    string Ssid,
    Guid? AdapterId,
    string? ProfileVersion,
    bool ProfileChanged,
    AttemptResult Result,
    string? FailureCode,
    string? FailureDescription,
    IReadOnlyList<LoggedObservation> Observations,
    IReadOnlyList<LoggedActivation> Activations,
    IReadOnlyList<LoggedRecommendation> Recommendations);

/// <summary>Локальный журнал (компонентная диаграмма ЛР 2).</summary>
public interface IAttemptLog
{
    long Append(AttemptRecord record);

    /// <summary>Последние записи, новые первыми. Верхняя граница фиксирует срез на время просмотра.</summary>
    IReadOnlyList<LoggedAttempt> Recent(int count, int offset = 0, long? throughId = null);

    /// <summary>Версия профиля при последней успешной сверке для сети и адаптера.</summary>
    string? LastVerifiedProfileVersion(string ssid, Guid adapterId);
}

/// <summary>Журнал не открылся при запуске: мастер продолжает работу, но попытки не сохраняются.</summary>
public sealed class UnavailableAttemptLog(string? reason = null) : IAttemptLog
{
    public string? Reason { get; } = string.IsNullOrWhiteSpace(reason) ? null : reason.Trim();

    public long Append(AttemptRecord record) => 0;

    public IReadOnlyList<LoggedAttempt> Recent(int count, int offset = 0, long? throughId = null) => [];

    public string? LastVerifiedProfileVersion(string ssid, Guid adapterId) => null;
}
