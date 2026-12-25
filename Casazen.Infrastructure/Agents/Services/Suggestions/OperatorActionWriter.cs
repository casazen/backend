using Casazen.Core.Agents;
using Casazen.Core.Agents.Entities;
using Casazen.Core.Agents.Options;
using Casazen.Core.Features;
using Casazen.Core.Multitenancy;
using Casazen.Infrastructure.Agents.Jobs;
using Casazen.Infrastructure.Data;
using Hangfire;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Casazen.Infrastructure.Agents.Services.Suggestions;

/// <summary>Whether the actions of this request are written down, and how. It does not ask for the database context: the context itself depends on it.</summary>
public sealed class OperatorActionWriter(
    ITenantContext tenant,
    IFeatureFlags featureFlags,
    Func<IBackgroundJobClient?> jobs,
    IOptions<AutomationSuggestionOptions> options,
    TimeProvider clock,
    ILogger<OperatorActionWriter> logger)
{
    private bool? _wanted;

    public DateTime Now => clock.GetUtcNow().UtcDateTime;

    /// <summary>The person at work, or <c>null</c> when nobody is: a guest, a job, a webhook, or an agent that acts for somebody.</summary>
    public (Guid OrgId, string UserId)? Person =>
        featureFlags.IsOn(FeatureFlags.AutomationSuggestions) && AgentRunScope.Current is null && tenant is { OrgId: { } orgId, UserId: { Length: > 0 and <= OperatorAction.UserIdMaxLength } userId } && orgId != Guid.Empty
            ? (orgId, userId)
            : null;

    public async Task<bool> IsWantedAsync(AppDbContext db, Guid orgId, CancellationToken ct) =>
        _wanted ??= !await db.AgentOrgSettings.AsNoTracking().AnyAsync(settings => settings.OrgId == orgId && !settings.SuggestionsEnabled, ct);

    public OperatorAction RowOf(Guid orgId, string userId, OperatorActionDraft draft)
    {
        ArgumentNullException.ThrowIfNull(draft);
        return new OperatorAction
        {
            OrgId = orgId,
            UserId = userId,
            ActionCode = draft.Code,
            SubjectType = draft.SubjectType,
            PropertyId = draft.PropertyId,
            Moment = draft.Moment,
            Conditions = draft.Conditions,
            OccurredAt = Now,
        };
    }

    // The action is done and saved: looking for a habit in it can never make it fail.
    public void LookForHabits(Guid orgId, string userId, IEnumerable<string> actionCodes)
    {
        ArgumentNullException.ThrowIfNull(actionCodes);
        try
        {
            foreach (var code in actionCodes.Distinct(StringComparer.Ordinal))
                jobs()?.Schedule<AutomationSuggestionJob>(job => job.RecognizeAsync(orgId, userId, code, CancellationToken.None), TimeSpan.FromSeconds(options.Value.DelaySeconds));
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "The recognition of the repeated actions of org {OrgId} could not be scheduled: the nightly one will do it", orgId);
        }
    }
}

/// <param name="MessageId">The message the action comes from: its template can be known a moment later, or the message can be withdrawn.</param>
public sealed record OperatorActionDraft(string Code, string SubjectType, Guid? PropertyId, string? Moment, string? Conditions, Guid? MessageId = null);

/// <inheritdoc />
public sealed class OperatorActionLog(AppDbContext db, OperatorActionWriter writer) : Core.Agents.Contracts.IOperatorActionLog
{
    public async Task RecordAsync(string actionCode, string subjectType, Guid? propertyId, IReadOnlyList<string> conditions, CancellationToken ct)
    {
        if (OperatorActionCatalog.Find(actionCode) is null || writer.Person is not { } person || !await writer.IsWantedAsync(db, person.OrgId, ct))
            return;

        db.OperatorActions.Add(writer.RowOf(person.OrgId, person.UserId, new OperatorActionDraft(actionCode, subjectType, propertyId, null, OperatorActionConditions.Join(conditions))));
        await db.SaveChangesAsync(ct);
        writer.LookForHabits(person.OrgId, person.UserId, [actionCode]);
    }
}
