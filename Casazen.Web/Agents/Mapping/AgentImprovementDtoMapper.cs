using System.Globalization;
using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Improvement;
using Casazen.Core.Agents.Models;
using Casazen.Infrastructure.Agents;
using Casazen.Infrastructure.Agents.Services;
using Casazen.Web.Agents.DTOs;

namespace Casazen.Web.Agents.Mapping;

/// <summary>A proposal as a person reads it: what went wrong, what changes, how the two versions did on the same cases.</summary>
public sealed class AgentImprovementDtoMapper(AgentTexts texts)
{
    private const string DeadlineCondition = "deadline.at_risk";

    public AgentImprovementDto Improvement(AgentImprovementView view)
    {
        ArgumentNullException.ThrowIfNull(view);

        var (candidate, results) = (view.Candidate, view.Results);
        var counted = results.Counted();
        return new AgentImprovementDto(
            candidate.Id,
            candidate.FlowId,
            view.FlowName,
            Of(results.Saving is null ? "AgentImprovementTitle" : "AgentLessAiTitle", view.FlowName),
            string.Join(' ', new[] { Mistake(results, view.SupplierName), texts.Pick(results.What) }.Where(text => !string.IsNullOrWhiteSpace(text))),
            new AgentImprovementScoreDto(candidate.BaseVersion, counted.Count(one => one.Before), counted.Count),
            new AgentImprovementScoreDto(view.NextVersion, counted.Count(one => one.After), counted.Count),
            [.. Changes(view.Before, view.After)],
            [
                .. view.Cases.Select(row => new AgentImprovementCaseDto(
                    texts.Subject(row.Case.SubjectType, row.Label),
                    new AgentImprovementEndDto(row.Case.Before, texts.Reason(row.Case.BeforeCode, null, null)),
                    new AgentImprovementEndDto(row.Case.After, texts.Reason(row.Case.AfterCode, null, null)))),
            ],
            view.CanDecide,
            candidate.CreatedAt,
            results.Saving is { } saving ? new AgentImprovementSavingDto(saving.Before, saving.After, saving.Recognized, saving.Cases) : null);
    }

    private string? Mistake(AgentImprovementResults results, string? supplier)
    {
        if (results.Saving is not null)
            return null;

        // A correction is worth a proposal by itself: «one time out of one» would say less.
        if (results.IsCorrection && results.Hits < AgentLessonPattern.MinCases)
            return Of("AgentMistakeCorrected");

        var culture = CultureInfo.CurrentUICulture;
        var day = results.Weekday is { } weekday ? culture.DateTimeFormat.GetDayName((DayOfWeek)(weekday % 7)) : string.Empty;
        var key = $"AgentMistake{AgentTextKeys.Pascal(results.Code)}";
        var (named, onDay) = (supplier is null ? null : "Named", day.Length == 0 ? null : "OnDay");
        foreach (var variant in new[] { named + onDay, named, onDay, string.Empty }.Distinct())
        {
            if (AgentImprovementTexts.Find(key + variant, culture, supplier ?? string.Empty, results.Hits, results.Total, day) is { } text)
                return text;
        }

        return Of("AgentMistakeOther" + onDay, texts.Reason(results.Code, null, null).TrimEnd('.'), results.Hits, results.Total, day);
    }

    private IEnumerable<AgentImprovementChangeDto> Changes(AgentFlowDefinition before, AgentFlowDefinition after)
    {
        for (var i = 0; i < Math.Min(before.Steps.Count, after.Steps.Count); i++)
        {
            var (old, step) = (before.Steps[i], after.Steps[i]);
            if (!string.Equals(old.Message, step.Message, StringComparison.Ordinal))
                yield return new AgentImprovementChangeDto(Of("AgentChangeTask", NameOf(old)), old.Message ?? string.Empty, step.Message ?? string.Empty);
            if (!old.After.ToHashSet(StringComparer.Ordinal).SetEquals(step.After))
                yield return new AgentImprovementChangeDto(Of("AgentChangeOrder", NameOf(old)), Order(before, old), Order(after, step));
            if (step.Way is { } way && old.Way?.Fit != way.Fit)
                yield return new AgentImprovementChangeDto(Of("AgentChangeWho", NameOf(old)), Of("AgentWhoAi"), Of(way.Ends ? "AgentWhoWhole" : "AgentWhoReads"));
            if (!string.Equals(old.When, step.When, StringComparison.Ordinal))
                yield return new AgentImprovementChangeDto(Of("AgentChangeCondition", NameOf(old)), Condition(before, old.When), Condition(after, step.When));
        }

        for (var i = 0; i < Math.Min(before.Triggers.Count, after.Triggers.Count); i++)
        {
            var (old, start) = (texts.Trigger(before.Triggers[i]), texts.Trigger(after.Triggers[i]));
            if (!string.Equals(old, start, StringComparison.Ordinal))
                yield return new AgentImprovementChangeDto(Of("AgentChangeStart"), old, start);
        }
    }

    private string Order(AgentFlowDefinition definition, AgentFlowStep step) =>
        step.After.Count == 0 ? Of("AgentOrderFirst") : Of("AgentOrderAfter", string.Join(", ", step.After.Select(key => NameOf(definition.Find(key)))));

    private string Condition(AgentFlowDefinition definition, string? when)
    {
        if (when is null)
            return Of("AgentWhenAlways");

        var condition = AgentFlowCondition.Parse(when);
        var not = condition.Negated ? "Not" : string.Empty;
        return condition is { StepKey: { } key, StepOutcome: { } outcome } ? Of($"AgentWhen{not}{outcome}", NameOf(definition.Find(key)))
            : condition.Code == DeadlineCondition ? Of($"AgentWhen{not}Deadline")
            : Of($"AgentWhen{not}Check", texts.Check(condition.Code));
    }

    private string NameOf(AgentFlowStep? step) => step switch
    {
        null => texts.StepKind(AgentStepKind.Agent),
        { Kind: AgentStepKind.Agent, AgentName.Length: > 0 } => step.AgentName,
        _ => texts.Pick(step.Name) ?? texts.StepKind(step.Kind),
    };

    private string Of(string key, params object[] values) => texts.Pick(AgentImprovementTexts.Of(key, values)) ?? string.Empty;
}
