using System.Globalization;

namespace WifiWizard.Core.Diagnosis;

public sealed record Recommendation(DiagnosticCheck Check, double Score, IReadOnlyList<int> SupportingRules, string Explanation);

public sealed record RuleActivation(int RuleNumber, double Degree);

public enum DiagnosisOutcome
{
    /// <summary>Есть ранжированные рекомендации.</summary>
    Ranked,
    /// <summary>Отказ проверки сертификата: обязательная остановка (ТЗ п. 4.2), вывод не выполняется.</summary>
    StoppedCertificate,
    /// <summary>Данных не хватает; см. MissingFeatures.</summary>
    NeedMoreData,
    /// <summary>Данных достаточно, но положительной оценки нет.</summary>
    NoRecommendation,
}

public sealed record DiagnosisResult(
    DiagnosisOutcome Outcome,
    IReadOnlyList<Recommendation> Recommendations,
    IReadOnlyList<RuleActivation> Activations,
    IReadOnlyList<string> MissingFeatures)
{
    public Recommendation? First => Recommendations.Count > 0 ? Recommendations[0] : null;
}

public interface IDiagnosisEngine
{
    DiagnosisResult Rank(ObservationSet observations);
}

/// <summary>Нечёткий вывод по Мамдани: min для активации, max для аккумуляции, синглтонные заключения (ТЗ п. 4.4).</summary>
public sealed class FuzzyInferenceEngine(IRuleRepository repository) : IDiagnosisEngine
{
    private const double Eps = 1e-9;
    private readonly RuleBase _base = repository.Load();

    /// <summary>Загруженная база правил (для объяснения и журнала).</summary>
    public RuleBase Rules => _base;

    public DiagnosisResult Rank(ObservationSet o)
    {
        if (o.Stage == FailureStage.Certificate)
            return new(DiagnosisOutcome.StoppedCertificate, [], [], []);

        var activations = new List<RuleActivation>();
        var missing = new SortedSet<string>(StringComparer.Ordinal);
        var best = new Dictionary<DiagnosticCheck, (double Score, bool Explicit, List<int> Rules)>();

        foreach (var rule in _base.Rules)
        {
            var (knownMin, unknown) = rule.Evaluate(o);
            if (unknown.Count > 0)
            {
                // Правило пропускается. Признаки просим собрать, только если они могут его включить:
                // известная посылка с нулевой степенью гасит правило при любых значениях остальных.
                if (knownMin > 0) missing.UnionWith(unknown);
                continue;
            }
            var truth = knownMin;
            activations.Add(new(rule.Number, truth));
            if (truth <= 0 || !Allowed(rule.Conclusion, o)) continue;

            if (!best.TryGetValue(rule.Conclusion, out var cur))
                best[rule.Conclusion] = (truth, rule.HasExplicitStage, [rule.Number]);
            else if (truth > cur.Score + Eps)
                best[rule.Conclusion] = (truth, rule.HasExplicitStage, [rule.Number]);
            else if (Math.Abs(truth - cur.Score) <= Eps)
            {
                cur.Rules.Add(rule.Number);
                best[rule.Conclusion] = (cur.Score, cur.Explicit || rule.HasExplicitStage, cur.Rules);
            }
        }

        var ranked = best
            .OrderByDescending(kv => Math.Round(kv.Value.Score / Eps))
            .ThenByDescending(kv => kv.Value.Explicit)
            .ThenBy(kv => kv.Key)
            .Select(kv => new Recommendation(kv.Key, kv.Value.Score, kv.Value.Rules.Order().ToList(),
                Explain(kv.Key, kv.Value.Score, kv.Value.Rules)))
            .ToList();

        if (ranked.Count > 0) return new(DiagnosisOutcome.Ranked, ranked, activations, missing.ToList());
        return new(missing.Count > 0 ? DiagnosisOutcome.NeedMoreData : DiagnosisOutcome.NoRecommendation,
            [], activations, missing.ToList());
    }

    /// <summary>Технические предпосылки: проверку IP предлагаем только при отказе на этапе получения IP.</summary>
    private static bool Allowed(DiagnosticCheck check, ObservationSet o) =>
        check != DiagnosticCheck.IpConfig || o.Stage == FailureStage.IpConfig;

    private static string Explain(DiagnosticCheck c, double score, List<int> rules) =>
        string.Create(CultureInfo.InvariantCulture,
            $"{Name(c)}: оценка {score:0.00}, правила {string.Join(", ", rules.Order())}");

    public static string Name(DiagnosticCheck c) => c switch
    {
        DiagnosticCheck.Radio => "Радиосвязь",
        DiagnosticCheck.EapProfile => "Профиль EAP-TTLS",
        DiagnosticCheck.Account => "Учётная запись",
        DiagnosticCheck.IpConfig => "Получение IP-адреса",
        _ => throw new ArgumentOutOfRangeException(nameof(c), c, "Неизвестная проверка."),
    };
}
