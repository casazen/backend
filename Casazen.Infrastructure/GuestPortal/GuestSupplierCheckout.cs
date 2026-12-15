using Casazen.Core.Entities;
using Casazen.Core.Services;
using Casazen.Core.Suppliers;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Stripe;

namespace Casazen.Infrastructure.GuestPortal;

public sealed partial class GuestSupplierCheckout(AppDbContext db, TimeProvider clock, IConfiguration configuration,
    ISupplierAgendaService? agenda = null)
{
    public const string Section = "GuestPortal:SupplierStripeSandbox";
    public const int MinTotalCents = 50;
    public const string Kind = "guest_supplier_order";
    public static readonly TimeSpan Horizon = TimeSpan.FromHours(48);
    public sealed record Session(string ClientSecret, string PublishableKey, string Mode = "payment");

    public const string LiveSection = "GuestPortal:SupplierStripeLive";

    // Live and test orders belong to different platform accounts. Never fall back to simulation or use the
    // other environment's keys if activation is incomplete or both payment sections are switched on.
    private static bool Production(IConfiguration config)
    {
        var environments = new[] { config["environment"], config["ASPNETCORE_ENVIRONMENT"], config["DOTNET_ENVIRONMENT"] };
        return environments.Any(name => !string.IsNullOrWhiteSpace(name)) &&
            environments.All(name => name is null || string.Equals(name, "Production", StringComparison.OrdinalIgnoreCase));
    }

    public static bool IsLive(IConfiguration? config) =>
        config?.GetValue<bool>($"{LiveSection}:Enabled") == true && Production(config) &&
        (config["RAILWAY_ENVIRONMENT_NAME"] is not { Length: > 0 } railway || railway.Equals("production", StringComparison.OrdinalIgnoreCase)) &&
        !config.GetValue<bool>($"{Section}:Enabled") && !config.GetValue<bool>(GuestSupplierOrders.SimulationSetting) &&
        config.GetValue<bool>($"{LiveSection}:PayoutsEnabled") &&
        ValidKeys(config, LiveSection, "live");

    private static bool ValidKeys(IConfiguration config, string section, string mode) =>
        config[$"{section}:SecretKey"]?.StartsWith($"sk_{mode}_", StringComparison.Ordinal) == true &&
        config[$"{section}:PublishableKey"]?.StartsWith($"pk_{mode}_", StringComparison.Ordinal) == true &&
        config[$"{section}:WebhookSecret"]?.StartsWith("whsec_", StringComparison.Ordinal) == true;

    public static string ActiveSection(IConfiguration config) => IsLive(config) ? LiveSection : Section;

    public static bool Enabled(IConfiguration? config) =>
        config?.GetValue<bool>($"{LiveSection}:Enabled") == true ? IsLive(config) :
        config?.GetValue<bool>($"{Section}:Enabled") == true && ValidKeys(config, Section, "test");

    public static bool SimulationEnabled(IConfiguration? config) =>
        config?.GetValue<bool>(GuestSupplierOrders.SimulationSetting) == true && !Production(config) &&
        !config.GetValue<bool>($"{LiveSection}:Enabled") && !config.GetValue<bool>($"{Section}:Enabled");

    public static bool OrdersEnabled(IConfiguration? config) => Enabled(config) || SimulationEnabled(config);

    public static bool MatchesMode(GuestSupplierOrder order, IConfiguration config) =>
        Enabled(config) && order.StripeSandbox != order.StripeLive && order.StripeLive == IsLive(config);

    public static IQueryable<GuestSupplierOrder> ForMode(IQueryable<GuestSupplierOrder> orders, IConfiguration config)
    {
        var live = IsLive(config);
        var sandbox = !live && Enabled(config);
        return OrdersEnabled(config)
            ? orders.Where(o => o.StripeSandbox == sandbox && o.StripeLive == live)
            : orders.Where(o => false);
    }

    private IStripeClient? client;

    internal GuestSupplierCheckout(AppDbContext db, TimeProvider clock, IConfiguration configuration, IStripeClient testClient)
        : this(db, clock, configuration) => client = testClient;

    private PaymentIntentService Intents => new(client ??= new StripeClient(configuration[$"{ActiveSection(configuration)}:SecretKey"]));
    private DateTime Now => clock.GetUtcNow().UtcDateTime;

    public async Task<Session?> StartAsync(GuestSupplierOrder order, int total, CancellationToken ct, string? consentVersion = null)
    {
        if (!MatchesMode(order, configuration)) return null;
        if (total != order.SupplierPriceCents + order.CommissionCents) return null;
        if (agenda is not null && order.State == GuestSupplierOrderState.Quoted &&
            order.StripeExpiredHoldIntentId is null && order.CreatedAt.AddMinutes(15) <= Now)
            return null;
        if (order.StripeLive)
        {
            if (string.IsNullOrWhiteSpace(order.CustomerBillingJson)) return null;
            var destinations = db.Orgs.Where(o => o.ConnectChargesEnabled && o.ConnectPayoutsEnabled &&
                o.StripeConnectedAccountId != null && o.StripeConnectedAccountId.StartsWith("acct_"));
            if (!await destinations.AnyAsync(o => o.Id == order.SupplierOrgId, ct) ||
                order.HostOrigin && order.CommissionCents > 0 && !await destinations.AnyAsync(o => o.Id == order.HostOrgId, ct))
                return null;
        }
        if (order.StripeDeferred)
            return await StartDeferredAsync(order, total, consentVersion, ct);
        var startedAt = Now;
        // Commit the first attempt timestamp before contacting Stripe, even if the SDK succeeds and the process dies.
        await db.GuestSupplierOrders.Where(x => x.Id == order.Id && x.StripeSandbox == order.StripeSandbox && x.StripeLive == order.StripeLive && x.StripeCheckoutStartedAt == null)
            .ExecuteUpdateAsync(u => u.SetProperty(x => x.StripeCheckoutStartedAt, startedAt), ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await LockAsync(order, ct);
        if (order.StripeDeferred || order.State != GuestSupplierOrderState.Quoted || total != order.SupplierPriceCents + order.CommissionCents ||
            total < MinTotalCents || order.RequestedFor <= Now || NeedsSavedCard(order.CreatedAt, order.RequestedFor, order.ExpectedSupplierConfirmationAt))
            return null;

        PaymentIntent intent;
        if (order.StripePaymentIntentId is null)
        {
            // Stripe can forget an idempotency key after 24h. An orphaned create must never result in a second hold.
            if (order.StripeCheckoutStartedAt is not { } first || Now >= first.AddHours(23)) return null;
            intent = await Intents.CreateAsync(new PaymentIntentCreateOptions
            {
                Amount = total,
                Currency = StayCurrency.ForStripe(order.Currency),
                CaptureMethod = "manual",
                PaymentMethodTypes = ["card"],
                Metadata = new() { ["kind"] = Kind, ["orderId"] = order.Id.ToString("D") }
            }, Key(order, "create"), ct);
            if (!Matches(order, intent)) return null;
            order.StripePaymentIntentId = intent.Id;
        }
        else
        {
            intent = await ReadIntentAsync(order.StripePaymentIntentId, ct);
            if (!Matches(order, intent)) return null;
        }
        Apply(order, intent);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return intent.Status is "requires_payment_method" or "requires_confirmation" or "requires_action"
            ? new Session(intent.ClientSecret, configuration[$"{ActiveSection(configuration)}:PublishableKey"]!) : null;
    }

    public async Task<bool> ReconcileAsync(GuestSupplierOrder order, CancellationToken ct)
    {
        if (!MatchesMode(order, configuration)) return false;
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await LockAsync(order, ct);
        if (order.StripeDeferred)
        {
            if (!await RefreshDeferredAsync(order, ct)) return false;
            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
            return true;
        }
        if (order.StripePaymentIntentId is null) return false;
        var intent = await ReadIntentAsync(order.StripePaymentIntentId, ct);
        if (!Matches(order, intent)) return false;
        ReadCaptureDeadline(order, intent);
        if (intent.Status == "requires_capture" && (order.RequestedFor <= Now || order.StripeCaptureBefore <= Now))
            intent = await ChangeAsync(order, capture: false, ct);
        if (intent.Status == "canceled" && order.RequestedFor > Now && order.State is GuestSupplierOrderState.Quoted or GuestSupplierOrderState.Authorized)
        {
            RecoverExpiredHold(order);
            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
            return true;
        }
        if (!Matches(order, intent)) return false;
        Apply(order, intent);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return true;
    }

    public async Task<bool> SupplierActionAsync(GuestSupplierOrder order, string action, CancellationToken ct)
    {
        if (!MatchesMode(order, configuration) || action is not ("accept" or "decline")) return false;
        var checkCapacity = action == "accept" && order.State != GuestSupplierOrderState.Accepted && agenda is not null;
        if (checkCapacity)
            await agenda!.RefreshForReservationAsync(order.SupplierOrgId, ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await LockAsync(order, ct);
        if (checkCapacity && order.State is GuestSupplierOrderState.Quoted or GuestSupplierOrderState.Authorized or GuestSupplierOrderState.CardSaved)
        {
            await PostgresAdvisoryLocks.BeginLockedTransactionAsync(db, ct, CalendarSyncService.AvailabilityLock(order.SupplierOrgId));
            var end = order.ScheduledEndUtc ?? order.RequestedFor.AddHours(1);
            var input = await agenda!.BuildPlanningInputAsync(order.SupplierOrgId, RomeCalendar.DateInRome(order.RequestedFor),
                RomeCalendar.DateInRome(end.AddTicks(-1)), order.Id, ct);
            if (!SupplierSlotPlanner.CanFit(input, order.RequestedFor, end))
                return false;
        }
        if (order.StripeDeferred)
        {
            if (!await PrepareSupplierDecisionAsync(order, action, ct)) return false;
            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
            if (action == "accept" && order.State == GuestSupplierOrderState.PaymentProcessing)
            {
                await transaction.DisposeAsync();
                return await ReconcileAsync(order, ct);
            }
            return true;
        }
        var target = action == "accept" ? GuestSupplierOrderState.Accepted : GuestSupplierOrderState.Declined;
        if (order.State == target) return true;
        if (order.State is not (GuestSupplierOrderState.Quoted or GuestSupplierOrderState.Authorized)) return false;
        if (order.StripePaymentIntentId is null)
        {
            if (action != "decline") return false;
            order.State = GuestSupplierOrderState.Declined;
        }
        else
        {
            var intent = await ReadIntentAsync(order.StripePaymentIntentId, ct);
            if (!Matches(order, intent)) return false;
            ReadCaptureDeadline(order, intent);
            if (action == "accept" && order.RequestedFor > Now && (intent.Status == "canceled" ||
                intent.Status == "requires_capture" && order.StripeCaptureBefore <= Now))
            {
                if (intent.Status != "canceled") intent = await ChangeAsync(order, capture: false, ct);
                if (!Matches(order, intent) || intent.Status != "canceled") return false;
                RecoverExpiredHold(order);
                await db.SaveChangesAsync(ct);
                await transaction.CommitAsync(ct);
                return false;
            }
            if (action == "decline" && intent.Status is not ("canceled" or "succeeded") ||
                intent.Status == "requires_capture" && order.RequestedFor <= Now)
                intent = await ChangeAsync(order, capture: false, ct);
            else if (action == "accept" && intent.Status == "requires_capture" && intent.AmountCapturable == intent.Amount)
                intent = await ChangeAsync(order, capture: true, ct);
            if (!Matches(order, intent)) return false;
            if (action == "accept" && intent.Status == "canceled" && order.RequestedFor > Now)
                RecoverExpiredHold(order);
            else
                Apply(order, intent);
        }
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return order.State == target;
    }

    private async Task LockAsync(GuestSupplierOrder order, CancellationToken ct)
    {
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT 1 FROM \"GuestSupplierOrders\" WHERE \"Id\" = {order.Id} FOR UPDATE", ct);
        await db.Entry(order).ReloadAsync(ct);
    }

    private async Task<PaymentIntent> ChangeAsync(GuestSupplierOrder order, bool capture, CancellationToken ct)
    {
        try
        {
            return capture
                ? await Intents.CaptureAsync(order.StripePaymentIntentId!, null, Key(order, "capture"), ct)
                : await Intents.CancelAsync(order.StripePaymentIntentId!, null, Key(order, "cancel"), ct);
        }
        catch (StripeException ex) when (ex.StripeError?.Code is "payment_intent_unexpected_state" or "charge_expired_for_capture")
        {
            return await Intents.GetAsync(order.StripePaymentIntentId!, cancellationToken: ct);
        }
    }

    private static RequestOptions Key(GuestSupplierOrder order, string action) =>
        new() { IdempotencyKey = $"guest-supplier:{order.Id:D}:{action}" };

    internal static bool Matches(GuestSupplierOrder order, PaymentIntent intent) =>
        order.StripeSandbox != order.StripeLive && order.StripeLive == intent.Livemode && !string.IsNullOrEmpty(intent.Id) &&
        intent.TransferData is null && intent.ApplicationFeeAmount is null && string.IsNullOrEmpty(intent.OnBehalfOfId) &&
        (order.StripePaymentIntentId is null || intent.Id == order.StripePaymentIntentId) &&
        intent.Metadata?.GetValueOrDefault("kind") == Kind && intent.Metadata.GetValueOrDefault("orderId") == order.Id.ToString("D") &&
        (order.StripeDeferred
            ? intent.CaptureMethod == "automatic" && order.StripeCustomerId is not null && intent.CustomerId == order.StripeCustomerId
            : intent.CaptureMethod == "manual") && intent.Currency == StayCurrency.ForStripe(order.Currency) && intent.Amount == order.SupplierPriceCents + order.CommissionCents;

    internal static void Apply(GuestSupplierOrder order, PaymentIntent intent)
    {
        if (order.State is not (GuestSupplierOrderState.Quoted or GuestSupplierOrderState.Authorized)) return;
        if (intent.Status == "requires_capture" && intent.AmountCapturable == intent.Amount)
            order.State = GuestSupplierOrderState.Authorized;
        else if (intent.Status == "succeeded" && intent.AmountReceived == intent.Amount)
            order.State = GuestSupplierOrderState.Accepted;
        else if (intent.Status == "canceled")
            order.State = GuestSupplierOrderState.Declined;
    }
}
