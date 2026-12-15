using Casazen.Infrastructure.GuestPortal;
using Stripe;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Events;
using Casazen.Core.OrgTeam;
using Casazen.Core.Repositories;
using Casazen.Core.Services;
using Casazen.Core.Suppliers;
using Casazen.Core.Options;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Events;
using Casazen.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using PlanTier = Casazen.Core.Entities.Enums.PlanTier;

namespace Casazen.Infrastructure.External;

public class StripeWebhookHandler(
    IPaymentRepository paymentRepository,
    IBookingRepository bookingRepository,
    IConnectOnboardingService connectOnboardingService,
    AppDbContext dbContext,
    IStripeBillingService stripeBillingService,
    IEntitlementService entitlementService,
    IPlatformInvoiceService platformInvoices,
    IRentBillingService rentBillingService,
    IPaymentRefundService paymentRefundService,
    CheckoutPaymentSettlementService checkoutPayments,
    DeferredChargeService deferredCharges,
    ISupplierPaymentWebhookService supplierPayments,
    ILogger<StripeWebhookHandler> logger,
    IActivityLog? activityLog = null,
    ConcordatoFacilePaymentHandler? concordatoFacilePayments = null,
    IConcordatoFacileGiftService? concordatoFacileGiftService = null,
    IOptions<ConcordatoFacileOptions>? concordatoFacileOptions = null,
    ISupplierShowcaseContentService? showcaseContent = null,
    IShowcaseBookingService? showcaseBookings = null,
    IServiceRequestOfferCompletion? offerCompletion = null,
    IDomainEventRecorder? domainEvents = null,
    IBankLinkService? bankLinks = null,
    ITouristTaxCollectionService? touristTaxCollection = null,
    Microsoft.Extensions.Configuration.IConfiguration? commercialConfiguration = null,
    GuestHostExtraService? hostExtras = null,
    IOrgAiCredit? aiCredit = null,
    OnSiteCardGuarantee? onSiteCards = null,
    IStripeSubscriptionSnapshotReader? subscriptionSnapshots = null,
    WorkspaceSdiBillingService? workspaceSdi = null)
{
    private const string DirectBookingKind = "direct-booking";

    // ConcordatoFacile one-time payment (ADR-005). Optional like the activity log, so that the existing tests keep building the
    // handler as they always did; the container always provides it.
    private ConcordatoFacilePaymentHandler CfPayments =>
        concordatoFacilePayments ??= new ConcordatoFacilePaymentHandler(dbContext, NullLogger<ConcordatoFacilePaymentHandler>.Instance);

    private OpenapiRegistrationPaymentHandler OpenapiPayments =>
        openapiRegistrationPayments ??= new OpenapiRegistrationPaymentHandler(dbContext, NullLogger<OpenapiRegistrationPaymentHandler>.Instance);

    private OpenapiRegistrationPaymentHandler? openapiRegistrationPayments;

    public Task HandleEventAsync(Event stripeEvent) =>
        HandleEventAsync(stripeEvent, WebhookSource.Platform);

    /// <summary>
    /// Applies one Stripe event exactly once, for the platform and the Connect endpoint alike (A1-09, A3-03).
    /// On PostgreSQL the claim of <see cref="Event.Id"/> (insert into <c>ProcessedStripeEvents</c>, primary key)
    /// and the business updates share one transaction:
    /// <list type="bullet">
    ///   <item>a duplicate delivered later finds the committed claim and is skipped;</item>
    ///   <item>a duplicate processed in parallel blocks on the uncommitted claim, then gets a unique violation
    ///   (skipped) when the first worker commits, or claims the event itself when the first worker rolls back;</item>
    ///   <item>a failure rolls back the claim with every partial update and is rethrown, so the Hangfire retry
    ///   or a new delivery from Stripe processes the event again.</item>
    /// </list>
    /// The signature was verified by <c>WebhooksController</c> before the event was queued.
    /// </summary>
    public async Task HandleEventAsync(Event stripeEvent, WebhookSource source)
    {
        await using var eventTransaction = await BeginEventTransactionAsync();

        var cfPayment = stripeEvent.Type == "payment_intent.succeeded"
            && IsConcordatoFacilePayment(stripeEvent.Data.Object as PaymentIntent);
        var cfRefund = stripeEvent.Type == "charge.refunded"
            && await IsConcordatoFacileRefundAsync(stripeEvent.Data.Object as Charge);
        var cfPaymentEnded = stripeEvent.Type is "payment_intent.payment_failed" or "payment_intent.canceled"
            && IsConcordatoFacilePayment(stripeEvent.Data.Object as PaymentIntent);

        if (!await TryClaimEventAsync(stripeEvent, cfPayment || cfRefund || cfPaymentEnded ? WebhookSource.ConcordatoFacile : source))
        {
            if (eventTransaction is not null)
                await eventTransaction.RollbackAsync();

            logger.LogInformation(
                "Skipping duplicate Stripe event {EventId} ({EventType}, source={Source})",
                stripeEvent.Id,
                stripeEvent.Type,
                source);
            return;
        }

        IReadOnlyList<Guid> succeededRefunds = [];
        CheckoutPaymentSettlement? checkoutSettlement = null;
        OnSiteCardGuarantee.Verified? verifiedCard = null;
        DeferredChargeNotice? deferredChargeNotice = null;
        RentPaymentNotice? rentNotice = null;
        // Platform invoice paid (PL-13): submitted to the configured SDI provider once the event is committed.
        Guid? sdiSubmission = null;
        IReadOnlyList<ServicePaymentNotice> servicePaymentNotices = [];
        ShowcaseHoldCompletion? holdCompletion = null;
        Guid? readySupplierOrgId = null;
        TouristTaxPaidNotice? touristTaxPaid = null;
        try
        {
            switch (stripeEvent.Type)
            {
                case "mandate.updated" when source == WebhookSource.Platform && string.IsNullOrWhiteSpace(stripeEvent.Account)
                    && stripeEvent.Data.Object is Mandate { Status: "inactive" }:
                    var mandate = (Mandate)stripeEvent.Data.Object;
                    var affected = await dbContext.RentSchedules.Where(s => s.MandateReference == mandate.Id).ToListAsync();
                    foreach (var schedule in affected.OrderBy(s => s.LeaseContractId))
                    {
                        await PostgresAdvisoryLocks.BeginLockedTransactionAsync(dbContext, CancellationToken.None,
                            (PostgresAdvisoryLocks.Scope.RentLease, schedule.LeaseContractId.ToString("N")));
                        await dbContext.Entry(schedule).ReloadAsync();
                        if (schedule.MandateReference != mandate.Id) continue;
                        schedule.SepaAutomaticEnabled = false;
                        schedule.SepaAutomaticFrom = null;
                        schedule.SepaAuthorizedAt = null;
                        schedule.SepaPaymentMethodId = null;
                        schedule.SepaSetupIntentId = null;
                        schedule.SepaCustomerId = null;
                        schedule.MandateReference = null;
                        schedule.SepaSetupGeneration++;
                    }
                    await dbContext.SaveChangesAsync();
                    break;
                case "payment_intent.succeeded" when IsDeferredCharge(stripeEvent.Data.Object as PaymentIntent):
                case "payment_intent.processing" when IsDeferredCharge(stripeEvent.Data.Object as PaymentIntent):
                case "payment_intent.payment_failed" when IsDeferredCharge(stripeEvent.Data.Object as PaymentIntent):
                case "payment_intent.canceled" when IsDeferredCharge(stripeEvent.Data.Object as PaymentIntent):
                    (checkoutSettlement, deferredChargeNotice) = await HandleDeferredChargeAsync(
                        (PaymentIntent)stripeEvent.Data.Object, stripeEvent.Type, source, stripeEvent.Account);
                    break;
                case "payment_intent.succeeded" when IsRentCharge(stripeEvent.Data.Object as PaymentIntent):
                case "payment_intent.processing" when IsRentCharge(stripeEvent.Data.Object as PaymentIntent):
                case "payment_intent.payment_failed" when IsRentCharge(stripeEvent.Data.Object as PaymentIntent):
                case "payment_intent.canceled" when IsRentCharge(stripeEvent.Data.Object as PaymentIntent):
                    rentNotice = await HandleRentChargeAsync(
                        (PaymentIntent)stripeEvent.Data.Object, stripeEvent.Type, source, stripeEvent.Account);
                    break;
                case "payment_intent.succeeded" or "payment_intent.amount_capturable_updated" or "payment_intent.canceled"
                    when stripeEvent.Account is { Length: > 0 } extraAccount && stripeEvent.Data.Object is PaymentIntent extraIntent
                    && extraIntent.Metadata?.GetValueOrDefault("kind") == "guest-host-extra":
                    await (hostExtras ?? throw new InvalidOperationException("Host extra settlement is unavailable."))
                        .ObserveAsync(extraIntent, extraAccount, CancellationToken.None);
                    break;
                case "payment_intent.succeeded" when IsTouristTax(stripeEvent.Data.Object as PaymentIntent):
                    touristTaxPaid = await HandleTouristTaxPaymentAsync((PaymentIntent)stripeEvent.Data.Object, stripeEvent);
                    break;
                case "payment_intent.processing" when IsTouristTax(stripeEvent.Data.Object as PaymentIntent):
                case "payment_intent.payment_failed" when IsTouristTax(stripeEvent.Data.Object as PaymentIntent):
                case "payment_intent.canceled" when IsTouristTax(stripeEvent.Data.Object as PaymentIntent):
                    logger.LogInformation(
                        "Tourist tax payment intent {PaymentIntentId}: {EventType} (source={Source}, account={AccountId}), nothing to record",
                        ((PaymentIntent)stripeEvent.Data.Object).Id,
                        stripeEvent.Type,
                        source,
                        stripeEvent.Account ?? "none");
                    break;
                case "payment_intent.succeeded" when IsBankLink(stripeEvent.Data.Object as PaymentIntent):
                case "payment_intent.processing" when IsBankLink(stripeEvent.Data.Object as PaymentIntent):
                case "payment_intent.payment_failed" when IsBankLink(stripeEvent.Data.Object as PaymentIntent):
                case "payment_intent.canceled" when IsBankLink(stripeEvent.Data.Object as PaymentIntent):
                    rentNotice = await HandleBankLinkAsync((PaymentIntent)stripeEvent.Data.Object, stripeEvent.Type);
                    break;
                case "payment_intent.succeeded" when cfPayment:
                    await CfPayments.HandlePaymentIntentSucceededAsync((PaymentIntent)stripeEvent.Data.Object, stripeEvent.Created);
                    break;
                case "payment_intent.payment_failed" when cfPaymentEnded:
                case "payment_intent.canceled" when cfPaymentEnded:
                    await CfPayments.HandlePaymentNotCompletedAsync((PaymentIntent)stripeEvent.Data.Object, stripeEvent.Type);
                    break;
                case "payment_intent.succeeded" when source == WebhookSource.Platform
                    && OpenapiRegistrationPaymentHandler.IsPayment(stripeEvent.Data.Object as PaymentIntent):
                    await OpenapiPayments.HandlePaymentIntentSucceededAsync(
                        (PaymentIntent)stripeEvent.Data.Object, WebhookSource.Platform, stripeEvent.Created);
                    break;
                // The payment of a supplier's service (SP-15b, kind = service-charge): BEFORE the generic payment_intent.succeeded
                // below, like the rent. Otherwise the event would be "processed" with no effect on the Connect endpoint (the generic
                // handler drops every kind but direct-booking) or, on the platform endpoint, handed to the booking settlement.
                case "payment_intent.succeeded" when IsServiceCharge(stripeEvent.Data.Object as PaymentIntent):
                case "payment_intent.processing" when IsServiceCharge(stripeEvent.Data.Object as PaymentIntent):
                case "payment_intent.payment_failed" when IsServiceCharge(stripeEvent.Data.Object as PaymentIntent):
                case "payment_intent.canceled" when IsServiceCharge(stripeEvent.Data.Object as PaymentIntent):
                case "payment_intent.amount_capturable_updated" when IsServiceCharge(stripeEvent.Data.Object as PaymentIntent):
                    (servicePaymentNotices, holdCompletion) = await HandleServiceChargeAsync(
                        stripeEvent, (PaymentIntent)stripeEvent.Data.Object, source);
                    break;
                // SP-15c-a: the charge side of the same events. The PaymentIntent events carry the same facts; these are handled as the
                // PaymentIntent event they accompany, so a missed one is made good by the other (idempotent).
                case "charge.captured" when IsServiceChargeOf(stripeEvent.Data.Object as Charge):
                case "charge.expired" when IsServiceChargeOf(stripeEvent.Data.Object as Charge):
                    servicePaymentNotices = await HandleServiceChargeEventAsync(stripeEvent, (Charge)stripeEvent.Data.Object);
                    break;
                case "transfer.created":
                case "transfer.reversed":
                    servicePaymentNotices = await HandleServiceTransferAsync(stripeEvent);
                    break;
                case "payment_intent.succeeded":
                    checkoutSettlement = await HandlePaymentSucceededAsync(
                        stripeEvent.Data.Object as PaymentIntent, source, stripeEvent.Account);
                    break;
                case "payment_intent.payment_failed":
                case "payment_intent.canceled":
                    await HandlePaymentFailedAsync(stripeEvent.Data.Object as PaymentIntent, source, stripeEvent.Type);
                    break;
                case "setup_intent.succeeded":
                    if (source == WebhookSource.Connected && stripeEvent.Data.Object is SetupIntent setup)
                    {
                        if (setup.Metadata?.GetValueOrDefault("kind") == OnSiteCardGuarantee.Kind && onSiteCards != null)
                            verifiedCard = await onSiteCards.VerifyAsync(setup, stripeEvent.Account);
                        else
                            checkoutSettlement = await HandleSetupIntentSucceededAsync(setup);
                    }
                    break;
                case "charge.refunded" when source == WebhookSource.Platform && string.IsNullOrEmpty(stripeEvent.Account)
                    && stripeEvent.Data.Object is Charge sdiCharge && sdiCharge.Metadata?.ContainsKey(WorkspaceSdiBillingService.OrderKey) == true:
                    if (workspaceSdi != null) await workspaceSdi.HandleRefundAsync(sdiCharge, CancellationToken.None);
                    break;
                case "charge.refunded":
                    {
                        var charge = stripeEvent.Data.Object as Charge;
                        var serviceRefund = await HandleServiceChargeRefundedAsync(charge, stripeEvent.Account);
                        if (serviceRefund is { Handled: true })
                            servicePaymentNotices = serviceRefund.Notices;
                        else if (cfRefund)
                            await CfPayments.HandleRefundAsync(charge!);
                        else if (await HandleTouristTaxRefundAsync(charge, stripeEvent.Account))
                            logger.LogInformation("Charge {ChargeId} refunded: a tourist tax paid online (E25/F01/US01/T01)", charge!.Id);
                        else
                            succeededRefunds = await HandleChargeRefundedAsync(charge, source, stripeEvent.Account);
                        break;
                    }
                case "refund.created":
                case "refund.updated":
                case "refund.failed":
                case "charge.refund.updated":
                    {
                        var serviceRefund = await HandleServiceRefundChangedAsync(stripeEvent.Data.Object as Refund, stripeEvent.Account);
                        if (serviceRefund is { Handled: true })
                            servicePaymentNotices = serviceRefund.Notices;
                        else
                            succeededRefunds = await HandleRefundChangedAsync(stripeEvent.Data.Object as Refund, source, stripeEvent.Account);
                        break;
                    }
                case "charge.dispute.created":
                case "charge.dispute.updated":
                case "charge.dispute.closed":
                case "charge.dispute.funds_withdrawn":
                case "charge.dispute.funds_reinstated":
                    {
                        // A dispute on a supplier's service payment: error in the log and an email to the admins (SP-15b); since SP-15c-a
                        // it is also recorded on the payment, and the platform endpoint reports the ones on the money CasaZen holds.
                        // Disputes of other payments are not handled here, as before.
                        var dispute = await HandleServiceDisputeAsync(stripeEvent);
                        if (dispute is { Handled: true })
                            servicePaymentNotices = dispute.Notices;
                        else
                            logger.LogInformation("Unhandled Stripe event: {EventType} (source={Source})", stripeEvent.Type, source);
                        break;
                    }
                case "account.updated":
                    if (source == WebhookSource.Connected)
                        readySupplierOrgId = await HandleAccountUpdatedAsync(stripeEvent.Data.Object as Account);
                    break;
                case "checkout.session.completed" or "checkout.session.async_payment_succeeded"
                    when source == WebhookSource.Platform && string.IsNullOrEmpty(stripeEvent.Account) && stripeEvent.Data.Object is Stripe.Checkout.Session sdiTopUp
                    && sdiTopUp.Metadata?.ContainsKey(SdiDocumentQuota.TopUpKey) == true:
                    await SdiDocumentQuota.ApplyTopUpAsync(dbContext, sdiTopUp, CancellationToken.None);
                    break;
                case "checkout.session.completed" or "checkout.session.async_payment_succeeded"
                    or "checkout.session.expired" or "checkout.session.async_payment_failed"
                    when source == WebhookSource.Platform && string.IsNullOrEmpty(stripeEvent.Account)
                    && stripeEvent.Data.Object is Stripe.Checkout.Session sdiCheckout
                    && sdiCheckout.Metadata?.ContainsKey(WorkspaceSdiBillingService.OrderKey) == true:
                    if (workspaceSdi != null)
                        await workspaceSdi.HandleCheckoutAsync(sdiCheckout, stripeEvent.Type == "checkout.session.async_payment_failed", CancellationToken.None);
                    break;
                case "checkout.session.completed" or "checkout.session.async_payment_succeeded"
                    when source == WebhookSource.Platform && stripeEvent.Data.Object is Stripe.Checkout.Session topUp
                    && topUp.Metadata?.ContainsKey(StripeBillingService.AiCreditTopUpMetadataKey) == true:
                    await HandleAiCreditTopUpAsync(topUp);
                    break;
                case "customer.subscription.created":
                case "customer.subscription.updated":
                case "customer.subscription.pending_update_applied":
                case "customer.subscription.pending_update_expired":
                case "customer.subscription.deleted":
                    if (source == WebhookSource.Platform && string.IsNullOrEmpty(stripeEvent.Account))
                        await HandleSubscriptionChangedAsync(stripeEvent.Data.Object as Subscription, stripeEvent.Type, stripeEvent.Id);
                    break;
                case "invoice.paid":
                    if (source == WebhookSource.Platform && string.IsNullOrEmpty(stripeEvent.Account))
                        sdiSubmission = await HandleInvoicePaidAsync(stripeEvent.Data.Object as Invoice, stripeEvent.Id);
                    break;
                case "invoice.payment_failed":
                    if (source == WebhookSource.Platform && string.IsNullOrEmpty(stripeEvent.Account))
                        await HandleInvoicePaymentFailedAsync(stripeEvent.Data.Object as Invoice, stripeEvent.Id);
                    break;
                default:
                    logger.LogInformation("Unhandled Stripe event: {EventType} (source={Source})", stripeEvent.Type, source);
                    break;
            }

            if (eventTransaction is not null)
                await eventTransaction.CommitAsync();
        }
        catch (Exception ex)
        {
            if (eventTransaction is not null)
            {
                await eventTransaction.RollbackAsync();
                dbContext.ChangeTracker.Clear();
            }
            else
            {
                await RemoveClaimedEventAsync(stripeEvent.Id);
            }

            logger.LogError(
                ex,
                "Error handling Stripe event {EventId} ({EventType}, source={Source}): claim released for the retry",
                stripeEvent.Id,
                stripeEvent.Type,
                source);
            throw;
        }

        foreach (var refundId in succeededRefunds)
            await paymentRefundService.NotifyGuestAsync(refundId);

        if (verifiedCard != null)
            await onSiteCards!.NotifyAsync(verifiedCard);

        if (checkoutSettlement is not null)
            await checkoutPayments.CompleteAsync(checkoutSettlement);

        if (deferredChargeNotice is not null)
            await deferredCharges.CompleteAsync(deferredChargeNotice);

        if (rentNotice is not null)
            await rentBillingService.CompleteAsync(rentNotice);

        if (sdiSubmission is { } platformInvoiceId)
            await platformInvoices.SubmitToSdiAsync(platformInvoiceId);

        if (servicePaymentNotices.Count > 0)
            await supplierPayments.CompleteAsync(servicePaymentNotices);

        if (holdCompletion is not null && showcaseBookings is not null)
            await showcaseBookings.CompleteHoldAuthorizationAsync(holdCompletion);

        // The card of an offer a customer accepted on a request on measure was blocked and the event is committed (SP-10b-b): the request is taken
        // now, under the supplier's calendar lock, the card charged before it changes state. It never throws: what cannot be done is logged and the
        // customer told; the customer's next acceptance finds the card and takes the request.
        if (offerCompletion is not null)
        {
            foreach (var notice in servicePaymentNotices.Where(n => n.Kind == ServicePaymentNoticeKind.OfferBlocked && n.RequestId is not null))
                await offerCompletion.CompleteOfferAcceptanceAsync(notice.RequestId!.Value);
        }

        if (readySupplierOrgId is { } supplierOrgId)
            supplierPayments.ScheduleSendPendingRequests(supplierOrgId);

        if (touristTaxPaid is not null && touristTaxCollection is not null)
            await touristTaxCollection.CompletePaidAsync(touristTaxPaid);
    }

    private async Task<IDbContextTransaction?> BeginEventTransactionAsync()
    {
        if (!dbContext.Database.IsRelational())
            return null;

        return await dbContext.Database.BeginTransactionAsync();
    }

    // Returns false if the event was already processed/claimed by another worker; true if claimed.
    // Production relational providers keep this insert uncommitted until business logic succeeds.
    // Events with no Id (e.g. synthetic test events) are always processed and not tracked.
    private async Task<bool> TryClaimEventAsync(Event stripeEvent, WebhookSource source)
    {
        if (string.IsNullOrEmpty(stripeEvent.Id))
            return true;

        if (await dbContext.ProcessedStripeEvents
                .AsNoTracking()
                .AnyAsync(e => e.EventId == stripeEvent.Id))
            return false;

        dbContext.ProcessedStripeEvents.Add(new ProcessedStripeEvent
        {
            EventId = stripeEvent.Id,
            EventType = stripeEvent.Type,
            Source = source,
            ProcessedAt = DateTime.UtcNow,
        });

        try
        {
            await dbContext.SaveChangesAsync();
            return true;
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            dbContext.ChangeTracker.Clear();
            return false;
        }
    }

    private async Task RemoveClaimedEventAsync(string? eventId)
    {
        if (string.IsNullOrEmpty(eventId))
            return;

        var processed = await dbContext.ProcessedStripeEvents.FindAsync(eventId);
        if (processed is null)
            return;

        dbContext.ProcessedStripeEvents.Remove(processed);
        await dbContext.SaveChangesAsync();
    }

    private async Task HandleSubscriptionChangedAsync(Subscription? subscription, string eventType, string eventId)
    {
        if (subscription is null)
            return;

        var org = await ResolveOrgForSubscriptionAsync(subscription);
        if (org is null)
        {
            logger.LogError("No org resolved for subscription {SubscriptionId} (event {EventId})", subscription.Id, eventId);
            return;
        }

        await ApplySubscriptionAsync(org, subscription.Id, eventType, eventId, subscription);
    }

    private async Task ApplySubscriptionAsync(Org org, string subscriptionId, string eventType, string eventId, Subscription? eventSnapshot = null)
    {
        // Hangfire may run two deliveries in either order. Read Stripe's applied items under the
        // same workspace lock used by checkout. Pending updates never appear in those items.
        await PostgresAdvisoryLocks.BeginLockedTransactionAsync(dbContext, CancellationToken.None,
            (PostgresAdvisoryLocks.Scope.OrgBillingCheckout, org.Id.ToString("N")));
        await dbContext.Entry(org).ReloadAsync();
        var subscription = subscriptionSnapshots is null
            ? eventSnapshot ?? throw new InvalidOperationException("A subscription snapshot is required.")
            : await subscriptionSnapshots.GetSubscriptionAsync(subscriptionId);

        if (subscription.Id != subscriptionId ||
            (!string.IsNullOrWhiteSpace(org.StripeCustomerId) && org.StripeCustomerId != subscription.CustomerId))
        {
            logger.LogWarning("Ignoring mismatched subscription {SubscriptionId} for org {OrgId}", subscription.Id, org.Id);
            return;
        }

        if (workspaceSdi != null && await workspaceSdi.HandleSubscriptionAsync(org.Id, subscription, CancellationToken.None) ||
            subscription.Metadata?.ContainsKey(WorkspaceSdiBillingService.OrderKey) == true ||
            eventSnapshot?.Metadata?.ContainsKey(WorkspaceSdiBillingService.OrderKey) == true)
            return;

        var status = eventType == "customer.subscription.deleted"
            ? SubscriptionStatus.Canceled
            : BillingSubscriptionPolicy.MapStripeStatus(subscription.Status);

        if (IsOutdatedSubscriptionEvent(org, subscription.Id, status, eventId))
            return;

        if (!string.Equals(org.SubscriptionId, subscription.Id, StringComparison.Ordinal))
        {
            org.PastDueSince = null;
            ClearCommercialAccess(org);
        }

        var previouslyConfirmed = CommercialEntitlements.HasConfirmedPlan(org);
        org.SubscriptionId = subscription.Id;
        org.SubscriptionStatus = status;
        org.CurrentPeriodEnd = subscription.Items?.Data?.FirstOrDefault()?.CurrentPeriodEnd;

        if (status is SubscriptionStatus.Active or SubscriptionStatus.Trialing)
            org.PastDueSince = null;
        else if (status == SubscriptionStatus.PastDue && org.PastDueSince is null)
            org.PastDueSince = DateTime.UtcNow;

        // A1-11: the tier of the price is granted only once Stripe reports the subscription active or trialing. An
        // incomplete (first payment not succeeded), unpaid or paused subscription never sets the tier it has not
        // paid for; past due keeps the tier already paid (grace period, see EntitlementService).
        var baseItems = subscription.Items?.Data?.Where(i => stripeBillingService.MapPriceIdToTier(i.Price?.Id).HasValue).ToArray();
        var baseItem = baseItems is { Length: 1 } ? baseItems[0] : null;
        var tier = stripeBillingService.MapPriceIdToTier(baseItem?.Price?.Id);
        var inGrace = status == SubscriptionStatus.PastDue && previouslyConfirmed;
        if (org.OrgType == OrgType.Supplier)
        {
            // The supplier fiscal-only Checkout has its own recurring price and no host plan item.
            ClearCommercialAccess(org);
            if (commercialConfiguration is not null && !SupplierPlanService.Apply(org, subscription, commercialConfiguration) &&
                org.CommercialSignupJson is null &&
                status is SubscriptionStatus.Active or SubscriptionStatus.Trialing &&
                !string.IsNullOrEmpty(org.StripeCustomerId) && subscription.CustomerId == org.StripeCustomerId &&
                subscription.Items is { HasMore: false, Data: [{ Quantity: 1 } item] } && item.Price?.Id is { } fiscalPrice &&
                LicensedAddonPrices.Matches(commercialConfiguration, CommercialAddon.Fiscal, org.PlanTier, fiscalPrice) &&
                subscription.Metadata?.GetValueOrDefault("commercialConfiguration") == FiscalAddonService.StandaloneKey(fiscalPrice))
            {
                org.CommercialPaymentConfirmed = true;
                org.CommercialPaidAddonsJson = System.Text.Json.JsonSerializer.Serialize(new[] { CommercialAddon.Fiscal });
            }
        }
        else if (status is SubscriptionStatus.Active or SubscriptionStatus.Trialing || inGrace)
        {
            var commercial = CommercialSignup.Read(org.CommercialSignupJson);
            var base31 = org.CommercialCatalog == CommercialCatalogs.Base31;
            var contract = base31 && commercialConfiguration is not null
                ? Base31StripePricing.Read(commercialConfiguration, org, subscription) : null;
            if (base31) tier = contract?.Tier;
            if (!tier.HasValue || (!base31 && (baseItem is null || subscription.Metadata?.ContainsKey(Base31StripePricing.CatalogKey) == true)) ||
                (commercial is not null && subscription.Metadata?.GetValueOrDefault("commercialConfiguration") != commercial.Fingerprint))
            {
                logger.LogWarning("Subscription {SubscriptionId} (event {EventId}) has no matching base plan or checkout configuration",
                    subscription.Id, eventId);
                ClearCommercialAccess(org);
            }
            else
            {
                if (org.PlanTier != tier.Value && (!inGrace || PlanCatalog.Rank(tier.Value) < PlanCatalog.Rank(org.PlanTier)))
                {
                    activityLog?.Record(OrgActivity.Of(
                        org.Id,
                        OrgActivityType.PlanChanged,
                        actorUserId: null,
                        org.Id.ToString(),
                        (OrgActivityDetailKeys.FromTier, org.PlanTier.ToString()),
                        (OrgActivityDetailKeys.ToTier, tier.Value.ToString()),
                        (OrgActivityDetailKeys.Source, PlanChangeSource.Subscription.Code())));
                    org.PlanTier = tier.Value;
                }

                if (contract is not null)
                    ApplyBase31Items(org, contract, inGrace);
                else if (commercialConfiguration is not null && baseItem is not null)
                    await ApplyCommercialItemsAsync(org, subscription, baseItem, tier.Value, inGrace, commercialConfiguration);
            }
        }
        else
            ClearCommercialAccess(org);

        if (!string.IsNullOrWhiteSpace(subscription.CustomerId))
            org.StripeCustomerId ??= subscription.CustomerId;

        if (status == SubscriptionStatus.Canceled && subscription.Metadata?.GetValueOrDefault(AgencyUsagePricing.MetadataKey) == AgencyUsagePricing.Version)
        {
            var ended = subscription.EndedAt ?? DateTime.UtcNow;
            await dbContext.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE "AgencyUsageContracts" SET "EndedAt" = {ended} WHERE "SubscriptionId" = {subscription.Id} AND "EndedAt" IS NULL
                """);
        }
        org.UpdatedAt = DateTime.UtcNow;
        await dbContext.SaveChangesAsync();
        await entitlementService.SyncFromSubscriptionAsync(org.Id);

        // The creation event may precede the first successful payment. Assign the one-time gift on confirmation.
        if (concordatoFacileGiftService is not null && org.CommercialPaymentConfirmed &&
            status is SubscriptionStatus.Active or SubscriptionStatus.Trialing &&
            (!previouslyConfirmed || eventType == "customer.subscription.created") &&
            baseItem?.Price.Id is string priceId && IsBiennialSubscriptionPrice(priceId))
            await concordatoFacileGiftService.GrantGiftAsync(org.Id, subscription.Id);
    }

    private static void ApplyBase31Items(Org org, Base31StripePricing.Contract contract, bool inGrace)
    {
        var purchased = new HashSet<string>(StringComparer.Ordinal);
        if (contract.Ai is not null) purchased.Add(CommercialAddon.Ai);
        if (contract.Sdi is not null) purchased.Add(CommercialAddon.Sdi);
        var properties = contract.Properties;
        var vats = (int)(contract.Sdi?.Quantity ?? 0);
        if (inGrace)
        {
            purchased.IntersectWith(CommercialEntitlements.ReadPaidModules(org.CommercialPaidAddonsJson));
            properties = Math.Min(org.CommercialRoomAllowance, properties);
            vats = Math.Min(org.CommercialVatAllowance, vats);
        }
        org.CommercialRoomAllowance = properties;
        org.CommercialVatAllowance = purchased.Contains(CommercialAddon.Sdi) ? vats : 0;
        org.CommercialPaidAddonsJson = System.Text.Json.JsonSerializer.Serialize(purchased.Order(StringComparer.Ordinal));
        org.CommercialPaymentConfirmed = true;
    }

    private async Task ApplyCommercialItemsAsync(Org org, Subscription subscription, SubscriptionItem baseItem,
        PlanTier tier, bool inGrace, IConfiguration configuration)
    {
        var metered = tier == PlanTier.Agency && AgencyUsagePricing.MatchesPriceId(configuration, AgencyUsagePricing.Base, baseItem.Price.Id);
        if (metered != (subscription.Metadata?.GetValueOrDefault(AgencyUsagePricing.MetadataKey) == AgencyUsagePricing.Version))
        {
            logger.LogWarning("Subscription {SubscriptionId} has inconsistent agency pricing and metadata", subscription.Id);
            ClearCommercialAccess(org);
            return;
        }
        if (!metered)
            org.CommercialRoomAllowance = tier == PlanTier.Agency ? checked((int)baseItem.Quantity) : 0;

        var purchased = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in subscription.Items.Data)
        {
            if (item == baseItem || (!metered && item.Quantity < Math.Max(1L, baseItem.Quantity)))
                continue;

            var matched = CommercialAddon.For(org.CommercialCatalog).Where(a => metered
                ? AgencyUsagePricing.MatchesPriceId(configuration, a.Code, item.Price?.Id)
                : LicensedAddonPrices.Matches(configuration, a.Code, tier, item.Price?.Id)).ToArray();
            // A price accidentally assigned to two add-ons identifies neither purchase.
            if (matched is { Length: 1 })
                purchased.Add(matched[0].Code);
        }

        if (metered)
        {
            var events = purchased.Prepend(AgencyUsagePricing.Base).Select(AgencyUsagePricing.EventName).Order().ToArray();
            await dbContext.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO "AgencyUsageContracts" ("SubscriptionId","OrgId","CustomerId","Events","StartedAt")
                VALUES ({subscription.Id},{org.Id},{subscription.CustomerId},{events},{subscription.StartDate})
                ON CONFLICT ("SubscriptionId") DO UPDATE SET "Events" = EXCLUDED."Events", "ReportedUnits" = NULL
                WHERE "AgencyUsageContracts"."Events" IS DISTINCT FROM EXCLUDED."Events"
                """);
        }

        if (!metered && tier != PlanTier.Agency && org.CommercialCatalog >= CommercialCatalogs.Addons2026 &&
            !purchased.Contains(CommercialAddon.Channels) &&
            CommercialPricing.PerPropertyPrice(configuration, CommercialAddon.Channels, tier) is { } perProperty &&
            subscription.Items.Data.Any(i => i.Price?.Id == perProperty))
            await stripeBillingService.SetSubscriptionItemQuantityAsync(subscription.Id, perProperty, 0, CancellationToken.None);

        // During renewal grace retain only items already granted; a removed item stops immediately.
        if (inGrace)
            purchased.IntersectWith(CommercialEntitlements.ReadPaidModules(org.CommercialPaidAddonsJson));
        org.CommercialPaymentConfirmed = true;
        org.CommercialPaidAddonsJson = System.Text.Json.JsonSerializer.Serialize(purchased.Order(StringComparer.Ordinal));
    }

    private static void ClearCommercialAccess(Org org)
    {
        org.CommercialPaymentConfirmed = false;
        org.CommercialPaidAddonsJson = "[]";
        org.CommercialRoomAllowance = 0;
        org.CommercialVatAllowance = 0;
    }

    /// <summary>
    /// A paid AI credit top-up (DEC-GEN-90): the tokens are added once per Checkout session, so a replayed event or the asynchronous success after the
    /// completion does not add them twice. A session not yet paid (a bank transfer still pending) adds nothing.
    /// </summary>
    private async Task HandleAiCreditTopUpAsync(Stripe.Checkout.Session session)
    {
        if (aiCredit is null || session.PaymentStatus != "paid" ||
            !Guid.TryParse(session.Metadata[StripeBillingService.AiCreditTopUpMetadataKey], out var orgId) ||
            !long.TryParse(session.Metadata.GetValueOrDefault(StripeBillingService.AiCreditTopUpTokensMetadataKey), System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out var tokens) || tokens <= 0)
            return;
        var org = await dbContext.Orgs.IgnoreQueryFilters().AsNoTracking().FirstOrDefaultAsync(o => o.Id == orgId);
        if (org is null || (org.OrgType == OrgType.Supplier && (tokens != 1_000_000 || session.AmountSubtotal != 300 ||
            session.Currency != SupplierPlans.StripeCurrency || string.IsNullOrEmpty(org.StripeCustomerId) || org.StripeCustomerId != session.CustomerId)) || (org.StripeCustomerId is not null && session.CustomerId is not null && org.StripeCustomerId != session.CustomerId))
        {
            logger.LogWarning("AI credit top-up {SessionId} names org {OrgId}, which does not match its customer: nothing added", session.Id, orgId);
            return;
        }
        if (org.CommercialCatalog >= CommercialCatalogs.Base31 &&
            (session.Mode != "payment" || session.Currency != Base31Offer.StripeCurrency || session.AmountSubtotal != OrgAiCreditService.BaseTopUpCents ||
             string.IsNullOrWhiteSpace(org.StripeCustomerId) || session.CustomerId != org.StripeCustomerId ||
             tokens != OrgAiCreditService.DefaultTopUpTokens))
        {
            logger.LogWarning("AI top-up {SessionId} does not match the workspace's offer", session.Id);
            return;
        }
        if (await aiCredit.AddTopUpAsync(orgId, session.Id, tokens))
            logger.LogInformation("AI credit top-up {SessionId}: {Tokens} tokens added to org {OrgId}", session.Id, tokens, orgId);
    }

    /// <summary>
    /// Stripe does not guarantee the order of events and Hangfire runs jobs in parallel, so an older event can be
    /// processed after a newer one. With fail-closed statuses that would lock out a paying org (a late
    /// <c>customer.subscription.created</c> with <c>incomplete</c> after the <c>active</c> update), or let an event of
    /// another subscription of the customer overwrite the one that is paying. Such events are ignored.
    /// </summary>
    private bool IsOutdatedSubscriptionEvent(Org org, string subscriptionId, SubscriptionStatus incoming, string eventId)
    {
        var stored = org.SubscriptionStatus;
        string? reason = null;

        if (string.Equals(org.SubscriptionId, subscriptionId, StringComparison.Ordinal))
        {
            // Stripe never moves a subscription back to incomplete; canceled and incomplete_expired are terminal.
            if (incoming == SubscriptionStatus.Incomplete && stored is not (SubscriptionStatus.None or SubscriptionStatus.Incomplete))
                reason = "a subscription never returns to incomplete";
            else if (stored == SubscriptionStatus.Canceled && incoming != SubscriptionStatus.Canceled)
                reason = "the subscription is already canceled";
        }
        else if (!string.IsNullOrWhiteSpace(org.SubscriptionId) && IsPaidSubscription(stored))
        {
            if (IsExistingSubscription(incoming))
            {
                logger.LogError(
                    "Org {OrgId} has a second subscription {SubscriptionId} ({SubscriptionStatus}, event {EventId}) besides {CurrentSubscriptionId}: the current one keeps the plan, cancel and refund the duplicate on Stripe",
                    org.Id,
                    subscriptionId,
                    incoming,
                    eventId,
                    org.SubscriptionId);
            }

            reason = "another subscription of the org drives the plan";
        }

        if (reason is null)
            return false;

        logger.LogInformation(
            "Ignoring Stripe event {EventId} for subscription {SubscriptionId} ({SubscriptionStatus}): {Reason}",
            eventId,
            subscriptionId,
            incoming,
            reason);
        return true;
    }

    private static bool IsPaidSubscription(SubscriptionStatus status) =>
        status is SubscriptionStatus.Active or SubscriptionStatus.Trialing or SubscriptionStatus.PastDue or SubscriptionStatus.Unpaid;

    private static bool IsExistingSubscription(SubscriptionStatus status) =>
        IsPaidSubscription(status) || status == SubscriptionStatus.Incomplete;

    /// <summary>
    /// Records a paid platform invoice with the tax Stripe Tax computed on it (PL-13, A1-08) and reactivates the org's
    /// subscription. Returns the id of the invoice to submit to the SDI provider after commit, if one is configured.
    /// </summary>
    private async Task<Guid?> HandleInvoicePaidAsync(Invoice? invoice, string eventId)
    {
        if (invoice is null || string.IsNullOrWhiteSpace(invoice.Id))
            return null;

        if (await dbContext.PlatformInvoices.AnyAsync(i => i.StripeInvoiceId == invoice.Id))
            return null;

        if (invoice.Status != "paid" || invoice.Total <= 0 || invoice.AmountRemaining != 0 ||
            invoice.AmountPaid < invoice.Total || await stripeBillingService.CollectedInvoiceAmountAsync(invoice.Id) < invoice.Total)
        {
            logger.LogWarning("Invoice {InvoiceId} without full Stripe collection, reconcile before issuance (event {EventId})", invoice.Id, eventId);
            return null;
        }

        var org = await ResolveOrgForInvoiceAsync(invoice);
        if (org is null)
        {
            logger.LogError("No org resolved for invoice {InvoiceId} (event {EventId})", invoice.Id, eventId);
            return null;
        }

        var subscriptionId = invoice.Parent?.SubscriptionDetails?.SubscriptionId;
        if (!string.IsNullOrWhiteSpace(subscriptionId))
        {
            if (subscriptionSnapshots is not null)
                await ApplySubscriptionAsync(org, subscriptionId, "invoice.paid", eventId);
            else if (org.CommercialCatalog != CommercialCatalogs.Base31)
                MarkSubscriptionPaid(org, subscriptionId, invoice.Id, eventId);
        }

        var platformInvoice = await platformInvoices.RecordPaidInvoiceAsync(invoice, org);
        await dbContext.SaveChangesAsync();
        await entitlementService.SyncFromSubscriptionAsync(org.Id);

        return platformInvoice.SdiStatus == PlatformInvoiceSdiStatuses.Pending ? platformInvoice.Id : null;
    }

    /// <summary>
    /// A paid invoice of the org's subscription makes it active again (past due or unpaid → active). It never
    /// reactivates a canceled subscription or changes the status on behalf of another subscription of the customer
    /// (events out of order, duplicate). The tier is set by the <c>customer.subscription.*</c> events.
    /// </summary>
    private void MarkSubscriptionPaid(Org org, string subscriptionId, string invoiceId, string eventId)
    {
        var sameSubscription = string.Equals(org.SubscriptionId, subscriptionId, StringComparison.Ordinal);
        if (!sameSubscription && !string.IsNullOrWhiteSpace(org.SubscriptionId))
        {
            logger.LogWarning(
                "Invoice {InvoiceId} (event {EventId}) paid for subscription {SubscriptionId}, not the org's current {CurrentSubscriptionId}: status unchanged",
                invoiceId,
                eventId,
                subscriptionId,
                org.SubscriptionId);
            return;
        }

        if (sameSubscription && org.SubscriptionStatus == SubscriptionStatus.Canceled)
        {
            logger.LogInformation(
                "Invoice {InvoiceId} (event {EventId}) paid for canceled subscription {SubscriptionId}: status unchanged",
                invoiceId,
                eventId,
                subscriptionId);
            return;
        }

        org.SubscriptionId = subscriptionId;
        org.SubscriptionStatus = SubscriptionStatus.Active;
        org.PastDueSince = null;
        org.UpdatedAt = DateTime.UtcNow;
    }

    private async Task HandleInvoicePaymentFailedAsync(Invoice? invoice, string eventId)
    {
        if (invoice is null)
            return;

        var subscriptionId = invoice.Parent?.SubscriptionDetails?.SubscriptionId;
        if (string.IsNullOrWhiteSpace(subscriptionId))
        {
            logger.LogInformation("Failed invoice {InvoiceId} (event {EventId}) has no subscription: ignored", invoice.Id, eventId);
            return;
        }

        if (string.Equals(invoice.BillingReason, "subscription_create", StringComparison.Ordinal))
        {
            logger.LogInformation(
                "First payment of subscription {SubscriptionId} failed (invoice {InvoiceId}, event {EventId}): it stays incomplete",
                subscriptionId,
                invoice.Id,
                eventId);
            return;
        }

        var org = await ResolveOrgForInvoiceAsync(invoice);
        if (org is null)
        {
            logger.LogError("No org resolved for failed invoice {InvoiceId} (event {EventId})", invoice.Id, eventId);
            return;
        }

        if (subscriptionSnapshots is not null)
        {
            await ApplySubscriptionAsync(org, subscriptionId, "invoice.payment_failed", eventId);
            return;
        }

        if (!string.Equals(org.SubscriptionId, subscriptionId, StringComparison.Ordinal) ||
            org.SubscriptionStatus is not (SubscriptionStatus.Active or SubscriptionStatus.Trialing or SubscriptionStatus.PastDue))
        {
            logger.LogInformation(
                "Failed invoice {InvoiceId} (event {EventId}) of subscription {SubscriptionId}: the org's subscription {CurrentSubscriptionId} is {SubscriptionStatus}, status unchanged",
                invoice.Id,
                eventId,
                subscriptionId,
                org.SubscriptionId,
                org.SubscriptionStatus);
            return;
        }

        org.SubscriptionStatus = SubscriptionStatus.PastDue;
        org.PastDueSince ??= DateTime.UtcNow;
        org.UpdatedAt = DateTime.UtcNow;
        await dbContext.SaveChangesAsync();
        await entitlementService.SyncFromSubscriptionAsync(org.Id);
    }

    private async Task<Org?> ResolveOrgForSubscriptionAsync(Subscription subscription)
    {
        if (subscription.Metadata?.TryGetValue("orgId", out var orgIdRaw) == true &&
            Guid.TryParse(orgIdRaw, out var orgId))
        {
            var org = await dbContext.Orgs.FirstOrDefaultAsync(o => o.Id == orgId);
            if (org is not null)
                return org;
        }

        var customerId = subscription.CustomerId;
        if (!string.IsNullOrWhiteSpace(customerId))
            return await dbContext.Orgs.FirstOrDefaultAsync(o => o.StripeCustomerId == customerId);

        return null;
    }

    private async Task<Org?> ResolveOrgForInvoiceAsync(Invoice invoice)
    {
        if (invoice.Metadata?.TryGetValue("orgId", out var orgIdRaw) == true &&
            Guid.TryParse(orgIdRaw, out var orgId))
        {
            var org = await dbContext.Orgs.FirstOrDefaultAsync(o => o.Id == orgId);
            if (org is not null)
                return org;
        }

        var customerId = invoice.CustomerId;
        if (!string.IsNullOrWhiteSpace(customerId))
        {
            var org = await dbContext.Orgs.FirstOrDefaultAsync(o => o.StripeCustomerId == customerId);
            if (org is not null)
                return org;
        }

        var subscriptionId = invoice.Parent?.SubscriptionDetails?.SubscriptionId;
        if (!string.IsNullOrWhiteSpace(subscriptionId))
            return await dbContext.Orgs.FirstOrDefaultAsync(o => o.SubscriptionId == subscriptionId);

        return null;
    }

    private async Task<Guid?> HandleAccountUpdatedAsync(Account? account)
    {
        if (account is null)
            return null;

        logger.LogInformation("Connect account updated: {AccountId}", account.Id);
        var snapshot = StripeConnectGateway.MapAccount(account);
        var update = await connectOnboardingService.ApplyAccountUpdatedAsync(snapshot);

        if (showcaseContent is not null && update is { SupplierReadinessChanged: true, OrgId: { } supplierOrgId })
            await showcaseContent.ReconcileBookingsAsync(supplierOrgId);

        return update is { SupplierBecameReady: true, OrgId: { } orgId } ? orgId : null;
    }

    private static bool IsServiceCharge(PaymentIntent? paymentIntent) =>
        paymentIntent is not null &&
        TryGetMetadataKind(paymentIntent, out var kind) &&
        string.Equals(kind, ServiceCharges.Kind, StringComparison.Ordinal);

    /// <summary>
    /// An event of a service payment's PaymentIntent, from the Connect endpoint or from the platform endpoint listening to connected
    /// accounts (the event's <c>account</c>), applied in the event transaction and never dropped as processed without effect. A
    /// payment is recorded as paid only if account, amount, currency and commission are the ones that were asked for; otherwise it
    /// goes to review (<see cref="ISupplierPaymentWebhookService"/>).
    /// </summary>
    private async Task<(IReadOnlyList<ServicePaymentNotice> Notices, ShowcaseHoldCompletion? HoldCompletion)> HandleServiceChargeAsync(
        Event stripeEvent,
        PaymentIntent paymentIntent,
        WebhookSource source)
    {
        logger.LogInformation(
            "Service payment intent {PaymentIntentId}: {EventType} (source={Source}, account={AccountId})",
            paymentIntent.Id,
            stripeEvent.Type,
            source,
            stripeEvent.Account ?? "none");

        var paymentId = paymentIntent.Metadata is not null
                        && paymentIntent.Metadata.TryGetValue(ServiceCharges.PaymentMetadataKey, out var raw)
                        && Guid.TryParse(raw, out var parsed)
            ? parsed
            : (Guid?)null;

        var holdId = paymentIntent.Metadata is not null
                     && paymentIntent.Metadata.TryGetValue(ServiceCharges.HoldMetadataKey, out var holdRaw)
                     && Guid.TryParse(holdRaw, out var parsedHold)
            ? parsedHold
            : (Guid?)null;

        if (stripeEvent.Type == "payment_intent.amount_capturable_updated"
            && holdId is { } hold
            && showcaseBookings is not null
            && paymentIntent.Metadata is not null
            && paymentIntent.Metadata.TryGetValue(ServiceCharges.SupplierMetadataKey, out var supplierRaw)
            && Guid.TryParse(supplierRaw, out var supplierOrgId))
        {
            var applied = await showcaseBookings.ApplyHoldAuthorizationAsync(new ShowcaseHoldAuthorization(
                supplierOrgId,
                hold,
                new HeldChargeObservation(
                    paymentIntent.Id,
                    stripeEvent.Account,
                    paymentIntent.Amount,
                    paymentIntent.AmountCapturable,
                    paymentIntent.AmountReceived,
                    paymentIntent.Currency,
                    paymentIntent.ApplicationFeeAmount),
                EventTime(stripeEvent)));
            if (applied.Handled)
                return (Array.Empty<ServicePaymentNotice>(), applied.Completion);
        }

        var notices = await supplierPayments.ApplyPaymentIntentEventAsync(new ServicePaymentIntentEvent(
            stripeEvent.Id ?? string.Empty,
            stripeEvent.Type,
            paymentIntent.Id,
            stripeEvent.Account,
            paymentId,
            paymentIntent.Amount,
            paymentIntent.AmountReceived,
            paymentIntent.Currency,
            paymentIntent.ApplicationFeeAmount,
            paymentIntent.LastPaymentError?.Code,
            EventTime(stripeEvent),
            paymentIntent.AmountCapturable,
            paymentIntent.LatestChargeId,
            holdId));
        return (notices, null);
    }

    private static bool IsServiceChargeOf(Charge? charge) =>
        charge is { Metadata: not null }
        && !string.IsNullOrWhiteSpace(charge.PaymentIntentId)
        && charge.Metadata.TryGetValue("kind", out var kind)
        && string.Equals(kind, ServiceCharges.Kind, StringComparison.Ordinal);

    private async Task<IReadOnlyList<ServicePaymentNotice>> HandleServiceChargeEventAsync(Event stripeEvent, Charge charge)
    {
        var captured = stripeEvent.Type == "charge.captured";
        var paymentId = charge.Metadata.TryGetValue(ServiceCharges.PaymentMetadataKey, out var raw) && Guid.TryParse(raw, out var parsed)
            ? parsed
            : (Guid?)null;
        var holdId = charge.Metadata.TryGetValue(ServiceCharges.HoldMetadataKey, out var holdRaw) && Guid.TryParse(holdRaw, out var parsedHold)
            ? parsedHold
            : (Guid?)null;

        return await supplierPayments.ApplyPaymentIntentEventAsync(new ServicePaymentIntentEvent(
            stripeEvent.Id ?? string.Empty,
            captured ? "payment_intent.succeeded" : "payment_intent.canceled",
            charge.PaymentIntentId,
            stripeEvent.Account,
            paymentId,
            charge.Amount,
            captured ? charge.AmountCaptured : 0,
            charge.Currency,
            charge.ApplicationFeeAmount,
            charge.FailureCode,
            EventTime(stripeEvent),
            AmountCapturableCents: 0,
            charge.Id,
            holdId));
    }

    private async Task<IReadOnlyList<ServicePaymentNotice>> HandleServiceTransferAsync(Event stripeEvent)
    {
        if (stripeEvent.Data.Object is not Transfer transfer
            || transfer.Metadata is null
            || !transfer.Metadata.TryGetValue("kind", out var kind)
            || !string.Equals(kind, ServiceCharges.TransferKind, StringComparison.Ordinal))
        {
            logger.LogInformation("Unhandled Stripe event: {EventType} (not a service transfer)", stripeEvent.Type);
            return [];
        }

        var paymentId = transfer.Metadata.TryGetValue(ServiceCharges.PaymentMetadataKey, out var raw) && Guid.TryParse(raw, out var parsed)
            ? parsed
            : (Guid?)null;
        var result = await supplierPayments.ApplyTransferEventAsync(new ServiceTransferEvent(
            stripeEvent.Id ?? string.Empty,
            stripeEvent.Type,
            transfer.Id,
            transfer.Amount,
            transfer.Currency,
            transfer.DestinationId,
            transfer.SourceTransactionId,
            transfer.TransferGroup,
            transfer.Reversed,
            paymentId));
        return result.Notices;
    }

    private static DateTime? EventTime(Event stripeEvent) =>
        stripeEvent.Created.Year >= 2000 ? DateTime.SpecifyKind(stripeEvent.Created, DateTimeKind.Utc) : null;

    private async Task<ServicePaymentEventResult> HandleServiceChargeRefundedAsync(Charge? charge, string? account) =>
        charge is null || string.IsNullOrWhiteSpace(charge.PaymentIntentId)
            ? ServicePaymentEventResult.NotOurs
            : await supplierPayments.ApplyChargeRefundedAsync(charge.PaymentIntentId, account);

    private async Task<ServicePaymentEventResult> HandleServiceRefundChangedAsync(Refund? refund, string? account) =>
        refund is null || string.IsNullOrWhiteSpace(refund.PaymentIntentId)
            ? ServicePaymentEventResult.NotOurs
            : await supplierPayments.ApplyRefundChangedAsync(StripeSupplierPaymentGateway.MapRefund(refund), account);

    private async Task<ServicePaymentEventResult> HandleServiceDisputeAsync(Event stripeEvent)
    {
        if (stripeEvent.Data.Object is not Dispute dispute || string.IsNullOrWhiteSpace(dispute.PaymentIntentId))
            return ServicePaymentEventResult.NotOurs;

        var disputeEvent = new ServiceDisputeEvent(
            stripeEvent.Id ?? string.Empty,
            dispute.Id,
            dispute.PaymentIntentId,
            stripeEvent.Account,
            dispute.Amount,
            dispute.Currency,
            dispute.Reason,
            dispute.Status,
            stripeEvent.Type);

        return stripeEvent.Type == "charge.dispute.created"
            ? await supplierPayments.ApplyDisputeCreatedAsync(disputeEvent)
            : await supplierPayments.ApplyDisputeChangedAsync(disputeEvent);
    }

    /// <summary>
    /// A PaymentIntent succeeded. Rent charges have their own handler (deferred charges too, see
    /// <see cref="HandleDeferredChargeAsync"/>); the checkout's PaymentIntents (<c>direct-booking</c>) on the Connect endpoint, and every booking payment reported by the platform
    /// endpoint, are settled by <see cref="CheckoutPaymentSettlementService"/>: the booking is confirmed, confirmed again
    /// when the dates are still free, or refunded in full when they are not (BK-04, A3-04). Never "Completed" on a
    /// cancelled booking without one of the two.
    /// </summary>
    private async Task<CheckoutPaymentSettlement?> HandlePaymentSucceededAsync(PaymentIntent? paymentIntent, WebhookSource source, string? account)
    {
        if (paymentIntent is null)
            return null;

        TryGetMetadataKind(paymentIntent, out var kind);
        if (source == WebhookSource.Connected && !string.Equals(kind, DirectBookingKind, StringComparison.Ordinal))
            return null;

        logger.LogInformation(
            "Booking payment succeeded: {PaymentIntentId} (source={Source}, account={AccountId})",
            paymentIntent.Id,
            source,
            account ?? "none");
        return await checkoutPayments.SettleSucceededPaymentAsync(paymentIntent.Id, source, account);
    }

    /// <summary>
    /// The card of a deferred payment is saved: the pending booking is confirmed (charged at the free-cancellation
    /// deadline). The confirmation emails follow the commit, once per transition (BK-10): the booking row is locked, so
    /// two different events of the same SetupIntent cannot both see it pending.
    /// </summary>
    private async Task<CheckoutPaymentSettlement?> HandleSetupIntentSucceededAsync(SetupIntent? setupIntent)
    {
        if (setupIntent is null)
            return null;

        logger.LogInformation("Direct booking setup intent succeeded: {SetupIntentId}", setupIntent.Id);

        if (!TryGetMetadataKind(setupIntent, out var kind) || !string.Equals(kind, "direct-booking-setup", StringComparison.Ordinal))
            return null;

        if (!setupIntent.Metadata.TryGetValue("bookingId", out var bookingIdRaw) || !Guid.TryParse(bookingIdRaw, out var bookingId))
        {
            logger.LogWarning("Setup intent has no bookingId metadata: {SetupIntentId}", setupIntent.Id);
            return null;
        }

        await LockBookingRowAsync(bookingId);
        var booking = await bookingRepository.GetByIdAsync(bookingId);
        if (booking is null)
        {
            logger.LogWarning("No booking found for setup intent: {BookingId}", bookingId);
            return null;
        }

        if (booking.Status != BookingStatus.Pending || booking.PaymentOption != PaymentOption.OnCancellationDeadline)
        {
            logger.LogWarning(
                "Ignoring setup intent {SetupIntentId} for booking {BookingId} in status {Status}",
                setupIntent.Id,
                bookingId,
                booking.Status);
            return null;
        }

        var paymentMethodId = setupIntent.PaymentMethodId;
        if (string.IsNullOrWhiteSpace(paymentMethodId))
        {
            logger.LogWarning("Setup intent has no payment method: {SetupIntentId}", setupIntent.Id);
            return null;
        }

        if (string.IsNullOrWhiteSpace(setupIntent.CustomerId))
        {
            logger.LogWarning("Setup intent has no customer: {SetupIntentId}", setupIntent.Id);
            return null;
        }

        booking.StripePaymentMethodId = paymentMethodId;
        booking.StripeCustomerId = setupIntent.CustomerId;
        booking.Status = BookingStatus.Confirmed;
        booking.UpdatedAt = DateTime.UtcNow;
        booking.ConfirmedAt = booking.UpdatedAt;

        // The card is saved and the stay confirmed: the event is saved with the confirmation, in the transaction of the Stripe event
        // (the repository takes it back if it refuses the booking).
        await BookingEvents.RecordAsync(domainEvents, dbContext, DomainEventType.BookingConfirmed, booking, BookingEventOrigin.Guest);
        await bookingRepository.UpdateAsync(booking);

        logger.LogInformation("Booking {BookingId} confirmed with payment method {PaymentMethodId}", bookingId, paymentMethodId);
        return new CheckoutPaymentSettlement(CheckoutPaymentOutcome.ConfirmedWithSavedCard, bookingId);
    }

    /// <summary>Row lock of the booking for the rest of the event transaction; nothing outside PostgreSQL.</summary>
    private async Task LockBookingRowAsync(Guid bookingId)
    {
        if (!dbContext.Database.IsNpgsql())
            return;

        await dbContext.Database
            .SqlQuery<Guid>($"""SELECT "Id" AS "Value" FROM "Bookings" WHERE "Id" = {bookingId} FOR UPDATE""")
            .ToListAsync();
    }

    private async Task<RentPaymentNotice?> HandleBankLinkAsync(PaymentIntent paymentIntent, string eventType)
    {
        if (bankLinks is null)
            throw new InvalidOperationException("Bank-link payments are not registered.");

        logger.LogInformation(
            "Bank-link payment intent {PaymentIntentId}: {EventType}",
            paymentIntent.Id,
            eventType);
        return await bankLinks.ApplyStripeEventAsync(new BankLinkStripeEvent(
            paymentIntent.Id,
            eventType,
            paymentIntent.Amount,
            paymentIntent.LastPaymentError?.Code));
    }

    private static bool IsBankLink(PaymentIntent? paymentIntent) =>
        paymentIntent is not null &&
        TryGetMetadataKind(paymentIntent, out var kind) &&
        string.Equals(kind, BankLinkCharges.Kind, StringComparison.Ordinal);

    private static bool IsTouristTax(PaymentIntent? paymentIntent) =>
        paymentIntent is not null &&
        TryGetMetadataKind(paymentIntent, out var kind) &&
        string.Equals(kind, TouristTaxCharges.Kind, StringComparison.Ordinal);

    /// <summary>
    /// <c>payment_intent.succeeded</c> of a tourist tax (E25/F01/US01/T01), from the Connect endpoint or the platform endpoint listening to connected accounts
    /// (the event's <c>account</c>): recorded on the stay with what the intent received, in the transaction of the event. Never consumed with no effect when
    /// the collection is not registered: the event is delivered again.
    /// </summary>
    private async Task<TouristTaxPaidNotice?> HandleTouristTaxPaymentAsync(PaymentIntent paymentIntent, Event stripeEvent)
    {
        if (touristTaxCollection is null)
            throw new InvalidOperationException("The tourist tax collection is not registered.");

        logger.LogInformation(
            "Tourist tax payment intent {PaymentIntentId} succeeded (account={AccountId})", paymentIntent.Id, stripeEvent.Account ?? "none");
        return await touristTaxCollection.ApplyPaymentSucceededAsync(new TouristTaxIntentEvent(
            paymentIntent.Id,
            stripeEvent.Account,
            paymentIntent.Metadata ?? new Dictionary<string, string>(),
            paymentIntent.AmountReceived > 0 ? paymentIntent.AmountReceived : paymentIntent.Amount,
            paymentIntent.Currency,
            EventTime(stripeEvent)));
    }

    private async Task<bool> HandleTouristTaxRefundAsync(Charge? charge, string? account) =>
        touristTaxCollection is not null
        && charge is not null
        && !string.IsNullOrWhiteSpace(charge.PaymentIntentId)
        && await touristTaxCollection.ApplyChargeRefundedAsync(new TouristTaxChargeRefund(charge.PaymentIntentId, account, charge.AmountRefunded));

    private static bool IsRentCharge(PaymentIntent? paymentIntent) =>
        paymentIntent is not null &&
        TryGetMetadataKind(paymentIntent, out var kind) &&
        string.Equals(kind, RentCharges.Kind, StringComparison.Ordinal);

    /// <summary>
    /// An event of a rent installment PaymentIntent (LT-06, A7-07), from the Connect endpoint or the platform endpoint
    /// listening to connected accounts (the event's <c>account</c>): applied in the event transaction, never dropped as
    /// processed without effect. Events of the platform account itself are ignored (rent is charged on the landlord's
    /// connected account).
    /// </summary>
    private async Task<RentPaymentNotice?> HandleRentChargeAsync(
        PaymentIntent paymentIntent,
        string eventType,
        WebhookSource source,
        string? account)
    {
        var installmentId = paymentIntent.Metadata.TryGetValue(RentCharges.InstallmentMetadataKey, out var raw) &&
                            Guid.TryParse(raw, out var parsed)
            ? parsed
            : (Guid?)null;
        logger.LogInformation(
            "Rent payment intent {PaymentIntentId}: {EventType} (source={Source}, account={AccountId})",
            paymentIntent.Id,
            eventType,
            source,
            account ?? "none");
        return await rentBillingService.ApplyPaymentIntentEventAsync(new RentPaymentIntentEvent(
            paymentIntent.Id,
            eventType,
            account,
            installmentId,
            paymentIntent.Amount,
            paymentIntent.LastPaymentError?.Code));
    }

    private static bool IsDeferredCharge(PaymentIntent? paymentIntent) =>
        paymentIntent is not null &&
        TryGetMetadataKind(paymentIntent, out var kind) &&
        string.Equals(kind, DeferredCharges.Kind, StringComparison.Ordinal);

    private static bool IsConcordatoFacilePayment(PaymentIntent? paymentIntent) =>
        paymentIntent is not null &&
        paymentIntent.Metadata is not null &&
        paymentIntent.Metadata.ContainsKey("leaseId") &&
        !paymentIntent.Metadata.ContainsKey("kind");

    private async Task<bool> IsConcordatoFacileRefundAsync(Charge? charge)
    {
        if (charge is null || string.IsNullOrWhiteSpace(charge.PaymentIntentId))
            return false;

        return await dbContext.ConcordatoFacilePurchases
            .AnyAsync(p => p.StripePaymentIntentId == charge.PaymentIntentId);
    }

    private async Task<(CheckoutPaymentSettlement? Settlement, DeferredChargeNotice? Notice)> HandleDeferredChargeAsync(
        PaymentIntent paymentIntent,
        string eventType,
        WebhookSource source,
        string? account)
    {
        var result = await deferredCharges.ApplyPaymentIntentEventAsync(paymentIntent, eventType, source, account);
        if (result.Outcome == DeferredChargeWebhookOutcome.SettleAsCheckoutPayment)
            return (await checkoutPayments.SettleSucceededPaymentAsync(paymentIntent.Id, source, account), null);

        return (null, result.Notice);
    }

    private async Task HandlePaymentFailedAsync(PaymentIntent? paymentIntent, WebhookSource source, string eventType)
    {
        if (paymentIntent is null)
            return;

        if (TryGetMetadataKind(paymentIntent, out var kind))
        {
            if (string.Equals(kind, DirectBookingKind, StringComparison.Ordinal) && source == WebhookSource.Connected)
            {
                logger.LogInformation("Direct booking payment failed/canceled: {PaymentIntentId}", paymentIntent.Id);
                await UpdatePaymentStatusAsync(paymentIntent.Id, FailedOrCanceled(eventType));
                return;
            }
        }

        if (source != WebhookSource.Platform)
            return;

        logger.LogInformation("Platform payment failed: {PaymentIntentId}", paymentIntent.Id);
        await UpdatePaymentStatusAsync(paymentIntent.Id, FailedOrCanceled(eventType));
    }

    private static PaymentStatus FailedOrCanceled(string eventType) =>
        eventType == "payment_intent.canceled" ? PaymentStatus.Canceled : PaymentStatus.Failed;

    /// <summary>
    /// A charge was refunded, fully or partly, from CasaZen or from the Stripe Dashboard (A3-05). Since API version
    /// 2022-11-15 the charge does not embed its refunds, so they are read from Stripe (on the event's connected
    /// account) and applied one by one: the payment is Refunded / PartiallyRefunded only for refunds that succeeded.
    /// </summary>
    private async Task<IReadOnlyList<Guid>> HandleChargeRefundedAsync(Charge? charge, WebhookSource source, string? account)
    {
        if (charge is null || string.IsNullOrWhiteSpace(charge.PaymentIntentId))
            return [];

        logger.LogInformation("Charge refunded: {ChargeId} ({PaymentIntentId}, source={Source})", charge.Id, charge.PaymentIntentId, source);
        if (!TryGetRefundAccount(source, account, out var connectedAccountId))
            return [];

        if (charge.Refunds?.Data is { Count: > 0 } embedded)
        {
            return await paymentRefundService.ApplyStripeRefundsAsync(
                embedded.Select(PaymentRefundService.ToSnapshot).ToList(),
                connectedAccountId);
        }

        return await paymentRefundService.SyncPaymentIntentRefundsAsync(charge.PaymentIntentId, connectedAccountId);
    }

    private async Task<IReadOnlyList<Guid>> HandleRefundChangedAsync(Refund? refund, WebhookSource source, string? account)
    {
        if (refund is null || string.IsNullOrWhiteSpace(refund.PaymentIntentId))
            return [];

        logger.LogInformation("Refund {RefundId} is {Status} (source={Source})", refund.Id, refund.Status, source);
        if (!TryGetRefundAccount(source, account, out var connectedAccountId))
            return [];

        return await paymentRefundService.ApplyStripeRefundsAsync([PaymentRefundService.ToSnapshot(refund)], connectedAccountId);
    }

    private bool TryGetRefundAccount(WebhookSource source, string? account, out string? connectedAccountId)
    {
        connectedAccountId = null;
        if (source == WebhookSource.Platform)
            return true;

        if (string.IsNullOrWhiteSpace(account))
        {
            logger.LogWarning("Connect refund event without account: ignored");
            return false;
        }

        connectedAccountId = account;
        return true;
    }

    private static bool TryGetMetadataKind(PaymentIntent paymentIntent, out string? kind) =>
        paymentIntent.Metadata.TryGetValue("kind", out kind) && !string.IsNullOrWhiteSpace(kind);

    private static bool TryGetMetadataKind(SetupIntent setupIntent, out string? kind) =>
        setupIntent.Metadata.TryGetValue("kind", out kind) && !string.IsNullOrWhiteSpace(kind);

    private async Task UpdatePaymentStatusAsync(string transactionId, PaymentStatus status)
    {
        var payment = await paymentRepository.GetByTransactionIdAsync(transactionId);
        if (payment is null)
            return;

        payment.Status = status;
        if (status == PaymentStatus.Completed)
            payment.ProcessedAt = DateTime.UtcNow;
        payment.UpdatedAt = DateTime.UtcNow;
        await paymentRepository.UpdateAsync(payment);
    }

    private bool IsBiennialSubscriptionPrice(string priceId)
    {
        if (concordatoFacileOptions is null)
            return false;

        var biennialPriceIds = concordatoFacileOptions.Value.BiennialPriceIds;
        if (biennialPriceIds is null || biennialPriceIds.Length == 0)
            return false;

        return Array.Exists(biennialPriceIds, id => string.Equals(id, priceId, StringComparison.Ordinal));
    }
}
