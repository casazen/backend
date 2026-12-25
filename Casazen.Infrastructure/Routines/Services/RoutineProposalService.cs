using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Features;
using Casazen.Core.Options;
using Casazen.Core.Routines.Contracts;
using Casazen.Core.Routines.Models;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Casazen.Infrastructure.Routines.Services;

public sealed class RoutineProposalService(
    AppDbContext db, IAiProvider ai, IFeatureFlags featureFlags, IOptions<GuestCheckInOptions> checkInOptions, TimeProvider clock) : IRoutineProposalService
{
    private const int RecurringWindowDays = 30;
    private const int MinRecurrences = 2;
    private const int MaxRecurring = 6;
    private const int MaxPropertyOptions = 3;

    private static readonly IReadOnlyDictionary<string, RecurringWorkAutomation> Automations = new Dictionary<string, RecurringWorkAutomation>(StringComparer.Ordinal)
    {
        [InternalActivity.CleaningActivityType] = RecurringWorkAutomation.Cleaning,
        [nameof(ActivityType.CleaningDue)] = RecurringWorkAutomation.Cleaning,
        [nameof(ActivityType.MessageToReply)] = RecurringWorkAutomation.Replies,
        [nameof(ActivityType.MessageToApprove)] = RecurringWorkAutomation.Replies,
        [nameof(ActivityType.AlloggiatiDeadline)] = RecurringWorkAutomation.Alloggiati,
        [nameof(ActivityType.CheckInPending)] = RecurringWorkAutomation.GuestDocuments,
        [nameof(ActivityType.CheckInLinkToSend)] = RecurringWorkAutomation.GuestDocuments,
        [nameof(ActivityType.OwnerDocumentExpiring)] = RecurringWorkAutomation.OwnerDocuments,
    };

    public async Task<RoutineProposal?> ProposeAsync(Guid orgId, IReadOnlyList<RoutineConversationTurn> turns, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(turns);

        var cleaned = turns
            .Select(turn => turn with { Text = ServiceRequestAssistPrompt.CleanText(turn.Text, RoutineProposalPrompt.MaxTurnLength) })
            .Where(turn => turn.Text.Length > 0)
            .ToList();
        if (cleaned.Count == 0 || !cleaned[^1].FromHost)
            return RoutineProposal.Unclear;

        var abilities = AbilitiesOf(featureFlags);
        var request = RoutineProposalPrompt.Build(cleaned, abilities);
        var answer = await ai.GenerateAsync(
            request, AiModelTier.Standard, $"routine-proposal:{orgId:N}:{ServiceRequestAssistPrompt.CacheKey(request)}", cancellationToken);
        if (!answer.ProviderConfigured)
            return null;

        var proposal = RoutineProposalPrompt.Parse(answer.Content, abilities);
        return proposal switch
        {
            { Outcome: RoutineProposalOutcome.Recurring } => proposal with { Recurring = await RecurringAsync(orgId, cancellationToken) },
            { Routine: { } routine } => await OnPropertyAsync(orgId, routine, cancellationToken),
            _ => proposal,
        };
    }

    /// <summary>What a routine may do with the features that are on.</summary>
    public static RoutineProposalAbilities AbilitiesOf(IFeatureFlags featureFlags)
    {
        ArgumentNullException.ThrowIfNull(featureFlags);

        // Without the scheduled messages the engine fills only what a conversation knows: a template with a link would block at every send.
        IEnumerable<string> variables = featureFlags.IsEnabled(FeatureFlags.ScheduledMessages)
            ? MessageTemplateRenderer.Variables
            :
            [
                MessageTemplateRenderer.GuestNameVariable, MessageTemplateRenderer.PropertyNameVariable, MessageTemplateRenderer.BookingCodeVariable,
                MessageTemplateRenderer.CheckInDateVariable, MessageTemplateRenderer.CheckOutDateVariable, MessageTemplateRenderer.CheckInTimeVariable,
                MessageTemplateRenderer.CheckOutTimeVariable, MessageTemplateRenderer.HostNameVariable, MessageTemplateRenderer.GuestPortalLinkVariable,
            ];
        if (!featureFlags.IsEnabled(FeatureFlags.GuestPortal))
            variables = variables.Where(name => name != MessageTemplateRenderer.GuestPortalLinkVariable);

        return new RoutineProposalAbilities(
            Enum.GetValues<RoutineActionType>().Where(type => RoutineActionCatalog.IsAvailable(type, featureFlags)).ToHashSet(),
            variables.ToHashSet(StringComparer.Ordinal),
            featureFlags.IsEnabled(FeatureFlags.RoutineCases));
    }

    private async Task<RoutineProposal> OnPropertyAsync(Guid orgId, ProposedRoutine routine, CancellationToken ct)
    {
        routine = routine with { CheckInLinkDays = CheckInLinkDaysOf(routine, (int)checkInOptions.Value.SessionLifetime.TotalDays) };
        if (routine.Conditions.PropertyName is not { } named)
            return new RoutineProposal(RoutineProposalOutcome.Proposal, Routine: routine);

        var properties = await db.Properties.AsNoTracking()
            .Where(property => property.OrgId == orgId)
            .OrderBy(property => property.Name)
            .Select(property => new { property.Id, property.Name })
            .ToListAsync(ct);
        var matches = properties.Where(property => string.Equals(property.Name.Trim(), named, StringComparison.OrdinalIgnoreCase)).ToList();
        if (matches.Count == 0)
            matches = [.. properties.Where(property => property.Name.Contains(named, StringComparison.OrdinalIgnoreCase))];

        // A routine on the wrong house, or on all of them, is worse than one more question.
        return matches is [var only]
            ? new RoutineProposal(
                RoutineProposalOutcome.Proposal, Routine: routine with { Conditions = routine.Conditions with { PropertyId = only.Id, PropertyName = only.Name } })
            : new RoutineProposal(
                RoutineProposalOutcome.Question, Options: [.. (matches.Count > 0 ? matches : properties).Select(property => property.Name).Distinct().Take(MaxPropertyOptions)]);
    }

    /// <summary>
    /// The link of the online check-in expires a few days after it is made: sent at the confirmation of a stay booked months ahead, it would be dead at the arrival.
    /// </summary>
    /// <returns><paramref name="lifetime"/> when the routine may send a link that is dead at the arrival, otherwise <c>null</c>.</returns>
    public static int? CheckInLinkDaysOf(ProposedRoutine routine, int lifetime)
    {
        ArgumentNullException.ThrowIfNull(routine);

        if (!routine.Actions.Any(action => action.Message?.Body.Contains(MessageTemplateRenderer.CheckInLinkVariable, StringComparison.OrdinalIgnoreCase) == true))
            return null;

        return routine.Event switch
        {
            RoutineEventType.BeforeCheckin => (routine.Days ?? 0) >= lifetime ? lifetime : null,
            RoutineEventType.BookingNew or RoutineEventType.BookingConfirmed or RoutineEventType.BookingModified => lifetime,
            _ => null,
        };
    }

    private async Task<IReadOnlyList<RecurringWork>> RecurringAsync(Guid orgId, CancellationToken ct)
    {
        var since = clock.GetUtcNow().UtcDateTime.AddDays(-RecurringWindowDays);
        var counts = await db.InternalActivities.AsNoTracking()
            .Where(activity => activity.OrgId == orgId && activity.CreatedAt >= since && activity.ActivityType != nameof(ActivityType.RoutineTask))
            .GroupBy(activity => activity.ActivityType)
            .Select(group => new { Type = group.Key, Count = group.Count() })
            .Where(row => row.Count >= MinRecurrences)
            .OrderByDescending(row => row.Count).ThenBy(row => row.Type)
            .Take(MaxRecurring)
            .ToListAsync(ct);

        return [.. counts.Select(row => new RecurringWork(row.Type, row.Count, Automations.TryGetValue(row.Type, out var automation) ? automation : null))];
    }
}
