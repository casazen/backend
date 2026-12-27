using System.Text.Json;
using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Entities;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Improvement;
using Casazen.Core.Agents.Models;
using Casazen.Web.Agents.DTOs;
using Casazen.Web.DTOs.Routines;

namespace Casazen.Web.Agents.Mapping;

public sealed class AgentDtoMapper(AgentTexts texts)
{
    private const string OwnName = "CasaZen";

    public static string NameOf<T>(T value)
        where T : struct, Enum =>
        JsonNamingPolicy.CamelCase.ConvertName(value.ToString());

    public AgentFlowSummaryDto Summary(AgentFlowView view)
    {
        ArgumentNullException.ThrowIfNull(view);

        var (flow, definition) = (view.Flow, view.Definition);
        return new AgentFlowSummaryDto(
            flow.Id,
            flow.Name,
            view.Version.Goal,
            NameOf(flow.Status),
            NameOf(flow.Autonomy),
            definition.Steps.Select(step => new AgentLabelDto(NameOf(step.Kind), step is { Kind: AgentStepKind.Agent, AgentName.Length: > 0 } ? step.AgentName : texts.StepKind(step.Kind))).Distinct().ToList(),
            view.Version.Number,
            Person(view, flow.CreatedByUserId),
            Person(view, flow.OwnerUserId),
            view.CanEdit,
            Trigger(view),
            new AgentFlowStatsDto(view.Stats.Done30Days, view.Stats.Total30Days, view.Stats.AskedYou30Days, view.Stats.Running, view.Stats.TokensPerCase, view.Stats.TokensThisMonth),
            flow.RoutineId,
            flow.BuiltinKey,
            definition.UsesAi(),
            flow.UpdatedAt);
    }

    public AgentFlowDetailDto Detail(AgentFlowView view)
    {
        ArgumentNullException.ThrowIfNull(view);

        var detail = view.Detail ?? throw new ArgumentException("The view has no detail.", nameof(view));
        var (flow, definition) = (view.Flow, view.Definition);
        var limits = definition.Limits ?? new AgentFlowLimits();
        return new AgentFlowDetailDto(Summary(view))
        {
            Definition = AgentJson.ToElement(definition.WithWaysOf(null)),
            Steps = definition.Steps.Select(step => Step(step, detail)).ToList(),
            Limits = new AgentFlowLimitsDto(flow.MaxAmount, limits.Currency, limits.MaxSteps, limits.MaxTokens),
            Asks = definition.Ask,
            PropertyIds = flow.PropertyIds,
            Versions = detail.Versions.Select(version => Version(view, version, detail.Outdated)).ToList(),
            Scripts = detail.Scripts.Select(script => new AgentFlowScriptDto(
                script.StepKey,
                script.Explanation,
                script.AllowedFunctions.Where(name => IsRead(detail, name)).Select(texts.Tool).ToList(),
                script.AllowedFunctions.Where(name => !IsRead(detail, name)).Select(texts.Tool).ToList())).ToList(),
            // An address nobody added yet is there too, still to confirm: that is where the person confirms it from.
            Webhooks = definition.Steps
                .Where(step => step is { Kind: AgentStepKind.Webhook, Target: not null })
                .Select(step => (step.Key, step.Target, Known: detail.WebhookTargets.GetValueOrDefault(step.Target!)))
                .Select(row => new AgentFlowWebhookDto(row.Key, row.Known?.Host ?? row.Target!, row.Known?.Status == AgentWebhookTargetStatus.Confirmed, row.Known?.IncludesGuests == true)).ToList(),
            Routine = detail.Routine is null ? null : RoutineDto.From(detail.Routine),
            Notice = detail.Notice is null ? null : Notice(flow, detail.Notice, view.People),
        };
    }

    public AgentNoticeDto Notice(AgentFlow flow, AgentFlowNotice notice, IReadOnlyDictionary<string, string?> people)
    {
        ArgumentNullException.ThrowIfNull(flow);
        ArgumentNullException.ThrowIfNull(notice);
        ArgumentNullException.ThrowIfNull(people);

        var items = AgentNoticeItem.Of(notice)
            .Select(item => new AgentNoticeItemDto(texts.Pick(item.Title) ?? string.Empty, texts.Pick(item.Detail) ?? string.Empty)).ToList();

        // The first item of an update is the sentence itself, the others are what became possible. A flow that changed hands has its sentence only.
        var isUpdate = notice.FromVersion != notice.ToVersion || notice.Status != AgentFlowNoticeStatus.Applied;
        return new AgentNoticeDto(
            notice.Id, flow.Id, flow.Name, items.Count == 0 ? string.Empty : items[0].Detail, isUpdate ? items.Skip(1).ToList() : items, notice.FromVersion, notice.ToVersion, NameOf(notice.Status),
            notice.CreatedAt, AgentNoticeItem.PreviousOwnerOf(notice) is { } previous && people.GetValueOrDefault(previous) is { } name ? new AgentPersonDto(previous, name) : null);
    }

    public AgentTrialDto Trial(AgentTrial trial)
    {
        ArgumentNullException.ThrowIfNull(trial);

        return new AgentTrialDto(
            trial.Cases.Select(item => new AgentTrialCaseDto(
                texts.Subject(item.Subject.Type, item.Label), NameOf(item.Outcome),
                item.Outcome == AgentTrialOutcome.Ask ? texts.Asked(item.ReasonCode, item.Facts) : texts.Reason(item.ReasonCode, null, item.Facts))).ToList(),
            new AgentTrialSummaryDto(
                trial.Cases.Count(item => item.Outcome == AgentTrialOutcome.Ok),
                trial.Cases.Count(item => item.Outcome == AgentTrialOutcome.Ask),
                trial.Cases.Count(item => item.Outcome == AgentTrialOutcome.Fail)));
    }

    public AgentRunSummaryDto Summary(AgentRunView view)
    {
        ArgumentNullException.ThrowIfNull(view);

        var run = view.Run;
        return new AgentRunSummaryDto(
            run.Id,
            run.FlowId,
            view.FlowName,
            new AgentSubjectDto(run.SubjectType, run.SubjectId, texts.Subject(run.SubjectType, view.Subject)),
            NameOf(run.Status),
            run.StartedAt,
            run.EndedAt,
            run.Deadline,
            run.TokensUsed,
            view.OpenWait is { } wait ? Question(wait, view.CanAnswer) : null,
            view.Assignee is { } person ? new AgentRunAssigneeDto(person.Name, person.IsMe) : null);
    }

    public AgentRunDetailDto Detail(AgentRunView view)
    {
        ArgumentNullException.ThrowIfNull(view);

        var detail = view.Detail ?? throw new ArgumentException("The view has no detail.", nameof(view));
        return new AgentRunDetailDto(Summary(view))
        {
            Goal = detail.Goal,
            Checks = detail.Checks.Select(check => new AgentRunCheckDto(check.Key, texts.Check(check.Key), check.Value)).ToList(),

            // A line with no outcome is an action still under way: it has nothing to tell yet.
            Steps = detail.Steps.Where(step => step.Outcome is not null).Select(step => Step(step, detail.Definition)).ToList(),
            Version = view.Run.FlowVersionNumber,
            CanResume = detail.CanResume,
            CanCancel = detail.CanCancel,
        };
    }

    public AgentSettingsDto Settings(AgentSettingsView view)
    {
        ArgumentNullException.ThrowIfNull(view);

        return new AgentSettingsDto(
            NameOf(view.Settings.DefaultAutonomy),
            view.Settings.DefaultMaxAmount,
            view.Settings.MemoryEnabled,
            view.Settings.ImprovementsEnabled,
            view.Settings.SuggestionsEnabled,
            new AgentCreditDto(view.Credit.Used, view.Credit.Included, view.Credit.Agents, view.Credit.Updates),
            view.WebhookTargets.Select(WebhookTarget).ToList());
    }

    public static AgentWebhookTargetDto WebhookTarget(AgentWebhookTarget target)
    {
        ArgumentNullException.ThrowIfNull(target);
        return new AgentWebhookTargetDto(target.Id, target.Host, target.ConfirmedAt, target.IncludesGuests, target.GuestsConfirmedAt);
    }

    public AgentQuestionDto? Question(AgentWait wait, bool canAnswer)
    {
        ArgumentNullException.ThrowIfNull(wait);

        if (AgentJson.Read<AgentQuestion>(wait.QuestionJson) is not { } question)
            return null;

        var text = texts.Question(question);
        return new AgentQuestionDto(
            wait.Id,
            wait.Code,
            text.Title,
            text.Detail,
            wait.Deadline,
            question.Options.Select(option => new AgentQuestionOptionDto(option.Key, text.Options[option.Key], option.Primary)).ToList(),
            question.Input is null ? null : new AgentQuestionInputDto(question.Input.Kind, question.Input.Value, question.Input.Kind == AgentQuestionInput.AmountKind ? question.Currency : null),
            canAnswer);
    }

    private AgentLabelDto Trigger(AgentFlowView view)
    {
        var first = view.Definition.Triggers.Count > 0 ? view.Definition.Triggers[0] : null;
        return new AgentLabelDto(NameOf(first?.Kind ?? AgentTriggerKind.Request), view.Flow.BuiltinKey is { } key ? texts.Of($"{AgentBuiltinTexts.ResourceOf(key)}Start") : texts.Trigger(first));
    }

    // Nobody signed the routines of before: they belong to the administrators.
    private AgentPersonDto Person(AgentFlowView view, string userId) =>
        texts.Person(userId, view.People)
        ?? new(userId, view.Flow.BuiltinKey is not null ? OwnName : texts.Of(userId.Length == 0 ? "AgentPersonAdministrators" : "AgentPersonGone"));

    private AgentFlowStepDto Step(AgentFlowStep step, AgentFlowDetailView detail)
    {
        var name = texts.Pick(step.Name);
        var title = step is { Kind: AgentStepKind.Agent, AgentName.Length: > 0 } ? step.AgentName : name ?? texts.StepKind(step.Kind);
        return new AgentFlowStepDto(
            step.Key,
            NameOf(step.Kind),
            title,
            title == name || name is null ? step.Message : name,
            step.AgentName,
            step.Tools,
            detail.StepStatuses.TryGetValue(step.Key, out var status) ? status == AgentRunStatus.Running ? "running" : "waiting" : "idle");
    }

    private AgentRunStepDto Step(AgentStep step, AgentFlowDefinition definition)
    {
        var planned = definition.Find(step.StepKey);
        var facts = AgentJson.Read<Dictionary<string, string>>(step.DetailJson);
        return new AgentRunStepDto(
            step.Number,
            NameOf(step.Kind),
            string.IsNullOrEmpty(step.AgentName) ? texts.StepKind(step.Kind) : step.AgentName,
            step.Tool is { } tool ? texts.Tool(tool) : texts.Pick(planned?.Name) ?? texts.StepKind(step.Kind),
            texts.Reason(step.ReasonCode, step.Outcome, facts),
            NameOf(step.Outcome!.Value),
            step.CompletedAt ?? step.StartedAt,
            (AgentJson.Read<List<AgentEvidence>>(step.EvidenceJson) ?? []).Where(CanOpen).Select(proof => new AgentProofDto(proof.Kind, proof.Reference)).ToList());
    }

    private AgentFlowVersionDto Version(AgentFlowView view, AgentFlowVersion version, IReadOnlySet<int> outdated)
    {
        var active = version.Number == view.Flow.ActiveVersion;
        var author = version.Author switch
        {
            AgentVersionAuthor.Builder => "Builder",
            AgentVersionAuthor.System => OwnName,
            _ => version.AuthorUserId is { } id ? Person(view, id).Name : null,
        };
        var reason = version.Reason is AgentFlowUpdateReasons.Version or AgentImprovementReasons.Version ? texts.Reason(version.Reason, null, null)
            : version.Reason is { Length: > 0 } written ? written : version.Number == 1 ? texts.Of("AgentVersionFirst") : null;
        return new AgentFlowVersionDto(version.Number, active, reason, author, version.CreatedAt, view.CanEdit && !active && !outdated.Contains(version.Number));
    }

    private static bool IsRead(AgentFlowDetailView detail, string tool) => detail.ToolEffects.TryGetValue(tool, out var effect) && effect == AgentToolEffect.Read;

    // Only addresses of CasaZen: what a tool of somebody else wrote is not a link to give to a person.
    private static bool CanOpen(AgentEvidence proof) =>
        proof.Reference.StartsWith('/') && !proof.Reference.StartsWith("//", StringComparison.Ordinal);
}
