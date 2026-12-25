using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Entities;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Core.Exceptions;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Casazen.Infrastructure.Agents.Services.Builder;

/// <summary>From the draft the person liked to the flow that works: first the trial on the past cases, then, with another yes, the switch.</summary>
public sealed class BuilderLaunch(
    AppDbContext db, IAgentFlowService flows, IAgentTrialService trials, BuilderCatalog catalog, BuilderRoutines routines, BuilderExperience experience, IAgentTextRenderer texts, ILogger<BuilderLaunch> logger)
{
    private const int MaxNameAttempts = 5;

    /// <param name="keep">Saves the draft with the routines just made: whoever comes back after an interruption finds them.</param>
    internal async Task<BuilderTurn> TryAsync(AgentRequest request, AgentRequestState state, Func<AgentRequestState, Task> keep, CancellationToken ct)
    {
        var abilities = await catalog.LoadAsync(request.OrgId, request.UserId, ct);
        if (NotAllowed(state.Proposal!, abilities) is { } gap)
            return BuilderTurn.Stop(state, gap);

        var proposal = await routines.PrepareAsync(request.OrgId, request.UserId, abilities.Reach, state.Proposal!, ct);
        state = state with { Proposal = proposal };
        await keep(state);

        // Without a way to run a routine inside a flow its only trial is the one of the routine itself, which starts switched on.
        var trial = proposal.Definition.IsOnlyRoutine() && !abilities.RoutineAmongSteps
            ? new AgentTrial([])
            : await trials.TryDraftAsync(
                request.OrgId, request.UserId,
                new AgentTrialDraft(proposal.Name, proposal.Definition, proposal.Scripts, proposal.FlowId, proposal.PropertyIds, proposal.ChangesHouses), ct);
        var note = trial.Cases.Count == 0 ? "TrialNoCases" : trial.Cases.All(item => item.Outcome == AgentTrialOutcome.Fail) ? "TrialAllFailed" : null;
        return new BuilderTurn((note is null ? state : state.Said(AgentRequestMessage.Casazen, AgentBuilderTexts.Of(note))) with { Trial = trial }, AgentRequestStatus.Ready);
    }

    internal async Task<BuilderTurn> SwitchOnAsync(AgentRequest request, AgentRequestState state, AgentAutonomy? autonomy, CancellationToken ct)
    {
        var proposal = state.Proposal!;
        var abilities = await catalog.LoadAsync(request.OrgId, request.UserId, ct);
        if (NotAllowed(proposal, abilities) is { } gap)
            return BuilderTurn.Stop(state, gap);

        // The other flow is looked at first: if it cannot be stopped the two would do the same job twice.
        if (proposal.PausesFlowId is { } other && await flows.GetAsync(request.OrgId, request.UserId, other, ct) is { CanEdit: false } theirs)
            return BuilderTurn.Stop(state, BuilderConversation.SomebodyElses(theirs));

        var reason = BuilderPlanReader.Cut(request.Text, AgentFlowVersion.ReasonMaxLength)!;
        var flow = proposal.FlowId is { } changed
            ? await ChangeAsync(request, proposal, changed, autonomy, reason, ct)
            : await CreateAsync(request, proposal, autonomy, reason, ct);
        await routines.SettleAsync(request.OrgId, proposal, ct);

        // A flow with a routine is as on, and as much in test mode, as its routine, which was settled only now.
        if (proposal.Routines.Count > 0)
            flow = await flows.GetAsync(request.OrgId, request.UserId, flow.Flow.Id, ct);
        if (proposal.PausesFlowId is { } paused)
            await flows.PauseAsync(request.OrgId, request.UserId, paused, ct);

        await experience.RememberAsync(request, state, flow, abilities, ct);

        logger.LogInformation("Request {RequestId} of org {OrgId} became version {Version} of flow {FlowId}", request.Id, request.OrgId, flow.Flow.ActiveVersion, flow.Flow.Id);
        var isOn = flow.Flow.Status == AgentFlowStatus.Active;
        return BuilderTurn.Finish(
            state.Said(AgentRequestMessage.Casazen, isOn ? StartsOf(flow, proposal) : AgentBuilderTexts.Of("ChangedWhilePaused")),
            new AgentRequestResult(AgentRequestResultKind.Flow, AgentBuilderTexts.Of(isOn ? "ResultFlowOn" : "ResultFlowChanged", flow.Flow.Name), flow.Flow.Id));
    }

    private async Task<AgentFlowView> CreateAsync(AgentRequest request, AgentRequestProposal proposal, AgentAutonomy? autonomy, string reason, CancellationToken ct)
    {
        // A routine may already have a flow of its own, made with it: two flows for one routine would start it twice.
        var own = proposal.Definition.IsOnlyRoutine() && Guid.TryParse(proposal.Definition.Steps[0].Routine, out var routineId)
            ? await db.AgentFlows.AsNoTracking().Where(flow => flow.OrgId == request.OrgId && flow.RoutineId == routineId && flow.DeletedAt == null).Select(flow => (Guid?)flow.Id).FirstOrDefaultAsync(ct)
            : null;
        if (own is { } known)
        {
            await flows.UpdateAsync(request.OrgId, request.UserId, known, new AgentFlowChange(Autonomy: autonomy), ct);
            return await flows.ActivateAsync(request.OrgId, request.UserId, known, ct);
        }

        for (var attempt = 1; ; attempt++)
        {
            try
            {
                var created = await flows.CreateAsync(
                    request.OrgId, request.UserId,
                    new AgentFlowDraft(attempt == 1 ? proposal.Name : $"{proposal.Name} ({attempt})", proposal.Definition, autonomy, proposal.PropertyIds, reason, AgentVersionAuthor.Builder, proposal.Scripts), ct);
                return await flows.ActivateAsync(request.OrgId, request.UserId, created.Flow.Id, ct);
            }
            catch (DomainConflictException ex) when (ex.Code == "agent_flow_name_taken" && attempt < MaxNameAttempts)
            {
                // Somebody else took the name, perhaps with a flow this person does not see.
                logger.LogInformation("The name of a flow of request {RequestId} is taken, attempt {Attempt}", request.Id, attempt);
            }
        }
    }

    private async Task<AgentFlowView> ChangeAsync(AgentRequest request, AgentRequestProposal proposal, Guid flowId, AgentAutonomy? autonomy, string reason, CancellationToken ct)
    {
        var before = await flows.GetAsync(request.OrgId, request.UserId, flowId, ct);

        // A flow that is only a routine changes with it: the routine is written over by the caller, and the step still names the same one.
        if (!proposal.Routines.Any(routine => routine.Replaces is not null))
            before = await flows.AddVersionAsync(request.OrgId, request.UserId, flowId, new AgentVersionDraft(proposal.Definition, reason, proposal.BaseVersion!.Value, AgentVersionAuthor.Builder, proposal.Scripts), ct);
        if (proposal.ChangesHouses || autonomy is not null)
        {
            before = await flows.UpdateAsync(
                request.OrgId, request.UserId, flowId,
                new AgentFlowChange(Autonomy: autonomy, PropertyIds: proposal.ChangesHouses ? proposal.PropertyIds : null, AllProperties: proposal.ChangesHouses && proposal.PropertyIds is null), ct);
        }

        return before.Flow.Status is AgentFlowStatus.Draft or AgentFlowStatus.Testing ? await flows.ActivateAsync(request.OrgId, request.UserId, flowId, ct) : before;
    }

    private string StartsOf(AgentFlowView flow, AgentRequestProposal proposal)
    {
        var starts = flow.Definition.Triggers.Where(trigger => trigger.Kind != AgentTriggerKind.Request).Select(texts.Trigger).ToList();
        return starts.Count > 0 ? AgentBuilderTexts.Of("StartsWhen", string.Join(" · ", starts))
            : proposal.Definition.IsOnlyRoutine() ? AgentBuilderTexts.Of("StartsAlone")
            : AgentBuilderTexts.Of("StartsOnRequest");
    }

    // Between the draft and the yes a permission, a module or a function can be gone.
    private static AgentRequestGap? NotAllowed(AgentRequestProposal proposal, BuilderAbilities abilities)
    {
        var used = BuilderFlowText.FunctionsOf(proposal.Definition);
        if (abilities.Blocked.FirstOrDefault(blocked => used.Contains(blocked.Tool.Name)) is { } denied)
            return BuilderGaps.Of(denied);

        return !abilities.HasAi || (proposal.Routines.Count > 0 && abilities.Routine is null) || used.Any(name => abilities.Find(name) is null)
            ? new AgentRequestGap(AgentBuilderTexts.Of("GapPermissionTitle"), AgentBuilderTexts.Of("GapChangedDetail"), null)
            : null;
    }
}
