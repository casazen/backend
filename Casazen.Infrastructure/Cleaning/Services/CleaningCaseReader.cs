using Casazen.Core.Bookings;
using Casazen.Core.Cleaning;
using Casazen.Core.Cleaning.Contracts;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Options;
using Casazen.Core.Regulatory;
using Casazen.Core.ServiceRequests;
using Casazen.Core.Services;
using Casazen.Core.Suppliers;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Bookings.Services;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Casazen.Infrastructure.Cleaning.Services;

public sealed class CleaningCaseReader(
    AppDbContext db,
    IBookingCleaningAssignmentService assignments,
    ISupplierAgendaService agenda,
    IOptions<ServiceRequestOptions> options,
    TimeProvider clock) : ICleaningCaseReader
{
    private const int MaxCandidates = 10;

    public async Task<CleaningCase?> ReadAsync(Guid orgId, Guid bookingId, DateTime? asOf = null, CancellationToken cancellationToken = default)
    {
        if (await CleaningAutomationService.ReadStayAsync(db, orgId, bookingId, cancellationToken) is not { } stay)
            return null;

        var setup = await BookingCleaningReader.ActiveSetupAsync(db, orgId, stay.PropertyId, cancellationToken);
        var planned = await CleaningAutomationService.StartForAsync(db, orgId, stay, setup, cancellationToken);
        var times = await AgreedStayTimes.ForBookingAsync(db, orgId, bookingId, null, stay.CheckOutBy, cancellationToken);
        var next = await NextStayAsync(orgId, stay, cancellationToken);

        var requests = asOf is null ? await BookingCleaningReader.Requests(db, orgId, bookingId).ToListAsync(cancellationToken) : [];
        var covering = BookingCleaningAssignRules.CurrentOf(requests.Select(r => new BookingCleaningCurrent(r.Id, r.SupplierOrgId, r.Status, r.CreatedAt)));
        var current = covering is null ? null : requests.Single(r => r.Id == covering.ServiceRequestId);
        var duration = current is { ScheduledStartUtc: { } from, ScheduledEndUtc: { } to } && to > from
            ? (int)(to - from).TotalMinutes
            : CleaningSchedule.DurationOf(setup?.DurationMinutes);
        var window = CleaningCaseRules.Window(
            times.DepartureUtc(stay.CheckOutDate, stay.Timezone), planned, duration, next?.ArrivalUtc, stay.CheckOutDate, stay.Timezone, asOf ?? clock.GetUtcNow().UtcDateTime);

        return new CleaningCase(
            bookingId,
            stay.PropertyId,
            CleaningAutomationService.IsDue(stay),
            stay.Timezone,
            StayCurrency.Normalize(stay.Currency),
            window,
            next?.BookingId,
            current is null ? null : await FactsOfAsync(current, cancellationToken),
            current is null ? requests.OrderByDescending(r => r.CreatedAt).ThenByDescending(r => r.Id).Select(ClosingOf).FirstOrDefault() : null,
            requests.Where(r => ClosingOf(r) is CleaningClosing.Refused or CleaningClosing.LeftBySupplier).Select(r => r.SupplierOrgId).ToHashSet(),
            requests.SelectMany(r => new[] { r.SupplierOrgId, r.PreviousSupplierOrgId ?? r.SupplierOrgId }).ToHashSet(),
            asOf is null && current is null ? await TeamTaskAsync(orgId, bookingId, cancellationToken) : null);
    }

    public async Task<IReadOnlyList<CleaningCandidate>> CandidatesAsync(
        Guid orgId, CleaningCase cleaning, DateTime? startUtc = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(cleaning);

        var suppliers = (await assignments.GetOptionsAsync(orgId, cleaning.BookingId, cancellationToken)).Candidates.Take(MaxCandidates).ToList();
        var ids = suppliers.Select(supplier => supplier.SupplierOrgId).ToList();
        var hostOrigin = await SupplierServiceCatalogService.HostOriginSupplierIds(db, orgId).Where(id => ids.Contains(id)).ToHashSetAsync(cancellationToken);
        var start = startUtc ?? cleaning.Window.SuggestedStartUtc;

        var candidates = new List<CleaningCandidate>();
        foreach (var supplier in suppliers)
        {
            var freeFrom = start is { } at
                ? await BookingCleaningReader.FreeFromAsync(agenda, supplier.SupplierOrgId, at, cleaning.Window.DurationMinutes, cleaning.Current?.Id, cancellationToken)
                : null;
            candidates.Add(new CleaningCandidate(
                supplier.SupplierOrgId,
                supplier.Name,
                supplier.Own,
                supplier.IsDefault,
                supplier.AgreedPriceCents / 100m,
                !hostOrigin.Contains(supplier.SupplierOrgId),
                freeFrom is not null && freeFrom == start,
                freeFrom,
                cleaning.RefusedBy.Contains(supplier.SupplierOrgId),
                cleaning.AskedBefore.Contains(supplier.SupplierOrgId)));
        }

        return candidates;
    }

    private sealed record NextStay(Guid BookingId, DateTime ArrivalUtc);

    private async Task<NextStay?> NextStayAsync(Guid orgId, CleaningAutomationService.StayFacts stay, CancellationToken ct)
    {
        var checkOutDay = stay.CheckOutDate.Date;
        var next = await db.Bookings.AsNoTracking()
            .Where(b => b.OrgId == orgId && b.PropertyId == stay.PropertyId && b.Id != stay.BookingId && b.NoShowAt == null
                && AlloggiatiStatusRules.ActiveBookingStatuses.Contains(b.Status) && b.CheckInDate >= checkOutDay)
            .OrderBy(b => b.CheckInDate)
            .Select(b => new { b.Id, b.CheckInDate, b.Property.CheckInFrom })
            .FirstOrDefaultAsync(ct);
        if (next is null)
            return null;

        var times = await AgreedStayTimes.ForBookingAsync(db, orgId, next.Id, next.CheckInFrom, null, ct);
        return new NextStay(next.Id, times.ArrivalUtc(next.CheckInDate, stay.Timezone));
    }

    private async Task<CleaningRequestFacts> FactsOfAsync(ServiceRequest request, CancellationToken ct)
    {
        var active = await db.SupplierProfiles.AsNoTracking().AnyAsync(sp => sp.OrgId == request.SupplierOrgId && sp.Status == SupplierStatus.Active, ct);
        var askedAt = request.ReassignedAt ?? request.CreatedAt;
        return new CleaningRequestFacts(
            request.Id,
            request.SupplierOrgId,
            active,
            request.Status,
            request.ScheduledStartUtc,
            request.ScheduledEndUtc,
            (request.FinalAmountCents ?? ServiceRequestPricing.ReferenceAmount(request.QuotedAmountCents, request.EstimatedAmountCents)) / 100m,
            request.Currency,
            askedAt,
            (request.LastRemindedAt ?? askedAt).AddMinutes(options.Value.HostResponseMinutes / 2.0),
            request.LastRemindedAt,
            request.LastRemindedAt?.AddHours(options.Value.RemindIntervalHours) ?? askedAt.AddMinutes(options.Value.HostResponseMinutes / 2.0),
            request.StartedAt,
            request.CompletedAt,
            request.GroupId is not null,
            request.HostSurchargePercent > 0,
            IsPriceAgreed(request),
            OfferOf(request),
            ProofOf(request));
    }

    private static CleaningOffer? OfferOf(ServiceRequest request)
    {
        if (ServiceRequestQuoteRules.PendingOf(request) is { } quote)
        {
            return new CleaningOffer(
                CleaningOfferKind.Price, quote.TotalCents / 100m, quote.ScheduledStartUtc ?? request.ScheduledStartUtc, quote.ScheduledEndUtc ?? request.ScheduledEndUtc, quote.SentAt);
        }

        return request is { Status: ServiceRequestStatus.Richiesto, ProposedStartUtc: { } start, ProposedEndUtc: { } end, ProposedAt: { } sentAt }
            ? new CleaningOffer(CleaningOfferKind.Time, ServiceRequestPricing.ReferenceAmount(request.QuotedAmountCents, request.EstimatedAmountCents) / 100m, start, end, sentAt)
            : null;
    }

    private static CleaningProof ProofOf(ServiceRequest request)
    {
        var photos = ServiceRequestJson.ReadPhotos(request.WorkPhotosJson).Where(photo => photo.Id != Guid.Empty && !string.IsNullOrWhiteSpace(photo.Key)).ToList();
        var checklist = ServiceRequestJson.ReadChecklist(request.ChecklistJson);
        return new CleaningProof(
            photos.Count(photo => photo.Phase == WorkPhotoPhase.Before),
            photos.Count(photo => photo.Phase == WorkPhotoPhase.After),
            ServiceRequestCompletion.RequiredBeforePhotos(request.Category, checklist.Count > 0),
            ServiceRequestCompletion.RequiredAfterPhotos(request.Category, checklist.Count > 0),
            checklist.Count - WorkChecklist.OpenCount(checklist),
            checklist.Count,
            !string.IsNullOrWhiteSpace(request.CompletionNotes));
    }

    private static bool IsPriceAgreed(ServiceRequest request) =>
        request.QuotedAmountCents is not { } quoted
        || quoted <= request.EstimatedAmountCents
        || ServiceRequestJson.ReadQuoteEvents(request.QuoteEventsJson).Any(answer => answer.Kind == ServiceRequestQuoteEventKinds.Accepted);

    private static CleaningClosing? ClosingOf(ServiceRequest request) => request switch
    {
        { Status: ServiceRequestStatus.Rifiutato } => CleaningClosing.Refused,
        { Status: ServiceRequestStatus.Annullato, CancelledBy: ServiceRequestActorParty.Supplier } => CleaningClosing.LeftBySupplier,
        { Status: ServiceRequestStatus.Annullato, CancelledBy: ServiceRequestActorParty.System } => CleaningClosing.NoAnswer,
        { Status: ServiceRequestStatus.Annullato } => CleaningClosing.CalledOff,
        _ => null,
    };

    private Task<CleaningTeamTask?> TeamTaskAsync(Guid orgId, Guid bookingId, CancellationToken ct) =>
        db.InternalActivities.AsNoTracking()
            .Where(a => a.OrgId == orgId
                        && a.BookingId == bookingId
                        && a.Action == null
                        && a.ActivityType == InternalActivity.CleaningActivityType
                        && a.Status != InternalActivity.StatusCancelled
                        && a.StaffUserId != null && a.StaffUserId != "")
            .OrderBy(a => a.CreatedAt)
            .Select(a => new CleaningTeamTask(a.Id, a.ScheduledAt, a.CompletedAt))
            .FirstOrDefaultAsync(ct);
}
