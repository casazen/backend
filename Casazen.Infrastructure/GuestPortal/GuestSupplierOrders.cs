using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.GuestPortal;
using Casazen.Core.Options;
using Casazen.Core.Services;
using Casazen.Core.Suppliers;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Options;

namespace Casazen.Infrastructure.GuestPortal;

public sealed class GuestSupplierOrders(AppDbContext db, TimeProvider clock, ISupplierAgendaService? agenda = null,
    IOptions<SupplierPaymentsOptions>? payments = null)
{
    // An offer may predate the current marketplace rate. Only orders already placed have a fixed commission.
    private int? MarketplaceBasisPoints => payments is null ? null :
        decimal.ToInt32(decimal.Round(payments.Value.RequireCommissionPercent() * 100m, 0, MidpointRounding.AwayFromZero));

    public Task<int?> ConfiguredResponseMinutesAsync(Guid supplierOrgId, CancellationToken ct) =>
        SupplierAgendaService.SettingsOf(db, supplierOrgId)
            .Select(settings => (int?)settings.RespondWithinMinutes).SingleOrDefaultAsync(ct);

    public const string SimulationSetting = "GuestPortal:SupplierOrderSimulation";
    public const int MaxPriceCents = 10_000_000;
    public static readonly TimeSpan DisputeWindow = TimeSpan.FromHours(24);

    public IQueryable<GuestSupplierOrder> ForStay(PortalContext portal) =>
        db.GuestSupplierOrders.Where(order => order.HostOrgId == portal.OrgId && order.BookingId == portal.BookingId && order.PropertyId == portal.PropertyId);

    public async Task<bool> AllowsRegionalSuppliersAsync(Guid orgId, Guid propertyId, CancellationToken ct)
    {
        var json = await db.Properties.IgnoreQueryFilters([AppDbContext.TenantQueryFilter])
            .Where(x => x.Id == propertyId && x.OrgId == orgId)
            .Select(x => x.GuestPortalSetupJson).SingleOrDefaultAsync(ct);
        return GuestPortalSetup.Read(json).RegionalSuppliers == true;
    }

    public IQueryable<Guid> TrustedSupplierIds(Guid orgId, Guid propertyId) =>
        db.TrustedSuppliers.IgnoreQueryFilters([AppDbContext.TenantQueryFilter])
            .Where(x => x.OrgId == orgId && (x.AssignedPropertyIds.Count == 0 || x.AssignedPropertyIds.Contains(propertyId)))
            .Select(x => x.SupplierOrgId);

    // Nothing is converted: the guest sees only the services of the suppliers that work in the currency of the property.
    public IQueryable<SupplierServiceListing> Listings(Guid orgId, Guid propertyId, bool allowsRegionalSuppliers)
    {
        var propertyCurrency = db.Properties.IgnoreQueryFilters([AppDbContext.TenantQueryFilter])
            .Where(x => x.Id == propertyId && x.OrgId == orgId)
            .Select(x => x.Currency);
        return SupplierServiceCatalogService.GuestPortalListings(db, TrustedSupplierIds(orgId, propertyId), allowsRegionalSuppliers)
            .Where(listing => propertyCurrency.Contains(listing.SupplierProfile.Currency) &&
                !listing.RequiresQuote && listing.PriceUnit == SupplierServicePriceUnit.PerJob && listing.PricesIncludeVat &&
                listing.PriceFromCents > 0 && listing.PriceFromCents <= MaxPriceCents);
    }

    private IQueryable<Guid> ApprovedTrustedServiceIds(Guid hostOrgId, Guid propertyId) =>
        from listing in SupplierServiceCatalogService.ListingsForOffers(db, TrustedSupplierIds(hostOrgId, propertyId))
        where listing.PubliclyListed == true || listing.PubliclyListed == null && (listing.GuestPortalApproved == true ||
            (listing.GuestPortalApproved == null && db.GuestSupplierOffers.Any(o =>
                o.HostOrgId == hostOrgId && o.PropertyId == propertyId && o.ServiceId == listing.Id &&
                o.SupplierOrgId == listing.OrgId && o.HostOrigin && o.Accepted)))
        select listing.Id;

    public IQueryable<ManagementListing> ManagementListings(Guid hostOrgId, Guid propertyId, bool allowsRegional)
    {
        var approved = ApprovedTrustedServiceIds(hostOrgId, propertyId);
        var assignedIds = TrustedSupplierIds(hostOrgId, propertyId);
        var hostOriginIds = SupplierServiceCatalogService.HostOriginSupplierIds(db, hostOrgId);
        return from item in Listings(hostOrgId, propertyId, allowsRegional)
               let hostOrigin = hostOriginIds.Contains(item.OrgId)
               where hostOrigin ? assignedIds.Contains(item.OrgId) && approved.Contains(item.Id) : allowsRegional && (item.PubliclyListed == true || item.PubliclyListed == null && item.SupplierProfile.GuestPortalMarketplaceEnabled)
               select new ManagementListing
               {
                   Id = item.Id,
                   Name = item.Name,
                   Category = item.Category,
                   OrgId = item.OrgId,
                   Supplier = item.SupplierProfile.LegalName,
                   Summary = item.Summary,
                   PhotoUrlsJson = item.PhotoUrlsJson,
                   PriceFromCents = item.PriceFromCents,
                   FixedGuestPrice = true,
                   Currency = item.SupplierProfile.Currency,
                   HostOrigin = hostOrigin
               };
    }

    public sealed class ManagementListing
    {
        public Guid Id { get; init; }
        public required string Name { get; init; }
        public required string Category { get; init; }
        public Guid OrgId { get; init; }
        public required string Supplier { get; init; }
        public string? Summary { get; init; }
        public required string PhotoUrlsJson { get; init; }
        public int? PriceFromCents { get; init; }
        public bool FixedGuestPrice { get; init; }
        public required string Currency { get; init; }
        public bool HostOrigin { get; init; }
    }

    public IQueryable<GuestSupplierOffer> LegacyMarketplaceOffers(Guid supplierOrgId)
    {
        var services = SupplierServiceCatalogService.ListingsOf(db, supplierOrgId)
            .Where(s => s.PubliclyListed == null).Select(s => s.Id);
        return db.GuestSupplierOffers.Where(o => o.SupplierOrgId == supplierOrgId && !o.HostOrigin && services.Contains(o.ServiceId));
    }

    public IQueryable<OfferView> OfferViews(IQueryable<GuestSupplierOffer> offers) =>
        from o in offers.AsNoTracking()
        join service in SupplierServiceCatalogService.ListingsForOffers(db, offers.Select(x => x.SupplierOrgId))
            on new { o.ServiceId, o.SupplierOrgId } equals new { ServiceId = service.Id, SupplierOrgId = service.OrgId }
        join supplier in db.SupplierProfiles on o.SupplierOrgId equals supplier.OrgId
        join property in db.Properties.IgnoreQueryFilters([AppDbContext.TenantQueryFilter]) on o.PropertyId equals property.Id
        join host in db.Orgs on o.HostOrgId equals host.Id
        where property.OrgId == o.HostOrgId
        select new OfferView(o.Id, o.HostOrgId, o.PropertyId, o.ServiceId, o.SupplierOrgId,
            o.HostOrigin, o.CommissionBasisPoints, o.Accepted, o.Enabled, o.Version,
            service.Name, supplier.LegalName, property.Name, host.Name);

    public sealed record OfferView(Guid Id, Guid HostOrgId, Guid PropertyId, Guid ServiceId, Guid SupplierOrgId,
        bool HostOrigin, int CommissionBasisPoints, bool Accepted, bool Enabled, uint Version, string ServiceName,
        string SupplierName, string PropertyName, string HostName);

    public static bool Quote(GuestSupplierOrder order, int price, DateTime now)
    {
        if (order.State != GuestSupplierOrderState.PendingQuote || order.RequestedFor <= now || price is <= 0 or > MaxPriceCents)
            return false;
        var commission = Commission(price, order.CommissionBasisPoints);
        if (order.StripeManaged && price + commission < GuestSupplierCheckout.MinTotalCents) return false;
        order.SupplierPriceCents = price;
        order.CommissionCents = commission;
        order.State = GuestSupplierOrderState.Quoted;
        return true;
    }

    public IQueryable<PublishedService> PublishedTrustedServices(Guid orgId, Guid propertyId, bool regional = false)
    {
        var approved = ApprovedTrustedServiceIds(orgId, propertyId);
        var marketplace = MarketplaceBasisPoints;
        return
        from offer in db.GuestSupplierOffers.AsNoTracking()
        join listing in Listings(orgId, propertyId, regional)
            on new { offer.ServiceId, offer.SupplierOrgId } equals new { ServiceId = listing.Id, SupplierOrgId = listing.OrgId }
        where offer.HostOrgId == orgId && offer.PropertyId == propertyId && offer.Enabled &&
            (offer.HostOrigin ? approved.Contains(listing.Id) : regional && listing.PubliclyListed == true)
        orderby listing.SupplierProfile.LegalName, listing.SortOrder, listing.Name
        select new PublishedService(offer.Id, listing.Name, listing.SupplierProfile.LegalName, listing.Summary,
            listing.PriceFromCents!.Value + Commission(listing.PriceFromCents.Value, offer.HostOrigin ? offer.CommissionBasisPoints : marketplace ?? offer.CommissionBasisPoints),
            listing.SupplierProfile.Currency, listing.Category, SupplierServiceListingJson.CoverPhoto(listing.PhotoUrlsJson));
    }

    public sealed record PublishedService(Guid Id, string ServiceName, string SupplierName, string? Summary, int? TotalCents, string Currency, string Category, string? PhotoUrl);

    public IQueryable<CatalogEntry> Catalog(Guid orgId, Guid propertyId, bool allowsRegionalSuppliers, Guid? offerId = null, bool requireCheckoutMinimum = false)
    {
        var approved = ApprovedTrustedServiceIds(orgId, propertyId);
        var marketplace = MarketplaceBasisPoints;
        var trusted = TrustedSupplierIds(orgId, propertyId);
        return
        from offer in db.GuestSupplierOffers.AsNoTracking()
        join listing in Listings(orgId, propertyId, allowsRegionalSuppliers) on offer.ServiceId equals listing.Id
        join supplier in db.SupplierProfiles.IgnoreQueryFilters() on offer.SupplierOrgId equals supplier.OrgId
        let rate = offer.HostOrigin ? offer.CommissionBasisPoints : marketplace ?? offer.CommissionBasisPoints
        where (offerId == null || offer.Id == offerId) && offer.HostOrgId == orgId && offer.PropertyId == propertyId && offer.Enabled
              && (offer.HostOrigin ? trusted.Contains(offer.SupplierOrgId) && approved.Contains(listing.Id) : allowsRegionalSuppliers && (listing.PubliclyListed == true || listing.PubliclyListed == null && offer.Accepted && supplier.GuestPortalMarketplaceEnabled))
              && (!requireCheckoutMinimum || (listing.PriceFromCents * (10_000L + rate) + 5_000) / 10_000 >= GuestSupplierCheckout.MinTotalCents)
              && listing.OrgId == supplier.OrgId
        orderby listing.SortOrder, listing.Name
        select new CatalogEntry(offer.Id, listing.Name, supplier.LegalName, listing.Category,
            listing.Summary, listing.PriceFromCents!.Value, rate, offer.HostOrigin, supplier.Currency, SupplierServiceListingJson.CoverPhoto(listing.PhotoUrlsJson),
            listing.DurationMinutes ?? 60, listing.MinNoticeHours, listing.WeekdaysMask);
    }

    public async Task<IDbContextTransaction?> LockForReservationAsync(Guid supplierOrgId, CancellationToken ct)
    {
        if (agenda is null)
            throw new InvalidOperationException("The supplier agenda is required for reservations.");
        await agenda.RefreshForReservationAsync(supplierOrgId, ct);
        return await PostgresAdvisoryLocks.BeginLockedTransactionAsync(db, ct, CalendarSyncService.AvailabilityLock(supplierOrgId));
    }

    public async Task<IReadOnlyList<SupplierSlot>> SlotsAsync(Guid supplierOrgId, DateOnly day, CatalogEntry entry, CancellationToken ct)
    {
        if (agenda is null)
            return [];
        var query = new SupplierSlotQuery(entry.DurationMinutes, entry.MinNoticeHours, entry.WeekdaysMask);
        var plan = await agenda.PlanAsync(supplierOrgId, day, day, query, ct);
        return plan.SelectMany(d => d.Slots).ToList();
    }

    public async Task<IReadOnlyDictionary<Guid, IReadOnlyList<DateOnly>>> AvailableDaysAsync(PortalContext portal,
        IReadOnlyList<CatalogEntry> entries, CancellationToken ct)
    {
        var from = DateOnly.FromDateTime(RomeCalendar.TodayAt(Now));
        var checkIn = DateOnly.FromDateTime(portal.CheckInDate);
        if (from < checkIn)
            from = checkIn;
        var to = DateOnly.FromDateTime(portal.CheckOutDate);
        if (to > from.AddDays(MaxAvailabilityDays - 1))
            to = from.AddDays(MaxAvailabilityDays - 1);

        var ids = entries.Select(x => x.Id).ToList();
        var suppliers = await db.GuestSupplierOffers.AsNoTracking()
            .Where(o => ids.Contains(o.Id) && o.HostOrgId == portal.OrgId && o.PropertyId == portal.PropertyId)
            .ToDictionaryAsync(o => o.Id, o => o.SupplierOrgId, ct);
        var days = new Dictionary<Guid, IReadOnlyList<DateOnly>>();
        foreach (var entry in entries)
        {
            if (agenda is null || from > to || !suppliers.TryGetValue(entry.Id, out var supplier))
            {
                days[entry.Id] = [];
                continue;
            }
            var query = new SupplierSlotQuery(entry.DurationMinutes, entry.MinNoticeHours, entry.WeekdaysMask);
            var plan = await agenda.PlanAsync(supplier, from, to, query, ct);
            days[entry.Id] = plan.Where(d => d.Slots.Count > 0).Select(d => d.Day).ToList();
        }
        return days;
    }

    public const int MaxAvailabilityDays = 31;

    public static int RefundCap(GuestSupplierOrder order) =>
        checked(order.SupplierPriceCents + order.CommissionCents);

    public static int CommissionRefund(GuestSupplierOrder order, int returnedCents)
    {
        var total = order.SupplierPriceCents + order.CommissionCents;
        return total == 0 ? 0 : (int)Math.Round(returnedCents * (decimal)order.CommissionCents / total, MidpointRounding.AwayFromZero);
    }

    public static int Commission(int price, int basisPoints) =>
        (int)Math.Round(price * (decimal)basisPoints / 10_000, MidpointRounding.AwayFromZero);

    public DateTime Now => clock.GetUtcNow().UtcDateTime;

    public GuestSupplierOrderView View(GuestSupplierOrder order, bool includeInternal = false)
    {
        var state = order.State;
        if (!order.StripeManaged && state == GuestSupplierOrderState.Completed && Now >= order.CompletedAt!.Value + DisputeWindow)
            state = GuestSupplierOrderState.Released;

        var total = order.SupplierPriceCents + order.CommissionCents;
        var commissionRefund = CommissionRefund(order, order.RefundCents);

        return new GuestSupplierOrderView(order.Id, order.ServiceName, order.SupplierName, state.ToString(),
            order.RequestedFor, order.CompletedAt, order.SupplierPriceCents, order.CommissionCents,
            order.HostOrigin, total, order.RefundCents, commissionRefund, order.RequestNote, order.Complaint,
            includeInternal ? order.SupplierReply : null, order.Decision, order.StripeSandbox, order.RefundStatus == "retrying" ? "processing" : order.RefundStatus, order.RefundRequestedCents,
            includeInternal ? order.BankDisputeStatus : null, order.StripeDeferred)
        {
            Currency = StayCurrency.Normalize(order.Currency),
            Guaranteed = order.Guaranteed,
            StripeLive = order.StripeLive,
            ScheduledEndUtc = order.ScheduledEndUtc,
            CompletionReport = order.CompletionReport,
            MaxRefundCents = RefundCap(order),
            DocumentPlan = includeInternal && total > 0
                ? new(order.SupplierOrgId, total, order.RefundCents,
                    order.CommissionCents == 0 ? null : new(order.HostOrigin ? "host" : "platform",
                        order.HostOrigin ? order.HostOrgId : null, order.SupplierOrgId, order.CommissionCents, commissionRefund))
                : null,
            Payout = includeInternal && order.StripeManaged && (order.StripePayoutClaimedAt != null || order.StripePayoutFailureCode != null)
                ? new(order.StripeCardFeeCents, order.StripeSupplierTransferCents, order.StripeHostTransferCents,
                    order.StripeSupplierTransferId != null, order.StripeHostTransferId != null, order.StripeReleasedAt, order.StripePayoutFailureCode)
                : null
        };
    }

    public sealed record CatalogEntry(Guid Id, string ServiceName, string SupplierName, string Category,
        string? Summary, int PriceCents, int CommissionBasisPoints, bool HostOrigin, string Currency = "EUR", string? PhotoUrl = null,
        int DurationMinutes = 60, int? MinNoticeHours = null, int? WeekdaysMask = null);

    public sealed record GuestSupplierOrderView(Guid Id, string ServiceName, string SupplierName, string State,
        DateTime RequestedFor, DateTime? CompletedAt, int SupplierPriceCents, int CommissionCents,
        bool HostOrigin, int TotalCents, int RefundCents, int CommissionRefundCents, string? RequestNote,
        string? Complaint, string? SupplierReply, string? Decision, bool StripeSandbox, string? RefundStatus, int RefundRequestedCents, string? BankDisputeStatus, bool StripeDeferred = false)
    {
        public ServiceDocumentPlan? DocumentPlan { get; init; }
        public GuestSupplierPayoutView? Payout { get; init; }
        public string Currency { get; init; } = "EUR";
        public bool Guaranteed { get; init; }
        public bool StripeLive { get; init; }
        public DateTime? ScheduledEndUtc { get; init; }
        public string? CompletionReport { get; init; }
        public int MaxRefundCents { get; init; }
    }

    /// <summary>Commercial amounts, inclusive of any applicable VAT. A planning view does not issue a document.</summary>
    public sealed record ServiceDocumentPlan(Guid SellerOrgId, int GuestGrossCents, int GuestRefundCents, CommissionDocumentPlan? Commission);
    public sealed record CommissionDocumentPlan(string IssuerRole, Guid? IssuerOrgId, Guid DebtorOrgId, int GrossCents, int RefundedCents);

    public sealed record GuestSupplierPayoutView(int? CardFeeCents, int SupplierTransferCents, int HostTransferCents,
        bool SupplierTransferred, bool HostTransferred, DateTime? ReleasedAt, string? HoldCode);
}
