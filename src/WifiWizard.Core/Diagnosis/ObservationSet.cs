namespace WifiWizard.Core.Diagnosis;

/// <summary>Тип значения признака: от него зависит, какие посылки допустимы.</summary>
public enum FeatureKind { Number, Stage, Bool }

/// <summary>Коды признаков, общие для наблюдений и правил.</summary>
public static class Features
{
    public const string Signal = "signal";
    public const string Drops = "drops";
    public const string Stage = "stage";
    public const string Ip = "ip";
    public const string ProfileChanged = "profileChanged";

    /// <summary>Тип признака или null, если такого признака нет.</summary>
    public static FeatureKind? KindOf(string feature) => feature switch
    {
        Signal or Drops => FeatureKind.Number,
        Stage => FeatureKind.Stage,
        Ip or ProfileChanged => FeatureKind.Bool,
        _ => null,
    };
}

/// <summary>
/// Итог сверки профиля, через который подключена Windows, с последней проверенной мастером версией
/// этого профиля (SSID, адаптер, имя). Признак profileChanged истинен только для Changed и Missing.
/// </summary>
public enum ProfileComparison
{
    /// <summary>Профиль совпадает с последней проверенной версией.</summary>
    Matches,
    /// <summary>Профиль отличается от последней проверенной версии.</summary>
    Changed,
    /// <summary>Проверенный профиль удалён: Windows его не находит.</summary>
    Missing,
    /// <summary>Для этого профиля на адаптере нет проверенной версии: сравнивать не с чем.</summary>
    NoReference,
    /// <summary>Профиль не удалось прочитать из Windows.</summary>
    ProfileUnreadable,
    /// <summary>Журнал мастера не прочитан: проверенная версия неизвестна.</summary>
    ReferenceUnreadable,
    /// <summary>Не удалось определить, через какой профиль подключена Windows.</summary>
    ActiveUnknown,
}

/// <summary>Набор наблюдений. null означает «неизвестно» (ТЗ п. 4.3).</summary>
public sealed record ObservationSet(
    int? SignalQuality = null,
    int? DropCount = null,
    FailureStage? Stage = null,
    bool? HasIpConfig = null,
    bool ProfileChanged = false)
{
    private readonly int? _signal = CheckSignal(SignalQuality);
    private readonly int? _drops = CheckDrops(DropCount);

    /// <summary>Качество сигнала WLAN, 0..100 %.</summary>
    public int? SignalQuality { get => _signal; init => _signal = CheckSignal(value); }

    /// <summary>Незапланированные обрывы за 10 минут, не меньше 0.</summary>
    public int? DropCount { get => _drops; init => _drops = CheckDrops(value); }

    /// <summary>Для текущего подключения этап отказа неприменим.</summary>
    public bool FailureStageNotApplicable { get; init; }

    /// <summary>
    /// Как сверялся профиль (null: сверка не выполнялась). Нечёткий вывод использует только ProfileChanged:
    /// отсутствие эталона или ошибка чтения не делают признак неизвестным, чтобы исправная связь
    /// не требовала дополнительных данных. Журнал отмечает такой признак как неизвестный.
    /// </summary>
    public ProfileComparison? ProfileComparison { get; init; }

    /// <summary>Признак profileChanged установлен по сверке с эталоном (или сверка не описана).</summary>
    public bool ProfileChangeKnown => ProfileComparison is null
        or Diagnosis.ProfileComparison.Matches or Diagnosis.ProfileComparison.Changed or Diagnosis.ProfileComparison.Missing;

    private static int? CheckSignal(int? v) => v is null or (>= 0 and <= 100) ? v
        : throw new ArgumentOutOfRangeException(nameof(SignalQuality), v, "Качество сигнала должно быть от 0 до 100 %.");

    private static int? CheckDrops(int? v) => v is null or >= 0 ? v
        : throw new ArgumentOutOfRangeException(nameof(DropCount), v, "Число обрывов не может быть отрицательным.");

    /// <summary>Значение признака по коду; null, если неизвестно.</summary>
    public object? Get(string feature) => feature switch
    {
        Features.Signal => SignalQuality,
        Features.Drops => DropCount,
        Features.Stage => Stage,
        Features.Ip => HasIpConfig,
        Features.ProfileChanged => ProfileChanged,
        _ => throw new ArgumentException($"Неизвестный признак: {feature}", nameof(feature)),
    };

    /// <summary>Числовое значение признака или null.</summary>
    public double? GetNumber(string feature) => Get(feature) switch
    {
        int i => i,
        double d => d,
        _ => null,
    };
}
