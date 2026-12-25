using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Entities;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Core.Agents.Options;
using Casazen.Core.Exceptions;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Casazen.Infrastructure.Agents.Services.Builder;

public sealed class AgentReadyFlows(AppDbContext db, BuilderCatalog catalog, AgentFlowComposer composer, IOptions<AgentBuilderOptions> options, TimeProvider clock) : IAgentReadyFlows
{
    public async Task<IReadOnlyList<AgentReadyFlow>> ListAsync(Guid orgId, string userId, CancellationToken ct) =>
        [.. UsableOf(await catalog.LoadAsync(orgId, userId, ct)).Select(flow => new AgentReadyFlow(
            flow.Key, flow.Name, flow.Description, [.. flow.Definition.Steps.Select(step => step.Kind).Distinct()], flow.Definition.UsesAi()))];

    public async Task<AgentRequestView> StartAsync(Guid orgId, string userId, string key, CancellationToken ct)
    {
        var context = await composer.ContextAsync(orgId, userId, new AgentRequestState(), AgentTokenPurposes.Agents, ct);
        var ready = UsableOf(context.Abilities).FirstOrDefault(flow => string.Equals(flow.Key, key, StringComparison.Ordinal))
            ?? throw new NotFoundException("The ready flow does not exist or this person cannot use it") { Code = "agent_template_not_found", MessageKey = "AgentTemplateNotFound" };

        var houses = context.Abilities.Reach.PropertyIds?.Order().ToList();
        var proposal = new AgentRequestProposal(
            BuilderPlanReader.FreeName(context, ready.Name),
            ready.Definition with { Limits = (ready.Definition.Limits ?? new AgentFlowLimits()) with { MaxAmount = context.Abilities.Rules.DefaultMaxAmount } })
        {
            Words = ready.Description,
            Scripts = ready.Scripts,
            PropertyIds = houses,
            Houses = [.. (houses ?? []).Select(context.Places.HouseName).OfType<string>()],
        };

        var chosen = AgentBuilderTexts.Of("ReadyFlowChosen", ready.Name);
        var state = BuilderConversation.Said(AgentRequestState.StartingFrom(chosen) with { Proposal = proposal }, proposal);
        if (BuilderFlowFinder.InTheWayOf(context, proposal) is { } other)
            state = state.Said(AgentRequestMessage.Casazen, AgentBuilderTexts.Of("ReadyFlowAlreadyOn", other.Flow.Name));

        // In whole microseconds, as the database keeps it: the next answer looks for the instant it has read.
        var now = clock.GetUtcNow().UtcDateTime;
        now = now.AddTicks(-(now.Ticks % TimeSpan.TicksPerMicrosecond));
        var request = new AgentRequest
        {
            OrgId = orgId,
            UserId = userId,
            Text = chosen,
            StateJson = state.ToJson(),
            Status = AgentRequestStatus.Proposal,
            CreatedAt = now,
            UpdatedAt = now,
            ExpiresAt = now.AddDays(options.Value.RequestDays),
        };
        db.AgentRequests.Add(request);
        await db.SaveChangesAsync(ct);
        db.Entry(request).State = EntityState.Detached;
        return new AgentRequestView(request, state);
    }

    // Without the module of the AI no flow can be switched on, not even one that never asks it.
    private static IReadOnlyList<BuilderReadyFlow> UsableOf(BuilderAbilities abilities) => abilities.HasAi ? [.. abilities.Ready.Where(flow => flow.IsForPeople)] : [];
}
