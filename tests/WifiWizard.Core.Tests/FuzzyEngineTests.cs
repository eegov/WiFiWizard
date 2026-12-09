using WifiWizard.Core.Diagnosis;
using Xunit;

namespace WifiWizard.Core.Tests;

public class FuzzyEngineTests
{
    private static readonly FuzzyInferenceEngine Engine = new(JsonRuleRepository.Default());

    [Fact]
    public void Example_from_TZ_42_percent_4_drops_EAP()
    {
        var r = Engine.Rank(new ObservationSet(42, 4, FailureStage.EapUnspecified, true));

        Assert.Equal(DiagnosisOutcome.Ranked, r.Outcome);
        Assert.Equal(2, r.Recommendations.Count);
        Assert.Equal(DiagnosticCheck.Radio, r.Recommendations[0].Check);
        Assert.Equal(0.60, r.Recommendations[0].Score, 9);
        Assert.Equal(DiagnosticCheck.Account, r.Recommendations[1].Check);
        Assert.Equal(0.40, r.Recommendations[1].Score, 9);
        Assert.Equal([1, 3], r.Recommendations[0].SupportingRules);
        // степени активации правил: 1 -> 0,60; 3 -> 0,60; 4 -> 0,40
        Assert.Equal(0.60, r.Activations.Single(a => a.RuleNumber == 1).Degree, 9);
        Assert.Equal(0.60, r.Activations.Single(a => a.RuleNumber == 3).Degree, 9);
        Assert.Equal(0.40, r.Activations.Single(a => a.RuleNumber == 4).Degree, 9);
    }

    [Theory]
    [InlineData(0, 1.0)] [InlineData(30, 1.0)] [InlineData(45, 0.5)] [InlineData(60, 0.0)] [InlineData(100, 0.0)]
    public void Weak_signal_membership(int signal, double expected)
    {
        var t = Terms("signal", "weak");
        Assert.Equal(expected, t.Function.Degree(signal), 9);
        Assert.Equal(1 - expected, Terms("signal", "sufficient").Function.Degree(signal), 9);
    }

    [Theory]
    [InlineData(0, 0.0)] [InlineData(1, 0.0)] [InlineData(3, 0.5)] [InlineData(5, 1.0)] [InlineData(9, 1.0)]
    public void Frequent_drops_membership(int drops, double expected) =>
        Assert.Equal(expected, Terms("drops", "frequent").Function.Degree(drops), 9);

    [Fact]
    public void Equal_scores_explicit_stage_rule_wins_over_check_order()
    {
        // Radio (правило 1, без этапа) = 1,0; IpConfig (правило 6, этап) = 1,0.
        // По порядку проверок Radio раньше IpConfig, но правило с этапом важнее.
        var r = Engine.Rank(new ObservationSet(10, 6, FailureStage.IpConfig, false));
        Assert.Equal([DiagnosticCheck.IpConfig, DiagnosticCheck.Radio], r.Recommendations.Select(x => x.Check));
        Assert.Equal(1.0, r.Recommendations[0].Score, 9);
        Assert.Equal(1.0, r.Recommendations[1].Score, 9);
    }

    [Fact]
    public void Equal_scores_without_explicit_stage_use_check_order()
    {
        // Правило 5 (EapProfile) = 1; правило 1 (Radio, без этапа) = 1: порядок проверок, Radio раньше.
        var r = Engine.Rank(new ObservationSet(10, 6, null, null, ProfileChanged: true));
        Assert.Equal([DiagnosticCheck.Radio, DiagnosticCheck.EapProfile], r.Recommendations.Select(x => x.Check));
    }

    [Fact]
    public void Explicit_stage_beats_check_order()
    {
        // Account (правило 4, этап) = 1,0 при сигнале 100; EapProfile (правило 5, без этапа) = 1,0.
        // По порядку проверок EapProfile раньше Account, но этап важнее.
        var r = Engine.Rank(new ObservationSet(100, null, FailureStage.EapUnspecified, null, ProfileChanged: true));
        Assert.Equal([DiagnosticCheck.Account, DiagnosticCheck.EapProfile], r.Recommendations.Select(x => x.Check));
    }

    [Fact]
    public void Unknown_premise_skips_rule_and_unknown_signal_hides_rules_3_4()
    {
        var r = Engine.Rank(new ObservationSet(null, null, FailureStage.EapUnspecified));
        Assert.Equal(DiagnosisOutcome.NeedMoreData, r.Outcome);
        // правило 6 уже ложно по этапу, поэтому ip не нужен; правила 1 и 3 ждут сигнал и обрывы
        Assert.Equal(["drops", "signal"], r.MissingFeatures);
        Assert.DoesNotContain(r.Activations, a => a.RuleNumber is 1 or 3 or 4);
    }

    [Fact]
    public void Known_zero_premise_does_not_request_unknown_drops()
    {
        // weak(80) = 0, поэтому правило 1 ложно при любых обрывах; правило 6 ложно (IP есть)
        var r = Engine.Rank(new ObservationSet(80, null, FailureStage.IpConfig, true));
        Assert.Equal(DiagnosisOutcome.NoRecommendation, r.Outcome);
        Assert.Empty(r.MissingFeatures);
    }

    [Fact]
    public void Known_zero_premise_does_not_request_unknown_signal()
    {
        // frequent(0) = 0 гасит правило 1; правила 3 и 4 ложны по этапу; правило 6 ложно (IP есть)
        var r = Engine.Rank(new ObservationSet(null, 0, FailureStage.IpConfig, true));
        Assert.Equal(DiagnosisOutcome.NoRecommendation, r.Outcome);
        Assert.Empty(r.MissingFeatures);
    }

    [Fact]
    public void Explanation_uses_invariant_culture()
    {
        var prev = System.Globalization.CultureInfo.CurrentCulture;
        try
        {
            System.Globalization.CultureInfo.CurrentCulture = new System.Globalization.CultureInfo("ru-RU");
            var r = Engine.Rank(new ObservationSet(42, 4, FailureStage.EapUnspecified, true));
            Assert.Contains("0.60", r.First!.Explanation);
        }
        finally { System.Globalization.CultureInfo.CurrentCulture = prev; }
    }

    [Theory]
    [InlineData(-1, null)] [InlineData(101, null)] [InlineData(null, -1)]
    public void Observation_values_out_of_range_are_rejected(int? signal, int? drops) =>
        Assert.Throws<ArgumentOutOfRangeException>(() => new ObservationSet(signal, drops));

    [Fact]
    public void Observation_with_expression_is_validated_too() =>
        Assert.Throws<ArgumentOutOfRangeException>(() => new ObservationSet(50) with { SignalQuality = 150 });

    [Theory]
    [InlineData(0, 0)] [InlineData(100, 99)]
    public void Observation_boundary_values_are_accepted(int signal, int drops) =>
        Assert.Equal(signal, new ObservationSet(signal, drops).SignalQuality);

    [Fact]
    public void Partial_data_still_ranks_known_rules()
    {
        var r = Engine.Rank(new ObservationSet(null, null, FailureStage.Radio));
        Assert.Equal(DiagnosisOutcome.Ranked, r.Outcome);
        Assert.Equal(DiagnosticCheck.Radio, r.First!.Check);
        Assert.Equal(1.0, r.First.Score, 9);
    }

    [Fact]
    public void Enough_data_but_no_positive_score_gives_no_recommendation()
    {
        var r = Engine.Rank(new ObservationSet(80, 0, FailureStage.IpConfig, true));
        // правило 6: этап IpConfig, но IP есть -> 0; остальные 0; неизвестных посылок нет
        Assert.Equal(DiagnosisOutcome.NoRecommendation, r.Outcome);
        Assert.Empty(r.Recommendations);
    }

    [Fact]
    public void Ip_check_offered_only_when_ip_missing_at_ip_stage()
    {
        var r = Engine.Rank(new ObservationSet(80, 0, FailureStage.IpConfig, false));
        Assert.Equal(DiagnosticCheck.IpConfig, r.First!.Check);
        Assert.Equal(1.0, r.First.Score, 9);
    }

    [Fact]
    public void Certificate_failure_stops_regardless_of_other_observations()
    {
        var r = Engine.Rank(new ObservationSet(10, 9, FailureStage.Certificate, false, ProfileChanged: true));
        Assert.Equal(DiagnosisOutcome.StoppedCertificate, r.Outcome);
        Assert.Empty(r.Recommendations);
    }

    [Fact]
    public void Rule_base_matches_table_2()
    {
        var rb = JsonRuleRepository.Default().Load();
        Assert.Equal(6, rb.Rules.Count);
        Assert.Equal(3, rb.Variables.Sum(v => v.Terms.Count));
        Assert.Equal(
            [DiagnosticCheck.Radio, DiagnosticCheck.Radio, DiagnosticCheck.Radio, DiagnosticCheck.Account,
             DiagnosticCheck.EapProfile, DiagnosticCheck.IpConfig],
            rb.Rules.Select(x => x.Conclusion));
        Assert.Equal([1, 2, 3, 4, 5, 6], rb.Rules.Select(x => x.Number));
        Assert.Equal([false, true, true, true, false, true], rb.Rules.Select(x => x.HasExplicitStage));
        Assert.Equal(
            ["signal:weak drops:frequent", "stage=Radio", "signal:weak stage=EapUnspecified",
             "signal:sufficient stage=EapUnspecified", "profileChanged=True", "stage=IpConfig ip=False"],
            rb.Rules.Select(r => string.Join(" ", r.Premises.Select(Describe))));
    }

    private static string Describe(Premise p) => p switch
    {
        FuzzyPremise f => $"{f.Feature}:{f.Term.Name}",
        CrispPremise c => $"{c.Feature}={c.Expected}",
        _ => throw new InvalidOperationException(),
    };

    private static Term Terms(string feature, string name) =>
        JsonRuleRepository.Default().Load().Variables.Single(v => v.FeatureCode == feature).Terms.Single(t => t.Name == name);
}
