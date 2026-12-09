namespace WifiWizard.Core.Diagnosis;

/// <summary>Коды признаков, общие для наблюдений и правил.</summary>
public static class Features
{
    public const string Signal = "signal";
    public const string Drops = "drops";
    public const string Stage = "stage";
    public const string Ip = "ip";
    public const string ProfileChanged = "profileChanged";
}

/// <summary>Набор наблюдений. null означает «неизвестно» (ТЗ п. 4.3).</summary>
public sealed record ObservationSet(
    int? SignalQuality = null,
    int? DropCount = null,
    FailureStage? Stage = null,
    bool? HasIpConfig = null,
    bool ProfileChanged = false)
{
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
