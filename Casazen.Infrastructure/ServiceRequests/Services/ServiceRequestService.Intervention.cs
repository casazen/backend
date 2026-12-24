using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Exceptions;
using Casazen.Core.ServiceRequests;
using Casazen.Core.ServiceRequests.Contracts;
using Casazen.Core.ServiceRequests.Enums;
using Casazen.Core.Services;
using Casazen.Core.Suppliers;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging;

namespace Casazen.Infrastructure.Services;

public partial class ServiceRequestService : IServiceRequestInterventionActions
{
    public async Task<ServiceRequest> SetPayerAsync(
        Guid id, Guid hostOrgId, ServiceRequestPayer payer, CancellationToken cancellationToken = default)
    {
        var request = await GetRequestOfHostOrThrow(id, hostOrgId, cancellationToken);
        if (!InterventionPayerRules.CanChange(request.Status))
            throw Refused(ServiceRequestInterventionErrors.PayerLocked);

        if (request.Payer == payer)
            return request;

        await EnsurePayerAllowedAsync(request.OrgId, request.PropertyId, payer, cancellationToken);

        var now = Now();
        request.Payer = payer;
        request.UpdatedAt = now;

        // The backups of a group may still become the request the host follows: they carry the same payer.
        if (request.GroupId is { } groupId)
        {
            var members = await db.ServiceRequests
                .IgnoreQueryFilters()
                .Where(r => r.GroupId == groupId && r.Id != request.Id && r.OrgId == hostOrgId)
                .ToListAsync(cancellationToken);
            foreach (var member in members)
                member.Payer = payer;
        }

        await SaveAsync(request, "payer changed", cancellationToken);
        logger.LogInformation("ServiceRequest {Id}: payer set to {Payer}", request.Id, payer);
        return request;
    }

    public async Task<ServiceRequest> RateSupplierAsync(
        Guid id, Guid hostOrgId, int rating, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(rating, InterventionRatingRules.Min);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(rating, InterventionRatingRules.Max);

        var request = await GetRequestOfHostOrThrow(id, hostOrgId, cancellationToken);
        if (!InterventionRatingRules.CanRate(request.Status))
            throw Refused(ServiceRequestInterventionErrors.RatingNotAllowed);

        if (request.HostRating == rating)
            return request;

        request.HostRating = rating;
        request.HostRatedAt = Now();

        await SaveAsync(request, "supplier rated", cancellationToken);
        logger.LogInformation("ServiceRequest {Id}: supplier rated {Rating}", request.Id, rating);
        return request;
    }

    public async Task<ServiceRequest> ReassignAsync(
        Guid id, Guid hostOrgId, Guid newSupplierOrgId, string userId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userId);

        var request = await GetRequestOfHostOrThrow(id, hostOrgId, cancellationToken);
        if (ServiceRequestReassignRules.RefusalOf(request.Status, request.GroupId, request.SupplierOrgId, newSupplierOrgId) is { } refusal)
            throw Refused(refusal);

        var property = request.PropertyId is null ? null : await PropertyOfReassignedRequestAsync(request, cancellationToken);

        // The catalogue service and its estimate belong to the previous supplier: the new one answers with its own price.
        var supplier = await AdmittedSupplierAsync(
            request.OrgId, property, newSupplierOrgId, request.Currency, request.Category, hasService: false, cancellationToken);

        var previousSupplierOrgId = request.SupplierOrgId;
        var hadOfferPayment = ServiceRequestQuoteRules.PendingOf(request) is not null && request.HostSurchargePercent > 0;
        var now = Now();

        await agenda.RefreshForReservationAsync(newSupplierOrgId, cancellationToken);
        IDbContextTransaction? transaction = await LockSupplierCalendarAsync(newSupplierOrgId, cancellationToken);
        await using (transaction)
        {
            // A quote request books no slot until the supplier answers it; any other request must fit the new supplier's agenda now.
            if (request.Kind != ServiceRequestKind.Quote && request.ScheduledStartUtc is not null && request.ScheduledEndUtc is not null)
            {
                await EnsureNoOverlappingCommitmentAsync(
                    newSupplierOrgId, request.Id, request.ScheduledStartUtc, request.ScheduledEndUtc, cancellationToken);
            }

            request.PreviousSupplierOrgId = previousSupplierOrgId;
            request.SupplierOrgId = newSupplierOrgId;
            request.ReassignedAt = now;
            request.ReassignedByUserId = userId;
            request.ServiceListingId = null;
            request.EstimatedAmountCents = null;
            request.ResponseDueAt = now.AddMinutes(options.Value.HostResponseMinutes);
            request.LastRemindedAt = null;
            request.ReminderSentAt = null;
            request.SupplierReminderSentAt = null;
            ClearProposal(request);
            ClearQuote(request);
            request.UpdatedAt = now;

            if (supplierPaymentOptions is not null)
            {
                var hostOrigin = await SupplierServiceCatalogService.HostOriginSupplierIds(db, request.OrgId)
                    .AnyAsync(supplierId => supplierId == newSupplierOrgId, cancellationToken);
                request.PaymentMode = ServiceRequestPaymentMode.Manual;
                ApplyAcquisitionTerms(request, hostOrigin, supplierPaymentOptions.Value.RequireCommissionPercent());
            }

            await SaveAsync(request, "reassigned", cancellationToken);
            await CommitAsync(transaction, cancellationToken);
        }

        if (hadOfferPayment)
            await ReleaseOfferPaymentAsync(request.Id, CancellationToken.None);

        logger.LogInformation(
            "ServiceRequest {Id}: reassigned by {UserId} from supplier {PreviousSupplierOrgId} to {SupplierOrgId}",
            request.Id, userId, previousSupplierOrgId, newSupplierOrgId);

        var reassigned = (await repository.GetByIdAsync(request.Id, cancellationToken))!;
        var comune = reassigned.Property?.City ?? reassigned.Location ?? string.Empty;
        var email = notifier.RenderCreatedEmail(reassigned, supplier.LegalName, comune);
        await notifier.QueueCreatedAsync(reassigned, supplier.Email, email, comune, cancellationToken);
        await notifier.NotifySupplierReassignedAwayAsync(reassigned, previousSupplierOrgId, cancellationToken);
        return reassigned;
    }

    private async Task EnsurePayerAllowedAsync(
        Guid hostOrgId, Guid? propertyId, ServiceRequestPayer payer, CancellationToken cancellationToken)
    {
        if (!Enum.IsDefined(payer))
            throw Refused(ServiceRequestInterventionErrors.PayerInvalid);

        var propertyHasOwner = payer == ServiceRequestPayer.Owner
            && propertyId is { } property
            && await PropertyHasOwnerAsync(hostOrgId, property, cancellationToken);
        if (InterventionPayerRules.RefusalOf(payer, propertyHasOwner) is { } refusal)
            throw Refused(refusal);
    }

    // IgnoreQueryFilters (tenant only): scoped by the explicit OrgId, like the property of a new request.
    private Task<bool> PropertyHasOwnerAsync(Guid hostOrgId, Guid propertyId, CancellationToken cancellationToken)
    {
        var now = Now();
        return db.PropertyOwnerships
            .IgnoreQueryFilters([AppDbContext.TenantQueryFilter])
            .AnyAsync(
                o => o.OrgId == hostOrgId
                     && o.PropertyId == propertyId
                     && o.OwnershipStart <= now
                     && (o.OwnershipEnd == null || o.OwnershipEnd > now),
                cancellationToken);
    }

    private async Task<Property> PropertyOfReassignedRequestAsync(ServiceRequest request, CancellationToken cancellationToken) =>
        await db.Properties
            .IgnoreQueryFilters([AppDbContext.TenantQueryFilter])
            .Include(p => p.Org)
            .FirstOrDefaultAsync(p => p.Id == request.PropertyId && p.OrgId == request.OrgId, cancellationToken)
        ?? throw new NotFoundException($"Property {request.PropertyId} not found for the service request")
        {
            Code = ServiceRequestErrorCodes.PropertyNotFound,
            MessageKey = ServiceRequestErrorCodes.PropertyNotFoundMessageKey,
        };

    private static DomainRuleException Refused(string code) => new(code, ServiceRequestInterventionErrors.MessageKeyOf(code));
}
