using System.Text.Json;

namespace WifiWizard.Core.Diagnosis;

/// <summary>
/// База правил из JSON (по логической модели ER: переменные, термы, правила, посылки).
/// Load() проверяет базу целиком и при ошибке бросает InvalidDataException, чтобы ошибка
/// в данных не проявилась позже как «вечный 0» или исключение во время вывода.
/// </summary>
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
            var feature = v.GetProperty("feature").GetString()!;
            if (Features.KindOf(feature) != FeatureKind.Number)
                throw new InvalidDataException($"Лингвистическая переменная возможна только для числового признака, а не для «{feature}».");
            var terms = v.GetProperty("terms").EnumerateArray().Select(t => ParseTerm(feature, t)).ToList();
            if (terms.Count == 0)
                throw new InvalidDataException($"У переменной «{feature}» нет термов.");
            variables.Add(new(feature, v.GetProperty("name").GetString()!, v.GetProperty("unit").GetString()!, terms));
        }

        var rules = new List<Rule>();
        var numbers = new HashSet<int>();
        foreach (var r in root.GetProperty("rules").EnumerateArray())
        {
            var number = r.GetProperty("number").GetInt32();
            if (!numbers.Add(number))
                throw new InvalidDataException($"Номер правила {number} повторяется.");

            var checkText = r.GetProperty("check").GetString();
            if (!Enum.TryParse<DiagnosticCheck>(checkText, ignoreCase: false, out var check) || !Enum.IsDefined(check)
                || int.TryParse(checkText, out _))
                throw new InvalidDataException($"Правило {number}: неизвестная проверка «{checkText}».");

            var premises = r.GetProperty("premises").EnumerateArray().Select(p => ParsePremise(number, p, variables)).ToList();
            if (premises.Count == 0)
                throw new InvalidDataException($"Правило {number}: нет посылок (по модели данных у правила 1..* посылок).");

            rules.Add(new(number, check, r.GetProperty("explicitStage").GetBoolean(), premises));
        }
        return new(root.GetProperty("version").GetString()!, variables, rules);
    }

    private static Premise ParsePremise(int rule, JsonElement p, List<LinguisticVariable> variables)
    {
        var feature = p.GetProperty("feature").GetString()!;
        var kind = Features.KindOf(feature)
            ?? throw new InvalidDataException($"Правило {rule}: неизвестный признак «{feature}».");

        if (p.TryGetProperty("term", out var t))
        {
            if (kind != FeatureKind.Number)
                throw new InvalidDataException($"Правило {rule}: нечёткая посылка на нечисловом признаке «{feature}».");
            var term = variables.Where(x => x.FeatureCode == feature)
                .SelectMany(x => x.Terms).FirstOrDefault(x => x.Name == t.GetString())
                ?? throw new InvalidDataException($"Правило {rule}: терм «{t.GetString()}» признака «{feature}» не определён.");
            return new FuzzyPremise(feature, term);
        }

        var text = p.GetProperty("expected").GetString();
        object expected = kind switch
        {
            FeatureKind.Stage when text is not null && !int.TryParse(text, out _)
                && Enum.TryParse<FailureStage>(text, ignoreCase: true, out var stage) && Enum.IsDefined(stage) => stage,
            FeatureKind.Bool when bool.TryParse(text, out var b) => b,
            FeatureKind.Number => throw new InvalidDataException(
                $"Правило {rule}: чёткая посылка на числовом признаке «{feature}», для него нужен терм."),
            _ => throw new InvalidDataException(
                $"Правило {rule}: значение «{text}» не подходит к типу признака «{feature}» ({kind})."),
        };
        return new CrispPremise(feature, expected);
    }

    private static Term ParseTerm(string feature, JsonElement t)
    {
        var name = t.GetProperty("name").GetString()!;
        double a = t.GetProperty("a").GetDouble(), b = t.GetProperty("b").GetDouble();
        if (!(a < b))
            throw new InvalidDataException($"Терм «{name}» признака «{feature}»: нужно a < b, а задано a = {a}, b = {b}.");
        MembershipFunction f = t.GetProperty("type").GetString() switch
        {
            "linearDecreasing" => new LinearDecreasing(a, b),
            "linearIncreasing" => new LinearIncreasing(a, b),
            "complementOfLinearDecreasing" => new Complement(new LinearDecreasing(a, b)),
            var other => throw new InvalidDataException($"Терм «{name}»: неизвестный тип функции «{other}»."),
        };
        return new(name, f);
    }
}
