using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Regulatory;
using Casazen.Core.Regulatory.Contracts;
using Casazen.Core.Services;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Regulatory.Services;

public sealed partial class IstatMonthService
{
    private static readonly TimeSpan SoonDue = TimeSpan.FromDays(3);

    public async Task<int> HandOverAsync(Guid orgId, string userId, IReadOnlyList<IstatMonthLeft> left, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userId);
        ArgumentNullException.ThrowIfNull(left);

        var culture = ComplianceReviewTexts.CultureOf(await db.Orgs.AsNoTracking().Where(o => o.Id == orgId).Select(o => o.DefaultLanguage).FirstOrDefaultAsync(ct));
        foreach (var month in left)
        {
            var reason = IstatMonthTexts.Of(month, clock.TodayInRomeAsDateOnly(), culture);
            var entityType = EntityTypeOf(month.Plan.Month);
            var open = await activities.FindOpenAsync(orgId, nameof(ActivityAction.CheckIstat), entityType, month.Plan.PropertyId, ct);
            if (open is not null && open.Reason == reason)
            {
                if (open.StaffUserId is null)
                    await activities.AssignAsync(orgId, [open.Id], userId, ct);
                continue;
            }

            // What it said is no longer true: the new one goes to who already had it.
            if (open is not null)
                await activities.CloseAsync(open.Id, InternalActivity.ClosedBySystem, ct);
            await activities.CreateAsync(
                new CreateTodoRequest
                {
                    Type = ActivityType.IstatToCheck,
                    Action = ActivityAction.CheckIstat,
                    EntityType = entityType,
                    EntityId = month.Plan.PropertyId,
                    PropertyId = month.Plan.PropertyId,
                    Urgency = month.Plan.Month < LastMonth || month.Plan.DueAt <= Now + SoonDue ? ActivityUrgency.High : ActivityUrgency.Medium,
                    Deadline = month.Plan.DueAt,
                    Reason = reason,
                    ForUserId = open?.StaffUserId ?? userId,
                }, ct);
        }

        return left.Count;
    }

    public async Task<IstatMonthStanding> StandingAsync(Guid orgId, DateOnly month, IReadOnlyCollection<Guid>? propertyIds, CancellationToken ct)
    {
        var plans = await PlanAsync(orgId, month, propertyIds, ct);
        var open = plans.Where(plan => plan.Route != IstatRoute.None).Select(plan => plan.PropertyId).ToList();
        var entityType = EntityTypeOf(month);
        var followed = await db.InternalActivities.AsNoTracking()
            .Where(a => a.OrgId == orgId && a.CompletedAt == null && a.StaffUserId != null && a.EntityType == entityType && a.EntityId != null && open.Contains(a.EntityId.Value)
                        && (a.Action == ActivityAction.CheckIstat || a.Action == ActivityAction.UploadIstatProof))
            .Select(a => a.EntityId!.Value).Distinct().CountAsync(ct);
        return new IstatMonthStanding(
            plans.Count(plan => plan is { Route: IstatRoute.None } && plan.Code != IstatMonthCodes.Sending), open.Count, plans.Count(plan => plan.Code == IstatMonthCodes.Sending),
            open.Count - followed);
    }

    private async Task CloseActivityAsync(IstatMonthWork work, CancellationToken ct)
    {
        if (await activities.FindOpenAsync(work.OrgId, nameof(ActivityAction.CheckIstat), EntityTypeOf(work.Plan.Month), work.Plan.PropertyId, ct) is { } open)
            await activities.CloseAsync(open.Id, InternalActivity.ClosedBySystem, ct);
    }

    private static string EntityTypeOf(DateOnly month) => ComplianceActivityFeeder.PeriodEntityTypePrefix + ComplianceLightRules.PeriodKey(month);
}
