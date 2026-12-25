using System.Globalization;
using Casazen.Core.Authorization;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.ServiceRequests;
using Casazen.Core.Services;
using Casazen.Core.SupplierPayments;
using Casazen.Core.SupplierPayments.Contracts;
using Casazen.Core.Suppliers;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.SupplierPayments.Services;

public sealed class SupplierPaymentTodos(AppDbContext db, IInternalActivityService activities) : ISupplierPaymentTodos
{
    public const string EntityType = nameof(ServiceRequest);

    private static readonly ServiceRequestStatus[] Finished = [ServiceRequestStatus.Completato, ServiceRequestStatus.Pagato];

    private static readonly ServiceDisputeStatus[] OpenDisputes = [ServiceDisputeStatus.AwaitingSupplier, ServiceDisputeStatus.AwaitingDecision];

    public async Task<SupplierPaymentCase?> ReadAsync(HostScope scope, Guid serviceRequestId, CancellationToken ct) =>
        (await ReadAsync(scope, request => request.Where(r => r.Id == serviceRequestId), ct)).SingleOrDefault();

    public async Task<IReadOnlyList<SupplierPaymentCase>> ReadStayAsync(HostScope scope, Guid bookingId, CancellationToken ct)
    {
        var finished = await ReadAsync(scope, requests => requests.Where(r => r.BookingId == bookingId && Finished.Contains(r.Status)), ct);
        var open = finished.Where(job => job.Standing is not (SupplierPaymentStanding.Paid or SupplierPaymentStanding.GivenBack)).ToList();
        return open.Count > 0 ? open : finished;
    }

    public async Task<SupplierPaymentWords> DescribeAsync(SupplierPaymentCase job, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(job);
        var culture = await CultureAsync(job.OrgId, ct);
        return new SupplierPaymentWords(SupplierPaymentTodoTexts.Amount(job, culture), SupplierPaymentTodoTexts.Proof(job, culture));
    }

    public async Task<Guid> RaiseAsync(SupplierPaymentCase job, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(job);
        if (!job.IsReady)
            throw new InvalidOperationException($"The job {job.ServiceRequestId} has nothing to pay now ({job.Standing}).");

        var reason = SupplierPaymentTodoTexts.Of(job, await CultureAsync(job.OrgId, ct));
        var id = await activities.CreateAsync(
            new CreateTodoRequest
            {
                Type = ActivityType.SupplierPaymentReady,
                Action = ActivityAction.PaySupplier,
                EntityType = EntityType,
                EntityId = job.ServiceRequestId,
                PropertyId = job.PropertyId,
                OrgId = job.OrgId,
                Urgency = ActivityUrgency.Medium,
                Reason = reason,
            },
            ct);

        // The amount may have been corrected since the first time: the person must not pay the old one.
        var activity = await db.InternalActivities.FirstAsync(a => a.Id == id, ct);
        if (activity.Reason != reason)
        {
            activity.Reason = reason;
            await db.SaveChangesAsync(ct);
        }

        return id;
    }

    public async Task CloseSettledAsync(HostScope scope, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(scope);

        var open = await db.InternalActivities.AsNoTracking()
            .Where(a => a.OrgId == scope.OrgId && a.ActivityType == nameof(ActivityType.SupplierPaymentReady) && a.EntityId != null && a.CompletedAt == null)
            .InScope(scope)
            .Select(a => new { a.Id, RequestId = a.EntityId!.Value })
            .ToListAsync(ct);
        if (open.Count == 0)
            return;

        var ids = open.Select(a => a.RequestId).ToList();
        var ready = (await ReadAsync(scope, requests => requests.Where(r => ids.Contains(r.Id)), ct)).Where(job => job.IsReady).Select(job => job.ServiceRequestId).ToHashSet();
        foreach (var activity in open.Where(a => !ready.Contains(a.RequestId)))
            await activities.CloseAsync(activity.Id, InternalActivity.ClosedBySystem, ct);
    }

    // The supplier is another organization and its name is outside the filter of this one: the organization is always in the condition.
    private async Task<IReadOnlyList<SupplierPaymentCase>> ReadAsync(HostScope scope, Func<IQueryable<ServiceRequest>, IQueryable<ServiceRequest>> wanted, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(scope);

        var requests = await wanted(db.ServiceRequests.AsNoTracking().IgnoreQueryFilters()
                .Where(r => r.OrgId == scope.OrgId && r.RentalContext == ServiceRequestRentalContext.ShortRent)
                .OnlyVisibleToHost()
                .InScope(scope))
            .Include(r => r.Property)
            .Include(r => r.SupplierOrg)
            .OrderBy(r => r.CompletedAt).ThenBy(r => r.Id)
            .ToListAsync(ct);
        if (requests.Count == 0)
            return [];

        var ids = requests.Select(r => r.Id).ToArray();
        var payments = await SupplierPaymentReadModels.HostStatesAsync(db, scope.OrgId, ids, ct);
        var disputed = await db.ServicePaymentDisputes.AsNoTracking().IgnoreQueryFilters()
            .Where(dispute => ids.Contains(dispute.ServiceRequestId) && OpenDisputes.Contains(dispute.Status))
            .Select(dispute => dispute.ServiceRequestId)
            .ToHashSetAsync(ct);
        return [.. requests.Select(request => CaseOf(request, payments.GetValueOrDefault(request.Id), disputed.Contains(request.Id)))];
    }

    private static SupplierPaymentCase CaseOf(ServiceRequest request, SupplierPaymentReadModels.HostPaymentState? payment, bool disputed)
    {
        var price = request.FinalAmountCents ?? request.QuoteTotalCents ?? ServiceRequestPricing.ReferenceAmount(request.QuotedAmountCents, request.EstimatedAmountCents);
        var cents = payment?.AmountCents ?? (price is { } own ? own + SupplierCommission.SurchargeCents(own, request.HostSurchargePercent ?? 0) : null);
        return new SupplierPaymentCase(
            request.Id,
            request.OrgId,
            request.PropertyId,
            string.IsNullOrWhiteSpace(request.SupplierOrg.DisplayName) ? request.SupplierOrg.Name : request.SupplierOrg.DisplayName,
            request.Category,
            (request.ScheduledStartUtc ?? request.CompletedAt) is { } at
                ? DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(at, DateTimeKind.Utc), RomeCalendar.ZoneOf(request.Property?.Timezone)))
                : null,
            cents / 100m,
            StayCurrency.Normalize(request.Currency),
            request.HostSurchargePercent > 0 || payment?.Status == ServicePaymentStatus.Released,
            SupplierPaymentStandings.Of(request.Status, request.FinalAmountNeedsConfirmation, payment?.Status, disputed),
            SupplierWorkProof.Of(request));
    }

    private async Task<CultureInfo> CultureAsync(Guid orgId, CancellationToken ct) =>
        SupplierPaymentTodoTexts.CultureOf(await db.Orgs.AsNoTracking().Where(org => org.Id == orgId).Select(org => org.DefaultLanguage).FirstOrDefaultAsync(ct));
}
