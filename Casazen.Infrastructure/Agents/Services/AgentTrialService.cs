using System.Globalization;
using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Entities;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Core.Agents.Options;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Exceptions;
using Casazen.Infrastructure.Agents.Services.Routines;
using Casazen.Infrastructure.Data;
using Microsoft.Extensions.Options;

namespace Casazen.Infrastructure.Agents.Services;

/// <summary>
/// The same plan and the same steps of a real run, with the switch of the trials on: no row is written, no tool has an effect, nobody is asked anything. What a person would
/// be asked ends the case there, because the answer is not known.
/// </summary>
public sealed class AgentTrialService(
    AppDbContext db,
    IAgentFlowService flows,
    IAgentReachReader reaches,
    IAgentSubjects subjects,
    IAgentGoalCheckCatalog checks,
    AgentVocabulary vocabulary,
    AgentStepDispatcher dispatcher,
    IOptions<AgentEngineOptions> options,
    TimeProvider clock) : IAgentTrialService
{
    private const int JobsReadForACase = 3;

    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(60);

    private static readonly HashSet<string> SupplierStarts = new(
        new[]
        {
            RoutineEventType.ActivityCompleted, RoutineEventType.SupplierJobAgreed, RoutineEventType.SupplierJobDeclined, RoutineEventType.SupplierQuoteReceived,
        }.Select(AgentVocabulary.NameOf),
        StringComparer.Ordinal);

    public async Task<AgentTrial> TryAsync(Guid orgId, string userId, Guid flowId, Guid? subjectId, CancellationToken ct)
    {
        var view = await OwnFlowAsync(orgId, userId, flowId, ct);
        if (AgentFlowDefinitionValidator.Validate(view.Definition, vocabulary.Current()) is { Count: > 0 } problems)
            throw AgentErrors.Invalid(problems);

        var draft = new AgentTrialDraft(view.Flow.Name, view.Definition, []) { ToolVersions = await AgentFunctionPins.OfAsync(db, orgId, view.Version.Id, ct) };
        return await TryViewAsync(orgId, userId, view, subjectId, draft, ct);
    }

    public async Task<AgentTrial> TryDraftAsync(Guid orgId, string userId, AgentTrialDraft draft, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(draft);

        if (AgentFlowDefinitionValidator.Validate(draft.Definition, vocabulary.Current()) is { Count: > 0 } problems)
            throw AgentErrors.Invalid(problems);

        AgentFlowView view;
        if (draft.FlowId is { } flowId)
        {
            view = await OwnFlowAsync(orgId, userId, flowId, ct);
            if (draft.ChangesHouses)
                view.Flow.PropertyIds = draft.PropertyIds?.ToArray();
        }
        else
        {
            var flow = new AgentFlow
            {
                OrgId = orgId,
                Name = draft.Name,
                CreatedByUserId = userId,
                OwnerUserId = userId,
                MaxAmount = draft.Definition.Limits?.MaxAmount,
                PropertyIds = draft.PropertyIds?.ToArray(),
            };
            view = new AgentFlowView(flow, new AgentFlowVersion { OrgId = orgId, FlowId = flow.Id }, draft.Definition, CanEdit: true, new AgentFlowStats(0, 0, 0, 0), new Dictionary<string, string?>());
        }

        // The start of its routine says which cases the flow is tried on.
        var definition = await AgentRoutineStart.FillAsync(db, orgId, draft.Definition, ct);
        return await TryViewAsync(orgId, userId, view with { Definition = definition }, null, draft, ct);
    }

    private async Task<AgentFlowView> OwnFlowAsync(Guid orgId, string userId, Guid flowId, CancellationToken ct)
    {
        var view = await flows.GetAsync(orgId, userId, flowId, ct);
        if (!view.CanEdit)
            throw AgentErrors.NotYours();
        return view.Flow.BuiltinKey is null ? view : throw new DomainConflictException("agent_builtin_no_trial", "AgentBuiltinNoTrial");
    }

    private async Task<AgentTrial> TryViewAsync(Guid orgId, string userId, AgentFlowView view, Guid? subjectId, AgentTrialDraft draft, CancellationToken ct)
    {
        // The cases are among the houses of who tries it, also when the flow belongs to somebody who has more.
        var reach = await reaches.ReachAsync(orgId, userId, ct) ?? throw AgentErrors.NoAccess();
        var cases = subjectId is { } id
            ? [await SubjectAsync(orgId, id, reach, ct) ?? throw new NotFoundException("The case of the trial was not found or is not within reach") { Code = "agent_subject_not_found", MessageKey = "AgentSubjectNotFound" }]
            : draft.Subjects is { } chosen ? [.. chosen.Where(subject => reach.Reaches(subject.PropertyId))]
            : await RecentAsync(orgId, view, reach, ct);
        var labels = await subjects.LabelsAsync(orgId, cases, ct);

        var started = clock.GetTimestamp();
        var results = new List<AgentTrialCase>();
        foreach (var subject in cases)
        {
            if (results.Count > 0 && clock.GetElapsedTime(started) > Budget)
                break;
            results.Add(await TryCaseAsync(orgId, userId, view, subject, labels.GetValueOrDefault(subject.Id), draft, ct));
        }

        return new AgentTrial(results);
    }

    private async Task<AgentTrialCase> TryCaseAsync(
        Guid orgId, string userId, AgentFlowView view, AgentSubject subject, AgentSubjectLabel? label, AgentTrialDraft draft, CancellationToken ct)
    {
        var (flow, definition) = (view.Flow, view.Definition);
        var limits = definition.Limits ?? new AgentFlowLimits();
        var state = new AgentRunState();
        var now = draft.At ?? clock.GetUtcNow().UtcDateTime;
        var deadline = now.AddHours(options.Value.DefaultDeadlineHours);
        var trialId = Guid.NewGuid();
        var (steps, tokens, decisions) = (0, 0, 0);
        AgentTrialCase? asked = null;
        AgentStepResult? last = null;

        // A routine nobody signed is tried with the permissions of who tries it.
        var owner = flow.OwnerUserId.Length > 0 ? flow.OwnerUserId : userId;

        AgentTrialCase Ends(AgentTrialOutcome outcome, string code, IReadOnlyDictionary<string, string>? facts = null, string? key = null) =>
            new(subject, label, outcome, code, facts ?? new Dictionary<string, string>(), key);

        while (true)
        {
            var conditions = new Dictionary<string, bool>(StringComparer.Ordinal);
            foreach (var code in AgentFlowPlanner.Conditions(definition, state))
            {
                conditions[code] = code != AgentReasons.DeadlineAtRisk && checks.Find(code) is { } check
                    && (await check.EvaluateAsync(new AgentCheckContext(orgId, subject, owner, now, deadline, DryRun: true, MaxAmount: flow.MaxAmount, Currency: limits.Currency, PropertyIds: flow.PropertyIds), ct)).Passed == true;
            }

            var plan = AgentFlowPlanner.Next(definition, state, conditions);
            if (plan.Kind == AgentPlanKind.Finished)
                return asked ?? (definition.IsOnlyRoutine() && last is not null ? Ends(AgentTrialOutcome.Ok, last.ReasonCode, last.Facts) : Ends(AgentTrialOutcome.Ok, AgentReasons.StepsDone));

            var step = plan.Step!;
            var progress = state.Of(step.Key);
            if (plan.Kind == AgentPlanKind.Skip)
            {
                (progress.State, progress.Outcome) = (AgentStepState.Skipped, AgentStepOutcome.Skipped);
                continue;
            }

            if (progress.Memory.Pending is not null || step.Kind != AgentStepKind.Agent)
                steps++;
            if (steps > limits.MaxSteps)
                return Ends(AgentTrialOutcome.Ask, AgentReasons.StepLimit, key: step.Key);

            progress.State = AgentStepState.Active;
            var result = await dispatcher.ExecuteAsync(
                new AgentStepContext(
                    orgId, null, flow.Id, view.Version.Id, flow.Name, definition, step, subject, owner, steps,
                    string.Create(CultureInfo.InvariantCulture, $"trial:{trialId:N}:{step.Key}:{progress.Visit}.{progress.Action}"),
                    AgentFlowRules.LimitsOf(flow, definition, step.Tools, dryRun: true) with { Autonomy = flow.Autonomy, ToolVersions = draft.ToolVersions }, AgentWebhookInbox.TrialOutputs(definition, state), progress.Memory, null, now, deadline,
                    limits.MaxTokens - tokens, draft.OnlyCode ? 0 : (definition.Loop?.MaxAiDecisions ?? AgentFlowDefinitionValidator.HighestDecisionLimit) - decisions, DryRun: true)
                {
                    Script = draft.Scripts.FirstOrDefault(script => script.StepKey == step.Key),
                    TokenPurpose = draft.TokenPurpose,
                    Recorder = draft.Recorder,
                },
                ct);
            last = result;
            tokens += result.Tokens;
            decisions += result.AiDecisions;
            if (result.Outcome == AgentStepOutcome.NeedsConfirmation)
                asked ??= Ends(AgentTrialOutcome.Ask, result.ReasonCode, result.Facts, step.Key);

            switch (result.Progress)
            {
                case AgentStepProgress.Decided:
                    break;
                case AgentStepProgress.Again:
                    progress.Action++;
                    break;
                case AgentStepProgress.Completed:
                    Close(progress, AgentStepState.Done, result.Outcome == AgentStepOutcome.NeedsConfirmation ? AgentStepOutcome.Ok : result.Outcome);
                    progress.Output = result.Output;
                    break;
                case AgentStepProgress.Rejected when step.OnReject is { } back && ++progress.Revisions <= back.Max:
                    AgentFlowPlanner.SendBack(definition, state, back.To, $"The work was refused: {result.ReasonCode}");
                    break;
                case AgentStepProgress.Rejected when AgentFlowRules.IsLookedAt(definition, step.Key, AgentStepOutcome.Rejected):
                    Close(progress, AgentStepState.Done, AgentStepOutcome.Rejected);
                    break;
                case AgentStepProgress.Failed when definition.Loop?.OnFailure == AgentLoopRules.Continue || AgentFlowRules.IsLookedAt(definition, step.Key, AgentStepOutcome.Failed):
                    Close(progress, AgentStepState.Failed, AgentStepOutcome.Failed);
                    break;
                case AgentStepProgress.Failed:
                    return Ends(AgentTrialOutcome.Fail, result.ReasonCode, result.Facts, step.Key) with { StoppedAt = result.StoppedAt };

                // A wait for something that happens in the world: from here on the case cannot be tried.
                case AgentStepProgress.Suspended when result.Wait is { Question: null }:
                    return asked ?? Ends(AgentTrialOutcome.Ok, result.ReasonCode, result.Facts, step.Key);
                default:
                    return asked ?? Ends(AgentTrialOutcome.Ask, result.ReasonCode, result.Facts, step.Key);
            }
        }
    }

    private static void Close(AgentStepProgressState progress, AgentStepState state, AgentStepOutcome outcome)
    {
        progress.State = state;
        progress.Outcome = outcome;
        progress.Action++;
        progress.Memory.Pending = null;
        progress.Memory.Note = null;
    }

    private async Task<AgentSubject?> SubjectAsync(Guid orgId, Guid id, AgentReach reach, CancellationToken ct)
    {
        foreach (var type in AgentSubjectTypes.All)
        {
            if (await subjects.ReadAsync(orgId, type, id, ct) is { } found)
                return reach.Reaches(found.Subject.PropertyId) ? found.Subject.AsItsEventOpens() : null;
        }

        return null;
    }

    private async Task<IReadOnlyList<AgentSubject>> RecentAsync(Guid orgId, AgentFlowView view, AgentReach reach, CancellationToken ct)
    {
        var starts = view.Definition.Triggers;
        var ofSuppliers = starts.Select(trigger => trigger.Event).OfType<string>().Where(SupplierStarts.Contains).ToList();
        IEnumerable<Guid>? houses = view.Flow.PropertyIds;
        if (reach.PropertyIds is { } reached)
            houses = houses?.Intersect(reached) ?? reached;

        var type = starts.Count > 0 && starts.All(trigger => trigger.Kind == AgentTriggerKind.Schedule) ? AgentSubjectTypes.Organization : AgentSubjectTypes.Booking;
        // A stay is tried once, on the last of its jobs: more jobs than cases are read, so that a stay with two of them does not leave the try short.
        var recent = ofSuppliers.Count > 0
            ? await subjects.RecentJobsAsync(orgId, ofSuppliers, houses?.ToList(), options.Value.TrialCases * JobsReadForACase, ct)
            : await subjects.RecentAsync(orgId, type, houses?.ToList(), options.Value.TrialCases, ct);
        return [.. recent.Select(subject => subject.AsItsEventOpens()).DistinctBy(subject => subject.Id).Take(options.Value.TrialCases)];
    }
}
