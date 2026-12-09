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

/// <summary>Чёткая посылка: степень 1 или 0.</summary>
public sealed class CrispPremise(string feature, string expected) : Premise(feature)
{
    public string Expected { get; } = expected;
    public override double? Truth(ObservationSet o) =>
        o.Get(Feature) is { } v
            ? string.Equals(v.ToString(), Expected, StringComparison.OrdinalIgnoreCase) ? 1 : 0
            : null;
}

public sealed class Rule(int number, DiagnosticCheck conclusion, bool hasExplicitStage, IReadOnlyList<Premise> premises)
{
    public int Number { get; } = number;
    public DiagnosticCheck Conclusion { get; } = conclusion;
    public bool HasExplicitStage { get; } = hasExplicitStage;
    public IReadOnlyList<Premise> Premises { get; } = premises;

    /// <summary>Истинность посылки по минимуму; null, если есть неизвестная посылка (правило пропускается).</summary>
    public double? Truth(ObservationSet o)
    {
        double min = 1;
        foreach (var p in Premises)
        {
            if (p.Truth(o) is not { } t) return null;
            min = Math.Min(min, t);
        }
        return min;
    }
}

public sealed record RuleBase(string Version, IReadOnlyList<LinguisticVariable> Variables, IReadOnlyList<Rule> Rules);

public interface IRuleRepository
{
    RuleBase Load();
}
