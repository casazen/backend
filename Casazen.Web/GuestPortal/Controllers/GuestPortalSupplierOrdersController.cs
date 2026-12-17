using System.ComponentModel.DataAnnotations;
using Casazen.Core.Entities;
using Casazen.Core.Services;
using Casazen.Core.Features;
using Casazen.Core.GuestPortal;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.GuestPortal;
using Casazen.Infrastructure.Services;
using Casazen.Web.Infrastructure;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Web.Controllers;

[FeatureGate(FeatureFlags.GuestPortalSupplierServices)]
public sealed partial class GuestPortalSupplierOrdersController(
    AppDbContext db, GuestSupplierOrders orders, IConfiguration configuration, IEnumerable<IGuestPortalPolicy> policies)
    : GuestPortalControllerBase
{
    [HttpGet("supplier-orders")]
    public async Task<IActionResult> List(CancellationToken ct)
    {
        var canShow = await CanStartOrderAsync(ct);
        var publishedServices = canShow
            ? await orders.PublishedTrustedServices(Portal.OrgId, Portal.PropertyId, await orders.AllowsRegionalSuppliersAsync(Portal.OrgId, Portal.PropertyId, ct)).ToListAsync(ct) : [];
        if (!Sandbox && publishedServices.Count == 0)
            return NotFound();

        var offers = Sandbox && canShow ? await (await CatalogAsync(ct)).ToListAsync(ct) : [];
        var history = Sandbox ? await StayOrders().AsNoTracking().OrderByDescending(x => x.CreatedAt).ToListAsync(ct) : [];
        // Only a card checkout reserves a slot of the supplier's agenda, so the stay days are checked in that mode alone.
        var availability = StripeEnabled && offers.Count > 0 ? await orders.AvailableDaysAsync(Portal, offers, ct) : null;
        return Ok(new
        {
            environment = StripeLive ? "stripe-live" : StripeEnabled ? "stripe-sandbox" : Sandbox ? "simulation" : "catalog",
            publishedServices,
            offers,
            availability,
            orders = history.Select(x => orders.View(x))
        });
    }

    [HttpGet("supplier-orders/{offerId:guid}/slots")]
    public async Task<IActionResult> Slots(Guid offerId, [FromQuery] DateOnly day, CancellationToken ct)
    {
        if (!Sandbox || !await CanStartOrderAsync(ct))
            return NotFound();
        if (day < DateOnly.FromDateTime(Portal.CheckInDate) || day > DateOnly.FromDateTime(Portal.CheckOutDate))
            return BadRequest();
        var entry = await (await CatalogAsync(ct, offerId)).SingleOrDefaultAsync(ct);
        if (entry is null)
            return NotFound();
        var supplier = await db.GuestSupplierOffers.Where(o => o.Id == entry.Id && o.HostOrgId == Portal.OrgId &&
            o.PropertyId == Portal.PropertyId).Select(o => o.SupplierOrgId).SingleAsync(ct);
        var slots = await orders.SlotsAsync(supplier, day, entry, ct);
        return Ok(new { entry.DurationMinutes, slots });
    }

    [HttpPost("supplier-orders")]
    [EnableRateLimiting(RateLimitPolicies.GuestPortalWrite)]
    public async Task<IActionResult> Create(CreateOrder request, CancellationToken ct)
    {
        if (!Sandbox)
            return NotFound();
        if (request.RequestId == Guid.Empty || request.RequestedFor.Offset != TimeSpan.Zero)
            return BadRequest();
        var existing = await StayOrders().SingleOrDefaultAsync(x => x.RequestId == request.RequestId, ct);
        if (existing is not null)
            return existing.OfferId == request.OfferId && existing.RequestedFor == request.RequestedFor.UtcDateTime &&
                   existing.RequestNote == request.Note?.Trim()
                ? Ok(orders.View(existing))
                : Conflict();
        if (!await CanStartOrderAsync(ct))
            return Conflict();

        var requestedFor = request.RequestedFor.UtcDateTime;
        if (requestedFor <= orders.Now || RomeCalendar.TodayAt(requestedFor) < Portal.CheckInDate.Date ||
            RomeCalendar.TodayAt(requestedFor) > Portal.CheckOutDate.Date)
            return BadRequest();

        var entry = await (await CatalogAsync(ct, request.OfferId)).SingleOrDefaultAsync(ct);
        if (entry is null)
            return NotFound();
        var offer = await db.GuestSupplierOffers.SingleAsync(x => x.Id == entry.Id, ct);
        var scheduledEnd = requestedFor.AddMinutes(entry.DurationMinutes);
        if (RomeCalendar.TodayAt(scheduledEnd.AddTicks(-1)) > Portal.CheckOutDate.Date)
            return BadRequest();
        var price = entry.PriceCents;
        var supplierCurrency = await db.SupplierProfiles.AsNoTracking()
            .Where(sp => sp.OrgId == offer.SupplierOrgId)
            .Select(sp => sp.Currency)
            .FirstAsync(ct);
        var responseMinutes = StripeEnabled
            ? await orders.ConfiguredResponseMinutesAsync(offer.SupplierOrgId, ct)
            : null;
        var confirmationAt = GuestSupplierCheckout.ExpectedConfirmation(orders.Now, requestedFor, responseMinutes);
        var order = new GuestSupplierOrder
        {
            HostOrgId = Portal.OrgId,
            PropertyId = Portal.PropertyId,
            BookingId = Portal.BookingId,
            SupplierOrgId = offer.SupplierOrgId,
            Currency = StayCurrency.Normalize(supplierCurrency),
            HostOrigin = entry.HostOrigin,
            OfferId = offer.Id,
            RequestId = request.RequestId,
            StripeSandbox = StripeEnabled && !StripeLive,
            StripeLive = StripeLive,
            ExpectedSupplierConfirmationAt = confirmationAt,
            StripeDeferred = StripeEnabled && GuestSupplierCheckout.NeedsSavedCard(orders.Now, requestedFor, confirmationAt),
            ServiceName = entry.ServiceName,
            SupplierName = entry.SupplierName,
            RequestedFor = requestedFor,
            ScheduledEndUtc = scheduledEnd,
            CreatedAt = orders.Now,
            RequestNote = request.Note?.Trim(),
            CommissionBasisPoints = entry.CommissionBasisPoints,
            SupplierPriceCents = price,
            CommissionCents = GuestSupplierOrders.Commission(price, entry.CommissionBasisPoints),
            Guaranteed = !entry.HostOrigin,
            State = GuestSupplierOrderState.Quoted
        };
        await using var reservation = order.StripeManaged ? await orders.LockForReservationAsync(order.SupplierOrgId, ct) : null;
        if (order.StripeManaged)
        {
            existing = await StayOrders().AsNoTracking().SingleOrDefaultAsync(x => x.RequestId == request.RequestId, ct);
            if (existing is not null)
                return existing.OfferId == order.OfferId && existing.RequestedFor == order.RequestedFor &&
                       existing.RequestNote == order.RequestNote ? Ok(orders.View(existing)) : Conflict();
            var slots = await orders.SlotsAsync(order.SupplierOrgId, RomeCalendar.DateInRome(requestedFor), entry, ct);
            if (!slots.Any(s => s.StartUtc == requestedFor && s.EndUtc == scheduledEnd))
                return Conflict(new { code = ServiceRequestErrorCodes.SlotUnavailable });
        }
        if (!GuestOrderBilling.Attach(order, request.FullName, request.Email, request.Billing))
            return UnprocessableEntity(new { code = "verify_fiscal_data" });
        db.GuestSupplierOrders.Add(order);
        // The unique order key applies even if two identical submissions concurrently passed the initial read.
        var inserted = await SaveOrderAsync(ct);
        if (inserted)
        {
            if (reservation is not null)
                await reservation.CommitAsync(ct);
            return Ok(orders.View(order));
        }

        db.Entry(order).State = EntityState.Detached;
        existing = await StayOrders().AsNoTracking().SingleOrDefaultAsync(x => x.RequestId == request.RequestId, ct);
        if (existing is null) return Conflict();
        return existing.OfferId == order.OfferId && existing.RequestedFor == order.RequestedFor &&
               existing.RequestNote == order.RequestNote ? Ok(orders.View(existing)) : Conflict();
    }

    [HttpPost("supplier-orders/{id:guid}/authorize")]
    [EnableRateLimiting(RateLimitPolicies.GuestPortalWrite)]
    public async Task<IActionResult> AuthorizeOrder(Guid id, AuthorizeOrderRequest request, CancellationToken ct)
    {
        if (!Sandbox)
            return NotFound();
        var order = await StayOrders().SingleOrDefaultAsync(x => x.Id == id, ct);
        if (order is null)
            return NotFound();
        if (order.StripeManaged || !GuestSupplierCheckout.SimulationEnabled(configuration) ||
            !await CanOrderAsync(ct) || order.State != GuestSupplierOrderState.Quoted ||
            order.RequestedFor <= orders.Now || request.TotalCents != order.SupplierPriceCents + order.CommissionCents)
            return Conflict();

        order.State = order.RequestedFor - orders.Now <= TimeSpan.FromDays(7)
            ? GuestSupplierOrderState.Authorized : GuestSupplierOrderState.CardSaved;
        return await SaveTransitionAsync(order, ct);
    }

    [HttpPost("supplier-orders/{id:guid}/dispute")]
    [EnableRateLimiting(RateLimitPolicies.GuestPortalWrite)]
    public async Task<IActionResult> Dispute(Guid id, OpenDispute request, CancellationToken ct)
    {
        if (!Sandbox)
            return NotFound();
        var order = await StayOrders().SingleOrDefaultAsync(x => x.Id == id, ct);
        if (order is null)
            return NotFound();

        var complaint = request.Text.Trim();
        if (complaint.Length == 0)
            return BadRequest();
        if (order.State != GuestSupplierOrderState.Completed || order.CompletedAt is not { } completed ||
            order.StripePayoutClaimedAt != null || order.StripeReleasedAt != null || orders.Now >= completed + GuestSupplierOrders.DisputeWindow)
            return Conflict();

        order.Complaint = complaint;
        order.State = GuestSupplierOrderState.Disputed;
        return await SaveTransitionAsync(order, ct);
    }

    private bool StripeLive => GuestSupplierCheckout.IsLive(configuration);
    private bool StripeEnabled => GuestSupplierCheckout.Enabled(configuration);
    private bool Sandbox => GuestSupplierCheckout.OrdersEnabled(configuration);

    [HttpPost("supplier-orders/{id:guid}/checkout")]
    [EnableRateLimiting(RateLimitPolicies.GuestPortalWrite)]
    public async Task<IActionResult> Checkout(Guid id, AuthorizeOrderRequest request, [FromServices] GuestSupplierCheckout checkout, CancellationToken ct)
    {
        if (!StripeEnabled) return NotFound();
        var order = await StayOrders().SingleOrDefaultAsync(x => x.Id == id, ct);
        if (order is null) return NotFound();
        if (!await CanOrderAsync(ct)) return Conflict();
        var result = await checkout.StartAsync(order, request.TotalCents, ct, request.ConsentVersion);
        return result is null ? Conflict() : Ok(result);
    }

    [HttpPost("supplier-orders/{id:guid}/reconcile")]
    [EnableRateLimiting(RateLimitPolicies.GuestPortalWrite)]
    public async Task<IActionResult> Reconcile(Guid id, [FromServices] GuestSupplierCheckout checkout, CancellationToken ct)
    {
        if (!StripeEnabled) return NotFound();
        var order = await StayOrders().SingleOrDefaultAsync(x => x.Id == id, ct);
        if (order is null) return NotFound();
        return await checkout.ReconcileAsync(order, ct) ? Ok(orders.View(order)) : Conflict();
    }

    private async Task<IQueryable<GuestSupplierOrders.CatalogEntry>> CatalogAsync(CancellationToken ct, Guid? offerId = null)
    {
        return orders.Catalog(Portal.OrgId, Portal.PropertyId,
            await orders.AllowsRegionalSuppliersAsync(Portal.OrgId, Portal.PropertyId, ct), offerId, requireCheckoutMinimum: StripeEnabled);
    }

    private IQueryable<GuestSupplierOrder> StayOrders() => GuestSupplierCheckout.ForMode(orders.ForStay(Portal), configuration);

    private async Task<bool> CanStartOrderAsync(CancellationToken ct) =>
        await CanOrderAsync(ct) && await CommercialModuleAccess.HasAsync(db, Portal.OrgId, "operations", configuration, ct);

    private async Task<bool> CanOrderAsync(CancellationToken ct)
    {
        if (Portal.Status is not (BookingStatus.Confirmed or BookingStatus.CheckedIn) || RomeCalendar.TodayAt(orders.Now) > Portal.CheckOutDate.Date)
            return false;
        foreach (var policy in policies)
            if (!await policy.CanShowPaidServicesAsync(Portal, ct))
                return false;
        return true;
    }

    private async Task<bool> SaveOrderAsync(CancellationToken ct)
    {
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateException ex) when (ex.InnerException is Npgsql.PostgresException
        { SqlState: Npgsql.PostgresErrorCodes.UniqueViolation, ConstraintName: "IX_GuestSupplierOrders_BookingId_RequestId" })
        { return false; }
        return true;
    }

    private async Task<IActionResult> SaveTransitionAsync(GuestSupplierOrder order, CancellationToken ct)
    {
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateConcurrencyException) { return Conflict(); }
        return Ok(orders.View(order));
    }

    public sealed record CreateOrder(Guid RequestId, Guid OfferId, DateTimeOffset RequestedFor,
        [MaxLength(2000)] string? Note,
        [MaxLength(200)] string? FullName = null, [MaxLength(254), EmailAddress] string? Email = null,
        Casazen.Core.Suppliers.PrivateCustomerBillingInput? Billing = null);
    public sealed record AuthorizeOrderRequest([Range(1, int.MaxValue)] int TotalCents, [MaxLength(64)] string? ConsentVersion = null);
    public sealed record OpenDispute([Required, MaxLength(2000)] string Text);
}
