using System.Globalization;

namespace WifiWizard.Core.Diagnosis;

/// <summary>Объяснение рекомендации: какие правила сработали и с какими степенями посылок (ТЗ п. 4.4).</summary>
public static class RuleExplainer
{
    private static readonly CultureInfo Ru = CultureInfo.GetCultureInfo("ru-RU");

    /// <summary>Строки вида «Правило 1. Сигнал слабый (степень 0,60) и обрывы частые (степень 0,75): радиосвязь, min(0,60; 0,75) = 0,60.»</summary>
    public static IReadOnlyList<string> Explain(RuleBase rules, DiagnosisResult result, ObservationSet o)
    {
        var lines = new List<string>();
        foreach (var rec in result.Recommendations)
            foreach (var number in rec.SupportingRules)
                if (rules.Rules.FirstOrDefault(r => r.Number == number) is { } rule)
                    lines.Add(Line(rule, o));
        return lines;
    }

    public static string Line(Rule rule, ObservationSet o)
    {
        var parts = new List<string>();
        var degrees = new List<double>();
        foreach (var p in rule.Premises)
        {
            var t = p.Truth(o) ?? 0;
            degrees.Add(t);
            parts.Add(p switch
            {
                FuzzyPremise f => $"{Feature(f.Feature)} {Term(f.Term.Name)} (степень {N(t)})",
                CrispPremise c => Crisp(c),
                _ => p.Feature,
            });
        }
        var text = string.Join(" и ", parts);
        text = char.ToUpper(text[0], Ru) + text[1..];
        var truth = degrees.Min();
        var formula = rule.Premises.Count(p => p is FuzzyPremise) > 1
            ? $"min({string.Join("; ", degrees.Select(N))}) = {N(truth)}"
            : N(truth);
        var name = FuzzyInferenceEngine.Name(rule.Conclusion);
        name = char.ToLower(name[0], Ru) + name[1..];
        return $"Правило {rule.Number}. {text}: {name}, {formula}.";
    }

    public static string N(double v) => v.ToString("0.00", Ru);

    private static string Feature(string f) => f switch
    {
        Features.Signal => "сигнал",
        Features.Drops => "обрывы",
        _ => f,
    };

    private static string Term(string t) => t switch
    {
        "weak" => "слабый",
        "sufficient" => "достаточный",
        "frequent" => "частые",
        _ => t,
    };

    private static string Crisp(CrispPremise c) => (c.Feature, c.Expected) switch
    {
        (Features.Stage, FailureStage s) => "этап отказа: " + StageName(s),
        (Features.Ip, false) => "IP-адреса нет",
        (Features.ProfileChanged, true) => "профиль изменён после сверки",
        _ => $"{c.Feature} = {c.Expected}",
    };

    public static string StageName(FailureStage s) => s switch
    {
        FailureStage.Radio => "радиосвязь",
        FailureStage.Certificate => "сертификат сервера",
        FailureStage.EapUnspecified => "EAP без указания причины",
        FailureStage.IpConfig => "получение IP-адреса",
        _ => s.ToString(),
    };
}
