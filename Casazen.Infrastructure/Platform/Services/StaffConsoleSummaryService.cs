using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Platform.Contracts;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Platform.Services;

// AdminOnly: every count spans all workspaces, so the tenant filter is lifted on purpose.
public sealed class StaffConsoleSummaryService(AppDbContext db) : IStaffConsoleSummaryService
{
    private static readonly string[] Tenant = [AppDbContext.TenantQueryFilter];

    public async Task<StaffNavCounts> GetNavCountsAsync(bool includeAssistRequests, CancellationToken cancellationToken)
    {
        var invoices = await ToCheck(Invoices).CountAsync(cancellationToken);
        var disputes = await db.ServicePaymentDisputes.AsNoTracking()
            .CountAsync(d => d.Status == ServiceDisputeStatus.AwaitingDecision, cancellationToken);
        int? assist = includeAssistRequests
            ? await db.OnboardingAssistRequests.AsNoTracking().IgnoreQueryFilters(Tenant)
                .CountAsync(r => r.Status == OnboardingAssistStatus.Requested || r.Status == OnboardingAssistStatus.InProgress, cancellationToken)
            : null;
        var attention = await db.Orgs.AsNoTracking().IgnoreQueryFilters(Tenant)
            .CountAsync(o => o.SubscriptionStatus == SubscriptionStatus.PastDue || o.SubscriptionStatus == SubscriptionStatus.Unpaid ||
                o.SubscriptionStatus == SubscriptionStatus.Incomplete, cancellationToken);
        return new StaffNavCounts(invoices, disputes, assist, attention);
    }

    public async Task<IReadOnlyList<StaffNewWorkspace>> GetNewWorkspacesAsync(int count, CancellationToken cancellationToken)
    {
        var rows = await db.Orgs.AsNoTracking().IgnoreQueryFilters(Tenant)
            .OrderByDescending(o => o.CreatedAt).ThenBy(o => o.Id)
            .Take(count)
            .Select(o => new
            {
                o.Id,
                o.Name,
                o.ContactEmail,
                o.CreatedAt,
                o.OrgType,
                Supplier = db.SupplierProfiles.Where(s => s.OrgId == o.Id).Select(s => (SupplierStatus?)s.Status).FirstOrDefault(),
                Properties = db.Properties.IgnoreQueryFilters(Tenant).Count(p => p.OrgId == o.Id),
                Pending = db.Properties.IgnoreQueryFilters(Tenant)
                    .Count(p => p.OrgId == o.Id && p.ComplianceStatus != PropertyComplianceStatus.Active),
                Channel = db.PropertyICalFeeds.IgnoreQueryFilters(Tenant)
                        .Any(f => f.OrgId == o.Id && !f.Deprecated && f.ImportUrl != null) ||
                    db.OtaIntegrations.IgnoreQueryFilters(Tenant).Any(i => i.OrgId == o.Id && i.IsActive) ||
                    db.OctorateConnections.IgnoreQueryFilters(Tenant)
                        .Any(c => c.OrgId == o.Id && c.Status == OctorateConnectionStatus.Connected),
            })
            .ToListAsync(cancellationToken);

        return [.. rows.Select(r => new StaffNewWorkspace(
            r.Id, r.Name, r.ContactEmail, r.CreatedAt, r.OrgType, r.Properties,
            r.OrgType == OrgType.Supplier
                ? WorkspaceActivationStates.OfSupplier(r.Supplier)
                : WorkspaceActivationStates.Of(r.Properties, r.Channel, r.Pending == 0)))];
    }

    public async Task<StaffPlatformInvoicing> GetPlatformInvoicingAsync(CancellationToken cancellationToken)
    {
        var toCheck = await ToCheck(Invoices).CountAsync(cancellationToken);
        var rejected = await Invoices.CountAsync(i => i.SdiStatus == PlatformInvoiceSdiStatuses.Rejected, cancellationToken);
        var lastSent = await Invoices.Where(i => i.SdiTransmissionId != null)
            .MaxAsync(i => i.SdiStatusUpdatedAt, cancellationToken);
        return new StaffPlatformInvoicing(toCheck, rejected, lastSent);
    }

    private IQueryable<PlatformInvoice> Invoices =>
        db.PlatformInvoices.AsNoTracking().IgnoreQueryFilters(Tenant);

    private static IQueryable<PlatformInvoice> ToCheck(IQueryable<PlatformInvoice> invoices) =>
        invoices.Where(i => i.TaxReviewReason != null ||
            i.SdiStatus == PlatformInvoiceSdiStatuses.ManualRequired || i.SdiStatus == PlatformInvoiceSdiStatuses.Failed ||
            i.SdiStatus == PlatformInvoiceSdiStatuses.Review || i.SdiStatus == PlatformInvoiceSdiStatuses.Rejected);
}
