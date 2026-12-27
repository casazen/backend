using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Suppliers;

namespace Casazen.Core.ServiceRequests;

/// <summary>
/// A request as it was at a moment of the past, told from the times it carries. Nobody writes the hour of a refusal: it is the last change of the request. What a later change
/// overwrote (an older hour of the job, a proposal that was answered) cannot be told, and stays as it is today or empty.
/// </summary>
public static class ServiceRequestPast
{
    /// <summary>
    /// The requests the host saw at that moment. Who it sees depends on the moment too: a backup shows up when it takes the job, and the supplier it takes the place of goes away.
    /// </summary>
    public static IEnumerable<ServiceRequest> VisibleToHostAt(IEnumerable<ServiceRequest> requests, DateTime moment) =>
        requests.Select(request => At(request, moment)).OfType<ServiceRequest>().Where(request => ServiceRequestGroupRules.IsVisibleToHost(request.GroupRole));

    /// <summary><c>null</c> when the request did not exist yet. The role of a backup is told only with the <see cref="ServiceRequest.Group"/> read too.</summary>
    public static ServiceRequest? At(ServiceRequest request, DateTime moment)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.CreatedAt > moment)
            return null;

        var past = request.Copy();
        past.Status = StatusAt(request, moment);
        past.TakenAt = Until(request.TakenAt);
        past.StartedAt = Until(request.StartedAt);
        past.CompletedAt = Until(request.CompletedAt);
        past.PaidAt = Until(request.PaidAt);
        past.LastRemindedAt = Until(request.LastRemindedAt);
        past.GroupRole = RoleAt(request, moment);
        past.WorkPhotosJson = ServiceRequestJson.Serialize(ServiceRequestJson.ReadPhotos(request.WorkPhotosJson).Where(photo => photo.UploadedAt <= moment));
        past.ChecklistJson = ServiceRequestJson.Serialize(ServiceRequestJson.ReadChecklist(request.ChecklistJson).Select(point => point with { DoneAt = Until(point.DoneAt) }));

        if (past.Status != ServiceRequestStatus.Annullato)
            (past.CancelledAt, past.CancelledBy, past.CancellationReason) = (null, null, null);
        if (past.Status != ServiceRequestStatus.Rifiutato)
            past.RejectionReason = null;
        if (past.Status is not (ServiceRequestStatus.Completato or ServiceRequestStatus.Pagato))
            (past.FinalAmountCents, past.FinalAmountNeedsConfirmation, past.CompletionNotes) = (null, false, null);
        // The price of the supplier is agreed when it takes the job, never before.
        if (past.Status == ServiceRequestStatus.Richiesto)
            past.QuotedAmountCents = null;

        if (request.ReassignedAt > moment)
        {
            past.SupplierOrgId = request.PreviousSupplierOrgId ?? request.SupplierOrgId;
            (past.PreviousSupplierOrgId, past.ReassignedAt) = (null, null);
        }

        if (request.ProposedAt > moment)
            (past.ProposedStartUtc, past.ProposedEndUtc, past.ProposedAt) = (null, null, null);
        SetQuote(past, moment);
        return past;

        DateTime? Until(DateTime? at) => at <= moment ? at : null;
    }

    private static ServiceRequestStatus StatusAt(ServiceRequest request, DateTime moment)
    {
        return Reached(ServiceRequestStatus.Annullato, request.CancelledAt) ? ServiceRequestStatus.Annullato
            : Reached(ServiceRequestStatus.Rifiutato, null) ? ServiceRequestStatus.Rifiutato
            : Reached(ServiceRequestStatus.Pagato, request.PaidAt) ? ServiceRequestStatus.Pagato
            : Reached(ServiceRequestStatus.Completato, request.CompletedAt) ? ServiceRequestStatus.Completato
            : Reached(ServiceRequestStatus.InCorso, request.StartedAt) ? ServiceRequestStatus.InCorso
            : WasTaken() ? ServiceRequestStatus.PresoInCarico
            : ServiceRequestStatus.Richiesto;

        bool Reached(ServiceRequestStatus stage, DateTime? at) => (at ?? (request.Status == stage ? request.UpdatedAt : null)) <= moment;

        // A job that went on had been taken, also when nobody wrote the hour.
        bool WasTaken() => Reached(ServiceRequestStatus.PresoInCarico, request.TakenAt)
            || (request is { TakenAt: null, Status: ServiceRequestStatus.InCorso or ServiceRequestStatus.Completato or ServiceRequestStatus.Pagato });
    }

    private static ServiceRequestGroupRole RoleAt(ServiceRequest request, DateTime moment) => request.GroupRole switch
    {
        ServiceRequestGroupRole.PromotedBackup when request.TakenAt > moment => ServiceRequestGroupRole.Backup,
        ServiceRequestGroupRole.ReplacedPrimary when request.Group?.ClosedAt > moment => ServiceRequestGroupRole.Primary,
        var role => role,
    };

    // A quote that was answered is no longer on the request: its events still say that it was waiting, and for how much.
    private static void SetQuote(ServiceRequest past, DateTime moment)
    {
        var events = ServiceRequestJson.ReadQuoteEvents(past.QuoteEventsJson).Where(one => one.At <= moment).ToList();
        past.QuoteEventsJson = ServiceRequestJson.Serialize(events);
        if (past.QuoteSentAt <= moment)
            return;

        var waiting = past is { Status: ServiceRequestStatus.Richiesto, ProposedAt: null } && events is [.., { Kind: ServiceRequestQuoteEventKinds.Sent } sent]
            && sent.At >= (past.ReassignedAt ?? past.CreatedAt) ? sent : null;
        (past.QuoteSentAt, past.QuoteTotalCents, past.QuoteLinesJson, past.QuoteNote) = (waiting?.At, waiting?.TotalCents, "[]", null);
        (past.QuoteScheduledStartUtc, past.QuoteScheduledEndUtc) = (null, null);
    }
}
