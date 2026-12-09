using System.Text;
using WifiWizard.Core.Diagnosis;
using Xunit;

namespace WifiWizard.Core.Tests;

public class RuleBaseTests
{
    private const string Variables = """
        "variables": [
          { "feature": "signal", "name": "s", "unit": "%", "terms": [
            { "name": "weak", "type": "linearDecreasing", "a": 30, "b": 60 } ] },
          { "feature": "drops", "name": "d", "unit": "", "terms": [
            { "name": "frequent", "type": "linearIncreasing", "a": 1, "b": 5 } ] }
        ]
        """;

    private static JsonRuleRepository Repo(string rules, string variables = Variables) =>
        new(() => new MemoryStream(Encoding.UTF8.GetBytes(
            $$"""{ "version": "t", {{variables}}, "rules": [ {{rules}} ] }""")));

    private static string RuleJson(int number, string check, bool explicitStage, string premises) =>
        $$"""{ "number": {{number}}, "check": "{{check}}", "explicitStage": {{(explicitStage ? "true" : "false")}}, "premises": [ {{premises}} ] }""";

    // ---- валидация Load() ----

    public static TheoryData<string, string> InvalidRules => new()
    {
        { "rule without premises", RuleJson(1, "Radio", false, "") },
        { "unknown feature", RuleJson(1, "Radio", false, """{ "feature": "noise", "expected": "true" }""") },
        { "fuzzy premise on crisp feature", RuleJson(1, "Radio", false, """{ "feature": "stage", "term": "weak" }""") },
        { "crisp premise on numeric feature", RuleJson(1, "Radio", false, """{ "feature": "signal", "expected": "42" }""") },
        { "stage typo", RuleJson(1, "Radio", true, """{ "feature": "stage", "expected": "Radoi" }""") },
        { "stage as number", RuleJson(1, "Radio", true, """{ "feature": "stage", "expected": "7" }""") },
        { "bool typo", RuleJson(1, "IpConfig", true, """{ "feature": "ip", "expected": "flase" }""") },
        { "profileChanged typo", RuleJson(1, "EapProfile", false, """{ "feature": "profileChanged", "expected": "yes" }""") },
        { "unknown check", RuleJson(1, "Radi0", false, """{ "feature": "ip", "expected": "true" }""") },
        { "duplicate numbers",
            RuleJson(1, "Radio", true, """{ "feature": "stage", "expected": "Radio" }""") + ", " +
            RuleJson(1, "Account", true, """{ "feature": "stage", "expected": "EapUnspecified" }""") },
    };

    [Theory]
    [MemberData(nameof(InvalidRules))]
    public void Invalid_rule_base_is_rejected_on_load(string reason, string rules)
    {
        _ = reason;
        Assert.Throws<InvalidDataException>(() => Repo(rules).Load());
    }

    [Theory]
    [InlineData(60, 30)]
    [InlineData(30, 30)]
    public void Term_with_a_not_less_than_b_is_rejected(int a, int b)
    {
        var variables = $$"""
            "variables": [ { "feature": "signal", "name": "s", "unit": "%", "terms": [
              { "name": "weak", "type": "linearDecreasing", "a": {{a}}, "b": {{b}} } ] } ]
            """;
        var rules = RuleJson(1, "Radio", false, """{ "feature": "signal", "term": "weak" }""");
        Assert.Throws<InvalidDataException>(() => Repo(rules, variables).Load());
    }

    [Fact]
    public void Valid_crisp_values_are_parsed_case_insensitively()
    {
        var rb = Repo(RuleJson(1, "IpConfig", true,
            """{ "feature": "stage", "expected": "ipconfig" }, { "feature": "ip", "expected": "False" }""")).Load();
        var engine = new FuzzyInferenceEngine(Repo(RuleJson(1, "IpConfig", true,
            """{ "feature": "stage", "expected": "ipconfig" }, { "feature": "ip", "expected": "False" }""")));
        Assert.Single(rb.Rules);
        Assert.Equal(1.0, engine.Rank(new ObservationSet(Stage: FailureStage.IpConfig, HasIpConfig: false)).First!.Score, 9);
    }

    // ---- объединение флага явного этапа внутри одной проверки ----

    // Конкурент Account с явным этапом: при равной оценке он обгоняет Radio, только если у Radio флаг false.
    private const string AccountExplicitHalf =
        """{ "number": 20, "check": "Account", "explicitStage": true, "premises": [ { "feature": "signal", "term": "weak" }, { "feature": "stage", "expected": "EapUnspecified" } ] }""";
    private const string AccountExplicitOne =
        """{ "number": 20, "check": "Account", "explicitStage": true, "premises": [ { "feature": "stage", "expected": "EapUnspecified" } ] }""";

    private static string RadioExplicitWeak(int n) =>
        RuleJson(n, "Radio", true, """{ "feature": "signal", "term": "weak" }, { "feature": "stage", "expected": "EapUnspecified" }""");
    private static string RadioImplicitDrops(int n) =>
        RuleJson(n, "Radio", false, """{ "feature": "drops", "term": "frequent" }""");

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Strictly_higher_implicit_rule_resets_explicit_flag(bool explicitFirst)
    {
        // Radio: явное правило 0,5 (сигнал 45), неявное правило 1,0 (5 обрывов): максимум даёт неявное, флаг false.
        // Account с явным этапом = 1,0 обходит Radio при равенстве оценок.
        var rules = explicitFirst
            ? $"{RadioExplicitWeak(10)}, {RadioImplicitDrops(11)}, {AccountExplicitOne}"
            : $"{RadioImplicitDrops(10)}, {RadioExplicitWeak(11)}, {AccountExplicitOne}";
        var r = new FuzzyInferenceEngine(Repo(rules)).Rank(new ObservationSet(45, 5, FailureStage.EapUnspecified));
        Assert.Equal([DiagnosticCheck.Account, DiagnosticCheck.Radio], r.Recommendations.Select(x => x.Check));
        // основание оценки Radio: только неявное правило
        Assert.Equal([explicitFirst ? 11 : 10], r.Recommendations[1].SupportingRules);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Tie_between_explicit_and_implicit_rules_keeps_explicit_flag(bool explicitFirst)
    {
        // Radio: явное правило 0,5 и неявное 0,5 (3 обрыва): ничья, флаг true.
        // Account с явным этапом = 0,5: оба с этапом, решает порядок проверок, Radio первым.
        var rules = explicitFirst
            ? $"{RadioExplicitWeak(10)}, {RadioImplicitDrops(11)}, {AccountExplicitHalf}"
            : $"{RadioImplicitDrops(10)}, {RadioExplicitWeak(11)}, {AccountExplicitHalf}";
        var r = new FuzzyInferenceEngine(Repo(rules)).Rank(new ObservationSet(45, 3, FailureStage.EapUnspecified));
        Assert.Equal([DiagnosticCheck.Radio, DiagnosticCheck.Account], r.Recommendations.Select(x => x.Check));
        Assert.Equal([10, 11], r.Recommendations[0].SupportingRules);
    }
}
