using System.Linq.Expressions;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Features;
using Casazen.Core.Options;
using Casazen.Core.Services;
using Casazen.Core.Suppliers;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Casazen.Infrastructure.Services;

/// <inheritdoc cref="ISupplierPaymentReadModels"/>
/// <remarks>
/// The only place of the console's reads that touches <c>ServiceRequestPayments</c> (SP-04e). The table has two parties and an anonymous
/// payer, so it is not tenant-filtered: every statement here carries <c>SupplierOrgId == supplierOrgId</c> as an explicit predicate, and
/// only the columns the console needs are selected (never the hash of the payment link, the PaymentIntent or the line items).
/// </remarks>
public sealed class SupplierPaymentReadModels(
    AppDbContext db,
    IFeatureFlags features,
    IOptions<SupplierPaymentsOptions> options,
    ILegalDocumentService legalDocuments,
    TimeProvider? timeProvider = null) : ISupplierPaymentReadModels
{
    public sealed record HostPaymentState(Guid ServiceRequestId, ServicePaymentStatus Status, DateTime? ReleaseAt, string? BillingJson, int AmountCents)
    {
        public int RefundedCents { get; init; }
        public int GuaranteeCents { get; init; }
    }

    public static Task<Dictionary<Guid, HostPaymentState>> HostStatesAsync(
        AppDbContext db, Guid hostOrgId, Guid[] ids, CancellationToken cancellationToken) =>
        db.ServiceRequestPayments.AsNoTracking()
            .Where(p => p.PayerOrgId == hostOrgId && ids.Contains(p.ServiceRequestId) && p.Status != ServicePaymentStatus.Canceled)
            .Select(p => new HostPaymentState(p.ServiceRequestId, p.Status, p.ReleaseAt, p.BillingJson, p.AmountCents)
            {
                RefundedCents = p.RefundedCents,
                GuaranteeCents = p.Guaranteed ? p.ApplicationFeeCents : 0,
            })
            .ToDictionaryAsync(p => p.ServiceRequestId, cancellationToken);

    // Held money is in one of these states only once nothing is left to transfer: the service was given back and the host owes nothing.
    // The guarantee CasaZen keeps makes the payment "partially" refunded even then.
    public static IQueryable<Guid> HostRefundedRequestIds(AppDbContext db, Guid hostOrgId) =>
        db.ServiceRequestPayments.AsNoTracking()
            .Where(p => p.PayerOrgId == hostOrgId
                        && (p.Status == ServicePaymentStatus.PartiallyRefunded || p.Status == ServicePaymentStatus.Refunded))
            .Select(p => p.ServiceRequestId);

    private static readonly ServicePaymentStatus[] ToCollectStatuses =
    [
        ServicePaymentStatus.Requested,
        ServicePaymentStatus.Processing,
        ServicePaymentStatus.Failed,
        ServicePaymentStatus.NeedsReview,
    ];

    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;

    public async Task<IReadOnlyDictionary<Guid, SupplierJobPayment>> SummariesAsync(
        Guid supplierOrgId,
        IReadOnlyCollection<SupplierPaymentSummaryInput> requests,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(requests);
        if (requests.Count == 0)
            return new Dictionary<Guid, SupplierJobPayment>();

        var requestIds = requests.Select(r => r.RequestId).Distinct().ToArray();

        var marketplace = await db.ServiceRequests.IgnoreQueryFilters().AsNoTracking()
            .Where(r => r.SupplierOrgId == supplierOrgId && requestIds.Contains(r.Id) && (r.HostSurchargePercent > 0 || r.RentalContext == ServiceRequestRentalContext.Showcase))
            .Select(r => r.Id).ToHashSetAsync(cancellationToken);
        var rows = await db.ServiceRequestPayments
            .AsNoTracking()
            .Where(p => p.SupplierOrgId == supplierOrgId && requestIds.Contains(p.ServiceRequestId) && p.Status != ServicePaymentStatus.Canceled)
            .Select(p => new PaymentRow(
                p.Id,
                p.ServiceRequestId,
                p.Status,
                p.AmountCents,
                p.CommissionPercent,
                p.ApplicationFeeCents,
                p.NetCents,
                p.PaidAt,
                p.PaidVia,
                p.RequestedAt,
                p.LastSentAt,
                p.SentCount,
                p.LateAt,
                p.CommissionAddedToPrice && p.PayerKind == ServicePayerKind.Host && p.PayerOrgId.HasValue && p.PaidVia != ServicePaymentChannel.Offline,
                p.RefundedCents,
                p.Guaranteed, p.BillingJson,
                p.StripeTransferId,
                p.ReleaseAt,
                p.ReleasedAt,
                p.AuthorizedAt,
                p.CapturedAt))
            .ToListAsync(cancellationToken);
        var live = rows.GroupBy(row => row.ServiceRequestId).ToDictionary(group => group.Key, group => group.First());

        var refunds = await RefundsAsync(rows, cancellationToken);

        var supplier = requests.Any(r => r.Status == ServiceRequestStatus.Completato)
            ? await ReadSupplierAsync(supplierOrgId, cancellationToken)
            : new SupplierFacts(MayAct: false, CanReceivePayments: false);
        var onlinePayments = features.IsEnabled(FeatureFlags.SupplierOnlinePayments);
        var minimum = options.Value.MinAmountCents;
        var now = _clock.GetUtcNow().UtcDateTime;

        var summaries = new Dictionary<Guid, SupplierJobPayment>();
        foreach (var request in requests)
        {
            live.TryGetValue(request.RequestId, out var payment);
            if (payment is null && request.Status != ServiceRequestStatus.Completato)
                continue;

            var facts = new ServicePaymentActionFacts(
                request.Status,
                request.PaymentMode,
                request.FinalAmountCents,
                request.FinalAmountNeedsConfirmation,
                payment?.Status,
                payment?.LastSentAt,
                onlinePayments,
                supplier.MayAct,
                supplier.CanReceivePayments,
                request.PayerHasEmail,
                minimum);

            summaries[request.RequestId] = new SupplierJobPayment(
                payment?.Id,
                payment?.Status,
                payment?.AmountCents ?? request.FinalAmountCents,
                payment?.CommissionPercent,
                payment?.ApplicationFeeCents,
                payment?.NetCents,
                payment?.PaidAt,
                payment?.PaidVia,
                payment?.RequestedAt,
                payment?.LastSentAt,
                payment?.SentCount ?? 0,
                Late: payment is { LateAt: not null } && ServicePaymentSchedule.IsOwed(payment.Status),
                request.FinalAmountNeedsConfirmation,
                ServicePaymentActions.CanRequest(facts, now),
                !marketplace.Contains(request.RequestId) && ServicePaymentActions.CanRecordOffline(facts))
            {
                Billing = ServiceBilling.Read(payment?.BillingJson),
                TransferId = payment?.StripeTransferId,
                ReleaseAt = payment?.ReleaseAt,
                ReleasedAt = payment?.ReleasedAt,
                AuthorizedAt = payment?.AuthorizedAt,
                CapturedAt = payment?.CapturedAt,
                Refunds = payment is null ? [] : refunds.GetValueOrDefault(payment.Id) ?? [],
                ServiceRefundedCents = payment is { Guaranteed: true }
                    ? ServiceGuarantee.SupplierRefundShare(payment.NetCents, payment.RefundedCents) : null,
                HostDocuments = payment switch
                {
                    { HostSale: true, Guaranteed: true } => new(payment.NetCents,
                        ServiceGuarantee.SupplierRefundShare(payment.NetCents, payment.RefundedCents), 0, 0),
                    { HostSale: true } => new(payment.AmountCents, payment.RefundedCents, payment.ApplicationFeeCents,
                        ServiceGuarantee.CommissionRefundedCents(
                            payment.Guaranteed, payment.ApplicationFeeCents, payment.AmountCents, payment.NetCents, payment.RefundedCents)),
                    _ => null
                }
            };
        }

        return summaries;
    }

    private async Task<Dictionary<Guid, SupplierJobRefund[]>> RefundsAsync(IReadOnlyList<PaymentRow> payments, CancellationToken cancellationToken)
    {
        // Only the money CasaZen holds is told step by step; the refund of a direct charge is on the supplier's own Stripe account.
        var paymentIds = payments.Where(p => p.Guaranteed).Select(p => p.Id).ToArray();
        if (paymentIds.Length == 0)
            return [];

        var rows = await db.ServiceRequestPaymentRefunds
            .AsNoTracking()
            .Where(r => paymentIds.Contains(r.ServiceRequestPaymentId))
            .OrderBy(r => r.Sequence)
            .Select(r => new { r.ServiceRequestPaymentId, r.AmountCents, r.Status, r.CreatedAt, r.CompletedAt })
            .ToListAsync(cancellationToken);
        return rows
            .GroupBy(r => r.ServiceRequestPaymentId)
            .ToDictionary(g => g.Key, g => g.Select(r => new SupplierJobRefund(r.AmountCents, r.Status.ToString(), r.CompletedAt ?? r.CreatedAt)).ToArray());
    }

    public Task<int> CountLateAsync(Guid supplierOrgId, CancellationToken cancellationToken = default) =>
        db.ServiceRequestPayments
            .AsNoTracking()
            .Where(p => p.SupplierOrgId == supplierOrgId
                        && p.LateAt != null
                        && (p.Status == ServicePaymentStatus.Requested || p.Status == ServicePaymentStatus.Failed))
            .CountAsync(cancellationToken);

    public Task<bool> HasPaymentsAsync(Guid supplierOrgId, CancellationToken cancellationToken = default) =>
        db.ServiceRequestPayments
            .AsNoTracking()
            .Where(p => p.SupplierOrgId == supplierOrgId && p.Status != ServicePaymentStatus.Canceled)
            .AnyAsync(cancellationToken);

    public async Task<SupplierPaymentTotals> PaidBetweenAsync(
        Guid supplierOrgId,
        DateTime fromUtc,
        DateTime toUtc,
        CancellationToken cancellationToken = default)
    {
        var totals = await PaidBetween(db, supplierOrgId, fromUtc, toUtc).SingleOrDefaultAsync(cancellationToken);
        return totals ?? SupplierPaymentTotals.None;
    }

    public async Task<IReadOnlyDictionary<Guid, int>> NetToCollectAsync(
        Guid supplierOrgId,
        IReadOnlyCollection<Guid> requestIds,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(requestIds);
        if (requestIds.Count == 0)
            return new Dictionary<Guid, int>();

        var ids = requestIds.ToArray();
        var rows = await db.ServiceRequestPayments
            .AsNoTracking()
            .Where(p => p.SupplierOrgId == supplierOrgId && ids.Contains(p.ServiceRequestId) && ToCollectStatuses.Contains(p.Status))
            .Select(p => new { p.ServiceRequestId, p.NetCents })
            .ToListAsync(cancellationToken);

        return rows.GroupBy(row => row.ServiceRequestId).ToDictionary(group => group.Key, group => group.First().NetCents);
    }

    public async Task<(IReadOnlyList<SupplierEarningRow> Items, int Total)> ListEarningsAsync(
        Guid supplierOrgId,
        SupplierEarningsQuery query,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);

        var rows = FilterEarnings(EarningsOf(db, supplierOrgId), query);
        var total = await rows.CountAsync(cancellationToken);
        var page = await rows
            .OrderByDescending(x => x.EventAt)
            .ThenBy(x => x.RequestId)
            .Skip((Math.Max(query.Page, 1) - 1) * query.PageSize)
            .Take(query.PageSize)
            .ToListAsync(cancellationToken);

        return (page.Select(ToEarningRow).ToList(), total);
    }

    public async Task<SupplierToCollect> ToCollectAsync(Guid supplierOrgId, CancellationToken cancellationToken = default)
    {
        var currency = await CurrentCurrencyAsync(supplierOrgId, cancellationToken);
        var totals = await EarningsOf(db, supplierOrgId)
            .Where(x => x.Currency == currency)
            .Where(OwedState)
            .GroupBy(_ => 1)
            .Select(g => new { Jobs = g.Count(), Cents = g.Sum(x => (long?)(x.PaymentNetCents ?? x.FinalAmountCents)) })
            .SingleOrDefaultAsync(cancellationToken);

        return new SupplierToCollect(totals?.Cents ?? 0, totals?.Jobs ?? 0);
    }

    public async Task<IReadOnlyList<SupplierPaidPayment>> PaidSinceAsync(
        Guid supplierOrgId,
        DateTime sinceUtc,
        CancellationToken cancellationToken = default)
    {
        // Amounts of two currencies are never added up: the figures above the list are the ones of the currency the supplier works in now.
        var currency = StayCurrency.ForStripe(await CurrentCurrencyAsync(supplierOrgId, cancellationToken));
        return await db.ServiceRequestPayments
            .AsNoTracking()
            .Where(p => p.SupplierOrgId == supplierOrgId
                        && (p.Status == ServicePaymentStatus.Paid || p.Status == ServicePaymentStatus.Released)
                        && p.PaidAt >= sinceUtc
                        && p.Currency == currency)
            .Select(p => new SupplierPaidPayment(p.PaidAt!.Value, p.ApplicationFeeCents, p.NetCents))
            .ToListAsync(cancellationToken);
    }

    private async Task<string> CurrentCurrencyAsync(Guid supplierOrgId, CancellationToken cancellationToken) =>
        StayCurrency.Normalize(await db.SupplierProfiles
            .AsNoTracking()
            .Where(sp => sp.OrgId == supplierOrgId)
            .Select(sp => sp.Currency)
            .FirstOrDefaultAsync(cancellationToken));

    private static readonly Expression<Func<EarningRow, bool>> OwedState = x =>
        (x.PaymentStatus == null && x.RequestStatus == ServiceRequestStatus.Completato)
        || x.PaymentStatus == ServicePaymentStatus.Requested
        || x.PaymentStatus == ServicePaymentStatus.Processing
        || x.PaymentStatus == ServicePaymentStatus.Failed
        || x.PaymentStatus == ServicePaymentStatus.NeedsReview
        || x.PaymentStatus == ServicePaymentStatus.Authorized
        || x.PaymentStatus == ServicePaymentStatus.Held
        || x.PaymentStatus == ServicePaymentStatus.Disputed
        || x.PaymentStatus == ServicePaymentStatus.TransferFailed;

    private static readonly Expression<Func<EarningRow, bool>> PaidState = x =>
        (x.PaymentStatus == null && x.RequestStatus == ServiceRequestStatus.Pagato)
        || x.PaymentStatus == ServicePaymentStatus.Paid
        || x.PaymentStatus == ServicePaymentStatus.Released
        || x.PaymentStatus == ServicePaymentStatus.PartiallyRefunded
        || x.PaymentStatus == ServicePaymentStatus.Refunded;

    private static readonly Expression<Func<EarningRow, bool>> LateState = x =>
        (x.PaymentStatus == ServicePaymentStatus.Requested || x.PaymentStatus == ServicePaymentStatus.Failed) && x.LateAt != null;

    private static readonly Expression<Func<EarningRow, bool>> ReviewState = x =>
        x.PaymentStatus == ServicePaymentStatus.NeedsReview;

    internal static IQueryable<EarningRow> FilterEarnings(IQueryable<EarningRow> rows, SupplierEarningsQuery query)
    {
        rows = query.Tab switch
        {
            SupplierEarningsTab.ToCollect => rows.Where(OwedState),
            SupplierEarningsTab.Paid => rows.Where(PaidState),
            SupplierEarningsTab.Late => rows.Where(LateState),
            SupplierEarningsTab.ToVerify => rows.Where(ReviewState),
            _ => rows,
        };

        if (query.From is { } from)
        {
            var startUtc = RomeCalendar.StartOfDayUtc(from);
            rows = rows.Where(x => x.EventAt >= startUtc);
        }

        if (query.To is { } to)
        {
            var endUtc = RomeCalendar.StartOfDayUtc(to.AddDays(1));
            rows = rows.Where(x => x.EventAt < endUtc);
        }

        if (query.ClientId is { } clientId)
            rows = rows.Where(x => x.ClientId == clientId);

        return rows;
    }

    /// <summary>
    /// The completed and paid jobs of <paramref name="supplierOrgId"/> (and of no other), each with its live payment: the one that is not canceled, at
    /// most one per request (a unique index). Neither table has a tenant filter (two parties), so the supplier is an explicit predicate on both;
    /// <c>IgnoreQueryFilters</c> opens the host org of the request (another tenant), as the reader of the requests does. Only the columns the earnings
    /// need are read (never the payment link, the PaymentIntent or the line items) and the name of a private customer, an encrypted column, only for
    /// the page that is returned.
    /// </summary>
    /// <remarks>Static and internal so a test can read the SQL it becomes on the PostgreSQL provider without a server.</remarks>
    internal static IQueryable<EarningRow> EarningsOf(AppDbContext db, Guid supplierOrgId) =>
        db.ServiceRequests
            .IgnoreQueryFilters()
            .AsNoTracking()
            .Where(r => r.SupplierOrgId == supplierOrgId
                        && (r.Status == ServiceRequestStatus.Completato || r.Status == ServiceRequestStatus.Pagato))
            .LeftJoin(
                db.ServiceRequestPayments
                    .AsNoTracking()
                    .Where(p => p.SupplierOrgId == supplierOrgId && p.Status != ServicePaymentStatus.Canceled),
                r => r.Id,
                p => p.ServiceRequestId,
                (r, p) => new EarningRow
                {
                    RequestId = r.Id,
                    RequestStatus = r.Status,
                    PaymentMode = r.PaymentMode,
                    Category = r.Category,
                    ServiceName = r.ServiceNameSnapshot,
                    CompletedAt = r.CompletedAt,
                    RequestPaidAt = r.PaidAt,
                    EventAt = (p == null ? null : p.PaidAt) ?? r.PaidAt ?? r.CompletedAt ?? r.CreatedAt,
                    FinalAmountCents = r.FinalAmountCents,
                    Currency = r.Currency,
                    ClientId = r.CustomerId ?? r.OrgId,
                    ClientIsPrivate = r.CustomerId != null,
                    CustomerFullName = r.Customer != null ? r.Customer.FullName : null,
                    CustomerAnonymizedAt = r.Customer != null ? r.Customer.AnonymizedAt : null,
                    HostDisplayName = r.Org.DisplayName,
                    HostName = r.Org.Name,
                    PaymentStatus = p == null ? null : p.Status,
                    PaymentAmountCents = p == null ? null : p.AmountCents,
                    PaymentCommissionPercent = p == null ? null : p.CommissionPercent,
                    PaymentCommissionCents = p == null ? null : p.ApplicationFeeCents,
                    PaymentNetCents = p == null ? null : p.NetCents,
                    PaymentPaidAt = p == null ? null : p.PaidAt,
                    PaymentPaidVia = p == null ? null : p.PaidVia,
                    PaymentRefundedCents = p == null ? null : p.RefundedCents,
                    LateAt = p == null ? null : p.LateAt,
                });

    private static SupplierEarningRow ToEarningRow(EarningRow x)
    {
        var state = SupplierEarningStates.Of(x.RequestStatus, x.PaymentStatus, x.LateAt);

        int? gross;
        decimal? percent;
        int? commission;
        int? net;
        if (x.PaymentStatus is not null)
        {
            gross = x.PaymentAmountCents;
            percent = x.PaymentCommissionPercent;
            commission = x.PaymentCommissionCents;
            net = x.PaymentNetCents;
        }
        else if (x.PaymentMode == ServiceRequestPaymentMode.Manual)
        {
            gross = x.FinalAmountCents;
            percent = 0m;
            commission = gross is null ? null : 0;
            net = gross;
        }
        else
        {
            gross = x.FinalAmountCents;
            percent = null;
            commission = null;
            net = null;
        }

        var anonymized = x.ClientIsPrivate && x.CustomerAnonymizedAt is not null;
        var label = x.ClientIsPrivate
            ? anonymized ? null : NullIfBlank(SupplierJobDisclosure.CustomerName(x.RequestStatus, x.CustomerFullName))
            : NullIfBlank(x.HostDisplayName) ?? NullIfBlank(x.HostName);

        return new SupplierEarningRow(
            x.RequestId,
            NullIfBlank(x.ServiceName),
            x.Category,
            x.ClientId,
            label,
            anonymized,
            x.CompletedAt,
            state,
            x.PaymentMode,
            gross,
            percent,
            commission,
            net,
            x.PaymentPaidAt ?? x.RequestPaidAt,
            x.PaymentStatus is null ? (x.RequestStatus == ServiceRequestStatus.Pagato ? ServicePaymentChannel.Offline : null) : x.PaymentPaidVia,
            x.PaymentRefundedCents ?? 0,
            state == SupplierEarningStates.Late ? x.LateAt : null,
            StayCurrency.Normalize(x.Currency));
    }

    private static string? NullIfBlank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    internal sealed class EarningRow
    {
        public Guid RequestId { get; init; }
        public string Currency { get; init; } = "EUR";
        public ServiceRequestStatus RequestStatus { get; init; }
        public ServiceRequestPaymentMode PaymentMode { get; init; }
        public string Category { get; init; } = string.Empty;
        public string? ServiceName { get; init; }
        public DateTime? CompletedAt { get; init; }
        public DateTime? RequestPaidAt { get; init; }
        public DateTime EventAt { get; init; }
        public int? FinalAmountCents { get; init; }
        public Guid ClientId { get; init; }
        public bool ClientIsPrivate { get; init; }
        public string? CustomerFullName { get; init; }
        public DateTime? CustomerAnonymizedAt { get; init; }
        public string? HostDisplayName { get; init; }
        public string? HostName { get; init; }
        public ServicePaymentStatus? PaymentStatus { get; init; }
        public int? PaymentAmountCents { get; init; }
        public decimal? PaymentCommissionPercent { get; init; }
        public int? PaymentCommissionCents { get; init; }
        public int? PaymentNetCents { get; init; }
        public DateTime? PaymentPaidAt { get; init; }
        public ServicePaymentChannel? PaymentPaidVia { get; init; }
        public int? PaymentRefundedCents { get; init; }
        public DateTime? LateAt { get; init; }
    }

    internal static IQueryable<SupplierPaymentTotals> PaidBetween(AppDbContext db, Guid supplierOrgId, DateTime fromUtc, DateTime toUtc) =>
        db.ServiceRequestPayments
            .AsNoTracking()
            .Where(p => p.SupplierOrgId == supplierOrgId
                        && (p.Status == ServicePaymentStatus.Paid || p.Status == ServicePaymentStatus.Released)
                        && p.PaidAt >= fromUtc
                        && p.PaidAt < toUtc)
            .GroupBy(_ => 1)
            .Select(g => new SupplierPaymentTotals(
                g.Sum(p => (long)p.AmountCents),
                g.Sum(p => (long)p.ApplicationFeeCents),
                g.Sum(p => (long)p.NetCents)));

    private async Task<SupplierFacts> ReadSupplierAsync(Guid supplierOrgId, CancellationToken cancellationToken)
    {
        var profile = await db.SupplierProfiles
            .AsNoTracking()
            .Where(sp => sp.OrgId == supplierOrgId)
            .Select(sp => new { sp.Status, sp.TosAcceptedAt, sp.TosVersion })
            .FirstOrDefaultAsync(cancellationToken);

        var org = await db.Orgs
            .AsNoTracking()
            .Where(o => o.Id == supplierOrgId)
            .Select(o => new { o.StripeConnectedAccountId, o.ConnectChargesEnabled, o.ConnectPayoutsEnabled })
            .FirstOrDefaultAsync(cancellationToken);

        var mayAct = profile is { Status: SupplierStatus.Active }
                     && !SupplierActivationRules
                         .TosState(
                             new SupplierProfile { TosAcceptedAt = profile.TosAcceptedAt, TosVersion = profile.TosVersion },
                             legalDocuments.GetTos().Version)
                         .BlocksActions;
        var canReceivePayments = org is not null
                                 && SupplierVerification.CanReceivePayments(org.StripeConnectedAccountId, org.ConnectChargesEnabled, org.ConnectPayoutsEnabled);
        return new SupplierFacts(mayAct, canReceivePayments);
    }

    private sealed record SupplierFacts(bool MayAct, bool CanReceivePayments);

    private sealed record PaymentRow(
        Guid Id,
        Guid ServiceRequestId,
        ServicePaymentStatus Status,
        int AmountCents,
        decimal CommissionPercent,
        int ApplicationFeeCents,
        int NetCents,
        DateTime? PaidAt,
        ServicePaymentChannel? PaidVia,
        DateTime? RequestedAt,
        DateTime? LastSentAt,
        int SentCount,
        DateTime? LateAt,
        bool HostSale,
        int RefundedCents,
        bool Guaranteed,
        string? BillingJson,
        string? StripeTransferId,
        DateTime? ReleaseAt,
        DateTime? ReleasedAt,
        DateTime? AuthorizedAt,
        DateTime? CapturedAt);
}
