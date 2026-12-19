using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Services;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Services;

public partial class AdminService
{
    public async Task<AdminOverview> GetOverviewAsync(CancellationToken cancellationToken)
    {
        LogPrivilegedCrossOrgRead(nameof(GetOverviewAsync));

        var users = await dbContext.Users.GroupBy(_ => 1)
            .Select(g => new { Total = g.Count(), Active = g.Count(u => u.IsActive) })
            .SingleOrDefaultAsync(cancellationToken);

        var workspaces = await dbContext.Orgs.GroupBy(_ => 1)
            .Select(g => new
            {
                Total = g.Count(),
                Active = g.Count(o => o.IsActive),
                Subscribed = g.Count(o => o.SubscriptionStatus == SubscriptionStatus.Active),
                Trialing = g.Count(o => o.SubscriptionStatus == SubscriptionStatus.Trialing),
                PastDue = g.Count(o => o.SubscriptionStatus == SubscriptionStatus.PastDue),
                Unpaid = g.Count(o => o.SubscriptionStatus == SubscriptionStatus.Unpaid),
            })
            .SingleOrDefaultAsync(cancellationToken);

        var today = _clock.TodayInRomeAsDateOnly();
        var first = new DateOnly(today.Year, today.Month, 1);
        var monthStart = RomeCalendar.StartOfDayUtc(first);
        var monthEnd = RomeCalendar.StartOfDayUtc(first.AddMonths(1));

        // The SDI queue includes subscriptions and commissions. Only add amounts explicitly recorded in euros.
        var invoices = await dbContext.PlatformInvoices
            .IgnoreQueryFilters([AppDbContext.TenantQueryFilter])
            .GroupBy(_ => 1)
            .Select(g => new
            {
                Total = g.Count(),
                TaxReview = g.Count(i => i.TaxReviewReason != null),
                ManualRequired = g.Count(i => i.SdiStatus == PlatformInvoiceSdiStatuses.ManualRequired),
                Failed = g.Count(i => i.SdiStatus == PlatformInvoiceSdiStatuses.Failed),
                Pending = g.Count(i => i.SdiStatus == PlatformInvoiceSdiStatuses.Pending),
                Submitted = g.Count(i => i.SdiStatus == PlatformInvoiceSdiStatuses.Submitted),
                ManualIssued = g.Count(i => i.SdiStatus == PlatformInvoiceSdiStatuses.ManualIssued),
                Queued = g.Count(i => i.SdiStatus == PlatformInvoiceSdiStatuses.Queued),
                Ready = g.Count(i => i.SdiStatus == PlatformInvoiceSdiStatuses.Ready),
                Review = g.Count(i => i.SdiStatus == PlatformInvoiceSdiStatuses.Review),
                Rejected = g.Count(i => i.SdiStatus == PlatformInvoiceSdiStatuses.Rejected),
                Delivered = g.Count(i => i.SdiStatus == PlatformInvoiceSdiStatuses.Delivered),
                Month = g.Count(i => i.CreatedAt >= monthStart && i.CreatedAt < monthEnd),
                MonthGrossEur = g.Sum(i => i.CreatedAt >= monthStart && i.CreatedAt < monthEnd &&
                    i.Currency != null && i.Currency.ToLower() == "eur" &&
                    ((i.AutomationKind != "manual" && i.AutomationKind != "credit") ||
                        (i.SdiStatus == PlatformInvoiceSdiStatuses.Delivered && i.ApprovedSandbox != true))
                    ? (i.CreditForId != null ? -i.TotalAmount : i.TotalAmount) : 0m),
            })
            .SingleOrDefaultAsync(cancellationToken);

        return new AdminOverview(
            users?.Total ?? 0, users?.Active ?? 0,
            workspaces?.Total ?? 0, workspaces?.Active ?? 0,
            workspaces?.Subscribed ?? 0, workspaces?.Trialing ?? 0, workspaces?.PastDue ?? 0, workspaces?.Unpaid ?? 0,
            invoices?.Total ?? 0, invoices?.TaxReview ?? 0,
            invoices?.ManualRequired ?? 0, invoices?.Failed ?? 0, invoices?.Pending ?? 0,
            invoices?.Submitted ?? 0, invoices?.ManualIssued ?? 0,
            invoices?.Queued ?? 0, invoices?.Ready ?? 0, invoices?.Review ?? 0,
            invoices?.Rejected ?? 0, invoices?.Delivered ?? 0,
            invoices?.Month ?? 0, invoices?.MonthGrossEur ?? 0m);
    }

    public async Task<(IReadOnlyList<AdminWorkspace> Items, int TotalCount)> GetWorkspacesAsync(
        string? search, SubscriptionStatus? subscriptionStatus, PlanTier? planTier,
        int page, int pageSize, CancellationToken cancellationToken, bool? longRentInternal = null)
    {
        LogPrivilegedCrossOrgRead(nameof(GetWorkspacesAsync));
        var query = dbContext.Orgs.AsNoTracking();
        if (subscriptionStatus.HasValue)
            query = query.Where(o => o.SubscriptionStatus == subscriptionStatus.Value);
        if (planTier.HasValue)
            query = query.Where(o => o.PlanTier == planTier.Value);
        if (longRentInternal.HasValue)
            query = query.Where(o => o.LongRentInternal == longRentInternal.Value);
        if (!string.IsNullOrWhiteSpace(search))
        {
            if (Guid.TryParse(search, out var orgId))
                query = query.Where(o => o.Id == orgId);
            else
            {
                var term = search.Trim().ToLowerInvariant();
                query = query.Where(o => o.Name.ToLower().Contains(term) || o.Slug.ToLower().Contains(term) ||
                    o.ContactEmail.ToLower().Contains(term));
            }
        }

        var total = await query.CountAsync(cancellationToken);
        var offset = (long)(page - 1) * pageSize;
        if (offset >= total)
            return ([], total);

        // AdminOnly. The tenant filter would hide the memberships and invoices of other workspaces.
        var items = await query
            .IgnoreQueryFilters([AppDbContext.TenantQueryFilter])
            .OrderByDescending(o => o.CreatedAt).ThenBy(o => o.Id)
            .Skip((int)offset).Take(pageSize)
            .Select(o => new AdminWorkspace(
                new Org
                {
                    Id = o.Id,
                    Name = o.Name,
                    Slug = o.Slug,
                    OrgType = o.OrgType,
                    IsAgency = o.IsAgency,
                    IsActive = o.IsActive,
                    ContactEmail = o.ContactEmail,
                    CreatedAt = o.CreatedAt,
                    PlanTier = o.PlanTier,
                    SubscriptionId = o.SubscriptionId,
                    SubscriptionStatus = o.SubscriptionStatus,
                    CurrentPeriodEnd = o.CurrentPeriodEnd,
                    PastDueSince = o.PastDueSince,
                    BillingCountry = o.BillingCountry,
                    LongRentInternal = o.LongRentInternal,
                },
                dbContext.OrgMembers.Count(m => m.OrgId == o.Id && m.Status == OrgMemberStatus.Active),
                dbContext.PlatformInvoices.Count(i => i.OrgId == o.Id)))
            .ToListAsync(cancellationToken);

        return (items, total);
    }
}
