using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Events;
using Casazen.Core.Exceptions;
using Casazen.Core.Features;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Services;

/// <summary>Use the issuance outbox for original invoices, credit notes and reissued corrections.
/// A refused submission is left to the issuer. Transient exceptions trigger the outbox's retry.</summary>
public sealed class FiscalDocumentSubmissionHandler(
    AppDbContext db, IFiscalDocumentSdiService sdi, IFeatureFlags features) : IEventHandler<DomainEvent>
{
    public async Task HandleAsync(DomainEvent domainEvent, CancellationToken ct)
    {
        if (domainEvent.Type is not (DomainEventType.FiscalDocumentIssued or DomainEventType.FiscalDocumentCreditNoteIssued)
            || !features.IsEnabled(FeatureFlags.FiscalDocumentIssuance) || !features.IsEnabled(FeatureFlags.SdiSubmission))
            return;

        if (!await db.FiscalDocuments.AsNoTracking().AnyAsync(d => d.OrgId == domainEvent.OrgId && d.Id == domainEvent.EntityId
            && d.SdiDelegationGrantedAt != null && d.SdiStatus == FiscalDocumentSdiStatuses.ToSend && d.SdiErrorCode == null, ct))
            return;
        try
        {
            await sdi.SubmitAsync(domainEvent.EntityId, ct);
        }
        catch (DomainException ex) when (ex.Code is "fiscal_delegation_required" or FiscalDocumentSdiErrors.NotToSend
            or SdiDocumentQuota.Exhausted or SdiDocumentQuota.Unlicensed)
        {
            // The issuer can resubmit manually after a top-up. Quota exhaustion is not a transport failure.
        }
    }
}
