using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Exceptions;
using Casazen.Core.Features;
using Casazen.Core.Options;
using Casazen.Core.Services;
using Casazen.Core.Suppliers;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Email;
using Casazen.Infrastructure.Email.Templates;
using Casazen.Infrastructure.Platform.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Casazen.Infrastructure.Services;

/// <inheritdoc cref="ISupplierPaymentService"/>
/// <remarks>
/// <para><b>Payment model (decision D2).</b> A <b>direct charge</b> on the supplier's own Stripe connected account with the platform
/// commission as <c>application_fee_amount</c>, created by <see cref="ISupplierPaymentGateway"/>; CasaZen holds no funds. The
/// PaymentIntent is created when the payer opens the payment session, never before (the amount and the supplier's account are
/// checked then), and reused while payable with the same amount, fee and account.</para>
/// <para><b>Concurrency.</b> Everything that creates, reuses or drops the PaymentIntent of a request, re-issues a link (the
/// supplier's request or reminder) or records an offline payment runs under the advisory lock
/// <see cref="PostgresAdvisoryLocks.Scope.ServiceRequestPayment"/> (key: the request id) in a READ COMMITTED transaction, held for
/// the Stripe calls, with the payment read again after the lock. The first link, issued with the completion or the host's
/// confirmation, takes no lock: the <c>xmin</c> check of the request and the unique partial index (one payment per request that
/// is not canceled) decide the race, and the loser gets a 409. Emails are queued after the commit, whether or not the caller is
/// still there. Logs carry request, payment and Stripe ids only: no names, no email, no link, no client secret.</para>
/// <para><b>SP-15b.</b> The same class holds, in its own files, the Stripe webhook that makes a payment <c>Paid</c> after checking
/// account, amount, currency and fee (<see cref="ISupplierPaymentWebhookService"/>, <c>.Webhook.cs</c>), the sync, reminder and
/// pending-request jobs (<see cref="ISupplierPaymentJobService"/>, <c>.Jobs.cs</c>) and the admin refunds
/// (<see cref="ISupplierPaymentRefundService"/>, <c>.Refunds.cs</c>): one payment lock, one way to issue a link and one way to
/// read a PaymentIntent for all of them. The admin reads are in <c>SupplierPaymentAdminService</c>.</para>
/// <para><b>SP-15c-a: the second model, money held by CasaZen.</b> A payment whose <c>FundsModel</c> is
/// <see cref="ServiceFundsModel.PlatformHeld"/> follows the cycle <c>Authorized → Held → Released</c> (or a refund) described in
/// <see cref="ISupplierFundsService"/>: the PaymentIntent is on the platform, the card is blocked then charged, and CasaZen transfers the
/// supplier's part. It lives in <c>.Funds.cs</c> (the lifecycle), <c>.FundsRelease.cs</c> (the transfer), <c>.FundsWebhook.cs</c> (the events) and
/// <c>.FundsJobs.cs</c> (the job), and uses the same lock, the same refund rows and the same notices as the direct charge. The code of the
/// direct charge is not changed except where a held payment would otherwise be mistaken for one (it is told apart by <c>FundsModel</c>).</para>
/// <para><b>SP-15c-c: the complaint and the dispute.</b> The payer's complaint about a job, the supplier's reply and the admin's decision
/// (<see cref="IServiceDisputeService"/>, <c>.Disputes.cs</c>, <c>.DisputesAdmin.cs</c>), their job (<see cref="IServiceDisputeJobService"/>,
/// <c>.DisputesJobs.cs</c>) and their e-mails (<c>.DisputesNotices.cs</c>) live here too, because they all act on the same payment under the same
/// lock: a complaint stops the money by moving the payment to <c>Disputed</c>, a decision for the customer reserves its refund in the same transaction,
/// and the payment leaves <c>Disputed</c> only when that refund has succeeded.</para>
/// </remarks>
public sealed partial class SupplierPaymentService(
    AppDbContext db,
    ISupplierPaymentGateway gateway,
    IEmailQueue emailQueue,
    IPushNotificationService pushNotifications,
    PublicSiteLinks links,
    IFeatureFlags features,
    IOptions<SupplierPaymentsOptions> options,
    IConfiguration configuration,
    ISupplierPaymentJobScheduler jobScheduler,
    ILogger<SupplierPaymentService> logger,
    TimeProvider? timeProvider = null,
    IPlatformPaymentGateway? platformGateway = null,
    IServiceCustomerReader? customerReader = null,
    ISupplierDisputePenalties? penalties = null,
    ISupplierReliabilityService? reliability = null,
    IDomainEventRecorder? recorder = null,
    Casazen.Core.SupplierPayments.Contracts.IServiceDisputeAssessor? disputeAssessor = null,
    Casazen.Core.SupplierPayments.Contracts.IServiceDisputeAiSettingsService? disputeAiSettings = null)
    : ISupplierPaymentService, ISupplierPaymentWebhookService, ISupplierPaymentJobService, ISupplierPaymentRefundService,
        ISupplierFundsService, ISupplierFundsJobService, IServiceDisputeService, IServiceDisputeJobService
{
    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;

    private DateTime Now() => _clock.GetUtcNow().UtcDateTime;

    private Task<string?> StaffNameAsync(string? userId, CancellationToken cancellationToken) => db.StaffNameAsync(userId, cancellationToken);

    private IPlatformPaymentGateway Platform =>
        platformGateway ?? throw new InvalidOperationException("The platform payment gateway is not configured.");

    private sealed record SupplierState(string? AccountId, bool CanReceivePayments, string Name);

    private sealed record PaymentContext(
        string SupplierName,
        string ServiceName,
        string PropertyName,
        DateTime? CompletedAt,
        Guid? PropertyId = null,
        ServiceRequestRentalContext RentalContext = ServiceRequestRentalContext.ShortRent);

    public async Task<ServiceRequestPaymentMode> ResolveModeAsync(Guid supplierOrgId, CancellationToken cancellationToken = default)
    {
        if (!features.IsEnabled(FeatureFlags.SupplierOnlinePayments))
            return ServiceRequestPaymentMode.Manual;

        var supplier = await ReadSupplierAsync(supplierOrgId, cancellationToken);
        return supplier.CanReceivePayments ? ServiceRequestPaymentMode.Online : ServiceRequestPaymentMode.Manual;
    }

    public async Task<ServicePaymentPlan> PlanTakeAsync(ServiceRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.RentalContext == ServiceRequestRentalContext.Showcase)
        {
            await RequireHeldAsync(request, cancellationToken);
            return new ServicePaymentPlan(ServiceRequestPaymentMode.Online, null, null);
        }

        var expected = await HostAuthorizationTermsAsync(request, cancellationToken);
        await using var transaction = await LockAsync(request.Id, cancellationToken);
        // The supplier calendar serializes takes but not withdrawals or host cancellations.
        // Lock the version just approved until the take commits, before calling Stripe.
        if (db.Database.IsNpgsql())
        {
            var versions = await db.Database.SqlQuery<long>($"""
                SELECT xmin::text::bigint AS "Value" FROM "ServiceRequests"
                WHERE "Id" = {request.Id} AND "OrgId" = {request.OrgId} AND "SupplierOrgId" = {request.SupplierOrgId}
                FOR UPDATE
                """).ToListAsync(cancellationToken);
            if (versions.Count != 1 || versions[0] != request.Version)
                throw new DomainConflictException(ServiceRequestErrorCodes.StateChanged, ServiceRequestErrorCodes.StateChangedMessageKey);
        }
        var payment = await FindHeldPaymentAsync(request.Id, cancellationToken);
        if (payment is not { Status: ServicePaymentStatus.Authorized or ServicePaymentStatus.Held, AuthorizedAt: not null, AuthorizationExpiresAt: not null }
            || !MatchesHostAuthorization(payment, expected))
            throw new DomainConflictException("service_payment_required", "ServicePaymentRequired");

        await CaptureForTakeAsync(request, cancellationToken);
        var held = await FindHeldPaymentAsync(request.Id, cancellationToken);
        if (held is not { Status: ServicePaymentStatus.Held, PaidVia: ServicePaymentChannel.Stripe, CapturedAt: not null }
            || held.Id != payment.Id)
            throw CaptureFailed();

        await CommitAsync(transaction, cancellationToken);
        return new ServicePaymentPlan(ServiceRequestPaymentMode.Online, null, null);
    }

    public async Task RequireHeldAsync(ServiceRequest request, CancellationToken cancellationToken)
    {
        var amount = ServiceRequestPricing.ReferenceAmount(request.QuotedAmountCents, request.EstimatedAmountCents);
        var payment = await FindHeldPaymentAsync(request.Id, cancellationToken);
        if (payment?.Status == ServicePaymentStatus.Disputed)
            throw ServiceDisputeErrors.CompletionBlockedByDispute();
        if (request.PaymentMode != ServiceRequestPaymentMode.Online ||
            payment is not { Status: ServicePaymentStatus.Held, PaidVia: ServicePaymentChannel.Stripe, CapturedAt: not null, StripePaymentIntentId: not null }
            || payment.SupplierOrgId != request.SupplierOrgId || ServiceGuarantee.SupplierPriceCents(payment.AmountCents, payment.ApplicationFeeCents, payment.CommissionAddedToPrice) != amount || payment.RefundedCents != 0)
            throw new DomainConflictException("service_payment_required", "ServicePaymentRequired");
    }

    public async Task<ServicePaymentPlan> PlanAsync(
        ServiceRequest request,
        int? finalAmountCents,
        IReadOnlyList<ServiceRequestPriceLine> lines,
        bool needsConfirmation,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(lines);

        if (request.PaymentMode != ServiceRequestPaymentMode.Online)
            return new ServicePaymentPlan(ServiceRequestPaymentMode.Manual, null, null);

        // A request from a supplier's public showcase (SP-10) never gets a payment link: it is either paid with the card the customer
        // blocked when it booked (SP-15c-a: the payment exists since the booking, and completing the work only fixes when the money is due)
        // or taken as a manual one. This keeps a path that set it online by mistake from sending a payment link to the supplier's own address.
        if (request.RentalContext == ServiceRequestRentalContext.Showcase || (request.HostSurchargePercent > 0 && request.CompletedAt == null))
            return await PlanHeldCompletionAsync(request, finalAmountCents, cancellationToken);

        if (!features.IsEnabled(FeatureFlags.SupplierOnlinePayments))
        {
            logger.LogInformation(
                "ServiceRequest {Id}: online payments are switched off, the request is completed as a manual one", request.Id);
            return new ServicePaymentPlan(ServiceRequestPaymentMode.Manual, null, null);
        }

        if (finalAmountCents is not { } amount || amount < options.Value.MinAmountCents)
        {
            logger.LogInformation(
                "ServiceRequest {Id}: the final amount cannot be charged online (missing or below {MinAmountCents} cents), the request is completed as a manual one",
                request.Id, options.Value.MinAmountCents);
            return new ServicePaymentPlan(ServiceRequestPaymentMode.Manual, null, null);
        }

        if (needsConfirmation)
            return new ServicePaymentPlan(ServiceRequestPaymentMode.Online, null, null);

        var now = Now();
        var payment = await NewPaymentAsync(request, amount, lines, now, cancellationToken);
        var supplier = await ReadSupplierAsync(request.SupplierOrgId, cancellationToken);

        // The link is issued only if it can be sent now: the supplier can be paid and the payer has an address. Otherwise the payment
        // is pending (no token, nothing sent) and the supplier asks for it once it can (SP-15b also sends the pending ones).
        string? token = null;
        if (supplier.CanReceivePayments && !string.IsNullOrWhiteSpace(await ReadPayerEmailAsync(payment.PayerOrgId, cancellationToken)))
            token = IssueToken(payment, now);

        db.ServiceRequestPayments.Add(payment);
        return new ServicePaymentPlan(ServiceRequestPaymentMode.Online, payment, token);
    }

    public async Task AnnounceAsync(ServicePaymentPlan plan, ServiceRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(plan);
        if (plan is not { Payment: { } payment, Token: { } token })
            return;

        var queued = false;
        try
        {
            queued = await QueueLinkEmailAsync(payment, token, reminder: false, CancellationToken.None);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Payment request email of payment {PaymentId} could not be prepared", payment.Id);
        }

        if (queued)
        {
            logger.LogInformation("Payment {PaymentId} of request {RequestId}: the payment request was queued", payment.Id, request.Id);
            return;
        }

        try
        {
            var stored = await db.ServiceRequestPayments.Where(p => p.Id == payment.Id).FirstAsync(CancellationToken.None);
            RevokeLink(stored, previousHash: null, previousRequestedAt: null, previousSentAt: null, previousSentCount: 0, Now());
            await db.SaveChangesAsync(CancellationToken.None);
            logger.LogWarning("Payment {PaymentId} of request {RequestId}: the payment request could not be sent, it stays pending", payment.Id, request.Id);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Payment {PaymentId}: the link that was not sent could not be taken back", payment.Id);
        }
    }

    public void Discard(ServicePaymentPlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        if (plan.Payment is { } payment && db.Entry(payment).State == EntityState.Added)
            db.Entry(payment).State = EntityState.Detached;
    }

    private async Task<ServiceRequestPayment> NewPaymentAsync(
        ServiceRequest request,
        int amountCents,
        IReadOnlyList<ServiceRequestPriceLine> lines,
        DateTime now,
        CancellationToken cancellationToken,
        bool requireHeld = false)
    {
        var percent = request.HostSurchargePercent ?? await GuaranteePercentAsync(request, cancellationToken);
        var fee = SupplierCommission.SurchargeCents(amountCents, percent);
        var total = checked(amountCents + fee);
        ServiceRequestPricing.EnsureValidAmount(total);
        var (payerKind, payerOrgId) = PayerOf(request);

        // SP-15c-b (decision VT-D1): what a host pays for a completed job goes through CasaZen — the card is charged on the platform, CasaZen
        // holds the money and releases the supplier's part later. The direct charge of SP-15a is kept for the payments that exist and, with
        // SupplierPayments:HeldForHosts off, as the way back. The model is fixed when the payment is created and never changes.
        var held = requireHeld || HostPaymentsAreHeld;
        var guaranteed = held && fee > 0;
        if (fee > 0)
            lines = [.. lines, new ServiceRequestPriceLine(ServiceRequestPriceLineKinds.PlatformFee, guaranteed ? "Garanzia CasaZen" : "Commissione CasaZen", fee)];

        return new ServiceRequestPayment
        {
            ServiceRequestId = request.Id,
            SupplierOrgId = request.SupplierOrgId,
            PayerKind = payerKind,
            PayerOrgId = payerOrgId,
            AmountCents = total,
            PrepaidAtAcceptance = requireHeld,
            CommissionAddedToPrice = true,
            Guaranteed = guaranteed,
            Currency = StayCurrency.ForStripe(request.Currency),
            CommissionPercent = percent,
            ApplicationFeeCents = fee,
            NetCents = SupplierCommission.NetCents(total, fee),
            Status = ServicePaymentStatus.Requested,
            FundsModel = held ? ServiceFundsModel.PlatformHeld : ServiceFundsModel.DirectCharge,
            TransferGroup = held ? ServiceCharges.TransferGroup(request.Id) : null,
            LineItemsJson = ServiceRequestJson.Serialize(lines),
            CreatedAt = now,
            UpdatedAt = now,
        };
    }

    private bool HostPaymentsAreHeld => options.Value.HeldForHosts && platformGateway is not null;

    /// <summary>
    /// How long the money of a held payment waits after the service: a day for a guaranteed one, so the client has the time to open a dispute
    /// (decision of the product owner, 2026-12-04); otherwise <c>SupplierPayments:ReleaseAfterMinutes</c>.
    /// </summary>
    private TimeSpan ReleaseWindowOf(ServiceRequestPayment payment) =>
        payment.Guaranteed ? options.Value.GuaranteeWindow : options.Value.ReleaseAfter;

    /// <summary>
    /// Who pays a request: the host org that asked for it or, for a request from a supplier's public showcase (SP-10, whose
    /// <c>OrgId</c> is the supplier's own and whose customer is a private person with no account), a private payer with no org.
    /// The supplier is never the payer of its own work.
    /// </summary>
    private static (ServicePayerKind Kind, Guid? OrgId) PayerOf(ServiceRequest request) =>
        request.RentalContext == ServiceRequestRentalContext.Showcase
            ? (ServicePayerKind.Private, null)
            : (ServicePayerKind.Host, request.OrgId);

    // A request saved before its surcharge was fixed at creation: the supplier the host invited costs nothing on top, any other carries the guarantee.
    private async Task<decimal> GuaranteePercentAsync(ServiceRequest request, CancellationToken cancellationToken)
    {
        if (PayerOf(request).Kind == ServicePayerKind.Host
            && await SupplierServiceCatalogService.HostOriginSupplierIds(db, request.OrgId).AnyAsync(id => id == request.SupplierOrgId, cancellationToken))
            return 0m;
        return options.Value.RequireCommissionPercent();
    }

    private async Task<SupplierState> ReadSupplierAsync(Guid supplierOrgId, CancellationToken cancellationToken)
    {
        var org = await db.Orgs
            .AsNoTracking()
            .Where(o => o.Id == supplierOrgId)
            .Select(o => new { o.StripeConnectedAccountId, o.ConnectChargesEnabled, o.ConnectPayoutsEnabled, o.DisplayName, o.Name })
            .FirstOrDefaultAsync(cancellationToken);
        if (org is null)
            return new SupplierState(null, false, string.Empty);

        return new SupplierState(
            org.StripeConnectedAccountId,
            SupplierVerification.CanReceivePayments(org.StripeConnectedAccountId, org.ConnectChargesEnabled, org.ConnectPayoutsEnabled),
            string.IsNullOrWhiteSpace(org.DisplayName) ? org.Name : org.DisplayName);
    }

    private async Task<string?> ReadPayerEmailAsync(Guid? payerOrgId, CancellationToken cancellationToken)
    {
        if (payerOrgId is not { } orgId)
            return null;

        return await db.Orgs
            .AsNoTracking()
            .Where(o => o.Id == orgId)
            .Select(o => o.ContactEmail)
            .FirstOrDefaultAsync(cancellationToken);
    }

    private async Task<PaymentContext> ReadContextAsync(ServiceRequestPayment payment, CancellationToken cancellationToken)
    {
        var request = await db.ServiceRequests
            .IgnoreQueryFilters()
            .AsNoTracking()
            .Where(r => r.Id == payment.ServiceRequestId)
            .Select(r => new { r.ServiceNameSnapshot, r.Category, r.PropertyId, r.CompletedAt, r.RentalContext })
            .FirstOrDefaultAsync(cancellationToken);

        // The property of the request is the payer's own; read by id, including a property deleted since (the payment outlives it).
        var propertyName = request is null
            ? string.Empty
            : await db.Properties
                .IgnoreQueryFilters()
                .AsNoTracking()
                .Where(p => p.Id == request.PropertyId)
                .Select(p => p.Name)
                .FirstOrDefaultAsync(cancellationToken) ?? string.Empty;

        var supplier = await ReadSupplierAsync(payment.SupplierOrgId, cancellationToken);
        var serviceName = !string.IsNullOrWhiteSpace(request?.ServiceNameSnapshot)
            ? request.ServiceNameSnapshot
            : EmailTemplates.ServiceCategoryLabel(EmailTemplates.DefaultCulture, request?.Category ?? string.Empty);
        return new PaymentContext(
            supplier.Name, serviceName, propertyName, request?.CompletedAt, request?.PropertyId, request?.RentalContext ?? ServiceRequestRentalContext.ShortRent);
    }

    private static string IssueToken(ServiceRequestPayment payment, DateTime now)
    {
        var token = CheckoutOutcomes.NewToken();
        payment.PaymentTokenHash = CheckoutOutcomes.HashToken(token);
        payment.RequestedAt ??= now;
        payment.LastSentAt = now;
        payment.SentCount++;
        payment.UpdatedAt = now;
        return token;
    }

    private static void RevokeLink(
        ServiceRequestPayment payment,
        string? previousHash,
        DateTime? previousRequestedAt,
        DateTime? previousSentAt,
        int previousSentCount,
        DateTime now)
    {
        payment.PaymentTokenHash = previousHash;
        payment.RequestedAt = previousRequestedAt;
        payment.LastSentAt = previousSentAt;
        payment.SentCount = previousSentCount;
        payment.UpdatedAt = now;
    }

    private DateTime? ValidUntil(ServiceRequestPayment payment) =>
        payment.LastSentAt?.AddDays(options.Value.PaymentLinkValidityDays);

    private bool LinkIsUsable(ServiceRequestPayment payment, string? token, DateTime now)
    {
        if (!CheckoutOutcomes.TokenMatches(payment.PaymentTokenHash, token))
            return false;

        return !IsOpen(payment.Status) || ValidUntil(payment) is { } validUntil && validUntil > now;
    }

    private static bool IsOpen(ServicePaymentStatus status) => status is ServicePaymentStatus.Requested or ServicePaymentStatus.Failed;

    private async Task<bool> QueueLinkEmailAsync(
        ServiceRequestPayment payment,
        string token,
        bool reminder,
        CancellationToken cancellationToken)
    {
        var recipient = await ReadPayerEmailAsync(payment.PayerOrgId, cancellationToken);
        if (string.IsNullOrWhiteSpace(recipient))
            return false;

        var context = await ReadContextAsync(payment, cancellationToken);
        var validUntil = ValidUntil(payment) ?? Now().AddDays(options.Value.PaymentLinkValidityDays);
        var url = links.ServicePayment(payment.Id, token);

        var content = reminder
            ? EmailTemplates.ServicePaymentReminder(
                EmailTemplates.DefaultCulture, context.SupplierName, context.ServiceName, context.PropertyName, payment.AmountCents, validUntil, url, currency: payment.Currency)
            : EmailTemplates.ServicePaymentRequest(
                EmailTemplates.DefaultCulture, context.SupplierName, context.ServiceName, context.PropertyName, payment.AmountCents, validUntil, url, currency: payment.Currency);
        return emailQueue.Enqueue(
            recipient,
            content,
            reminder ? EmailTemplates.Names.ServicePaymentReminder : EmailTemplates.Names.ServicePaymentRequest);
    }

    /// <summary>
    /// The PaymentIntent as Stripe has it now, or null when it (or the connected account it lives on) no longer exists: Stripe says
    /// <c>resource_missing</c> or <c>account_invalid</c>. That is what a supplier that replaced its Stripe account leaves behind (SP-14
    /// replaces an account only when Stripe says the old one is gone), and it must never leave a payment impossible to pay or to
    /// withdraw. Any other Stripe failure is rethrown (503 <c>payment_provider_error</c>): only a certain "gone" is acted upon.
    /// </summary>
    private async Task<ServiceChargeIntent?> ReadIntentAsync(
        string paymentIntentId,
        string connectedAccountId,
        CancellationToken cancellationToken)
    {
        try
        {
            return await gateway.GetAsync(paymentIntentId, connectedAccountId, cancellationToken);
        }
        catch (Stripe.StripeException ex) when (ex.StripeError?.Code is "resource_missing" or "account_invalid")
        {
            logger.LogWarning(
                "Payment intent {PaymentIntentId} no longer exists on Stripe ({StripeCode}): the payment does not depend on it any more",
                paymentIntentId, ex.StripeError!.Code);
            return null;
        }
    }

    /// <summary>
    /// Opens a READ COMMITTED transaction holding the payment lock of the request (key: the request id), or null outside PostgreSQL:
    /// everything read after it sees what the previous holder committed.
    /// </summary>
    private Task<IDbContextTransaction?> LockAsync(Guid requestId, CancellationToken cancellationToken) =>
        PostgresAdvisoryLocks.BeginLockedTransactionAsync(
            db, cancellationToken, (PostgresAdvisoryLocks.Scope.ServiceRequestPayment, requestId.ToString("N")));

    private static async Task CommitAsync(IDbContextTransaction? transaction, CancellationToken cancellationToken)
    {
        if (transaction is not null)
            await transaction.CommitAsync(cancellationToken);
    }

    private async Task SaveAsync(CancellationToken cancellationToken)
    {
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            logger.LogInformation("A service request changed while its payment was being saved: nothing was saved");
            throw new DomainConflictException(ServiceRequestErrorCodes.StateChanged, ServiceRequestErrorCodes.StateChangedMessageKey);
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            logger.LogInformation("A second live payment for a service request was refused by the database: nothing was saved");
            throw new DomainConflictException(ServicePaymentErrors.StateChanged, ServicePaymentErrors.StateChangedMessageKey);
        }
    }

    private static NotFoundException LinkInvalid() =>
        new("The service payment link does not match a payment")
        {
            Code = ServicePaymentErrors.LinkInvalid,
            MessageKey = ServicePaymentErrors.LinkInvalidMessageKey,
        };

    private static NotFoundException PaymentNotFound() =>
        new("The service request has no payment for the caller")
        {
            Code = ServicePaymentErrors.NotFound,
            MessageKey = ServicePaymentErrors.NotFoundMessageKey,
        };

    private static DomainConflictException AlreadyPaid() =>
        new(ServicePaymentErrors.NotPayable, ServicePaymentErrors.AlreadyPaidMessageKey);

    private static DomainConflictException NotPayable() =>
        new(ServicePaymentErrors.NotPayable, ServicePaymentErrors.NotPayableMessageKey);

    private static DomainConflictException InFlight() =>
        new(ServicePaymentErrors.InFlight, ServicePaymentErrors.InFlightMessageKey);

    private static DomainConflictException SupplierNotReady() =>
        new(ServicePaymentErrors.SupplierNotReady, ServicePaymentErrors.SupplierNotReadyMessageKey);
}
