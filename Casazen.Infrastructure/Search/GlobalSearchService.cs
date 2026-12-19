using System.Globalization;
using System.Text.Json;
using Casazen.Core.Authorization;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Search;
using Casazen.Core.Services;
using Casazen.Core.Suppliers;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Email.Templates;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Casazen.Infrastructure.Search;

/// <summary>
/// The global search of the palette (UI-13a, <see cref="IGlobalSearchService"/>): one short query per group the caller may read, each
/// bound in SQL to the org and, for a caller who reaches only some properties, to those (<c>InScope</c>, the rule of AM-03), each
/// ordered and cut to the limit. The words of the term are matched with the stored search keys and their full-text indexes
/// (<see cref="SearchKeyModel"/>); nothing is read in memory to be filtered, and no group is read that the web layer did not allow.
/// </summary>
/// <remarks>
/// <para><b>What each group matches and shows.</b> Properties: name, city, CIN (title the name, subtitle the city). Bookings: the
/// booking code (a prefix of at least <see cref="SearchText.MinBookingCodeLength"/> characters) or the name of the guest (title the guest,
/// subtitle the code and the property). Guests: name and e-mail; the e-mail is only searched, it is shown <b>masked</b>, and the phone and
/// the document are neither searched nor shown. Leases: the name of a tenant (title the tenants, subtitle the property); fiscal code
/// and e-mail of the parties are never read. Service requests of the host: the name of the service as the supplier wrote it, or the
/// category (title the service or the category in the caller's language, subtitle the property). Suppliers: only the ones the org
/// already asked for something (<c>OrgTrustedSupplier</c>, the list of the preferred suppliers, does not exist yet), by business
/// name. Requests of the supplier: its own inbox, by service name, comune or the code the customer quotes (title the service,
/// subtitle the comune: what the supplier sees before it takes the request, decision D9). Fiscal documents: an issued document by its number (title
/// the number, subtitle the guest and the property of its booking); the recipient snapshot is encrypted and never read.</para>
/// <para><b>Who is left out.</b> A guest erased or anonymized (<see cref="Guest.DataAnonymizedDate"/>), a guest deleted by the host, a
/// party of a lease anonymized (<see cref="Party.AnonymizedAt"/>), a property deleted or switched off, a supplier that is not active. A
/// guest and a booking of a caller who reaches only some properties are those of its properties (a guest with no stay there is not
/// found).</para>
/// <para><b>No term in the logs.</b> A search term is often a person's name: it is never logged, only the number of groups found.</para>
/// </remarks>
public sealed class GlobalSearchService(AppDbContext db, ILogger<GlobalSearchService> logger) : IGlobalSearchService
{
    private const int TenantNamesInTitle = 2;

    private const int CategoriesInSubtitle = 2;

    public const string SubtitleSeparator = " \u00B7 ";

    private readonly bool _fullText = db.Database.IsNpgsql();

    public async Task<GlobalSearchResult> SearchAsync(GlobalSearchRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Query.IsEmpty)
            return GlobalSearchResult.Empty;

        var limit = Math.Clamp(request.Limit, 1, SearchLimits.MaxLimit);
        var groups = new List<SearchGroup>();

        if (request.Host is { } host)
        {
            Add(groups, await PropertiesAsync(request.Query, limit, host, cancellationToken));
            Add(groups, await BookingsAsync(request.Query, limit, host, cancellationToken));
            Add(groups, await GuestsAsync(request.Query, limit, host, cancellationToken));
            Add(groups, await LeasesAsync(request.Query, limit, host, cancellationToken));
            if (host.Operations)
            {
                Add(groups, await HostRequestsAsync(request.Query, limit, request.Culture, host, cancellationToken));
                Add(groups, await SuppliersAsync(request.Query, limit, request.Culture, host, cancellationToken));
            }
            Add(groups, await FiscalDocumentsAsync(request.Query, limit, host, cancellationToken));
        }

        if (request.SupplierOrgId is { } supplierOrgId)
        {
            Add(groups, await SupplierRequestsAsync(request.Query, limit, request.Culture, supplierOrgId, cancellationToken));
            if (request.SupplierCatalog)
            {
                Add(groups, await SupplierClientsAsync(request.Query, limit, supplierOrgId, cancellationToken));
                Add(groups, await SupplierServicesAsync(request.Query, limit, request.Culture, supplierOrgId, cancellationToken));
            }
        }

        logger.LogDebug("Global search: {Groups} group(s) with results", groups.Count);
        return new GlobalSearchResult(groups);
    }

    private static void Add(List<SearchGroup> groups, SearchGroup? group)
    {
        if (group is { Items.Count: > 0 })
            groups.Add(group);
    }

    private async Task<SearchGroup?> PropertiesAsync(SearchQuery query, int limit, HostSearchAccess host, CancellationToken ct)
    {
        var modes = new List<RentalMode>();
        if (host.ShortRentProperties)
            modes.Add(RentalMode.Short);
        if (host.LongRentProperties)
            modes.Add(RentalMode.Long);
        if (modes.Count == 0)
            return null;

        var scope = host.Scope;
        var (rows, hasMore) = await TakeAsync(
            db.Properties.AsNoTracking()
                .Where(p => p.OrgId == scope.OrgId && p.IsActive && modes.Contains(p.RentalMode))
                .InScope(scope)
                .WhereKeyMatches(query, _fullText)
                .OrderByKey()
                .ThenBy(p => p.Id)
                .Select(p => new { p.Id, p.Name, p.City, p.RentalMode }),
            limit,
            ct);

        return new SearchGroup(
            SearchTypes.Property,
            rows.Select(p => new SearchHit(
                SearchTypes.Property,
                p.Id,
                p.Name,
                NullIfBlank(p.City),
                p.RentalMode == RentalMode.Long ? SearchDestinations.LongRentProperty : SearchDestinations.ShortRentProperty)).ToList(),
            hasMore);
    }

    private async Task<SearchGroup?> BookingsAsync(SearchQuery query, int limit, HostSearchAccess host, CancellationToken ct)
    {
        if (!host.Bookings)
            return null;

        var scope = host.Scope;

        // The property and the guest are joined here, before the limit (they are of the org of the booking by construction): a
        // booking whose property was deleted is not in the page, instead of being dropped from it afterwards.
        IQueryable<Booking> ScopedBookings() => db.Bookings.AsNoTracking()
            .Where(b => b.OrgId == scope.OrgId && b.Property.OrgId == scope.OrgId && b.Guest.OrgId == scope.OrgId)
            .InScope(scope);

        var guestIds = db.Guests
            .Where(g => g.OrgId == scope.OrgId && !g.IsDeleted && g.DataAnonymizedDate == null)
            .WhereKeyMatches(query, _fullText)
            .Select(g => g.Id);

        var byGuest = await TakeAsync(Project(ScopedBookings().Where(b => guestIds.Contains(b.GuestId))), limit, ct);

        var rows = byGuest.Rows.ToList();
        var hasMore = byGuest.HasMore;
        if (query.BookingCodePrefix is { } prefix)
        {
            var pattern = prefix + "%";
            var byCode = await TakeAsync(Project(ScopedBookings().Where(b => EF.Functions.Like(b.BookingCode, pattern))), limit, ct);
            rows = rows.Concat(byCode.Rows).GroupBy(row => row.Id).Select(group => group.First()).ToList();
            hasMore |= byCode.HasMore;
        }

        var ordered = rows.OrderByDescending(row => row.CheckInDate).ThenBy(row => row.Id).ToList();
        hasMore |= ordered.Count > limit;

        return new SearchGroup(
            SearchTypes.Booking,
            ordered.Take(limit).Select(ToHit).ToList(),
            hasMore);

        static IQueryable<BookingRow> Project(IQueryable<Booking> bookings) =>
            bookings
                .OrderByDescending(b => b.CheckInDate)
                .ThenBy(b => b.Id)
                .Select(b => new BookingRow(
                    b.Id,
                    b.BookingCode,
                    b.CheckInDate,
                    b.Guest.FirstName,
                    b.Guest.LastName,
                    b.Guest.IsDeleted || b.Guest.DataAnonymizedDate != null,
                    b.Property.Name));

        static SearchHit ToHit(BookingRow row)
        {
            var code = BookingCodes.Format(row.BookingCode);
            return row.GuestHidden
                ? new SearchHit(SearchTypes.Booking, row.Id, code, NullIfBlank(row.PropertyName), SearchDestinations.ShortRentBooking)
                : new SearchHit(
                    SearchTypes.Booking,
                    row.Id,
                    FullName(row.GuestFirstName, row.GuestLastName),
                    NullIfBlank(string.Join(SubtitleSeparator, new[] { code, row.PropertyName }.Where(part => !string.IsNullOrWhiteSpace(part)))),
                    SearchDestinations.ShortRentBooking);
        }
    }

    private sealed record BookingRow(
        Guid Id,
        string BookingCode,
        DateTime CheckInDate,
        string GuestFirstName,
        string GuestLastName,
        bool GuestHidden,
        string PropertyName);

    private async Task<SearchGroup?> GuestsAsync(SearchQuery query, int limit, HostSearchAccess host, CancellationToken ct)
    {
        if (!host.Guests)
            return null;

        var scope = host.Scope;

        var guests = db.Guests.AsNoTracking()
            .Where(g => g.OrgId == scope.OrgId && !g.IsDeleted && g.DataAnonymizedDate == null)
            .InScope(scope, db.Bookings);

        var (rows, hasMore) = await TakeAsync(
            guests
                .WhereKeyMatches(query, _fullText)
                .OrderByKey()
                .ThenBy(g => g.Id)
                .Select(g => new { g.Id, g.FirstName, g.LastName, g.Email }),
            limit,
            ct);

        return new SearchGroup(
            SearchTypes.Guest,
            rows.Select(g => new SearchHit(
                SearchTypes.Guest,
                g.Id,
                FullName(g.FirstName, g.LastName),
                NullIfBlank(PersonalDataMasking.MaskEmail(g.Email)),
                SearchDestinations.ShortRentGuest)).ToList(),
            hasMore);
    }

    private async Task<SearchGroup?> LeasesAsync(SearchQuery query, int limit, HostSearchAccess host, CancellationToken ct)
    {
        if (!host.Leases)
            return null;

        var scope = host.Scope;

        var leaseIds = db.Parties
            .Where(p => p.Role == PartyRole.Tenant && p.AnonymizedAt == null)
            .WhereKeyMatches(query, _fullText)
            .Select(p => p.LeaseContractId);

        var (rows, hasMore) = await TakeAsync(
            db.LeaseContracts.AsNoTracking()
                .Where(l => l.OrgId == scope.OrgId && l.Property.OrgId == scope.OrgId && leaseIds.Contains(l.Id))
                .InScope(scope)
                .OrderByDescending(l => l.CreatedAt)
                .ThenBy(l => l.Id)
                .Select(l => new { l.Id, PropertyName = l.Property.Name }),
            limit,
            ct);
        if (rows.Count == 0)
            return null;

        var ids = rows.Select(row => row.Id).ToList();
        var tenants = (await db.Parties.AsNoTracking()
                .Where(p => ids.Contains(p.LeaseContractId) && p.Role == PartyRole.Tenant && p.AnonymizedAt == null)
                .OrderBy(p => p.Position)
                .Select(p => new { p.LeaseContractId, p.FirstName, p.LastName })
                .ToListAsync(ct))
            .GroupBy(p => p.LeaseContractId)
            .ToDictionary(group => group.Key, group => group.Select(p => FullName(p.FirstName, p.LastName)).ToList());

        return new SearchGroup(
            SearchTypes.Lease,
            rows.Select(row => new SearchHit(
                SearchTypes.Lease,
                row.Id,
                TenantTitle(tenants.GetValueOrDefault(row.Id) ?? []),
                NullIfBlank(row.PropertyName),
                SearchDestinations.LongRentLease)).ToList(),
            hasMore);
    }

    private static string TenantTitle(IReadOnlyList<string> names)
    {
        var shown = string.Join(", ", names.Take(TenantNamesInTitle));
        return names.Count > TenantNamesInTitle ? $"{shown} +{names.Count - TenantNamesInTitle}" : shown;
    }

    private async Task<SearchGroup?> HostRequestsAsync(
        SearchQuery query, int limit, CultureInfo culture, HostSearchAccess host, CancellationToken ct)
    {
        var contexts = new List<ServiceRequestRentalContext>();
        if (host.ShortRentProperties)
            contexts.Add(ServiceRequestRentalContext.ShortRent);
        if (host.LongRentProperties)
            contexts.Add(ServiceRequestRentalContext.LongRent);
        if (contexts.Count == 0)
            return null;

        var scope = host.Scope;
        var (rows, hasMore) = await TakeAsync(
            db.ServiceRequests.AsNoTracking()
                .OnlyVisibleToHost()
                .Where(r => r.OrgId == scope.OrgId && contexts.Contains(r.RentalContext) && (r.PropertyId == null || r.Property != null))
                .InScope(scope)
                .WhereKeyMatches(query, _fullText)
                .OrderByDescending(r => r.CreatedAt)
                .ThenBy(r => r.Id)
                .Select(r => new { r.Id, r.ServiceNameSnapshot, r.Category, r.RentalContext, PropertyName = r.Property != null ? r.Property.Name : null }),
            limit,
            ct);

        return new SearchGroup(
            SearchTypes.ServiceRequest,
            rows.Select(r => new SearchHit(
                SearchTypes.ServiceRequest,
                r.Id,
                ServiceTitle(r.ServiceNameSnapshot, r.Category, culture),
                NullIfBlank(r.PropertyName),
                r.RentalContext == ServiceRequestRentalContext.LongRent
                    ? SearchDestinations.LongRentServiceRequest
                    : SearchDestinations.ShortRentServiceRequest)).ToList(),
            hasMore);
    }

    private async Task<SearchGroup?> SuppliersAsync(
        SearchQuery query, int limit, CultureInfo culture, HostSearchAccess host, CancellationToken ct)
    {
        if (!host.ShortRentProperties)
            return null;

        var scope = host.Scope;

        var asked = db.ServiceRequests
            .OnlyVisibleToHost()
            .Where(r => r.OrgId == scope.OrgId)
            .InScope(scope)
            .Select(r => r.SupplierOrgId);

        var (rows, hasMore) = await TakeAsync(
            db.SupplierProfiles.AsNoTracking()
                .Where(sp => sp.Status == SupplierStatus.Active && asked.Contains(sp.OrgId))
                .WhereKeyMatches(query, _fullText)
                .OrderByKey()
                .ThenBy(sp => sp.OrgId)
                .Select(sp => new { sp.OrgId, sp.LegalName, sp.CategoriesJson }),
            limit,
            ct);

        return new SearchGroup(
            SearchTypes.Supplier,
            rows.Select(sp => new SearchHit(
                SearchTypes.Supplier,
                sp.OrgId,
                sp.LegalName,
                CategoryLabels(sp.CategoriesJson, culture),
                SearchDestinations.ShortRentSupplier)).ToList(),
            hasMore);
    }

    private async Task<SearchGroup?> FiscalDocumentsAsync(SearchQuery query, int limit, HostSearchAccess host, CancellationToken ct)
    {
        if (!host.FiscalDocuments)
            return null;

        var scope = host.Scope;

        // The rule of the list of the documents (FiscalDocumentService): a deleted booking keeps its documents, and a caller who reaches only some
        // properties reads only the documents of the bookings of those (a document without a booking, such as an owner invoice, only org-wide).
        var bookings = db.Bookings
            .IgnoreQueryFilters([AppDbContext.SoftDeleteQueryFilter])
            .Where(b => b.OrgId == scope.OrgId)
            .InScope(scope);
        var documents = db.FiscalDocuments.AsNoTracking().Where(d => d.OrgId == scope.OrgId && d.Number != null);
        if (!scope.IsOrgWide)
            documents = documents.Where(d => d.BookingId != null && bookings.Any(b => b.Id == d.BookingId));

        var (rows, hasMore) = await TakeAsync(
            documents
                .WhereKeyMatches(query, _fullText)
                .OrderByDescending(d => d.IssueDate)
                .ThenByDescending(d => d.CreatedAt)
                .ThenBy(d => d.Id)
                .Select(d => new { d.Id, d.Number, d.BookingId }),
            limit,
            ct);
        if (rows.Count == 0)
            return null;

        var bookingIds = rows.Where(row => row.BookingId != null).Select(row => row.BookingId!.Value).Distinct().ToList();
        var stays = await bookings
            .AsNoTracking()
            .Where(b => bookingIds.Contains(b.Id))
            .Select(b => new
            {
                b.Id,
                b.Guest.FirstName,
                b.Guest.LastName,
                GuestHidden = b.Guest.IsDeleted || b.Guest.DataAnonymizedDate != null,
                PropertyName = b.Property.Name,
            })
            .ToDictionaryAsync(b => b.Id, ct);

        return new SearchGroup(
            SearchTypes.FiscalDocument,
            rows.Select(row =>
            {
                var stay = row.BookingId is { } bookingId ? stays.GetValueOrDefault(bookingId) : null;
                var guest = stay is null || stay.GuestHidden ? null : FullName(stay.FirstName, stay.LastName);
                var subtitle = string.Join(SubtitleSeparator, new[] { guest, stay?.PropertyName }.Where(part => !string.IsNullOrWhiteSpace(part)));
                return new SearchHit(
                    SearchTypes.FiscalDocument,
                    row.Id,
                    row.Number!,
                    NullIfBlank(subtitle),
                    SearchDestinations.ShortRentFiscalDocument);
            }).ToList(),
            hasMore);
    }

    private async Task<SearchGroup?> SupplierRequestsAsync(
        SearchQuery query, int limit, CultureInfo culture, Guid supplierOrgId, CancellationToken ct)
    {
        var (rows, hasMore) = await TakeAsync(
            db.ServiceRequests.AsNoTracking()
                // Two parties own a request (the host's OrgId and SupplierOrgId) and it is not tenant filtered; the supplier reads the
                // comune of the host's property, which the tenant filter of Property would hide from it. Bound to SupplierOrgId here, as
                // every query of ServiceRequestRepository is.
                .IgnoreQueryFilters()
                .Where(r => r.SupplierOrgId == supplierOrgId)
                .WhereKeyMatches(query, _fullText)
                .OrderByDescending(r => r.CreatedAt)
                .ThenBy(r => r.Id)
                .Select(r => new
                {
                    r.Id,
                    r.ServiceNameSnapshot,
                    r.Category,
                    City = r.Property != null ? r.Property.City : r.LocationCity,
                }),
            limit,
            ct);

        return new SearchGroup(
            SearchTypes.SupplierRequest,
            rows.Select(r => new SearchHit(
                SearchTypes.SupplierRequest,
                r.Id,
                ServiceTitle(r.ServiceNameSnapshot, r.Category, culture),
                NullIfBlank(r.City),
                SearchDestinations.SupplierRequest)).ToList(),
            hasMore);
    }

    // The host clients only: a private customer of the showcase has its name encrypted, so no key can match it in SQL.
    private async Task<SearchGroup?> SupplierClientsAsync(SearchQuery query, int limit, Guid supplierOrgId, CancellationToken ct)
    {
        var hosts = db.ServiceRequests
            .IgnoreQueryFilters()
            .WithoutWaitingBackups()
            .Where(r => r.SupplierOrgId == supplierOrgId
                        && r.CustomerId == null
                        && r.Status != ServiceRequestStatus.Rifiutato
                        && r.Status != ServiceRequestStatus.Annullato)
            .Select(r => r.OrgId);

        var (rows, hasMore) = await TakeAsync(
            db.Orgs.AsNoTracking()
                .Where(o => hosts.Contains(o.Id))
                .WhereKeyMatches(query, _fullText)
                .OrderByKey()
                .ThenBy(o => o.Id)
                .Select(o => new { o.Id, o.DisplayName, o.Name }),
            limit,
            ct);

        return new SearchGroup(
            SearchTypes.SupplierClient,
            rows.Select(o => new SearchHit(
                SearchTypes.SupplierClient,
                o.Id,
                NullIfBlank(o.DisplayName) ?? o.Name,
                null,
                SearchDestinations.SupplierClient)).ToList(),
            hasMore);
    }

    private async Task<SearchGroup?> SupplierServicesAsync(SearchQuery query, int limit, CultureInfo culture, Guid supplierOrgId, CancellationToken ct)
    {
        var (rows, hasMore) = await TakeAsync(
            db.SupplierServiceListings.AsNoTracking()
                .Where(l => l.OrgId == supplierOrgId && l.DeletedAt == null)
                .WhereKeyMatches(query, _fullText)
                .OrderByKey()
                .ThenBy(l => l.Id)
                .Select(l => new { l.Id, l.Name, l.Category }),
            limit,
            ct);

        return new SearchGroup(
            SearchTypes.SupplierService,
            rows.Select(s => new SearchHit(
                SearchTypes.SupplierService,
                s.Id,
                s.Name,
                EmailTemplates.ServiceCategoryLabel(culture, s.Category),
                SearchDestinations.SupplierService)).ToList(),
            hasMore);
    }

    private static async Task<(List<T> Rows, bool HasMore)> TakeAsync<T>(IQueryable<T> query, int limit, CancellationToken ct)
    {
        var rows = await query.Take(limit + 1).ToListAsync(ct);
        return (rows.Take(limit).ToList(), rows.Count > limit);
    }

    private static string FullName(string firstName, string lastName) => $"{firstName} {lastName}".Trim();

    private static string? NullIfBlank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string ServiceTitle(string? serviceName, string category, CultureInfo culture) =>
        string.IsNullOrWhiteSpace(serviceName) ? EmailTemplates.ServiceCategoryLabel(culture, category) : serviceName.Trim();

    private static string? CategoryLabels(string? json, CultureInfo culture)
    {
        if (string.IsNullOrWhiteSpace(json))
            return null;

        try
        {
            var codes = JsonSerializer.Deserialize<List<string>>(json) ?? [];
            var labels = codes
                .Where(code => !string.IsNullOrWhiteSpace(code))
                .Take(CategoriesInSubtitle)
                .Select(code => EmailTemplates.ServiceCategoryLabel(culture, code))
                .ToList();
            return labels.Count == 0 ? null : string.Join(", ", labels);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
