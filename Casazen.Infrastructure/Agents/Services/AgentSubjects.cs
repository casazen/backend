using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Events;
using Casazen.Core.Regulatory;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Agents.Services;

public sealed class AgentSubjects(AppDbContext db, TimeProvider clock) : IAgentSubjects
{
    private static readonly TimeOnly DefaultCheckIn = new(15, 0);
    private static readonly TimeOnly DefaultCheckOut = new(10, 0);

    public async Task<AgentSubjectState?> ReadAsync(Guid orgId, string type, Guid id, CancellationToken ct)
    {
        switch (type)
        {
            case AgentSubjectTypes.Booking:
                var booking = await db.Bookings.AsNoTracking()
                    .Where(b => b.Id == id && b.OrgId == orgId)
                    .Select(b => new { b.PropertyId, b.Status, b.NoShowAt })
                    .FirstOrDefaultAsync(ct);
                return booking is null
                    ? null
                    : new AgentSubjectState(new AgentSubject(type, id, booking.PropertyId, id), booking.Status == BookingStatus.Cancelled || booking.NoShowAt is not null);
            case AgentSubjectTypes.Property:
                var property = await db.Properties.AsNoTracking().Where(p => p.Id == id && p.OrgId == orgId).Select(p => new { p.IsDeleted, p.IsActive }).FirstOrDefaultAsync(ct);
                return property is null ? null : new AgentSubjectState(new AgentSubject(type, id, id), property.IsDeleted || !property.IsActive);
            case AgentSubjectTypes.ServiceRequest:
                var request = await db.ServiceRequests.AsNoTracking().Where(r => r.Id == id && r.OrgId == orgId).Select(r => new { r.PropertyId, r.BookingId }).FirstOrDefaultAsync(ct);
                return request is null ? null : new AgentSubjectState(new AgentSubject(type, id, request.PropertyId, request.BookingId), false);
            case AgentSubjectTypes.Organization:
                return id == orgId ? new AgentSubjectState(new AgentSubject(type, id), false) : null;
            default:
                return null;
        }
    }

    public async Task<DateTime?> MomentAsync(Guid orgId, AgentSubject subject, string anchor, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(subject);

        if (subject.PropertyId is not { } propertyId)
            return null;

        var house = await db.Properties.AsNoTracking()
            .Where(p => p.Id == propertyId && p.OrgId == orgId)
            .Select(p => new { p.CheckInFrom, p.CheckOutBy, p.Timezone })
            .FirstOrDefaultAsync(ct);
        if (house is null)
            return null;

        var stay = subject.BookingId is { } bookingId
            ? await db.Bookings.AsNoTracking()
                .Where(b => b.Id == bookingId && b.OrgId == orgId)
                .Select(b => new { b.Id, b.CheckInDate, b.CheckOutDate })
                .FirstOrDefaultAsync(ct)
            : null;
        switch (anchor)
        {
            case AgentDeadlineAnchors.CheckIn when stay is not null:
                return At(stay.CheckInDate, house.CheckInFrom ?? DefaultCheckIn, house.Timezone);
            case AgentDeadlineAnchors.CheckOut when stay is not null:
                return At(stay.CheckOutDate, house.CheckOutBy ?? DefaultCheckOut, house.Timezone);
            case AgentDeadlineAnchors.NextArrival:
                var from = stay?.CheckOutDate.Date ?? RomeCalendar.TodayAt(clock.GetUtcNow());
                var stayId = stay?.Id;
                var next = await db.Bookings.AsNoTracking()
                    .Where(b => b.OrgId == orgId && b.PropertyId == propertyId && b.Id != stayId && b.CheckInDate >= from
                                && AlloggiatiStatusRules.ActiveBookingStatuses.Contains(b.Status) && b.NoShowAt == null)
                    .OrderBy(b => b.CheckInDate)
                    .Select(b => (DateTime?)b.CheckInDate)
                    .FirstOrDefaultAsync(ct);
                return next is { } arrival ? At(arrival, house.CheckInFrom ?? DefaultCheckIn, house.Timezone) : null;
            default:
                return null;
        }
    }

    public async Task<IReadOnlyList<AgentSubject>> RecentAsync(Guid orgId, string type, IReadOnlyCollection<Guid>? propertyIds, int count, CancellationToken ct)
    {
        var today = RomeCalendar.TodayAt(clock.GetUtcNow());
        switch (type)
        {
            case AgentSubjectTypes.Booking:
                return await db.Bookings.AsNoTracking()
                    .Where(b => b.OrgId == orgId && b.CheckOutDate <= today && AlloggiatiStatusRules.ActiveBookingStatuses.Contains(b.Status) && b.NoShowAt == null)
                    .Where(b => propertyIds == null || propertyIds.Contains(b.PropertyId))
                    .OrderByDescending(b => b.CheckOutDate).ThenBy(b => b.Id)
                    .Take(count)
                    .Select(b => new AgentSubject(AgentSubjectTypes.Booking, b.Id, b.PropertyId, b.Id))
                    .ToListAsync(ct);
            case AgentSubjectTypes.ServiceRequest:
                return await db.ServiceRequests.AsNoTracking()
                    .Where(r => r.OrgId == orgId && (propertyIds == null || (r.PropertyId != null && propertyIds.Contains(r.PropertyId.Value))))
                    .OrderByDescending(r => r.CreatedAt).ThenBy(r => r.Id)
                    .Take(count)
                    .Select(r => new AgentSubject(AgentSubjectTypes.ServiceRequest, r.Id, r.PropertyId, r.BookingId))
                    .ToListAsync(ct);
            case AgentSubjectTypes.Property:
                return await db.Properties.AsNoTracking()
                    .Where(p => p.OrgId == orgId && p.IsActive && !p.IsDeleted && (propertyIds == null || propertyIds.Contains(p.Id)))
                    .OrderBy(p => p.Name).ThenBy(p => p.Id)
                    .Take(count)
                    .Select(p => new AgentSubject(AgentSubjectTypes.Property, p.Id, p.Id, null))
                    .ToListAsync(ct);
            default:
                return [new AgentSubject(AgentSubjectTypes.Organization, orgId)];
        }
    }

    public async Task<IReadOnlyList<AgentSubject>> RecentJobsAsync(Guid orgId, IReadOnlyCollection<string> events, IReadOnlyCollection<Guid>? propertyIds, int count, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(events);
        var (done, agreed, declined, quoted) = (Has(RoutineEventType.ActivityCompleted), Has(RoutineEventType.SupplierJobAgreed), Has(RoutineEventType.SupplierJobDeclined), Has(RoutineEventType.SupplierQuoteReceived));

        // A paid job is among the finished ones: a trial looks at it as it was the day it was finished. The no of a supplier kept in reserve starts nothing: it is not a case.
        var jobs = db.ServiceRequests.AsNoTracking()
            .Where(r => r.OrgId == orgId && (propertyIds == null || (r.PropertyId != null && propertyIds.Contains(r.PropertyId.Value))))
            .Where(r => (done && (r.Status == ServiceRequestStatus.Completato || r.Status == ServiceRequestStatus.Pagato))
                || (agreed && r.Status == ServiceRequestStatus.PresoInCarico)
                || (declined && r.Status == ServiceRequestStatus.Rifiutato && r.GroupRole != ServiceRequestGroupRole.Backup)
                || (quoted && r.Status == ServiceRequestStatus.Richiesto && r.QuoteSentAt != null));

        // A stay is one case, opened by the last of its jobs: the ones before it would only leave the trial short.
        return await jobs
            .Where(r => r.BookingId == null || !jobs.Any(later => later.BookingId == r.BookingId && (later.UpdatedAt > r.UpdatedAt || (later.UpdatedAt == r.UpdatedAt && later.Id.CompareTo(r.Id) < 0))))
            .OrderByDescending(r => r.UpdatedAt).ThenBy(r => r.Id)
            .Take(count)
            .Select(r => new AgentSubject(AgentSubjectTypes.ServiceRequest, r.Id, r.PropertyId, r.BookingId))
            .ToListAsync(ct);

        bool Has(RoutineEventType kind) => events.Contains(AgentVocabulary.NameOf(kind), StringComparer.Ordinal);
    }

    public async Task<IReadOnlyList<AgentSubject>> LateJobsAsync(
        Guid orgId, IReadOnlyCollection<Guid>? propertyIds, IReadOnlyCollection<Guid>? bookingIds, int count, CancellationToken ct)
    {
        var late = db.OutboxEvents.AsNoTracking()
            .Where(e => e.OrgId == orgId && e.EventType == DomainEventType.CleaningCompletionEscalation)
            .Join(
                db.ServiceRequests.AsNoTracking().Where(r => r.OrgId == orgId && r.BookingId != null
                    && (propertyIds == null || (r.PropertyId != null && propertyIds.Contains(r.PropertyId.Value)))
                    && (bookingIds == null || bookingIds.Contains(r.BookingId.Value))),
                e => e.EntityId, r => r.Id, (e, r) => new { r.Id, r.PropertyId, r.BookingId, r.ScheduledEndUtc, EventId = e.Id, At = e.OccurredAt })
            .Where(job => job.ScheduledEndUtc <= job.At);

        return await late
            .Where(job => !late.Any(later => later.BookingId == job.BookingId && (later.At > job.At || (later.At == job.At && later.EventId.CompareTo(job.EventId) < 0))))
            .OrderByDescending(job => job.At).ThenBy(job => job.Id)
            .Take(count)
            .Select(job => new AgentSubject(AgentSubjectTypes.ServiceRequest, job.Id, job.PropertyId, job.BookingId) { LateAt = job.At })
            .ToListAsync(ct);
    }

    public async Task<IReadOnlyDictionary<Guid, AgentSubjectLabel>> LabelsAsync(Guid orgId, IReadOnlyCollection<AgentSubject> subjects, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(subjects);

        var propertyIds = subjects.Where(subject => subject.PropertyId is not null).Select(subject => subject.PropertyId!.Value).Distinct().ToList();
        var bookingIds = subjects.Where(subject => subject.BookingId is not null).Select(subject => subject.BookingId!.Value).Distinct().ToList();
        var names = await db.Properties.AsNoTracking()
            .Where(p => p.OrgId == orgId && propertyIds.Contains(p.Id))
            .Select(p => new { p.Id, p.Name })
            .ToDictionaryAsync(p => p.Id, p => p.Name, ct);
        var stays = await db.Bookings.AsNoTracking()
            .Where(b => b.OrgId == orgId && bookingIds.Contains(b.Id))
            .Select(b => new { b.Id, b.CheckInDate, b.CheckOutDate })
            .ToDictionaryAsync(b => b.Id, ct);

        var today = RomeCalendar.TodayAt(clock.GetUtcNow());
        var labels = new Dictionary<Guid, AgentSubjectLabel>();
        foreach (var subject in subjects)
        {
            var name = subject.PropertyId is { } property ? names.GetValueOrDefault(property) : null;
            var stay = subject.BookingId is { } booking ? stays.GetValueOrDefault(booking) : null;
            // The arrival while it is still ahead, then the departure: the day the case is about.
            labels[subject.Id] = new AgentSubjectLabel(name, stay is null ? null : DateOnly.FromDateTime(stay.CheckInDate.Date > today ? stay.CheckInDate : stay.CheckOutDate));
        }

        return labels;
    }

    public async Task<IReadOnlyList<AgentPromptPerson>> PeopleAsync(Guid orgId, AgentSubject subject, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(subject);

        var people = new List<AgentPromptPerson>();
        if (subject.BookingId is { } bookingId)
        {
            var guests = await db.Bookings.AsNoTracking()
                .Where(b => b.Id == bookingId && b.OrgId == orgId)
                .Join(db.Guests, b => b.GuestId, guest => guest.Id, (_, guest) => new { guest.FirstName, guest.LastName })
                .ToListAsync(ct);
            var companions = await db.StayGuests.AsNoTracking()
                .Where(guest => guest.BookingId == bookingId && guest.OrgId == orgId)
                .OrderBy(guest => guest.Position)
                .Select(guest => new { guest.FirstName, guest.LastName })
                .ToListAsync(ct);
            people.AddRange(guests.Concat(companions).Select(guest => new AgentPromptPerson(AgentPersonKind.Guest, $"{guest.FirstName} {guest.LastName}".Trim())));
        }

        if (subject.Job() is { } job)
        {
            var supplier = db.ServiceRequests.Where(r => r.Id == job && r.OrgId == orgId).Select(r => r.SupplierOrgId);
            // The supplier is another organization: its name is read outside the filter of this one, only for the request of this case.
            var shown = await db.Orgs.IgnoreQueryFilters().AsNoTracking().Where(org => supplier.Contains(org.Id)).Select(org => org.DisplayName).ToListAsync(ct);
            var legal = await db.SupplierProfiles.AsNoTracking().Where(profile => supplier.Contains(profile.OrgId)).Select(profile => profile.LegalName).ToListAsync(ct);
            people.AddRange(shown.Concat(legal).Where(name => !string.IsNullOrWhiteSpace(name)).Select(name => new AgentPromptPerson(AgentPersonKind.Supplier, name)));
        }

        return people;
    }

    private static DateTime At(DateTime date, TimeOnly time, string? timezone) =>
        RomeCalendar.ToUtc(DateOnly.FromDateTime(date), time, RomeCalendar.ZoneOf(timezone));
}
