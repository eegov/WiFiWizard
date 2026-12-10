namespace WifiWizard.Core.Diagnosis;

/// <summary>Посылка правила. Возвращает истинность 0..1 или null, если наблюдение неизвестно.</summary>
public abstract class Premise(string feature)
{
    public string Feature { get; } = feature;
    public abstract double? Truth(ObservationSet o);
}

public sealed class FuzzyPremise(string feature, Term term) : Premise(feature)
{
    public Term Term { get; } = term;
    public override double? Truth(ObservationSet o) => o.GetNumber(Feature) is { } x ? Term.Function.Degree(x) : null;
}

/// <summary>Чёткая посылка: степень 1 или 0. Expected уже приведён к типу признака (FailureStage или bool).</summary>
public sealed class CrispPremise(string feature, object expected) : Premise(feature)
{
    public object Expected { get; } = expected;
    public override double? Truth(ObservationSet o)
    {
        if (o.Get(Feature) is { } v) return v.Equals(Expected) ? 1 : 0;
        return Feature == Features.Stage && o.FailureStageNotApplicable ? 0 : null;
    }
}

public sealed class Rule(int number, DiagnosticCheck conclusion, bool hasExplicitStage, IReadOnlyList<Premise> premises)
{
    public int Number { get; } = number;
    public DiagnosticCheck Conclusion { get; } = conclusion;
    public bool HasExplicitStage { get; } = hasExplicitStage;
    public IReadOnlyList<Premise> Premises { get; } = premises;

    /// <summary>
    /// Минимум по известным посылкам и список признаков неизвестных посылок.
    /// Если KnownMin = 0, правило ложно при любых значениях неизвестных признаков.
    /// </summary>
    public (double KnownMin, IReadOnlyList<string> Unknown) Evaluate(ObservationSet o)
    {
        double min = 1;
        var unknown = new List<string>();
        foreach (var p in Premises)
        {
            if (p.Truth(o) is { } t) min = Math.Min(min, t);
            else unknown.Add(p.Feature);
        }
        return (min, unknown);
    }

    /// <summary>Истинность посылки по минимуму; null, если есть неизвестная посылка (правило пропускается).</summary>
    public double? Truth(ObservationSet o)
    {
        var (min, unknown) = Evaluate(o);
        return unknown.Count == 0 ? min : null;
    }
}

public sealed record RuleBase(string Version, IReadOnlyList<LinguisticVariable> Variables, IReadOnlyList<Rule> Rules);

public interface IRuleRepository
{
    RuleBase Load();
}
