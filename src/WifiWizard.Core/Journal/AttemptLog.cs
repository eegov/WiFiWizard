using WifiWizard.Core.Diagnosis;

namespace WifiWizard.Core.Journal;

public enum AttemptResult
{
    /// <summary>Профиль записан и прошёл сверку.</summary>
    ProfileApplied,
    /// <summary>Профиль не записан или не прошёл сверку: подключение заблокировано.</summary>
    ProfileRejected,
    Connected,
    /// <summary>Отказ подключения (кроме отказа сертификата).</summary>
    Failed,
    /// <summary>Отказ проверки сертификата: обязательная остановка.</summary>
    CertificateRejected,
    /// <summary>Подключение есть, но нестабильно: выполнена диагностика.</summary>
    Unstable,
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

public sealed record LoggedObservation(string FeatureCode, string? Value, bool IsKnown);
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

    /// <summary>Последние записи, новые первыми.</summary>
    IReadOnlyList<LoggedAttempt> Recent(int count);

    /// <summary>Версия профиля при последней успешной сверке для сети и адаптера.</summary>
    string? LastVerifiedProfileVersion(string ssid, Guid adapterId);
}
