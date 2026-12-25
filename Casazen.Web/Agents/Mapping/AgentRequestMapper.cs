using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Infrastructure.Agents;
using Casazen.Infrastructure.Agents.Services;
using Casazen.Web.Agents.DTOs;

namespace Casazen.Web.Agents.Mapping;

/// <summary>The conversation as the app reads it. The labels are written at every reading, in the language of who reads; only what fits the state is shown.</summary>
public sealed class AgentRequestMapper(AgentTexts texts, AgentDtoMapper mapper)
{
    public AgentRequestStateDto State(AgentRequestView view)
    {
        ArgumentNullException.ThrowIfNull(view);

        var (request, state) = view;
        var showsDraft = request.Status is AgentRequestStatus.Proposal or AgentRequestStatus.Testing or AgentRequestStatus.Ready;
        return new AgentRequestStateDto(
            request.Id,
            AgentDtoMapper.NameOf(request.Status),
            [.. state.Messages.Select(message => new AgentRequestMessageDto(message.From, message.Text))],
            state.Question is { } question && request.Status is AgentRequestStatus.Asking or AgentRequestStatus.Conflict ? Question(state.Question!) : null,
            showsDraft && state.Proposal is { } proposal ? Proposal(proposal) : null,
            request.Status == AgentRequestStatus.Match && state.Match is { } match ? new AgentRequestMatchDto(match.FlowId, match.Name, match.Before, match.After) : null,
            request.Status == AgentRequestStatus.NotPossible && state.Gap is { } gap ? new AgentRequestGapDto(gap.Title, gap.Detail, gap.Alternative) : null,
            request.Status == AgentRequestStatus.Ready && state.Trial is { } trial ? mapper.Trial(trial) : null,
            state.Result is { } result ? new AgentRequestResultDto(AgentDtoMapper.NameOf(result.Kind), result.FlowId, result.Url, result.Label) : null);
    }

    private static AgentRequestQuestionDto Question(AgentRequestQuestion question) => new(
        question.Id, question.Text, AgentDtoMapper.NameOf(question.Kind), [.. question.Options.Select(option => new AgentRequestOptionDto(option.Key, option.Label, option.Detail))], question.AllowText);

    private AgentRequestProposalDto Proposal(AgentRequestProposal proposal) => new(
        proposal.Name,
        proposal.Definition.Goal?.Text ?? proposal.Words,
        [.. proposal.Definition.Steps.Select(step => Step(step, proposal))],
        Facts(proposal),
        AgentJson.ToElement(proposal.Definition.WithWaysOf(null)));

    private AgentRequestStepDto Step(AgentFlowStep step, AgentRequestProposal proposal)
    {
        var name = texts.Pick(step.Name) ?? texts.StepKind(step.Kind);
        var title = step is { Kind: AgentStepKind.Agent, AgentName.Length: > 0 } ? $"{step.AgentName} · {name}" : name;
        var detail = step.Kind switch
        {
            AgentStepKind.Agent => proposal.Why.GetValueOrDefault(step.Key) ?? step.Message ?? string.Join(" · ", step.Tools.Select(texts.Tool)),
            AgentStepKind.Script => proposal.Scripts.FirstOrDefault(script => script.StepKey == step.Key)?.Explanation,
            AgentStepKind.Routine => proposal.Routines.FirstOrDefault(routine => routine.StepKey == step.Key)?.Routine.Summary,
            AgentStepKind.Check => string.Join(" · ", step.Input.Select(texts.Check)),
            _ => step.Message,
        };
        return new AgentRequestStepDto(AgentDtoMapper.NameOf(step.Kind), title, string.IsNullOrWhiteSpace(detail) ? null : detail);
    }

    private List<AgentRequestFactDto> Facts(AgentRequestProposal proposal)
    {
        var definition = proposal.Definition;
        var facts = new List<AgentRequestFactDto>();
        void Add(string key, string? value)
        {
            if (!string.IsNullOrWhiteSpace(value))
                facts.Add(new AgentRequestFactDto(AgentBuilderTexts.Of(key), value));
        }

        Add("FactStarts", string.Join(" · ", definition.Triggers.Concat(RoutineStarts(proposal)).Select(texts.Trigger)));
        Add("FactHouses", proposal.Houses.Count > 0 ? string.Join(", ", proposal.Houses) : proposal.FlowId is not null && !proposal.ChangesHouses ? null : AgentBuilderTexts.Of("FactAllHouses"));
        if (!definition.IsOnlyRoutine() && definition.Limits is { MaxAmount: { } amount } limits)
            Add("FactAmount", AgentAmounts.Format(amount, limits.Currency));
        Add("FactAsks", string.Join(", ", AsksOf(definition)));
        Add("FactLinked", string.Join(", ", proposal.LinkedRoutines));
        Add("FactPauses", proposal.PausesFlowName);
        return facts;
    }

    // The start of a routine is written in the routine and not in the flow around it.
    private static IEnumerable<AgentFlowTrigger> RoutineStarts(AgentRequestProposal proposal) => proposal.Definition.IsOnlyRoutine()
        ? proposal.Routines.Select(draft => new AgentFlowTrigger
        {
            Kind = AgentTriggerKind.Event,
            Event = AgentVocabulary.NameOf(draft.Routine.Event),
            OffsetHours = (((draft.Routine.Days ?? 0) * 24) + (draft.Routine.Hours ?? 0)) is > 0 and var hours ? hours : null,
        })
        : [];

    private IEnumerable<string> AsksOf(AgentFlowDefinition definition) => definition.Ask
        .Select(code => code switch
        {
            AgentReasons.ToolAmountOverLimit when definition.Limits?.MaxAmount is null || !definition.Steps.Any(step => step.Tools.Count > 0) => null,
            AgentReasons.ToolAmountOverLimit => AgentBuilderTexts.Of("AskOverAmount"),
            AgentReasons.DeadlineAtRisk => AgentBuilderTexts.Of("AskDeadline"),
            _ => texts.Tool(code) is var tool && tool != code ? tool : texts.Check(code) is var check && check != code ? check : null,
        })
        .Concat(definition.Steps.Where(step => step.Kind == AgentStepKind.Confirm).Select(step => texts.Pick(step.Name)))
        .OfType<string>()
        .Distinct(StringComparer.CurrentCultureIgnoreCase);
}
