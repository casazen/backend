using System.Globalization;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Exceptions;
using Casazen.Core.Features;
using Casazen.Core.GuestPortal;
using Casazen.Core.Services;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Events;
using Casazen.Infrastructure.External;
using Casazen.Infrastructure.GuestPortal.Services;
using Casazen.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Stripe;

namespace Casazen.Infrastructure.GuestPortal;

public sealed record GuestHostExtraPayment(string ClientSecret, string PublishableKey, string StripeAccountId);
public sealed record GuestHostExtraOrderView(Guid Id, string Name, int Quantity, decimal Amount, string Currency,
    GuestHostExtraStatus Status, GuestHostExtraCalendar? AgreedCalendar, string? AgreedTime, DateTime? PaymentDueAt = null,
    Guid? ExtraId = null, bool InCart = false, bool CardHeld = false, bool AddedByHost = false);

public sealed partial class GuestHostExtraService(AppDbContext db, IStripeService stripe, IConfiguration configuration,
    IEnumerable<IGuestPortalPolicy> policies, TimeProvider clock, ILogger<GuestHostExtraService> logger,
    IFeatureFlags? flags = null, GuestHostExtraEmails? emails = null, GuestExtraHostAlerts? hostAlerts = null)
{
    public static readonly TimeSpan HostReminderAfter = TimeSpan.FromHours(12);
    private static readonly TimeSpan StaleAfter = TimeSpan.FromDays(1);
    private readonly List<(GuestHostExtraOrder Order, GuestHostExtraEmail Email)> outbox = [];
    private readonly List<(GuestHostExtraOrder Order, GuestExtraHostNotice? Notice)> hostOutbox = [];
    private bool AgreedTimesEnabled => flags?.IsEnabled(FeatureFlags.BookingFlowAgreedTimes) == true;
    private bool PayAfterApproval => flags?.IsEnabled(FeatureFlags.GuestExtrasPayAfterApproval) == true;
    public bool InboxEnabled => flags?.IsEnabled(FeatureFlags.GuestExtraRequestInbox) == true;

    public GuestHostExtraOrderView View(GuestHostExtraOrder order)
    {
        var confirmed = order.AgreedTime is not null && order.Status is GuestHostExtraStatus.Paid or GuestHostExtraStatus.Fulfilled;
        return new(order.Id, order.Name, order.Quantity, order.Amount, order.Currency, order.Status,
            AgreedTimesEnabled || confirmed ? order.AgreedCalendar : null,
            AgreedTimesEnabled || confirmed ? order.AgreedTime?.ToString("HH:mm", CultureInfo.InvariantCulture) : null,
            order.Status is GuestHostExtraStatus.ReadyToPay or GuestHostExtraStatus.Paid or GuestHostExtraStatus.Fulfilled ? order.PaymentDueAt : null,
            order.ExtraId, CartEnabled && IsInCart(order),
            // A request authorized on the card is charged when the host approves: the guest has nothing more to pay.
            order.Status == GuestHostExtraStatus.Requested && order.StripeIntentId is not null,
            order.IsHostCharge);
    }

    public async Task<(Guid? Id, bool Forbidden)> SaveAsync(Guid orgId, Guid propertyId, Guid id,
        GuestHostExtra values, bool published, Func<Guid, Task<bool>> canEdit, CancellationToken ct)
    {
        await using var tx = await LockAsync(id == Guid.Empty ? orgId : id, ct);
        var extra = await db.GuestHostExtras.SingleOrDefaultAsync(x => x.OrgId == orgId && x.Id == id, ct);
        if (extra is null)
        {
            if (id != Guid.Empty) return (null, false);
            extra = new GuestHostExtra { OrgId = orgId };
            db.GuestHostExtras.Add(extra);
        }
        else
        {
            var updatesSharedCatalog = extra.Name != values.Name || extra.Description != values.Description ||
                extra.Price != values.Price || extra.Pricing != values.Pricing || extra.Inventory != values.Inventory ||
                extra.CutoffHours != values.CutoffHours || extra.DuringStay != values.DuringStay ||
                extra.RequiresApproval != values.RequiresApproval || extra.Calendar != values.Calendar ||
                extra.DefaultTime != values.DefaultTime;
            if (updatesSharedCatalog)
                foreach (var otherId in extra.PropertyIds.Where(x => x != propertyId))
                    if (!await canEdit(otherId)) return (null, true);
        }
        if (extra.Name != values.Name || extra.Description != values.Description)
            extra.TranslationsJson = null;
        extra.Name = values.Name;
        extra.Description = values.Description;
        extra.Price = values.Price;
        extra.Pricing = values.Pricing;
        extra.Inventory = values.Inventory;
        extra.CutoffHours = values.CutoffHours;
        extra.DuringStay = values.DuringStay;
        extra.RequiresApproval = values.RequiresApproval;
        extra.Calendar = values.Calendar;
        extra.DefaultTime = values.Calendar == GuestHostExtraCalendar.None ? null : values.DefaultTime;
        extra.PropertyIds = published ? extra.PropertyIds.Append(propertyId).Distinct().ToArray()
            : extra.PropertyIds.Where(x => x != propertyId).ToArray();
        await db.SaveChangesAsync(ct);
        if (tx is not null) await tx.CommitAsync(ct);
        return (extra.Id, false);
    }

    public async Task<(IReadOnlyList<DirectCheckoutExtraOffer> Offers, IReadOnlyList<GuestHostExtraOrderView> Orders)> ListAsync(
        PortalContext portal, CancellationToken ct, string? language = null)
    {
        var displayLanguage = GuestLanguages.Normalize(language) ?? portal.Language;
        var offers = new List<DirectCheckoutExtraOffer>();
        var orders = await Orders(portal).OrderByDescending(x => x.CreatedAt).ToListAsync(ct);
        var booking = await BookingAsync(portal, ct);
        if (CanSell(booking) && CommercialEntitlements.Resolve(booking!.Org, configuration).Active && await AllowsSalesAsync(portal, ct))
        {
            var extras = await db.GuestHostExtras.AsNoTracking()
                .Where(x => x.OrgId == portal.OrgId && x.PropertyIds.Contains(portal.PropertyId))
                .OrderBy(x => x.Name).ToListAsync(ct);
            foreach (var extra in extras)
            {
                var active = orders.Where(x => x.ExtraId == extra.Id && IsActive(x.Status)).ToList();
                // With the cart an extra waiting there stays in the catalog, so the guest sees it added and can change its quantity.
                var inCart = CartEnabled && active.Count == 1 && IsInCart(active[0]) ? active[0] : null;
                if ((active.Count == 0 || inCart is not null) &&
                    await IsAvailableAsync(extra, booking!, inCart?.Quantity ?? 1, inCart?.Id, ct))
                {
                    offers.Add(Offer(extra, booking!, displayLanguage));
                }
            }
        }
        return (offers, orders.Select(View).ToList());
    }

    public async Task<IReadOnlyList<DirectCheckoutExtraOffer>> CheckoutOffersAsync(Property property, DateTime arrival,
        DateTime departure, int guests, string? language, CancellationToken ct)
    {
        if (!CheckoutUsesTestKeys() || await db.Orgs.AsNoTracking().SingleOrDefaultAsync(x => x.Id == property.OrgId, ct) is not { CanTakeDirectPayments: true })
            return [];

        var stay = new Booking
        {
            PropertyId = property.Id,
            Property = property,
            OrgId = property.OrgId,
            CheckInDate = arrival,
            CheckOutDate = departure,
            NumberOfGuests = guests
        };
        var catalog = await db.GuestHostExtras.AsNoTracking()
            .Where(x => x.OrgId == property.OrgId && x.PropertyIds.Contains(property.Id)).OrderBy(x => x.Name).ToListAsync(ct);
        var offers = new List<DirectCheckoutExtraOffer>();
        foreach (var extra in catalog)
        {
            if (!await IsAvailableAsync(extra, stay, 1, null, ct)) continue;
            offers.Add(Offer(extra, stay, language));
        }
        return offers;
    }

    private bool CheckoutUsesTestKeys()
    {
        var secret = configuration["Stripe:SecretKey"];
        return configuration["Stripe:PublishableKey"]?.StartsWith("pk_test_", StringComparison.Ordinal) == true &&
            (secret?.StartsWith("sk_test_", StringComparison.Ordinal) == true || secret?.StartsWith("rk_test_", StringComparison.Ordinal) == true);
    }

    private static DirectCheckoutExtraOffer Offer(GuestHostExtra extra, Booking booking, string? language)
    {
        var copy = GuestHostExtraTranslator.ForLanguage(extra.TranslationsJson, GuestLanguages.Normalize(language) ?? "it");
        return new(extra.Id, copy?.Name ?? extra.Name, copy?.Description ?? extra.Description, Price(extra, booking, 1),
            StayCurrency.ForProperty(booking.Property), extra.Pricing == GuestHostExtraPricing.PerUnit, extra.RequiresApproval);
    }

    public async Task<Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction?> LockCheckoutAsync(
        IReadOnlyList<DirectCheckoutExtra> selections, CancellationToken ct)
    {
        if (!CheckoutUsesTestKeys() || selections.Count > 50 || selections.Any(s => s is null || s.Id == Guid.Empty || s.Quantity is < 1 or > 100) ||
            selections.Select(s => s.Id).Distinct().Count() != selections.Count)
            throw Unavailable();
        return await PostgresAdvisoryLocks.BeginLockedTransactionAsync(db, ct, selections.Select(s => s.Id).Order()
            .Select(id => (PostgresAdvisoryLocks.Scope.GuestHostExtra, id.ToString("N"))).ToArray());
    }

    public async Task<decimal> PrepareCheckoutAsync(Booking booking, Property property,
        IReadOnlyList<DirectCheckoutExtra> selections, CancellationToken ct)
    {
        var ids = selections.Select(s => s.Id).ToArray();
        var catalog = await db.GuestHostExtras.AsNoTracking().Where(x => x.OrgId == booking.OrgId &&
            x.PropertyIds.Contains(property.Id) && ids.Contains(x.Id)).ToDictionaryAsync(x => x.Id, ct);
        var stay = new Booking
        {
            Id = booking.Id,
            OrgId = booking.OrgId,
            PropertyId = booking.PropertyId,
            Property = property,
            CheckInDate = booking.CheckInDate,
            CheckOutDate = booking.CheckOutDate,
            NumberOfGuests = booking.NumberOfGuests
        };
        decimal collected = 0;
        var orders = new List<GuestHostExtraOrder>();
        foreach (var selection in selections)
        {
            if (!catalog.TryGetValue(selection.Id, out var extra) ||
                (extra.Pricing != GuestHostExtraPricing.PerUnit && selection.Quantity != 1) ||
                Price(extra, stay, 1) != selection.ExpectedUnitPrice ||
                !await IsAvailableAsync(extra, stay, selection.Quantity, null, ct))
                throw Unavailable();
            var amount = Price(extra, stay, selection.Quantity);
            if (amount > 999_999.99m) throw Unavailable();
            var bundled = !extra.RequiresApproval && booking.PaymentOption != PaymentOption.OnSite;
            if (bundled) collected += amount;
            orders.Add(new()
            {
                OrgId = booking.OrgId,
                BookingId = booking.Id,
                ExtraId = extra.Id,
                Name = extra.Name,
                AgreedCalendar = extra.Calendar == GuestHostExtraCalendar.None ? null : extra.Calendar,
                AgreedTime = DefaultTimeFor(extra, property),
                Quantity = selection.Quantity,
                Amount = amount,
                Currency = StayCurrency.ForProperty(property),
                CreatedAt = clock.GetUtcNow().UtcDateTime,
                NeedsApproval = extra.RequiresApproval,
                ServiceStartsAt = ServiceStartsAt(null, extra, stay),
                Status = bundled ? GuestHostExtraStatus.PendingBookingPayment :
                    !extra.RequiresApproval ? GuestHostExtraStatus.ReadyToPay :
                    PayAfterApproval ? GuestHostExtraStatus.Requested : GuestHostExtraStatus.AwaitingAuthorization
            });
        }
        db.GuestHostExtraOrders.AddRange(orders);
        foreach (var order in orders.Where(x => x.Status == GuestHostExtraStatus.Requested))
            RecordRequested(order);
        return collected;
    }

    public static async Task RecordBookingPaymentAsync(AppDbContext db, Booking booking, CancellationToken ct)
    {
        var rows = await db.GuestHostExtraOrders.Where(x => x.OrgId == booking.OrgId && x.BookingId == booking.Id &&
            x.Status == GuestHostExtraStatus.PendingBookingPayment).ToListAsync(ct);
        foreach (var row in rows)
            await GuestExtraFiscalPayment.SavePaidAsync(db, row, ct);
    }

    public async Task<GuestHostExtraOrderView> OrderAsync(PortalContext portal, Guid extraId, int quantity, Guid requestId,
        CancellationToken ct, string? note = null)
    {
        var booking = await BookingAsync(portal, ct);
        if (!CanSell(booking) || !await AllowsSalesAsync(portal, ct) || requestId == Guid.Empty)
            throw Unavailable();

        await using var tx = await LockAsync(extraId, ct);
        var orders = Orders(portal);
        var scopedId = new Guid(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes($"{portal.OrgId:N}:{portal.BookingId:N}:{extraId:N}:{requestId:N}")).AsSpan(0, 16));
        var retry = await orders.SingleOrDefaultAsync(x => x.Id == scopedId && x.ExtraId == extraId, ct);
        if (retry is not null)
            return View(retry);
        if (!CommercialEntitlements.Resolve(booking!.Org, configuration).Active)
            throw Unavailable();

        var extra = await db.GuestHostExtras.SingleOrDefaultAsync(x =>
            x.OrgId == portal.OrgId && x.Id == extraId && x.PropertyIds.Contains(portal.PropertyId), ct);
        if (extra is null || quantity is < 1 or > 100 || (extra.Pricing != GuestHostExtraPricing.PerUnit && quantity != 1) ||
            await orders.AnyAsync(x => x.ExtraId == extraId && x.Status != GuestHostExtraStatus.Declined &&
                x.Status != GuestHostExtraStatus.Cancelled, ct) ||
            !await IsAvailableAsync(extra, booking!, quantity, null, ct))
            throw Unavailable();

        var amount = Price(extra, booking!, quantity);
        if (amount > 999_999.99m) throw Unavailable();

        var order = new GuestHostExtraOrder
        {
            Id = scopedId,
            OrgId = portal.OrgId,
            BookingId = portal.BookingId,
            ExtraId = extraId,
            Name = extra.Name,
            AgreedCalendar = extra.Calendar == GuestHostExtraCalendar.None ? null : extra.Calendar,
            AgreedTime = DefaultTimeFor(extra, booking!.Property),
            Quantity = quantity,
            Amount = amount,
            Currency = StayCurrency.ForProperty(booking!.Property),
            CreatedAt = clock.GetUtcNow().UtcDateTime,
            NeedsApproval = extra.RequiresApproval,
            GuestNote = extra.RequiresApproval && InboxEnabled && !string.IsNullOrWhiteSpace(note) ? Truncate(note.Trim(), GuestHostExtraOrder.GuestNoteMaxLength) : null,
            // Paid after approval, the request holds no money on the guest's card while the host decides.
            Status = !extra.RequiresApproval ? GuestHostExtraStatus.ReadyToPay
                : PayAfterApproval ? GuestHostExtraStatus.Requested : GuestHostExtraStatus.AwaitingAuthorization
        };
        order.ServiceStartsAt = ServiceStartsAt(order, extra, booking);
        db.GuestHostExtraOrders.Add(order);
        if (order.Status == GuestHostExtraStatus.Requested)
            RecordRequested(order);
        await db.SaveChangesAsync(ct);
        if (tx is not null) await tx.CommitAsync(ct);
        if (order.Status == GuestHostExtraStatus.Requested)
            hostOutbox.Add((order, GuestExtraHostNotice.Requested));
        await FlushEmailsAsync(ct);
        return View(order);
    }

    public async Task<GuestHostExtraPayment> PayAsync(PortalContext portal, Guid orderId, CancellationToken ct)
    {
        var booking = await BookingAsync(portal, ct);
        var publicKey = configuration["Stripe:PublishableKey"];
        if (!CanSell(booking) || !await AllowsSalesAsync(portal, ct) || string.IsNullOrWhiteSpace(publicKey))
            throw Unavailable();
        var orderKey = await Orders(portal).Where(x => x.Id == orderId).Select(x => (Guid?)x.ExtraId).SingleOrDefaultAsync(ct);
        if (orderKey is null) throw Unavailable();
        if (await CartOfAsync(portal, orderId, ct) is { Count: > 1 } cart)
            return await PayCartAsync(portal, cart, ct);

        await using var tx = await LockAsync(orderKey.Value, ct);
        var order = await Orders(portal).SingleAsync(x => x.Id == orderId, ct);
        var authorization = order.Status == GuestHostExtraStatus.AwaitingAuthorization;
        if (!authorization && order.Status != GuestHostExtraStatus.ReadyToPay)
            throw Unavailable();
        var lapsed = order.PaymentDueAt is { } due && clock.GetUtcNow().UtcDateTime >= due;
        if (lapsed && order.StripeIntentId is null)
            throw Unavailable();

        var account = order.StripeAccountId ?? booking!.Org.StripeConnectedAccountId!;
        PaymentIntent intent;
        if (order.StripeIntentId is null)
        {
            if (!await IsStillPayableAsync(portal, order, booking!, ct))
                throw Unavailable();

            var metadata = new Dictionary<string, string>
            {
                ["kind"] = "guest-host-extra",
                ["order_id"] = order.Id.ToString("D"),
                ["org_id"] = portal.OrgId.ToString("D"),
            };
            var key = $"guest-host-extra:{order.Id:N}";
            var currency = StayCurrency.ForStripe(order.Currency);
            intent = authorization
                ? await stripe.CreateConnectedAuthorizationAsync(account, Minor(order.Amount), currency, metadata, key, order.Name, ct)
                : await stripe.CreateConnectedAccountPaymentIntentAsync(account, Minor(order.Amount), currency, metadata, key, order.Name, ct);
            order.StripeIntentId = intent.Id;
            order.StripeAccountId = account;
            await db.SaveChangesAsync(ct);
        }
        else
        {
            intent = await stripe.GetPaymentIntentAsync(order.StripeIntentId, account, ct);
        }
        await ApplyObservationAsync(order, intent, account, ct);
        if (tx is not null) await tx.CommitAsync(ct);
        await FlushEmailsAsync(ct);
        if (lapsed || intent.Status is not ("requires_payment_method" or "requires_confirmation" or "requires_action"))
            throw Unavailable();
        return new(intent.ClientSecret, publicKey, account);
    }

    public async Task<bool> ChangeStatusAsync(Guid orgId, Guid bookingId, Guid id, GuestHostExtraStatus target,
        bool isHost, CancellationToken ct, string? agreedTime = null, GuestExtraDeclineReason? declineReason = null,
        string? declineMessage = null)
    {
        var orders = db.GuestHostExtraOrders.Where(x => x.OrgId == orgId && x.BookingId == bookingId);
        var key = await orders.Where(x => x.Id == id).Select(x => (Guid?)x.ExtraId).SingleOrDefaultAsync(ct);
        if (key is null) return false;

        await using var tx = await LockAsync(key.Value, ct);
        var order = await orders.SingleAsync(x => x.Id == id, ct);
        var capture = target == GuestHostExtraStatus.CapturePending;
        if (capture && agreedTime is null && order.Status == GuestHostExtraStatus.ReadyToPay && order.ApprovedAt is not null)
            return true;
        if (order.Status == target || (capture && order.Status is GuestHostExtraStatus.Paid or GuestHostExtraStatus.Fulfilled))
        {
            if (agreedTime is null) return true;
            if (!isHost || !AgreedTimesEnabled) throw Unavailable();
            if (order.AgreedTime is { } previous)
            {
                if (previous.ToString("HH:mm", CultureInfo.InvariantCulture) != agreedTime) throw Unavailable();
                return true;
            }
            // An extra sold without approval may already have been paid at direct checkout.
            if (target != GuestHostExtraStatus.Paid || order.Status != GuestHostExtraStatus.Paid) throw Unavailable();
            order.AgreedTime = await ValidateTimeAsync(order, agreedTime, ct);
            GuestExtraFiscalPayment.RecordDeparture(db, order, clock.GetUtcNow().UtcDateTime);
            await db.SaveChangesAsync(ct);
            if (tx is not null) await tx.CommitAsync(ct);
            return true;
        }
        var wasRequested = order.Status == GuestHostExtraStatus.Requested;
        if (agreedTime is not null && (!capture || !isHost || !AgreedTimesEnabled)) throw Unavailable();

        var allowed = (isHost, order.Status, target) switch
        {
            (true, GuestHostExtraStatus.Requested, GuestHostExtraStatus.CapturePending or GuestHostExtraStatus.Declined) => true,
            (true, GuestHostExtraStatus.Paid, GuestHostExtraStatus.Fulfilled) => true,
            (_, GuestHostExtraStatus.Requested or GuestHostExtraStatus.ReadyToPay or GuestHostExtraStatus.AwaitingAuthorization,
                GuestHostExtraStatus.Cancelled) => true,
            _ => false,
        };
        if (!allowed || (order.IsHostCharge && !isHost)) throw Unavailable();
        if (capture && order.StripeIntentId is null && order.Status == GuestHostExtraStatus.Requested)
        {
            await ApproveForPaymentAsync(order, agreedTime, ct);
            if (tx is not null) await tx.CommitAsync(ct);
            hostOutbox.Add((order, null));
            await FlushEmailsAsync(ct);
            return true;
        }
        if (target == GuestHostExtraStatus.CapturePending)
        {
            if (order.StripeIntentId is null || order.StripeAccountId is null) throw Unavailable();
            if (AgreedTimesEnabled && (order.AgreedCalendar is not null || agreedTime is not null))
            {
                if (string.IsNullOrWhiteSpace(agreedTime))
                    agreedTime = order.AgreedTime?.ToString("HH:mm", CultureInfo.InvariantCulture)
                        ?? throw new DomainConflictException("guest_host_extra_time_required", "GuestHostExtraTimeRequired");
                order.AgreedTime = await ValidateTimeAsync(order, agreedTime, ct);
                await RefreshServiceStartAsync(order, ct);
            }
            var observed = await stripe.GetPaymentIntentAsync(order.StripeIntentId, order.StripeAccountId, ct);
            await ApplyObservationAsync(order, observed, order.StripeAccountId, ct);
            if (observed.Status == "canceled" || order.Status == GuestHostExtraStatus.Paid)
            {
                if (tx is not null) await tx.CommitAsync(ct);
                hostOutbox.Add((order, null));
                await FlushEmailsAsync(ct);
                return true;
            }
            if (observed.Status != "processing" && !IsCapturable(order, observed)) throw Unavailable();
            if (observed.Status != "processing")
            {
                var booking = await db.Bookings.AsNoTracking().Include(x => x.Property).Include(x => x.Org)
                    .SingleOrDefaultAsync(x => x.Id == bookingId && x.OrgId == orgId, ct);
                var extra = await db.GuestHostExtras.SingleOrDefaultAsync(x => x.OrgId == orgId && x.Id == order.ExtraId, ct);
                if (!CanSell(booking) || extra is null || !extra.PropertyIds.Contains(booking!.PropertyId) ||
                    (AgreedTimesEnabled && (order.AgreedCalendar ?? GuestHostExtraCalendar.None) != extra.Calendar) ||
                    !await IsAvailableAsync(extra, booking, order.Quantity, order.Id, ct))
                    throw Unavailable();
                var captured = await stripe.CaptureConnectedAuthorizationAsync(order.StripeAccountId, order.StripeIntentId,
                    $"guest-host-extra-capture:{order.Id:N}", ct);
                if (captured.Status is not ("processing" or "succeeded")) throw Unavailable();
                await ApplyObservationAsync(order, captured, order.StripeAccountId, ct);
                if (order.Status == GuestHostExtraStatus.Paid)
                {
                    if (tx is not null) await tx.CommitAsync(ct);
                    hostOutbox.Add((order, null));
                    await FlushEmailsAsync(ct);
                    return true;
                }
            }
        }
        if ((target is GuestHostExtraStatus.Cancelled or GuestHostExtraStatus.Declined) && order.StripeIntentId is { } intentId)
        {
            var intent = await stripe.GetPaymentIntentAsync(intentId, order.StripeAccountId, ct);
            if (intent.Status is "processing" or "succeeded") throw Unavailable();
            await DetachSiblingsAsync(order, ct);
            if (intent.Status != "canceled")
                await stripe.CancelPaymentIntentAsync(intent.Id, order.StripeAccountId, $"guest-host-extra-cancel:{order.Id:N}", ct);
        }
        order.Status = target;
        if (target is GuestHostExtraStatus.Declined or GuestHostExtraStatus.Cancelled)
        {
            order.ClosedAt = clock.GetUtcNow().UtcDateTime;
            order.ClosedReason = target == GuestHostExtraStatus.Declined || isHost ? GuestExtraClosedReason.Declined : GuestExtraClosedReason.GuestCancelled;
        }
        if (target == GuestHostExtraStatus.Declined)
        {
            order.DeclineReason = declineReason;
            order.DeclineMessage = string.IsNullOrWhiteSpace(declineMessage) ? null
                : Truncate(declineMessage.Trim(), GuestHostExtraOrder.DeclineMessageMaxLength);
        }
        await db.SaveChangesAsync(ct);
        if (tx is not null) await tx.CommitAsync(ct);
        if (target == GuestHostExtraStatus.Declined && (PayAfterApproval || InboxEnabled))
            outbox.Add((order, GuestHostExtraEmail.Declined));
        if (wasRequested)
            hostOutbox.Add((order, null));
        await FlushEmailsAsync(ct);
        return true;
    }

    private async Task ApproveForPaymentAsync(GuestHostExtraOrder order, string? agreedTime, CancellationToken ct)
    {
        var booking = await db.Bookings.AsNoTracking().Include(x => x.Property).Include(x => x.Org)
            .SingleOrDefaultAsync(x => x.Id == order.BookingId && x.OrgId == order.OrgId, ct);
        var extra = await db.GuestHostExtras.SingleOrDefaultAsync(x => x.OrgId == order.OrgId && x.Id == order.ExtraId, ct);
        if (!CanSell(booking) || extra is null || !extra.PropertyIds.Contains(booking!.PropertyId))
            throw Unavailable();
        if (AgreedTimesEnabled && (order.AgreedCalendar is not null || agreedTime is not null))
        {
            if (string.IsNullOrWhiteSpace(agreedTime))
                agreedTime = order.AgreedTime?.ToString("HH:mm", CultureInfo.InvariantCulture)
                    ?? throw new DomainConflictException("guest_host_extra_time_required", "GuestHostExtraTimeRequired");
            order.AgreedTime = await ValidateTimeAsync(order, agreedTime, ct);
        }
        order.ServiceStartsAt = ServiceStartsAt(order, extra, booking);
        if ((AgreedTimesEnabled && (order.AgreedCalendar ?? GuestHostExtraCalendar.None) != extra.Calendar) ||
            !await IsAvailableAsync(extra, booking, order.Quantity, order.Id, ct, approved: true))
            throw Unavailable();

        var now = clock.GetUtcNow().UtcDateTime;
        order.Status = GuestHostExtraStatus.ReadyToPay;
        order.ApprovedAt = now;
        order.PaymentDueAt = GuestExtraPaymentDeadline.DueAt(now, ServiceStartsAt(order, extra, booking));
        order.PaymentRemindersSent = GuestExtraPaymentDeadline.RemindersCoveredByApproval(now, order.PaymentDueAt.Value);
        await db.SaveChangesAsync(ct);
        outbox.Add((order, GuestHostExtraEmail.Approved));
    }

    public async Task<IReadOnlyList<(Guid OrgId, Guid OrderId)>> PaymentDeadlineDueAsync(int take, CancellationToken ct)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        var horizon = now + GuestExtraPaymentDeadline.FirstReminder;
        var rows = await db.GuestHostExtraOrders.IgnoreQueryFilters([AppDbContext.TenantQueryFilter])
            .Where(x => x.Status == GuestHostExtraStatus.ReadyToPay && x.PaymentDueAt != null && x.PaymentDueAt <= horizon &&
                (x.PaymentRemindersSent < 2 || x.PaymentDueAt <= now))
            .OrderBy(x => x.PaymentDueAt).Take(take)
            .Select(x => new { x.OrgId, x.Id }).ToListAsync(ct);
        return rows.Select(x => (x.OrgId, x.Id)).ToList();
    }

    public async Task EnforcePaymentDeadlineAsync(Guid orgId, Guid orderId, CancellationToken ct)
    {
        var orders = db.GuestHostExtraOrders.IgnoreQueryFilters([AppDbContext.TenantQueryFilter])
            .Where(x => x.OrgId == orgId && x.Id == orderId);
        var key = await orders.Select(x => (Guid?)x.ExtraId).SingleOrDefaultAsync(ct);
        if (key is null) return;
        await using var tx = await LockAsync(key.Value, ct);
        var order = await orders.SingleAsync(ct);
        if (order.Status != GuestHostExtraStatus.ReadyToPay || order.PaymentDueAt is not { } due)
            return;

        var now = clock.GetUtcNow().UtcDateTime;
        if (now < due)
        {
            if (GuestExtraPaymentDeadline.ReminderToSend(now, due, order.PaymentRemindersSent) is not { } reminder)
                return;
            order.PaymentRemindersSent = reminder;
            await db.SaveChangesAsync(ct);
            if (tx is not null) await tx.CommitAsync(ct);
            outbox.Add((order, GuestHostExtraEmail.PaymentReminder));
            await FlushEmailsAsync(ct);
            return;
        }

        if (order.StripeIntentId is { } intentId && order.StripeAccountId is { } account)
        {
            var intent = await stripe.GetPaymentIntentAsync(intentId, account, ct);
            await ApplyObservationAsync(order, intent, account, ct);
            // Money already moving wins over the deadline: the guest paid in time from their side.
            if (order.Status != GuestHostExtraStatus.ReadyToPay || intent.Status is "processing" or "succeeded")
            {
                if (tx is not null) await tx.CommitAsync(ct);
                await FlushEmailsAsync(ct);
                return;
            }
            await DetachSiblingsAsync(order, ct);
            if (intent.Status != "canceled")
                await stripe.CancelPaymentIntentAsync(intent.Id, account, $"guest-host-extra-lapse:{order.Id:N}", ct);
        }
        order.Status = GuestHostExtraStatus.Cancelled;
        order.ClosedReason = GuestExtraClosedReason.PaymentLapsed;
        order.ClosedAt = now;
        await db.SaveChangesAsync(ct);
        if (tx is not null) await tx.CommitAsync(ct);
        outbox.Add((order, GuestHostExtraEmail.Lapsed));
        hostOutbox.Add((order, GuestExtraHostNotice.Lapsed));
        await FlushEmailsAsync(ct);
    }

    public async Task<bool> WithdrawApprovalAsync(Guid orgId, Guid bookingId, Guid id, CancellationToken ct)
    {
        var orders = db.GuestHostExtraOrders.Where(x => x.OrgId == orgId && x.BookingId == bookingId);
        var key = await orders.Where(x => x.Id == id).Select(x => (Guid?)x.ExtraId).SingleOrDefaultAsync(ct);
        if (key is null) return false;

        await using var tx = await LockAsync(key.Value, ct);
        var order = await orders.SingleAsync(x => x.Id == id, ct);
        if (order.Status == GuestHostExtraStatus.Requested && order.HostRemindedAt is not null && order.ApprovedAt is null)
            return true;
        if (!CanWithdraw(order)) throw Unavailable();

        // Back to the host's decision: the guest has not started paying, so nothing is held or refunded.
        order.Status = GuestHostExtraStatus.Requested;
        order.ApprovedAt = null;
        order.PaymentDueAt = null;
        order.PaymentRemindersSent = 0;
        order.AgreedTime = null;
        order.HostRemindedAt = clock.GetUtcNow().UtcDateTime;
        await RefreshServiceStartAsync(order, ct);
        await db.SaveChangesAsync(ct);
        if (tx is not null) await tx.CommitAsync(ct);
        outbox.Add((order, GuestHostExtraEmail.Withdrawn));
        await FlushEmailsAsync(ct);
        return true;
    }

    public bool CanWithdraw(GuestHostExtraOrder order) => InboxEnabled && order.NeedsApproval &&
        order.Status == GuestHostExtraStatus.ReadyToPay && order.ApprovedAt is not null && order.StripeIntentId is null;

    public async Task<IReadOnlyList<(Guid OrgId, Guid OrderId)>> RequestFollowUpDueAsync(int take, CancellationToken ct)
    {
        if (!InboxEnabled) return [];
        var now = clock.GetUtcNow().UtcDateTime;
        var remindBefore = now - HostReminderAfter;
        // A request chosen at checkout is reminded once its booking is confirmed: the host cannot see it before.
        var pendingBookings = db.Bookings.IgnoreQueryFilters([AppDbContext.TenantQueryFilter])
            .Where(b => b.Status == BookingStatus.Pending).Select(b => b.Id);
        var rows = await db.GuestHostExtraOrders.IgnoreQueryFilters([AppDbContext.TenantQueryFilter])
            .Where(x => x.Status == GuestHostExtraStatus.Requested && x.NeedsApproval &&
                (x.ServiceStartsAt == null || x.ServiceStartsAt <= now || (x.HostRemindedAt == null && x.CreatedAt <= remindBefore &&
                    !pendingBookings.Contains(x.BookingId))))
            .OrderBy(x => x.ServiceStartsAt).Take(take)
            .Select(x => new { x.OrgId, x.Id }).ToListAsync(ct);
        return rows.Select(x => (x.OrgId, x.Id)).ToList();
    }

    public async Task FollowUpRequestAsync(Guid orgId, Guid orderId, CancellationToken ct)
    {
        var orders = db.GuestHostExtraOrders.IgnoreQueryFilters([AppDbContext.TenantQueryFilter])
            .Where(x => x.OrgId == orgId && x.Id == orderId);
        var key = await orders.Select(x => (Guid?)x.ExtraId).SingleOrDefaultAsync(ct);
        if (key is null) return;
        await using var tx = await LockAsync(key.Value, ct);
        var order = await orders.SingleAsync(ct);
        if (order.Status != GuestHostExtraStatus.Requested || !order.NeedsApproval)
            return;

        var now = clock.GetUtcNow().UtcDateTime;
        if (order.ServiceStartsAt is null)
        {
            await RefreshServiceStartAsync(order, ct);
            order.ServiceStartsAt ??= now;
        }

        if (order.ServiceStartsAt <= now)
        {
            if (order.StripeIntentId is { } intentId && order.StripeAccountId is { } account)
            {
                var intent = await stripe.GetPaymentIntentAsync(intentId, account, ct);
                await ApplyObservationAsync(order, intent, account, ct);
                if (order.Status != GuestHostExtraStatus.Requested || intent.Status is "processing" or "succeeded")
                {
                    await db.SaveChangesAsync(ct);
                    if (tx is not null) await tx.CommitAsync(ct);
                    await FlushEmailsAsync(ct);
                    return;
                }
                if (intent.Status != "canceled")
                    await stripe.CancelPaymentIntentAsync(intent.Id, account, $"guest-host-extra-expire:{order.Id:N}", ct);
            }
            // Nobody decided before the service time: the guest is not charged and the request closes by itself.
            order.Status = GuestHostExtraStatus.Cancelled;
            order.ClosedReason = GuestExtraClosedReason.NotDecided;
            order.ClosedAt = now;
            await db.SaveChangesAsync(ct);
            if (tx is not null) await tx.CommitAsync(ct);
            // Requests left over from before the inbox existed close quietly: a message days after the stay helps nobody.
            if (order.ServiceStartsAt > now - StaleAfter)
            {
                outbox.Add((order, GuestHostExtraEmail.NotConfirmed));
                hostOutbox.Add((order, GuestExtraHostNotice.Expired));
            }
            else
            {
                hostOutbox.Add((order, null));
            }
            await FlushEmailsAsync(ct);
            return;
        }

        if (order.HostRemindedAt is null && order.CreatedAt <= now - HostReminderAfter)
        {
            order.HostRemindedAt = now;
            await db.SaveChangesAsync(ct);
            if (tx is not null) await tx.CommitAsync(ct);
            hostOutbox.Add((order, GuestExtraHostNotice.Reminder));
            await FlushEmailsAsync(ct);
            return;
        }
        await db.SaveChangesAsync(ct);
        if (tx is not null) await tx.CommitAsync(ct);
    }

    private async Task RefreshServiceStartAsync(GuestHostExtraOrder order, CancellationToken ct)
    {
        var booking = await db.Bookings.IgnoreQueryFilters([AppDbContext.TenantQueryFilter]).AsNoTracking().Include(x => x.Property)
            .SingleOrDefaultAsync(x => x.Id == order.BookingId && x.OrgId == order.OrgId, ct);
        var extra = await db.GuestHostExtras.IgnoreQueryFilters([AppDbContext.TenantQueryFilter]).AsNoTracking()
            .SingleOrDefaultAsync(x => x.OrgId == order.OrgId && x.Id == order.ExtraId, ct);
        if (booking is not null)
            order.ServiceStartsAt = ServiceStartsAt(order, extra, booking);
    }

    private void RecordRequested(GuestHostExtraOrder order) =>
        DomainEventRecorder.Add(db, order.OrgId, DomainEventType.GuestExtraRequested, order.BookingId,
            new { order.BookingId, OrderId = order.Id }, clock.GetUtcNow().UtcDateTime, dedupKey: null);

    private async Task FlushEmailsAsync(CancellationToken ct)
    {
        var notices = hostOutbox.ToList();
        hostOutbox.Clear();
        if (hostAlerts is not null && InboxEnabled)
        {
            foreach (var (order, notice) in notices.Where(x => x.Order.NeedsApproval))
            {
                if (notice is not (GuestExtraHostNotice.Requested or GuestExtraHostNotice.Reminder))
                    await hostAlerts.ResolveAsync(order.OrgId, order.Id, ct);
                if (notice is { } raised)
                    hostAlerts.Raise(order.OrgId, order.Id, raised);
            }
        }
        if (emails is null)
        {
            outbox.Clear();
            return;
        }
        var pending = outbox.ToList();
        outbox.Clear();
        foreach (var (order, email) in pending)
            await emails.SendAsync(order, email, ct);
    }

    private TimeOnly? DefaultTimeFor(GuestHostExtra extra, Property property) =>
        AgreedTimesEnabled ? GuestExtraDefaultTime.For(extra, property.CheckInFrom, property.CheckOutBy) : null;

    private static string Truncate(string value, int max) => value.Length <= max ? value : value[..max];

    private static DateTime ServiceStartsAt(GuestHostExtraOrder? order, GuestHostExtra? extra, Booking booking)
    {
        var property = booking.Property;
        var zone = RomeCalendar.ZoneOf(property.Timezone);
        var arrival = property.CheckInFrom ?? BookingFlowRules.FallbackCheckInTime;
        var departure = property.CheckOutBy ?? BookingFlowRules.FallbackCheckOutTime;
        return (order?.AgreedCalendar ?? extra?.Calendar) switch
        {
            GuestHostExtraCalendar.EarlyCheckIn => RomeCalendar.ToUtc(DateOnly.FromDateTime(booking.CheckInDate), order?.AgreedTime ?? arrival, zone),
            GuestHostExtraCalendar.LateCheckOut => RomeCalendar.ToUtc(DateOnly.FromDateTime(booking.CheckOutDate), order?.AgreedTime ?? departure, zone),
            _ when extra?.DuringStay == true => RomeCalendar.ToUtc(DateOnly.FromDateTime(booking.CheckOutDate), departure, zone),
            _ => RomeCalendar.ToUtc(DateOnly.FromDateTime(booking.CheckInDate), arrival, zone),
        };
    }

    private async Task<TimeOnly> ValidateTimeAsync(GuestHostExtraOrder order, string? input, CancellationToken ct)
    {
        if (!TimeOnly.TryParseExact(input, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var time))
            throw Unavailable();

        // Share the lock used by automatic arrival and departure until the extra transaction commits.
        await using var bookingLock = await LockStayAsync(order.BookingId, ct);
        var booking = await db.Bookings.AsNoTracking().Include(x => x.Property)
            .SingleOrDefaultAsync(x => x.OrgId == order.OrgId && x.Id == order.BookingId && x.Property.OrgId == order.OrgId, ct);
        if (booking is null || !GuestPortalRules.IsStayOpenToReservedData(booking.Status, booking.NoShowAt))
            throw Unavailable();

        var property = booking.Property;
        var day = order.AgreedCalendar switch
        {
            GuestHostExtraCalendar.EarlyCheckIn when booking.Status == BookingStatus.Confirmed &&
                time < (property.CheckInFrom ?? BookingFlowRules.FallbackCheckInTime) => booking.CheckInDate,
            GuestHostExtraCalendar.LateCheckOut when time > (property.CheckOutBy ?? BookingFlowRules.FallbackCheckOutTime)
                => booking.CheckOutDate,
            _ => throw Unavailable(),
        };
        var zone = RomeCalendar.ZoneOf(property.Timezone);
        var local = DateOnly.FromDateTime(day).ToDateTime(time);
        if (zone.IsInvalidTime(local) || zone.IsAmbiguousTime(local) ||
            TimeZoneInfo.ConvertTimeToUtc(local, zone) <= clock.GetUtcNow().UtcDateTime)
            throw Unavailable();
        return time;
    }

    public async Task ObserveAsync(PaymentIntent intent, string account, CancellationToken ct)
    {
        if (intent.Metadata?.TryGetValue("org_id", out var tenant) != true || !Guid.TryParse(tenant, out var orgId))
            return;
        if (intent.Metadata.TryGetValue(CartOrdersKey, out var cart))
        {
            await ObserveCartAsync(intent, account, orgId, cart, ct);
            return;
        }
        if (intent.Metadata.TryGetValue("order_id", out var id) != true || !Guid.TryParse(id, out var orderId))
            return;

        var orders = db.GuestHostExtraOrders.IgnoreQueryFilters([AppDbContext.TenantQueryFilter])
            .Where(x => x.OrgId == orgId && x.Id == orderId);
        var key = await orders.Select(x => (Guid?)x.ExtraId).SingleOrDefaultAsync(ct);
        if (key is null) return;
        await using var tx = await LockAsync(key.Value, ct);
        var order = await orders.SingleAsync(ct);
        await using var bookingLock = order.AgreedTime is not null
            ? await LockStayAsync(order.BookingId, ct) : null;
        await ApplyObservationAsync(order, intent, account, ct);
        if (tx is not null) await tx.CommitAsync(ct);
        await FlushEmailsAsync(ct);
    }

    public async Task<bool> ConfirmAuthorizationAsync(PortalContext portal, Guid orderId, CancellationToken ct)
    {
        var key = await Orders(portal).Where(x => x.Id == orderId).Select(x => (Guid?)x.ExtraId).SingleOrDefaultAsync(ct);
        if (key is null) return false;
        await using var tx = await LockAsync(key.Value, ct);
        var order = await Orders(portal).SingleAsync(x => x.Id == orderId, ct);
        if (order.Status == GuestHostExtraStatus.AwaitingAuthorization &&
            order.StripeIntentId is { } id && order.StripeAccountId is { } account)
        {
            var intent = await stripe.GetPaymentIntentAsync(id, account, ct);
            await ApplyObservationAsync(order, intent, account, ct);
        }
        if (tx is not null) await tx.CommitAsync(ct);
        await FlushEmailsAsync(ct);
        return true;
    }

    private async Task ApplyObservationAsync(GuestHostExtraOrder order, PaymentIntent intent, string account, CancellationToken ct)
    {
        if (order.StripeIntentId != intent.Id || order.StripeAccountId != account ||
            intent.Currency != StayCurrency.ForStripe(order.Currency))
            return;
        var expected = Minor(await IntentTotalAsync(order, ct));

        var status = (order.Status, intent.Status) switch
        {
            (GuestHostExtraStatus.AwaitingAuthorization, "requires_capture") when IsCapturable(order, intent) => GuestHostExtraStatus.Requested,
            (GuestHostExtraStatus.Requested or GuestHostExtraStatus.CapturePending or GuestHostExtraStatus.ReadyToPay, "succeeded")
                when intent.AmountReceived == expected => GuestHostExtraStatus.Paid,
            (GuestHostExtraStatus.AwaitingAuthorization or GuestHostExtraStatus.Requested or GuestHostExtraStatus.CapturePending
                or GuestHostExtraStatus.ReadyToPay, "canceled") => GuestHostExtraStatus.Cancelled,
            _ => order.Status
        };
        if (status == order.Status) return;
        var wasRequested = order.Status == GuestHostExtraStatus.Requested;
        if (status == GuestHostExtraStatus.Paid)
        {
            order.PaidAt ??= clock.GetUtcNow().UtcDateTime;
            await GuestExtraFiscalPayment.SavePaidAsync(db, order, ct);
            if (order.ApprovedAt is not null)
            {
                outbox.Add((order, GuestHostExtraEmail.Confirmed));
                hostOutbox.Add((order, GuestExtraHostNotice.Paid));
            }
            else if (wasRequested)
            {
                hostOutbox.Add((order, null));
            }
            return;
        }
        if (status == GuestHostExtraStatus.Cancelled && order.ClosedReason is null)
        {
            order.ClosedReason = GuestExtraClosedReason.GuestCancelled;
            order.ClosedAt = clock.GetUtcNow().UtcDateTime;
        }
        order.Status = status;
        if (status == GuestHostExtraStatus.Requested)
        {
            RecordRequested(order);
            hostOutbox.Add((order, GuestExtraHostNotice.Requested));
        }
        else if (wasRequested)
            hostOutbox.Add((order, null));
        await db.SaveChangesAsync(ct);
    }

    private static bool IsCapturable(GuestHostExtraOrder order, PaymentIntent intent) =>
        intent.Status == "requires_capture" && intent.CaptureMethod == "manual" &&
        intent.AmountCapturable == Minor(order.Amount) && intent.AmountReceived == 0 &&
        intent.Currency == StayCurrency.ForStripe(order.Currency);

    private async Task<bool> IsAvailableAsync(GuestHostExtra extra, Booking booking, int quantity, Guid? existingOrder,
        CancellationToken ct, bool approved = false)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        var zone = RomeCalendar.ZoneOf(booking.Property.Timezone);
        var calendarExtra = AgreedTimesEnabled && extra.Calendar != GuestHostExtraCalendar.None;
        var arrival = RomeCalendar.ToUtc(DateOnly.FromDateTime(booking.CheckInDate),
            booking.Property.CheckInFrom ?? (calendarExtra ? BookingFlowRules.FallbackCheckInTime : TimeOnly.MinValue), zone);
        var departure = RomeCalendar.ToUtc(DateOnly.FromDateTime(booking.CheckOutDate),
            booking.Property.CheckOutBy ?? (calendarExtra ? BookingFlowRules.FallbackCheckOutTime : TimeOnly.MaxValue), zone);
        // The cutoff limits new requests; one the host has already approved stays payable until its own deadline.
        if (now >= departure || (!approved && !extra.DuringStay && now >= arrival.AddHours(-extra.CutoffHours)))
            return false;

        if (extra.Calendar != GuestHostExtraCalendar.None)
        {
            var early = extra.Calendar == GuestHostExtraCalendar.EarlyCheckIn;
            var day = early ? booking.CheckInDate.AddDays(-1) : booking.CheckOutDate;
            var next = day.AddDays(1);
            if ((early && now >= arrival) ||
                await db.Bookings.Where(PropertyOccupancy.BookingTakesNightIn(booking.PropertyId, day, next))
                    .Where(CheckoutHolds.OccupiesDates(null))
                    .AnyAsync(x => x.OrgId == booking.OrgId && x.Id != booking.Id, ct) ||
                await db.CalendarBlocks.Where(PropertyOccupancy.BlockTakesNightIn(booking.PropertyId, day, next))
                    .AnyAsync(x => x.OrgId == booking.OrgId, ct))
                return false;
        }
        if (extra.Inventory is not { } inventory)
            return true;

        var occupied = await (from order in db.GuestHostExtraOrders
                              join other in db.Bookings on order.BookingId equals other.Id
                              where order.OrgId == booking.OrgId && other.OrgId == booking.OrgId && order.ExtraId == extra.Id &&
                                    order.Id != existingOrder && other.Status != BookingStatus.Cancelled && order.Status != GuestHostExtraStatus.Cancelled &&
                                    order.Status != GuestHostExtraStatus.Declined && other.CheckInDate < booking.CheckOutDate &&
                                    other.CheckOutDate > booking.CheckInDate
                              select order.Quantity).SumAsync(ct);
        return quantity <= inventory - occupied;
    }

    private IQueryable<GuestHostExtraOrder> Orders(PortalContext portal) =>
        db.GuestHostExtraOrders.Where(x => x.OrgId == portal.OrgId && x.BookingId == portal.BookingId);

    private Task<Booking?> BookingAsync(PortalContext portal, CancellationToken ct) =>
        db.Bookings.AsNoTracking().Include(x => x.Org).Include(x => x.Property)
            .SingleOrDefaultAsync(x => x.OrgId == portal.OrgId && x.Id == portal.BookingId && x.PropertyId == portal.PropertyId, ct);

    private async Task<bool> AllowsSalesAsync(PortalContext portal, CancellationToken ct)
    {
        foreach (var policy in policies)
        {
            try
            {
                if (!await policy.CanShowPaidServicesAsync(portal, ct)) return false;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Guest portal policy {Policy} failed for link {LinkId}", policy.GetType().Name, portal.LinkId);
                return false;
            }
        }
        return true;
    }

    private static bool CanSell(Booking? booking) => booking is { Org.CanTakeDirectPayments: true } &&
        GuestPortalRules.IsStayOpenToReservedData(booking.Status, booking.NoShowAt);
    private static bool IsActive(GuestHostExtraStatus status) =>
        status is not (GuestHostExtraStatus.Declined or GuestHostExtraStatus.Cancelled);
    private static decimal Price(GuestHostExtra extra, Booking booking, int quantity) => extra.Price *
        (extra.Pricing switch
        {
            GuestHostExtraPricing.PerNight => Math.Max(1, (booking.CheckOutDate - booking.CheckInDate).Days),
            GuestHostExtraPricing.PerGuest => Math.Max(1, booking.NumberOfGuests),
            GuestHostExtraPricing.PerUnit => quantity,
            _ => 1,
        });
    private static long Minor(decimal amount) => decimal.ToInt64(amount * 100);
    private static DomainConflictException Unavailable() => new("guest_host_extra_unavailable", "GuestHostExtraUnavailable");
    private Task<Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction?> LockStayAsync(Guid bookingId, CancellationToken ct) =>
        PostgresAdvisoryLocks.BeginLockedTransactionAsync(db, ct,
            (PostgresAdvisoryLocks.Scope.BookingCancellation, bookingId.ToString("N")));

    private Task<Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction?> LockAsync(Guid extraId, CancellationToken ct) =>
        PostgresAdvisoryLocks.BeginLockedTransactionAsync(db, ct,
            (PostgresAdvisoryLocks.Scope.GuestHostExtra, extraId.ToString("N")));
}
