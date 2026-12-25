using System.Text.Json;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Models;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Exceptions;
using Casazen.Core.Routines.Models;
using Casazen.Core.Routines.Services;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Casazen.Infrastructure.Agents.Services.Builder;

/// <summary>
/// The routines a proposal needs. They are made, switched off and in test mode, only when the person tries the flow, because a trial needs the real one; whoever gives up leaves
/// nothing behind.
/// </summary>
public sealed class BuilderRoutines(AppDbContext db, IRoutineManagementService routines, IMessageTemplateService templates, ILogger<BuilderRoutines> logger)
{
    private const int MaxTemplateNames = 20;

    /// <summary>The proposal with every routine it names really there.</summary>
    public async Task<AgentRequestProposal> PrepareAsync(Guid orgId, string userId, AgentReach reach, AgentRequestProposal proposal, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(proposal);
        ArgumentNullException.ThrowIfNull(reach);

        var drafts = new List<AgentRoutineDraft>();
        var definition = proposal.Definition;
        foreach (var draft in proposal.Routines)
        {
            var ready = draft;
            if (draft.RoutineId is null)
            {
                var templateIds = new List<Guid>();
                var command = await CommandAsync(reach, draft.Routine, proposal.PropertyIds, templateIds, ct) with { CreatedByUserId = userId };
                var created = await routines.CreateAsync(orgId, command, ct);
                ready = draft with { RoutineId = created.Id, TemplateIds = templateIds };
            }

            drafts.Add(ready);
            definition = definition with
            {
                Steps = [.. definition.Steps.Select(step => step.Key == ready.StepKey ? step with { Routine = ready.RoutineId!.Value.ToString("D") } : step)],
            };
        }

        return proposal with { Definition = definition, Routines = drafts };
    }

    /// <summary>The routine leaves the test mode; when it takes the place of another one, the other one becomes like it and this one goes.</summary>
    public async Task SettleAsync(Guid orgId, AgentRequestProposal proposal, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(proposal);
        foreach (var draft in proposal.Routines.Where(draft => draft.RoutineId is not null))
        {
            if (draft.Replaces is not { } old)
            {
                await routines.SetTestModeAsync(orgId, draft.RoutineId!.Value, false, ct);
                continue;
            }

            var written = await routines.GetAsync(orgId, draft.RoutineId!.Value, ct);
            await routines.UpdateAsync(
                orgId, old,
                new RoutineCommand(
                    null, written.EventType.ToString(), Json(written.EventConfig), Json(written.ConditionJson),
                    [.. JsonSerializer.Deserialize<List<StoredAction>>(written.ActionsJson, JsonSerializerOptions.Web)!.Select(action => new RoutineActionInput(action.Type, action.Config))],
                    null, null),
                ct);
            await routines.DeleteAsync(orgId, draft.RoutineId.Value, ct);
        }
    }

    public async Task DiscardAsync(Guid orgId, AgentReach reach, AgentRequestProposal? proposal, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(reach);
        foreach (var draft in proposal?.Routines ?? [])
        {
            try
            {
                if (draft.RoutineId is { } id)
                    await routines.DeleteAsync(orgId, id, ct);
                foreach (var template in draft.TemplateIds)
                    await templates.DeleteAsync(reach.Scope, template, ct);
            }
            catch (NotFoundException)
            {
                logger.LogInformation("A routine tried by the Builder in org {OrgId} was already gone", orgId);
            }
        }
    }

    /// <summary>The same draft with nothing made yet, for when it goes back to being words.</summary>
    internal static AgentRequestProposal Unprepared(AgentRequestProposal proposal) => proposal with
    {
        Definition = proposal.Definition with
        {
            Steps = [.. proposal.Definition.Steps.Select(step => proposal.Routines.Any(draft => draft.StepKey == step.Key) ? step with { Routine = Guid.Empty.ToString("D") } : step)],
        },
        Routines = [.. proposal.Routines.Select(draft => draft with { RoutineId = null, TemplateIds = [] })],
    };

    private async Task<RoutineCommand> CommandAsync(AgentReach reach, ProposedRoutine routine, IReadOnlyList<Guid>? houses, List<Guid> templateIds, CancellationToken ct)
    {
        var actions = new List<RoutineActionInput>();
        foreach (var action in routine.Actions)
        {
            object? config = action.Type switch
            {
                RoutineActionType.MessageToGuest => new { channel = "email", templateId = await TemplateAsync(reach, routine.Name, action.Message!, templateIds, ct) },
                RoutineActionType.CreateActivity => new { text = action.Text, dueInDays = action.DueInDays },
                RoutineActionType.Wait => new { days = action.Days, hours = action.Hours },
                RoutineActionType.AddTag => new { tag = action.Tag },
                RoutineActionType.ApplyStayChange => new { kinds = action.StayChange!.Kinds.Select(kind => kind.ToString()), maxExtraNights = action.StayChange.MaxExtraNights, maxPriceDrop = action.StayChange.MaxPriceDrop },
                _ => new { },
            };
            actions.Add(new RoutineActionInput(action.Type.ToString(), AgentJson.ToElement(config)));
        }

        return new RoutineCommand(
            await FreeNameAsync(reach.Scope.OrgId, routine.Name, ct),
            routine.Event.ToString(),
            routine.Days is null && routine.Hours is null ? AgentJson.Empty : AgentJson.ToElement(new { days = routine.Days, hours = routine.Hours }),
            ConditionOf(routine.Conditions, houses),
            actions,
            TestMode: true,
            Active: false);
    }

    private static JsonElement ConditionOf(ProposedConditions conditions, IReadOnlyList<Guid>? houses)
    {
        var rules = new List<object>();
        void Add(string field, string comparison, object value) => rules.Add(new { fieldId = field, @operator = comparison, value });

        if (houses is { Count: > 0 })
            Add("propertyId", "in", houses.Select(id => id.ToString("D")));
        if (conditions.Channels is { Count: > 0 } channels)
            Add("channel", "in", channels.Select(channel => channel.ToString()));
        if (conditions.MinNights is { } minNights)
            Add("stayDuration", "greaterThan", minNights - 1);
        if (conditions.MaxNights is { } maxNights)
            Add("stayDuration", "lessThan", maxNights + 1);
        if (conditions.MinGuests is { } minGuests)
            Add("guestCount", "greaterThan", minGuests - 1);
        if (conditions.MaxGuests is { } maxGuests)
            Add("guestCount", "lessThan", maxGuests + 1);
        return rules.Count == 0 ? AgentJson.Empty : AgentJson.ToElement(new { version = "1.0", groups = new[] { new { @operator = "AND", rules } } });
    }

    private async Task<Guid> TemplateAsync(AgentReach reach, string name, ProposedMessage message, List<Guid> created, CancellationToken ct)
    {
        for (var number = 1; ; number++)
        {
            try
            {
                var template = await templates.CreateAsync(reach.Scope, number == 1 ? name : $"{name} ({number})", message.Language, message.Body, isActive: true, ct);
                created.Add(template.Id);
                return template.Id;
            }
            catch (DomainConflictException) when (number < MaxTemplateNames)
            {
                // The name is taken in this language: the next number is tried.
            }
        }
    }

    private async Task<string> FreeNameAsync(Guid orgId, string name, CancellationToken ct)
    {
        var taken = (await db.Routines.AsNoTracking().Where(routine => routine.OrgId == orgId).Select(routine => routine.Name).ToListAsync(ct)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var free = name;
        for (var number = 2; taken.Contains(free); number++)
            free = $"{name} ({number})";
        return free;
    }

    private static JsonElement Json(string text) => JsonDocument.Parse(text).RootElement.Clone();

    private sealed record StoredAction(string Type, JsonElement? Config);
}
