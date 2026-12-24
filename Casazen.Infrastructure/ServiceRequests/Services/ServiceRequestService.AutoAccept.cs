using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Services;
using Casazen.Core.Suppliers;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Casazen.Infrastructure.Services;

public partial class ServiceRequestService
{
    public async Task<string?> AgreedRequestAutoAcceptBlockerAsync(
        Guid hostOrgId,
        Guid propertyId,
        Guid supplierOrgId,
        DateTime scheduledStartUtc,
        int durationMinutes,
        CancellationToken cancellationToken = default)
    {
        var supplier = await db.SupplierProfiles
            .IgnoreQueryFilters()
            .AsNoTracking()
            .FirstOrDefaultAsync(sp => sp.OrgId == supplierOrgId, cancellationToken);
        if (supplier is null)
            return ServiceRequestAutoAcceptCodes.NotTrusted;

        var start = UtcDateTime.Normalize(scheduledStartUtc);
        return await AgreedRequestBlockerAsync(hostOrgId, propertyId, supplier, start, start.AddMinutes(durationMinutes), cancellationToken);
    }

    public async Task<DateTime?> FirstFreeStartAsync(
        Guid supplierOrgId, IReadOnlyList<DateTime> startsUtc, int durationMinutes, CancellationToken cancellationToken = default)
    {
        if (startsUtc.Count == 0)
            return null;

        var input = await agenda.BuildPlanningInputAsync(
            supplierOrgId,
            RomeCalendar.DateInRome(startsUtc.Min()),
            RomeCalendar.DateInRome(startsUtc.Max().AddMinutes(durationMinutes).AddTicks(-1)),
            null,
            cancellationToken);
        return startsUtc.Order().Select(start => (DateTime?)start)
            .FirstOrDefault(start => SupplierSlotPlanner.CanFit(input, start!.Value, start.Value.AddMinutes(durationMinutes)));
    }

    // Called with the supplier's calendar lock held and the overlap with its taken jobs already checked, so the take is saved by the very transaction that
    // verified the time: an automatic acceptance never makes two jobs overlap. Unless every condition holds the request stays Richiesto, as ever.
    private async Task AcceptAutomaticallyIfRegularAsync(
        ServiceRequest request,
        CreateServiceRequestCommand command,
        SupplierProfile supplier,
        SupplierServiceForRequest? service,
        RequestSchedule schedule,
        CancellationToken cancellationToken)
    {
        string reason;
        if (ServiceRequestAutoAccept.IsEligibleRequest(service, command.DurationMinutes))
        {
            if (!(await agenda.GetSettingsAsync(supplier.OrgId, cancellationToken)).AutoAcceptRegulars || TosBlocks(supplier))
                return;

            if (await TrustedRelations(request.OrgId, request.SupplierOrgId)
                .AnyAsync(t => t.AutoAcceptEnabled == false, cancellationToken))
                return;

            var jobsTaken = await JobsTakenAsync(request.OrgId, request.SupplierOrgId, cancellationToken);
            if (!ServiceRequestAutoAccept.IsRegular(jobsTaken, options.Value.RegularHostMinJobs))
                return;

            reason = $"a regular host ({jobsTaken} jobs taken with it)";
        }
        else if (ServiceRequestAutoAccept.IsAgreedRequest(command.AgreedAmountCents, command.DurationMinutes))
        {
            var blocker = await AgreedRequestBlockerAsync(
                request.OrgId, command.PropertyId, supplier, schedule.Start, schedule.End, cancellationToken);
            if (blocker is not null)
            {
                logger.LogInformation(
                    "ServiceRequest {Id}: the agreed request waits for supplier {SupplierOrgId} to accept it ({Reason})",
                    request.Id, request.SupplierOrgId, blocker);
                return;
            }

            reason = "an agreed request of a host that trusts it, at a free time of its agenda";
        }
        else
        {
            return;
        }

        request.PaymentMode = await ResolvePaymentModeAsync(request, cancellationToken);
        request.Status = ServiceRequestStatus.PresoInCarico;
        request.AutoAccepted = true;
        FixWorkChecklist(request);
        request.TakenAt = request.CreatedAt;
        request.TakenByUserId = null;
        request.ResponseDueAt = null;

        logger.LogInformation(
            "ServiceRequest {Id}: accepted automatically for supplier {SupplierOrgId}: {Reason}",
            request.Id, request.SupplierOrgId, reason);
    }

    private async Task<string?> AgreedRequestBlockerAsync(
        Guid hostOrgId,
        Guid? propertyId,
        SupplierProfile supplier,
        DateTime startUtc,
        DateTime endUtc,
        CancellationToken cancellationToken)
    {
        var assignments = await TrustedRelations(hostOrgId, supplier.OrgId)
            .Select(t => new { t.AssignedPropertyIds, t.AutoAcceptEnabled })
            .ToListAsync(cancellationToken);
        if (!assignments.Any(t => t.AssignedPropertyIds.Count == 0 || (propertyId is { } id && t.AssignedPropertyIds.Contains(id))))
            return ServiceRequestAutoAcceptCodes.NotTrusted;

        if (assignments.Any(t => t.AutoAcceptEnabled == false))
            return ServiceRequestAutoAcceptCodes.HostOff;

        if (!(await agenda.GetSettingsAsync(supplier.OrgId, cancellationToken)).AutoAcceptRegulars)
            return ServiceRequestAutoAcceptCodes.Off;

        if (TosBlocks(supplier))
            return ServiceRequestAutoAcceptCodes.TosPending;

        var day = RomeCalendar.DateInRome(startUtc);
        var input = await agenda.BuildPlanningInputAsync(supplier.OrgId, day, day, cancellationToken);
        return ServiceRequestAutoAccept.AgendaBlocker(input, startUtc, endUtc);
    }

    private IQueryable<TrustedSupplier> TrustedRelations(Guid hostOrgId, Guid supplierOrgId) =>
        db.TrustedSuppliers
            .IgnoreQueryFilters([AppDbContext.TenantQueryFilter])
            .AsNoTracking()
            .Where(t => t.OrgId == hostOrgId && t.SupplierOrgId == supplierOrgId);

    private bool TosBlocks(SupplierProfile supplier) =>
        SupplierActivationRules.TosState(supplier, legalDocuments.GetTos().Version).BlocksActions;

    private Task<int> JobsTakenAsync(Guid hostOrgId, Guid supplierOrgId, CancellationToken cancellationToken) =>
        db.ServiceRequests
            .IgnoreQueryFilters()
            .AsNoTracking()
            .CountAsync(
                r => r.OrgId == hostOrgId
                    && r.SupplierOrgId == supplierOrgId
                    && r.RentalContext != ServiceRequestRentalContext.Showcase
                    && ServiceRequestAutoAccept.JobStatuses.Contains(r.Status),
                cancellationToken);
}
