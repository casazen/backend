using Casazen.Core.Authorization;
using Casazen.Core.Entities;
using Casazen.Core.Guests.Contracts;
using Casazen.Core.Repositories;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Repositories;

public class GuestRepository(AppDbContext context) : IGuestRepository
{
    private static readonly BookingStatus[] OpenBookingStatuses =
        [BookingStatus.Pending, BookingStatus.Confirmed, BookingStatus.CheckedIn];

    public async Task<Guest?> GetByIdAsync(Guid id)
    {
        return await context.Guests
            .Include(g => g.Bookings)
            .FirstOrDefaultAsync(g => g.Id == id);
    }

    public async Task<Guest?> GetByIdInScopeAsync(HostScope scope, Guid id, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(scope);

        return await GuestsInScope(scope)
            .Include(g => g.Bookings)
            .FirstOrDefaultAsync(g => g.Id == id, cancellationToken);
    }

    public async Task<(IReadOnlyList<Guest> Items, int TotalCount)> GetPageAsync(
        HostScope scope,
        string? searchTerm,
        int page,
        int pageSize,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(scope);

        var query = GuestsInScope(scope)
            .AsNoTracking()
            .Where(g => !g.IsDeleted && g.Bookings.Any());

        if (!string.IsNullOrWhiteSpace(searchTerm))
        {
            var term = searchTerm.Trim();
            var lowerTerm = term.ToLower();
            query = query.Where(g => g.FirstName.ToLower().Contains(lowerTerm) ||
                                     g.LastName.ToLower().Contains(lowerTerm) ||
                                     g.Email.ToLower().Contains(lowerTerm) ||
                                     g.PhoneNumber.Contains(term));
        }

        var total = await query.CountAsync(cancellationToken);
        var items = await query
            .OrderByDescending(g => g.CreatedAt)
            .ThenBy(g => g.Id)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .ToListAsync(cancellationToken);

        return (items, total);
    }

    public async Task<GuestListPage> GetListPageAsync(
        HostScope scope, GuestListQuery query, DateTime today, IQueryable<Guid>? groupProfileIds = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(query);

        var stays = StaysInScope(scope);
        var weekEnd = GuestListRules.ArrivingSoonEnd(today);

        var guests = GuestsInScope(scope)
            .AsNoTracking()
            .Where(g => !g.IsDeleted && g.Bookings.Any());

        if (!string.IsNullOrWhiteSpace(query.Search))
        {
            var term = query.Search.Trim();
            var lowerTerm = term.ToLower();
            guests = query.SearchContacts
                ? guests.Where(g => g.FirstName.ToLower().Contains(lowerTerm) ||
                                    g.LastName.ToLower().Contains(lowerTerm) ||
                                    g.Email.ToLower().Contains(lowerTerm) ||
                                    g.PhoneNumber.Contains(term))
                : guests.Where(g => g.FirstName.ToLower().Contains(lowerTerm) || g.LastName.ToLower().Contains(lowerTerm));
        }

        if (GuestListRules.NormalizeCountry(query.Country) is { } country)
            guests = guests.Where(g => g.Country.ToUpper() == country);

        if (GuestListRules.NormalizeLanguage(query.Language) is { } language)
            guests = guests.Where(g => g.CrmProfile != null && g.CrmProfile.Language.ToLower() == language);

        if (groupProfileIds is not null)
            guests = guests.Where(g => g.GuestCrmProfileId != null && groupProfileIds.Contains(g.GuestCrmProfileId.Value));

        var facts = guests.Select(g => new GuestFacts
        {
            Guest = g,
            Stays = stays.Count(b => b.GuestId == g.Id || (g.GuestCrmProfileId != null && b.Guest.GuestCrmProfileId == g.GuestCrmProfileId)),
            InHouse = stays.Any(b => (b.GuestId == g.Id || (g.GuestCrmProfileId != null && b.Guest.GuestCrmProfileId == g.GuestCrmProfileId))
                                     && b.CheckInDate <= today && b.CheckOutDate > today),
            ArrivingSoon = stays.Any(b => (b.GuestId == g.Id || (g.GuestCrmProfileId != null && b.Guest.GuestCrmProfileId == g.GuestCrmProfileId))
                                          && b.CheckInDate >= today && b.CheckInDate < weekEnd),
            AtProperty = query.PropertyId == null || stays.Any(b =>
                (b.GuestId == g.Id || (g.GuestCrmProfileId != null && b.Guest.GuestCrmProfileId == g.GuestCrmProfileId))
                && b.PropertyId == query.PropertyId),
            NextCheckIn = stays
                .Where(b => (b.GuestId == g.Id || (g.GuestCrmProfileId != null && b.Guest.GuestCrmProfileId == g.GuestCrmProfileId))
                            && b.CheckOutDate > today)
                .Min(b => (DateTime?)b.CheckInDate),
            LastCheckOut = stays
                .Where(b => (b.GuestId == g.Id || (g.GuestCrmProfileId != null && b.Guest.GuestCrmProfileId == g.GuestCrmProfileId))
                            && b.CheckOutDate <= today)
                .Max(b => (DateTime?)b.CheckOutDate),
            Spent = stays
                .Where(b => b.GuestId == g.Id || (g.GuestCrmProfileId != null && b.Guest.GuestCrmProfileId == g.GuestCrmProfileId))
                .Sum(b => (decimal?)b.TotalPrice) ?? 0m,
            Consent = g.MarketingConsent
                      || (g.CrmProfile != null && (g.CrmProfile.MarketingConsentEmail || g.CrmProfile.MarketingConsentWhatsApp)),
            Language = g.CrmProfile != null ? g.CrmProfile.Language : null,
            ProfileEmailConsent = g.CrmProfile != null && g.CrmProfile.MarketingConsentEmail,
            ProfileWhatsAppConsent = g.CrmProfile != null && g.CrmProfile.MarketingConsentWhatsApp,
        }).Where(f => f.AtProperty);

        var counts = await CountAsync(facts, cancellationToken);

        var filtered = query.Status switch
        {
            GuestListStatus.InHouse => facts.Where(f => f.InHouse),
            GuestListStatus.ArrivingSoon => facts.Where(f => f.ArrivingSoon),
            GuestListStatus.Returning => facts.Where(f => f.Stays >= GuestListRules.ReturningMinStays),
            GuestListStatus.MarketingConsent => facts.Where(f => f.Consent),
            _ => facts,
        };

        var total = query.Status switch
        {
            GuestListStatus.InHouse => counts.InHouse,
            GuestListStatus.ArrivingSoon => counts.ArrivingSoon,
            GuestListStatus.Returning => counts.Returning,
            GuestListStatus.MarketingConsent => counts.MarketingConsent,
            _ => counts.All,
        };

        var page = await Sorted(filtered, query.Sort)
            .Skip((query.Page - 1) * query.PageSize)
            .Take(query.PageSize)
            .ToListAsync(cancellationToken);

        var rows = await DescribeAsync(stays, page, today, cancellationToken);
        return new GuestListPage(rows, total, counts);
    }

    public async Task<Guest> AddAsync(Guest guest)
    {
        context.Guests.Add(guest);
        await context.SaveChangesAsync();
        return guest;
    }

    public async Task<Guest> UpdateAsync(Guest guest)
    {
        guest.UpdatedAt = DateTime.UtcNow;
        context.Guests.Update(guest);
        await context.SaveChangesAsync();
        return guest;
    }

    public async Task DeleteAsync(Guid id)
    {
        var guest = await context.Guests.FindAsync(id);
        if (guest != null)
        {
            context.Guests.Remove(guest);
            await context.SaveChangesAsync();
        }
    }

    public async Task<bool> ExistsAsync(Guid id)
    {
        return await context.Guests.AnyAsync(g => g.Id == id);
    }

    public async Task<bool> ExistsByEmailAsync(Guid orgId, string email, CancellationToken cancellationToken = default)
    {
        var normalized = email.Trim().ToLower();
        return await context.Guests.AnyAsync(
            g => g.OrgId == orgId && g.Email.ToLower() == normalized,
            cancellationToken);
    }

    public async Task<GuestUsage> GetUsageAsync(Guid guestId, DateTime today, CancellationToken cancellationToken = default)
    {
        var bookings = context.Bookings.IgnoreQueryFilters().AsNoTracking().Where(b => b.GuestId == guestId);

        var hasOpenBookings = await bookings.AnyAsync(
            b => OpenBookingStatuses.Contains(b.Status),
            cancellationToken);
        var hasReferences = hasOpenBookings
            || await bookings.AnyAsync(cancellationToken)
            || await context.AlloggiatiWebReports.IgnoreQueryFilters().AsNoTracking()
                .AnyAsync(r => r.GuestId == guestId, cancellationToken);

        return new GuestUsage(hasReferences, hasOpenBookings);
    }

    private static async Task<GuestListCounts> CountAsync(IQueryable<GuestFacts> facts, CancellationToken cancellationToken)
    {
        var counts = await facts
            .GroupBy(_ => 1)
            .Select(all => new GuestListCounts(
                all.Count(),
                all.Count(f => f.InHouse),
                all.Count(f => f.ArrivingSoon),
                all.Count(f => f.Stays >= GuestListRules.ReturningMinStays),
                all.Count(f => f.Consent)))
            .FirstOrDefaultAsync(cancellationToken);
        return counts ?? new GuestListCounts(0, 0, 0, 0, 0);
    }

    private static IQueryable<GuestFacts> Sorted(IQueryable<GuestFacts> facts, GuestListSort sort) => sort switch
    {
        GuestListSort.Name => facts.OrderBy(f => f.Guest.LastName).ThenBy(f => f.Guest.FirstName).ThenBy(f => f.Guest.Id),
        GuestListSort.NextArrival => facts.OrderBy(f => f.NextCheckIn == null).ThenBy(f => f.NextCheckIn).ThenBy(f => f.Guest.Id),
        GuestListSort.LastStay => facts.OrderBy(f => f.LastCheckOut == null).ThenByDescending(f => f.LastCheckOut).ThenBy(f => f.Guest.Id),
        GuestListSort.TotalSpent => facts.OrderByDescending(f => f.Spent).ThenBy(f => f.Guest.Id),
        GuestListSort.Stays => facts.OrderByDescending(f => f.Stays).ThenBy(f => f.Guest.Id),
        _ => facts.OrderByDescending(f => f.Guest.CreatedAt).ThenBy(f => f.Guest.Id),
    };

    // One query for the stays of the whole page, so the property and the currency of each stay never cost a query per guest.
    private static async Task<IReadOnlyList<GuestListRow>> DescribeAsync(
        IQueryable<Booking> stays, IReadOnlyList<GuestFacts> page, DateTime today, CancellationToken cancellationToken)
    {
        if (page.Count == 0)
            return [];

        var guestIds = page.Select(f => f.Guest.Id).ToList();
        var profileIds = page.Where(f => f.Guest.GuestCrmProfileId != null).Select(f => f.Guest.GuestCrmProfileId!.Value).Distinct().ToList();

        var pageStays = await stays
            .Where(b => guestIds.Contains(b.GuestId)
                        || (b.Guest.GuestCrmProfileId != null && profileIds.Contains(b.Guest.GuestCrmProfileId.Value)))
            .Select(b => new
            {
                b.Id,
                b.GuestId,
                ProfileId = b.Guest.GuestCrmProfileId,
                b.PropertyId,
                PropertyName = b.Property.Name,
                PropertyCode = b.Property.ShortCode,
                b.Property.Currency,
                b.CheckInDate,
                b.CheckOutDate,
                b.TotalPrice,
            })
            .ToListAsync(cancellationToken);

        return page.Select(f =>
        {
            var guest = f.Guest;
            var own = pageStays
                .Where(b => b.GuestId == guest.Id || (guest.GuestCrmProfileId != null && b.ProfileId == guest.GuestCrmProfileId))
                .ToList();
            var next = own.Where(b => b.CheckOutDate > today).OrderBy(b => b.CheckInDate).ThenBy(b => b.Id).FirstOrDefault();
            var last = own.Where(b => b.CheckOutDate <= today).OrderByDescending(b => b.CheckOutDate).ThenBy(b => b.Id).FirstOrDefault();
            var currencies = own.Select(b => b.Currency).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var currency = currencies.Count switch { 0 => null, 1 => currencies[0].ToUpperInvariant(), _ => null };
            decimal? spent = currencies.Count > 1 ? null : own.Sum(b => b.TotalPrice);
            var (consent, channels) = GuestListRules.ConsentOf(
                guest.MarketingConsent,
                f.ProfileEmailConsent,
                f.ProfileWhatsAppConsent,
                guest.ConsentDate != null || guest.MarketingConsentDate != null);

            return new GuestListRow(
                guest,
                string.IsNullOrWhiteSpace(f.Language) ? null : f.Language,
                own.Count,
                own.Any(b => b.CheckInDate <= today && b.CheckOutDate > today),
                next is null ? null : new GuestStayReference(next.Id, next.PropertyId, next.PropertyName, next.PropertyCode, next.CheckInDate, next.CheckOutDate),
                last is null ? null : new GuestStayReference(last.Id, last.PropertyId, last.PropertyName, last.PropertyCode, last.CheckInDate, last.CheckOutDate),
                spent,
                currency,
                consent,
                channels);
        }).ToList();
    }

    private IQueryable<Booking> StaysInScope(HostScope scope)
    {
        var orgId = scope.OrgId;
        var statuses = GuestListRules.StayStatuses;
        return context.Bookings.Where(b => b.OrgId == orgId && statuses.Contains(b.Status)).InScope(scope);
    }

    private sealed class GuestFacts
    {
        public Guest Guest { get; init; } = null!;
        public int Stays { get; init; }
        public bool InHouse { get; init; }
        public bool ArrivingSoon { get; init; }
        public bool AtProperty { get; init; }
        public DateTime? NextCheckIn { get; init; }
        public DateTime? LastCheckOut { get; init; }
        public decimal Spent { get; init; }
        public bool Consent { get; init; }
        public string? Language { get; init; }
        public bool ProfileEmailConsent { get; init; }
        public bool ProfileWhatsAppConsent { get; init; }
    }

    /// <summary>
    /// The guests of the org of <paramref name="scope"/> that the scope reaches (SR-04b): the whole org for an org-wide scope,
    /// otherwise the guests with a stay at one of the properties it reaches. Every read of a guest for the host starts here, so
    /// the document number and the scan of a guest follow the same rule as the guest.
    /// </summary>
    private IQueryable<Guest> GuestsInScope(HostScope scope) =>
        context.Guests
            .Where(g => g.OrgId == scope.OrgId)
            .InScope(scope, context.Bookings);
}
