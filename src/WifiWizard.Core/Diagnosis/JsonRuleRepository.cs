using System.Text.Json;

namespace WifiWizard.Core.Diagnosis;

/// <summary>База правил из JSON (по логической модели ER: переменные, термы, правила, посылки).</summary>
public sealed class JsonRuleRepository(Func<Stream> open) : IRuleRepository
{
    /// <summary>Встроенная база: таблица 2 ТЗ и термы первой версии.</summary>
    public static JsonRuleRepository Default() => new(() =>
        typeof(JsonRuleRepository).Assembly.GetManifestResourceStream("rules.json")
        ?? throw new InvalidOperationException("Встроенный rules.json не найден."));

    public static JsonRuleRepository FromFile(string path) => new(() => File.OpenRead(path));

    public RuleBase Load()
    {
        using var s = open();
        using var doc = JsonDocument.Parse(s);
        var root = doc.RootElement;

        var variables = new List<LinguisticVariable>();
        foreach (var v in root.GetProperty("variables").EnumerateArray())
        {
            var terms = v.GetProperty("terms").EnumerateArray().Select(ParseTerm).ToList();
            variables.Add(new(v.GetProperty("feature").GetString()!, v.GetProperty("name").GetString()!,
                v.GetProperty("unit").GetString()!, terms));
        }

        var rules = new List<Rule>();
        foreach (var r in root.GetProperty("rules").EnumerateArray())
        {
            var premises = new List<Premise>();
            foreach (var p in r.GetProperty("premises").EnumerateArray())
            {
                var feature = p.GetProperty("feature").GetString()!;
                if (p.TryGetProperty("term", out var t))
                {
                    var term = variables.Where(x => x.FeatureCode == feature)
                        .SelectMany(x => x.Terms).FirstOrDefault(x => x.Name == t.GetString())
                        ?? throw new InvalidDataException($"Терм {t.GetString()} признака {feature} не определён.");
                    premises.Add(new FuzzyPremise(feature, term));
                }
                else premises.Add(new CrispPremise(feature, p.GetProperty("expected").GetString()!));
            }
            rules.Add(new(r.GetProperty("number").GetInt32(),
                Enum.Parse<DiagnosticCheck>(r.GetProperty("check").GetString()!),
                r.GetProperty("explicitStage").GetBoolean(), premises));
        }
        return new(root.GetProperty("version").GetString()!, variables, rules);
    }

    private static Term ParseTerm(JsonElement t)
    {
        double a = t.GetProperty("a").GetDouble(), b = t.GetProperty("b").GetDouble();
        MembershipFunction f = t.GetProperty("type").GetString() switch
        {
            "linearDecreasing" => new LinearDecreasing(a, b),
            "linearIncreasing" => new LinearIncreasing(a, b),
            "complementOfLinearDecreasing" => new Complement(new LinearDecreasing(a, b)),
            var other => throw new InvalidDataException($"Неизвестный тип функции: {other}"),
        };
        return new(t.GetProperty("name").GetString()!, f);
    }
}
