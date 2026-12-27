using Casazen.Core.Agents;
using Casazen.Core.Authorization;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Exceptions;
using Casazen.Core.Features;
using Casazen.Core.Regulatory;
using Casazen.Core.Services;
using Casazen.Infrastructure.Agents.Services;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Casazen.Infrastructure.Services;

public class InternalActivityService(
    AppDbContext context,
    ILogger<InternalActivityService> logger,
    TimeProvider? timeProvider = null,
    IStayGuestService? stayGuests = null,
    IFeatureFlags? flags = null) : IInternalActivityService
{
    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;

    public async Task<InternalActivity> CreateActivityAsync(
        Guid propertyId,
        string staffUserId,
        string activityType,
        DateTime scheduledAt,
        decimal? internalRate = null,
        bool rechargeToOwner = false,
        Guid? bookingId = null,
        string? notes = null,
        string? createdByUserId = null)
    {
        ArgumentNullException.ThrowIfNull(staffUserId);
        ArgumentNullException.ThrowIfNull(activityType);

        var property = await context.Properties
            .AsNoTracking()
            .FirstOrDefaultAsync(p => p.Id == propertyId);

        if (property == null)
            throw new NotFoundException("Property not found.");

        var activity = new InternalActivity
        {
            PropertyId = propertyId,
            OrgId = property.OrgId,
            StaffUserId = staffUserId,
            ActivityType = activityType,
            ScheduledAt = scheduledAt,
            InternalRate = internalRate,
            RechargeToOwner = rechargeToOwner,
            BookingId = bookingId,
            Notes = notes,
            Status = InternalActivity.StatusPending,
            CreatedAt = _clock.GetUtcNow().UtcDateTime,
            CreatedByUserId = createdByUserId
        };

        context.InternalActivities.Add(activity);
        await context.SaveChangesAsync();

        logger.LogInformation(
            "Created internal activity {ActivityId} of type {Type} for property {PropertyId} assigned to staff {StaffId}",
            activity.Id, activityType, propertyId, staffUserId);

        return activity;
    }

    public async Task<InternalActivity> UpdateStatusAsync(Guid activityId, string status, string? notes = null)
    {
        ArgumentNullException.ThrowIfNull(status);

        var activity = await context.InternalActivities
            .FirstOrDefaultAsync(a => a.Id == activityId && a.Action == null);

        if (activity == null)
            throw new NotFoundException("Activity not found.");

        if (string.Equals(activity.Status, InternalActivity.StatusCancelled, StringComparison.Ordinal)
            && !string.Equals(status, InternalActivity.StatusCancelled, StringComparison.Ordinal))
        {
            throw new DomainRuleException(InternalActivityErrors.Cancelled, InternalActivityErrors.CancelledMessageKey);
        }

        activity.Status = status;

        if (notes != null)
            activity.Notes = notes;

        if (status == InternalActivity.StatusCompleted && activity.CompletedAt == null)
            activity.CompletedAt = _clock.GetUtcNow().UtcDateTime;

        await context.SaveChangesAsync();

        logger.LogInformation(
            "Updated activity {ActivityId} status to {Status}",
            activityId, status);

        return activity;
    }

    public async Task<IReadOnlyList<InternalActivity>> GetActivitiesAsync(
        HostScope scope,
        Guid? propertyId = null,
        string? staffUserId = null,
        CancellationToken cancellationToken = default)
    {
        var query = StaffWork()
            .InScope(scope)
            .Include(a => a.Property)
            .Include(a => a.Booking)
            .AsQueryable();

        if (propertyId.HasValue)
            query = query.Where(a => a.PropertyId == propertyId.Value);

        if (!string.IsNullOrEmpty(staffUserId))
            query = query.Where(a => a.StaffUserId == staffUserId);

        return await query
            .OrderByDescending(a => a.ScheduledAt)
            .ToListAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<InternalActivity>> GetMyActivitiesAsync(
        HostScope scope,
        string staffUserId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(staffUserId);

        return await StaffWork()
            .InScope(scope)
            .Where(a => a.StaffUserId == staffUserId)
            .Include(a => a.Property)
            .Include(a => a.Booking)
            .OrderByDescending(a => a.ScheduledAt)
            .ToListAsync(cancellationToken);
    }

    public async Task<InternalActivity?> GetActivityAsync(Guid activityId, CancellationToken cancellationToken = default)
    {
        return await StaffWork()
            .Include(a => a.Property)
            .Include(a => a.Booking)
            .FirstOrDefaultAsync(a => a.Id == activityId, cancellationToken);
    }

    public async Task<IReadOnlyList<InternalActivity>> GetPendingAsync(
        HostScope scope,
        CancellationToken ct,
        bool excludeRoutineTasks = false,
        IReadOnlyCollection<ActivityType>? excludeTypes = null)
    {
        ArgumentNullException.ThrowIfNull(scope);

        var open = await CurrentTodosAsync(scope, excludeRoutineTasks, excludeTypes, ct);
        var pendingReviews = VerificationHandOff.PendingInScope(context, scope).Select(s => s.BookingId);
        var results = await open.OrderByDescending(a => a.Urgency ?? ActivityUrgency.Low)
            .ThenBy(a => a.Deadline == null)
            .ThenBy(a => a.Deadline)
            .ThenBy(a => a.CreatedAt)
            .ThenBy(a => a.Id)
            .Take(TodoLimits.MaxPendingItems)
            .AsNoTracking()
            .Select(a => new
            {
                Activity = a,
                PendingReview = a.Action == ActivityAction.VerifyIdentity && a.EntityId != null && pendingReviews.Contains(a.EntityId.Value),
            })
            .ToListAsync(ct);
        foreach (var result in results.Where(r => r.PendingReview))
            result.Activity.Reason = ComplianceReasonCodes.OperatorDecisionRequired;

        return results.Select(r => r.Activity).ToList();
    }

    public async Task<IReadOnlyDictionary<Guid, string>> FlowNamesAsync(Guid orgId, IReadOnlyCollection<InternalActivity> items, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(items);
        if (flags?.IsEnabled(FeatureFlags.AgentEngine) != true)
            return new Dictionary<Guid, string>();

        var names = await AgentRunNames.ReadAsync(context, orgId, items.Select(item => item.AgentRunId), withAgents: false, ct);
        var flows = new Dictionary<Guid, string>();
        foreach (var item in items)
        {
            if (names.FlowOf(item.AgentRunId) is { } flow)
                flows[item.Id] = flow;
        }

        return flows;
    }

    public async Task<int> CountUrgentAsync(
        HostScope scope,
        CancellationToken ct,
        bool excludeRoutineTasks = false,
        IReadOnlyCollection<ActivityType>? excludeTypes = null)
    {
        ArgumentNullException.ThrowIfNull(scope);

        var open = await CurrentTodosAsync(scope, excludeRoutineTasks, excludeTypes, ct);
        return await open.CountAsync(a => a.Urgency == ActivityUrgency.High, ct);
    }

    public async Task<bool> AnyOpenAsync(Guid orgId, IReadOnlyCollection<ActivityType> types, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(types);
        if (types.Count == 0)
            return false;

        var names = types.Select(type => type.ToString()).ToList();
        return await context.InternalActivities
            .AsNoTracking()
            .AnyAsync(a => a.OrgId == orgId && a.Action != null && a.CompletedAt == null && names.Contains(a.ActivityType), ct);
    }

    private async Task<IQueryable<InternalActivity>> CurrentTodosAsync(HostScope scope, bool excludeRoutineTasks, IReadOnlyCollection<ActivityType>? excludeTypes, CancellationToken ct)
    {
        var open = OpenTodos(scope, excludeRoutineTasks, excludeTypes);
        var pendingReviews = VerificationHandOff.PendingInScope(context, scope).Select(session => session.BookingId);
        open = open.Where(a => a.Action != ActivityAction.VerifyIdentity
            || (a.EntityId != null && pendingReviews.Contains(a.EntityId.Value)));

        var arrivalsWithFollowUp = open.Where(a => a.ActivityType == nameof(ActivityType.CheckInArrivalFollowUp)
            && a.EntityType == InternalActivity.BookingEntityType).Select(a => a.EntityId);
        open = open.Where(a => a.ActivityType != nameof(ActivityType.CheckInPending)
            || a.EntityType != InternalActivity.BookingEntityType
            || a.EntityId == null || !arrivalsWithFollowUp.Contains(a.EntityId));

        if (stayGuests is null)
            return open;

        var checkIns = open.Where(a => a.Action == ActivityAction.StartCheckIn
            && a.Reason == ComplianceReasonCodes.GuestDataMissing
            && a.EntityType == InternalActivity.BookingEntityType).Select(a => a.EntityId);
        var bookings = await context.Bookings.AsNoTracking().Include(b => b.Guest)
            .Where(b => b.OrgId == scope.OrgId && checkIns.Contains(b.Id))
            .Include(b => b.Property).ToListAsync(ct);
        if (bookings.Count == 0)
            return open;

        var guests = await stayGuests.GetForBookingsAsync(bookings, ct);
        var guestOwnedOrCompleteIds = bookings
            .Where(b => SwissGuestRecordRules.HasAllGuests(b, guests[b.Id])
                || GuestCheckInReminderActions.NeedsDocument(b, guests[b.Id]))
            .Select(b => b.Id).ToList();
        return open.Where(a => a.Action != ActivityAction.StartCheckIn
            || a.Reason != ComplianceReasonCodes.GuestDataMissing
            || a.EntityType != InternalActivity.BookingEntityType
            || a.EntityId == null || !guestOwnedOrCompleteIds.Contains(a.EntityId.Value));
    }

    public async Task<Guid> CreateAsync(CreateTodoRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!Enum.IsDefined(request.Type) || !Enum.IsDefined(request.Action) || !Enum.IsDefined(request.Urgency))
            throw new ArgumentException("The type, the action and the urgency of a To do must be declared members.", nameof(request));
        if (request.EntityId == Guid.Empty)
            throw new ArgumentException("A To do names the entity it is about.", nameof(request));

        var entityType = Bounded(request.EntityType, TodoLimits.EntityTypeMaxLength, nameof(request.EntityType))
            ?? throw new ArgumentException("A To do names the type of the entity it is about.", nameof(request));
        var reason = Bounded(OneLine(request.Reason), TodoLimits.ReasonMaxLength, nameof(request.Reason));
        var forUserId = Bounded(request.ForUserId, TodoLimits.UserIdMaxLength, nameof(request.ForUserId));
        var type = request.Type.ToString();
        var orgId = await OrgOfAsync(request, ct);

        if (await OpenTodoIdAsync(orgId, type, entityType, request.EntityId, ct) is { } open)
            return open;

        var now = _clock.GetUtcNow().UtcDateTime;
        var activity = new InternalActivity
        {
            OrgId = orgId,
            PropertyId = request.PropertyId,
            StaffUserId = forUserId,
            ActivityType = type,
            Action = request.Action,
            EntityType = entityType,
            EntityId = request.EntityId,
            Urgency = request.Urgency,
            Deadline = request.Deadline,
            Reason = reason,
            Status = InternalActivity.StatusPending,
            ScheduledAt = request.Deadline ?? now,
            CreatedAt = now,
            AgentRunId = AgentRunScope.Acting,
        };

        context.InternalActivities.Add(activity);
        try
        {
            await context.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (OrgTeamAccess.IsUniqueViolation(ex, InternalActivity.OpenTodoIndexName))
        {
            context.Entry(activity).State = EntityState.Detached;
            if (await OpenTodoIdAsync(orgId, type, entityType, request.EntityId, ct) is { } winner)
                return winner;

            throw;
        }

        logger.LogInformation(
            "Raised To do {ActivityId} ({ActivityType}, action {Action}) on {EntityType} {EntityId} of org {OrgId}",
            activity.Id, type, request.Action, entityType, request.EntityId, orgId);

        return activity.Id;
    }

    public async Task<bool> RaiseUrgencyAsync(Guid activityId, ActivityUrgency urgency, DateTime? deadline, string? reason, CancellationToken ct)
    {
        if (!Enum.IsDefined(urgency))
            throw new ArgumentException("The urgency of a To do must be a declared member.", nameof(urgency));

        var cleanReason = Bounded(OneLine(reason), TodoLimits.ReasonMaxLength, nameof(reason));
        var activity = await context.InternalActivities
            .FirstOrDefaultAsync(a => a.Id == activityId && a.Action != null && a.CompletedAt == null, ct);
        if (activity is null)
            return false;

        var raised = (activity.Urgency ?? ActivityUrgency.Low) < urgency;
        var sooner = deadline is { } due && (activity.Deadline is null || due < activity.Deadline);
        if (!raised && !sooner)
            return false;

        if (raised)
        {
            activity.Urgency = urgency;
            if (cleanReason is not null)
                activity.Reason = cleanReason;
        }

        if (sooner)
        {
            activity.Deadline = deadline;
            activity.ScheduledAt = deadline!.Value;
        }

        await context.SaveChangesAsync(ct);
        logger.LogInformation(
            "Raised To do {ActivityId} ({ActivityType}) of org {OrgId}: urgency {Urgency}, due {Deadline:O}",
            activity.Id, activity.ActivityType, activity.OrgId, activity.Urgency, activity.Deadline);
        return true;
    }

    public async Task CloseAsync(Guid activityId, string closedBy, CancellationToken ct)
    {
        var closer = ClosedByOf(closedBy);
        var activity = await context.InternalActivities
            .FirstOrDefaultAsync(a => a.Id == activityId && a.Action != null, ct)
            ?? throw new NotFoundException("To do not found.");

        await MarkClosedAsync(activity, closer, ct);
    }

    public async Task CloseInScopeAsync(Guid activityId, HostScope scope, string closedBy, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(scope);
        _ = ClosedByOf(closedBy);
        var activity = await Todos(scope)
            .FirstOrDefaultAsync(a => a.Id == activityId, ct)
            ?? throw new NotFoundException("To do not found.");

        if (activity.CompletedAt is null)
            throw new DomainConflictException(InternalActivityErrors.ManagedAutomatically, InternalActivityErrors.ManagedAutomaticallyMessageKey);
    }

    public async Task<InternalActivity?> FindOpenAsync(Guid orgId, string action, string entityType, Guid entityId, CancellationToken ct = default)
    {
        var found = await FindOpenAsync(orgId, action, entityType, [entityId], ct);
        return found.GetValueOrDefault(entityId);
    }

    public async Task<IReadOnlyDictionary<Guid, InternalActivity>> FindOpenAsync(
        Guid orgId,
        string action,
        string entityType,
        IReadOnlyCollection<Guid> entityIds,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(entityIds);
        var parsed = ParseAction(action);
        var type = Bounded(entityType, TodoLimits.EntityTypeMaxLength, nameof(entityType))
                   ?? throw new ArgumentException("A To do names the type of the entity it is about.", nameof(entityType));
        if (entityIds.Count == 0)
            return new Dictionary<Guid, InternalActivity>();

        var ids = entityIds.Distinct().ToList();
        var rows = await context.InternalActivities
            .AsNoTracking()
            .Where(a => a.OrgId == orgId
                        && a.Action == parsed
                        && a.CompletedAt == null
                        && a.EntityType == type
                        && a.EntityId != null
                        && ids.Contains(a.EntityId.Value))
            .OrderBy(a => a.CreatedAt)
            .ThenBy(a => a.Id)
            .ToListAsync(ct);

        return rows
            .GroupBy(a => a.EntityId!.Value)
            .ToDictionary(g => g.Key, g => g.First());
    }

    public async Task<IReadOnlyList<InternalActivity>> FindOpenInScopeAsync(
        HostScope scope,
        string action,
        string entityType,
        IReadOnlyCollection<Guid> exceptEntityIds,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(exceptEntityIds);
        var parsed = ParseAction(action);
        var type = Bounded(entityType, TodoLimits.EntityTypeMaxLength, nameof(entityType))
                   ?? throw new ArgumentException("A To do names the type of the entity it is about.", nameof(entityType));

        var except = exceptEntityIds.Distinct().ToList();
        return await OpenTodos(scope)
            .Where(a => a.Action == parsed && a.EntityType == type && a.EntityId != null && !except.Contains(a.EntityId.Value))
            .OrderBy(a => a.CreatedAt)
            .ThenBy(a => a.Id)
            .Take(TodoLimits.MaxPendingItems * 10)
            .AsNoTracking()
            .ToListAsync(ct);
    }

    public async Task<int> AssignAsync(Guid orgId, IReadOnlyCollection<Guid> activityIds, string userId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(activityIds);
        ArgumentException.ThrowIfNullOrWhiteSpace(userId);
        var person = Bounded(userId, TodoLimits.UserIdMaxLength, nameof(userId))!;
        if (activityIds.Count == 0)
            return 0;

        var ids = activityIds.Distinct().ToList();
        var nobodys = await context.InternalActivities
            .Where(a => a.OrgId == orgId && ids.Contains(a.Id) && a.Action != null && a.CompletedAt == null && a.StaffUserId == null)
            .ToListAsync(ct);
        foreach (var activity in nobodys)
            activity.StaffUserId = person;
        await context.SaveChangesAsync(ct);
        return nobodys.Count;
    }

    private static ActivityAction ParseAction(string action)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(action);
        return Enum.TryParse<ActivityAction>(action, ignoreCase: false, out var parsed)
               && Enum.IsDefined(parsed)
               && string.Equals(parsed.ToString(), action, StringComparison.Ordinal)
            ? parsed
            : throw new ArgumentException($"'{action}' is not an action of the To do list.", nameof(action));
    }

    private IQueryable<InternalActivity> StaffWork() =>
        context.InternalActivities.Where(a => a.Action == null && a.Property != null);

    private IQueryable<InternalActivity> Todos(HostScope scope)
    {
        var orgId = scope.OrgId;
        return context.InternalActivities
            .Where(a => a.OrgId == orgId && a.Action != null)
            .Where(a => a.PropertyId == null || a.Property != null)
            .InScope(scope);
    }

    private IQueryable<InternalActivity> OpenTodos(HostScope scope, bool excludeRoutineTasks = false, IReadOnlyCollection<ActivityType>? excludeTypes = null)
    {
        var awaitingPhoto = VerificationHandOff.AwaitingReplacementPhoto(context, scope.OrgId);
        var open = Todos(scope).Where(a => a.CompletedAt == null &&
            (a.Action != ActivityAction.VerifyIdentity || a.EntityId == null || !awaitingPhoto.Contains(a.EntityId.Value)));
        if (excludeRoutineTasks)
            open = open.Where(a => a.ActivityType != nameof(ActivityType.RoutineTask));

        if (excludeTypes is { Count: > 0 })
        {
            var hidden = excludeTypes.Select(type => type.ToString()).ToList();
            open = open.Where(a => !hidden.Contains(a.ActivityType));
        }

        return open;
    }

    private Task<Guid?> OpenTodoIdAsync(Guid orgId, string type, string entityType, Guid entityId, CancellationToken ct) =>
        context.InternalActivities
            .AsNoTracking()
            .Where(a => a.OrgId == orgId
                        && a.Action != null
                        && a.CompletedAt == null
                        && a.ActivityType == type
                        && a.EntityType == entityType
                        && a.EntityId == entityId)
            .Select(a => (Guid?)a.Id)
            .FirstOrDefaultAsync(ct);

    private async Task<Guid> OrgOfAsync(CreateTodoRequest request, CancellationToken ct)
    {
        if (request.PropertyId is { } propertyId)
        {
            var propertyOrgId = await context.Properties
                .AsNoTracking()
                .Where(p => p.Id == propertyId)
                .Select(p => (Guid?)p.OrgId)
                .FirstOrDefaultAsync(ct)
                ?? throw new NotFoundException("Property not found.");

            if (request.OrgId is { } requested && requested != propertyOrgId)
                throw new ArgumentException("The org of a To do is the org of its property.", nameof(request));

            return propertyOrgId;
        }

        return request.OrgId is { } orgId && orgId != Guid.Empty
            ? orgId
            : throw new ArgumentException("An organization-level To do needs the org it is raised for.", nameof(request));
    }

    private async Task MarkClosedAsync(InternalActivity activity, string closedBy, CancellationToken ct)
    {
        if (activity.CompletedAt is not null)
            return;

        activity.Status = InternalActivity.StatusCompleted;
        activity.CompletedAt = _clock.GetUtcNow().UtcDateTime;
        activity.ClosedBy = closedBy;
        await context.SaveChangesAsync(ct);

        logger.LogInformation(
            "Closed To do {ActivityId} ({ActivityType}) of org {OrgId}, closed by the {Closer}",
            activity.Id, activity.ActivityType, activity.OrgId, closedBy == InternalActivity.ClosedBySystem ? "system" : "user");
    }

    private static string ClosedByOf(string closedBy)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(closedBy);
        return Bounded(closedBy, TodoLimits.UserIdMaxLength, nameof(closedBy))!;
    }

    private static string? Bounded(string? value, int maxLength, string name)
    {
        var trimmed = value?.Trim();
        if (string.IsNullOrEmpty(trimmed))
            return null;

        return trimmed.Length <= maxLength
            ? trimmed
            : throw new ArgumentException($"{name} is longer than {maxLength} characters.", name);
    }

    private static string? OneLine(string? value) =>
        value is null ? null : string.Join(' ', value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
}
