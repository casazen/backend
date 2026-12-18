using Casazen.Core.Assistant;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Services;
using Xunit;

namespace Casazen.Tests.Unit.Assistant;

public sealed class AutoSendRulesTests
{
    private static readonly TimeOnly Noon = new(12, 0);

    [Fact]
    public void Evaluate_EverythingHolds_Allows()
    {
        var verdict = AutoSendRules.Evaluate(Context(), featureEnabled: true, Noon);

        Assert.True(verdict.Allowed);
        Assert.Empty(verdict.FailureCodes);
    }

    [Fact]
    public void Evaluate_FeatureOff_RefusesWithTheNotEnabledCodeOnly()
    {
        var verdict = AutoSendRules.Evaluate(Context(), featureEnabled: false, Noon);

        Assert.False(verdict.Allowed);
        Assert.Equal([AutoSendVerdict.NotEnabledCode], verdict.FailureCodes);
    }

    [Theory]
    [InlineData(0.89, false)]
    [InlineData(0.90, true)]
    [InlineData(0.95, true)]
    public void Evaluate_ConfidenceEqualOrAboveTheThreshold_IsEnough(double score, bool allowed)
    {
        var verdict = AutoSendRules.Evaluate(Context(score: (decimal)score), featureEnabled: true, Noon);

        Assert.Equal(allowed, verdict.Allowed);
        Assert.Equal(!allowed, verdict.FailureCodes.Contains(AutoSendRules.BelowThresholdCode));
    }

    [Fact]
    public void Evaluate_SwitchOff_Refuses()
    {
        var verdict = AutoSendRules.Evaluate(Context(autoSend: false), featureEnabled: true, Noon);

        Assert.Equal([AutoSendRules.SwitchOffCode], verdict.FailureCodes);
    }

    [Fact]
    public void Evaluate_AssistantOff_RefusesEvenWithTheSwitchOn()
    {
        var verdict = AutoSendRules.Evaluate(Context(enabled: false), featureEnabled: true, Noon);

        Assert.Equal([AutoSendRules.SwitchOffCode], verdict.FailureCodes);
    }

    [Fact]
    public void Evaluate_TheHostCannotLiftThePlatformRules()
    {
        var verdict = AutoSendRules.Evaluate(
            Context(situation: AssistantSituation.DiscountRequest, sensitive: SensitiveCategory.Money, urgency: AssistantUrgency.Urgent, conflict: true),
            featureEnabled: true,
            Noon);

        Assert.False(verdict.Allowed);
        Assert.Equal(
            [AutoSendRules.SensitiveCode, AutoSendRules.SituationNotAutomaticCode, AutoSendRules.UrgentCode, AutoSendRules.SourcesConflictCode],
            verdict.FailureCodes);
    }

    [Fact]
    public void Evaluate_OtherSituation_IsNeverAutomatic()
    {
        var verdict = AutoSendRules.Evaluate(Context(situation: AssistantSituation.Other), featureEnabled: true, Noon);

        Assert.Equal([AutoSendRules.SituationNotAutomaticCode], verdict.FailureCodes);
    }

    [Fact]
    public void Evaluate_ABrokenSoftRule_Refuses()
    {
        var verdict = AutoSendRules.Evaluate(Context(broken: [AssistantConfidence.SignatureRule]), featureEnabled: true, Noon);

        Assert.Equal([AutoSendRules.BrokenRulesCode], verdict.FailureCodes);
    }

    [Theory]
    [InlineData(9, 0, 21, 0, 12, 0, true)]
    [InlineData(9, 0, 21, 0, 21, 0, false)]
    [InlineData(9, 0, 21, 0, 8, 59, false)]
    [InlineData(22, 0, 6, 0, 23, 30, true)]
    [InlineData(22, 0, 6, 0, 5, 59, true)]
    [InlineData(22, 0, 6, 0, 12, 0, false)]
    public void WithinHours_HandlesWindowsThatCrossMidnight(int fromH, int fromM, int toH, int toM, int atH, int atM, bool within)
    {
        Assert.Equal(within, AutoSendRules.WithinHours(new TimeOnly(fromH, fromM), new TimeOnly(toH, toM), new TimeOnly(atH, atM)));
    }

    [Fact]
    public void Evaluate_OutsideTheHours_Refuses()
    {
        var rules = Rules() with { HoursFrom = new TimeOnly(9, 0), HoursTo = new TimeOnly(18, 0) };

        var verdict = AutoSendRules.Evaluate(Context(rules: rules), featureEnabled: true, new TimeOnly(19, 0));

        Assert.Equal([AutoSendRules.OutsideHoursCode], verdict.FailureCodes);
    }

    private static EffectiveAssistantRules Rules(bool enabled = true, bool autoSend = true) =>
        EffectiveAssistantRules.Defaults with { Enabled = enabled, AutoSend = autoSend, ConfidenceThreshold = 0.9m };

    private static AutoSendContext Context(
        decimal score = 0.95m,
        bool enabled = true,
        bool autoSend = true,
        AssistantSituation situation = AssistantSituation.Parking,
        SensitiveCategory sensitive = SensitiveCategory.None,
        AssistantUrgency urgency = AssistantUrgency.Normal,
        bool conflict = false,
        IReadOnlyList<string>? broken = null,
        EffectiveAssistantRules? rules = null) =>
        new(
            Guid.NewGuid(),
            Guid.NewGuid(),
            "ota:thread",
            situation,
            AssistantMode.Draft,
            null,
            urgency,
            sensitive,
            [],
            new AssistantConfidenceScore(score, score, 1m, 1m, broken ?? []),
            rules ?? Rules(enabled, autoSend),
            FromTemplate: false,
            Simulation: false,
            AtUtc: new DateTime(2026, 12, 17, 11, 0, 0, DateTimeKind.Utc),
            SourcesConflict: conflict);
}
