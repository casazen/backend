using Casazen.Core.ServiceRequests;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Exceptions;
using Casazen.Core.Options;
using Casazen.Core.Services;
using Casazen.Core.Suppliers;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Casazen.Infrastructure.Services;

/// <summary>
/// The admin tools of the service payments (SP-15b): the list and the detail of the payments, the commission of a supplier, and the
/// monthly commission export. See <see cref="ISupplierPaymentAdminService"/>.
/// </summary>
/// <remarks>
/// <para>A payment has two parties and an anonymous payer, so <c>ServiceRequestPayments</c> is not tenant-filtered; these are the
/// platform admin's reads across every supplier on purpose (the endpoints are <c>AdminOnly</c>), read-only projections that return
/// ids, names, amounts and Stripe's codes and never an email, a phone or an address. The commission change is the only write, and
/// it is saved together with its audit entry.</para>
/// </remarks>
public sealed class SupplierPaymentAdminService(
    AppDbContext db,
    IOptions<SupplierPaymentsOptions> options,
    ILogger<SupplierPaymentAdminService> logger,
    TimeProvider? timeProvider = null) : ISupplierPaymentAdminService
{
    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;

    private DateTime Now() => _clock.GetUtcNow().UtcDateTime;

    private static readonly ServicePaymentStatus[] PaidStatuses =
    [
        ServicePaymentStatus.Paid,
        ServicePaymentStatus.PartiallyRefunded,
        ServicePaymentStatus.Refunded,
    ];

    public async Task<(IReadOnlyList<AdminServicePaymentItem> Items, int Total)> ListAsync(
        AdminServicePaymentQuery query,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        var page = Math.Max(query.Page, 1);
        var pageSize = Math.Clamp(query.PageSize, 1, ServicePaymentLimits.AdminMaxPageSize);

        var payments = InView(query.View);
        if (query.Status is { } status)
            payments = payments.Where(p => p.Status == status);
        if (query.SupplierOrgId is { } supplier)
            payments = payments.Where(p => p.SupplierOrgId == supplier);
        if (query.Late is true)
            payments = payments.Where(p => p.LateAt != null);
        else if (query.Late is false)
            payments = payments.Where(p => p.LateAt == null);
        if (query.CreatedFrom is { } from)
            payments = payments.Where(p => p.CreatedAt >= from);
        if (query.CreatedTo is { } to)
            payments = payments.Where(p => p.CreatedAt < to);

        var total = await payments.CountAsync(cancellationToken);
        var rows = await payments
            .OrderByDescending(p => p.CreatedAt)
            .ThenBy(p => p.Id)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .ToListAsync(cancellationToken);

        var names = await ReadNamesAsync(rows, cancellationToken);
        return (await WithJobsAsync(rows.Select(row => ToItem(row, names)).ToList(), cancellationToken), total);
    }

    public async Task<AdminServicePaymentCounts> CountAsync(CancellationToken cancellationToken = default) =>
        new(
            await InView(AdminServicePaymentView.All).CountAsync(cancellationToken),
            await InView(AdminServicePaymentView.Review).CountAsync(cancellationToken),
            await InView(AdminServicePaymentView.Held).CountAsync(cancellationToken),
            await InView(AdminServicePaymentView.Paid).CountAsync(cancellationToken),
            await InView(AdminServicePaymentView.Refunded).CountAsync(cancellationToken));

    private IQueryable<ServiceRequestPayment> InView(AdminServicePaymentView view)
    {
        var payments = db.ServiceRequestPayments.AsNoTracking().AsQueryable();
        if (view == AdminServicePaymentView.All)
            return payments;

        var failedRefunds = FailedRefunds();
        var review = payments.Where(p => p.Status == ServicePaymentStatus.NeedsReview
                                         || p.Status == ServicePaymentStatus.TransferFailed
                                         || p.CardDisputeId != null
                                         || failedRefunds.Contains(p.Id));
        if (view == AdminServicePaymentView.Review)
            return review;

        var regular = payments.Where(p => !review.Select(r => r.Id).Contains(p.Id));
        return view switch
        {
            AdminServicePaymentView.Held => regular.Where(p => p.Status == ServicePaymentStatus.Authorized
                                                               || p.Status == ServicePaymentStatus.Held
                                                               || p.Status == ServicePaymentStatus.Disputed),
            AdminServicePaymentView.Paid => regular.Where(p => p.RefundedCents == 0
                                                               && (p.Status == ServicePaymentStatus.Paid || p.Status == ServicePaymentStatus.Released)),
            _ => regular.Where(p => p.RefundedCents > 0
                                    && p.Status != ServicePaymentStatus.Held
                                    && p.Status != ServicePaymentStatus.Disputed),
        };
    }

    // The payments whose last refund Stripe refused: the payer is still waiting for the money.
    private IQueryable<Guid> FailedRefunds() =>
        db.ServiceRequestPaymentRefunds.AsNoTracking().Where(r => r.Status == ServicePaymentRefundStatus.Failed
                && !db.ServiceRequestPaymentRefunds.AsNoTracking().Where(later => later.ServiceRequestPaymentId == r.ServiceRequestPaymentId
                                                                                  && later.Sequence > r.Sequence).Any())
            .Select(r => r.ServiceRequestPaymentId);

    private async Task<IReadOnlyList<AdminServicePaymentItem>> WithJobsAsync(
        IReadOnlyList<AdminServicePaymentItem> items, CancellationToken cancellationToken)
    {
        if (items.Count == 0)
            return items;

        var requestIds = items.Select(i => i.ServiceRequestId).Distinct().ToList();
        var jobs = await db.ServiceRequests
            .AsNoTracking()
            .IgnoreQueryFilters()
            .Where(r => requestIds.Contains(r.Id))
            .Select(r => new { r.Id, r.Number, r.ServiceNameSnapshot, r.Category, PropertyName = r.Property != null ? r.Property.Name : null })
            .ToDictionaryAsync(r => r.Id, cancellationToken);
        var paymentIds = items.Select(i => i.Id).ToList();
        var failed = await FailedRefunds().Where(id => paymentIds.Contains(id)).ToListAsync(cancellationToken);

        return items
            .Select(i => jobs.TryGetValue(i.ServiceRequestId, out var job)
                ? i with { RequestNumber = ServiceRequestNumbers.Format(job.Number), ServiceName = job.ServiceNameSnapshot, Category = job.Category, PropertyName = job.PropertyName, RefundFailed = failed.Contains(i.Id) }
                : i with { RefundFailed = failed.Contains(i.Id) })
            .ToList();
    }

    public async Task<AdminServicePaymentDetail> GetAsync(Guid paymentId, CancellationToken cancellationToken = default)
    {
        var payment = await db.ServiceRequestPayments.AsNoTracking().Where(p => p.Id == paymentId).FirstOrDefaultAsync(cancellationToken)
            ?? throw new NotFoundException($"Service payment {paymentId} not found")
            {
                Code = ServicePaymentErrors.NotFound,
                MessageKey = ServicePaymentErrors.NotFoundMessageKey,
            };

        var refunds = await db.ServiceRequestPaymentRefunds
            .AsNoTracking()
            .Where(r => r.ServiceRequestPaymentId == paymentId)
            .OrderBy(r => r.Sequence)
            .ToListAsync(cancellationToken);

        var names = await ReadNamesAsync([payment], cancellationToken);
        var items = await WithJobsAsync([ToItem(payment, names)], cancellationToken);
        return new AdminServicePaymentDetail(items[0], refunds);
    }

    private sealed record Names(IReadOnlyDictionary<Guid, string> Orgs, IReadOnlyDictionary<Guid, string?> VatNumbers);

    /// <summary>The names of the supplier and payer orgs of the payments, and the suppliers' P.IVA: read once for the whole page.</summary>
    private async Task<Names> ReadNamesAsync(IReadOnlyCollection<ServiceRequestPayment> payments, CancellationToken cancellationToken)
    {
        var orgIds = payments.SelectMany(p => new[] { (Guid?)p.SupplierOrgId, p.PayerOrgId }).OfType<Guid>().Distinct().ToList();

        var orgs = await db.Orgs
            .AsNoTracking()
            .Where(o => orgIds.Contains(o.Id))
            .Select(o => new { o.Id, o.Name, o.DisplayName })
            .ToListAsync(cancellationToken);

        var supplierIds = payments.Select(p => p.SupplierOrgId).Distinct().ToList();
        var profiles = await db.SupplierProfiles
            .AsNoTracking()
            .Where(sp => supplierIds.Contains(sp.OrgId))
            .Select(sp => new { sp.OrgId, sp.LegalName, sp.VatNumber })
            .ToListAsync(cancellationToken);

        var names = orgs.ToDictionary(o => o.Id, o => string.IsNullOrWhiteSpace(o.DisplayName) ? o.Name : o.DisplayName);
        foreach (var profile in profiles.Where(profile => !string.IsNullOrWhiteSpace(profile.LegalName)))
            names[profile.OrgId] = profile.LegalName;

        return new Names(names, profiles.ToDictionary(profile => profile.OrgId, profile => profile.VatNumber));
    }

    private static AdminServicePaymentItem ToItem(ServiceRequestPayment p, Names names) => new(
        p.Id,
        p.ServiceRequestId,
        p.SupplierOrgId,
        names.Orgs.GetValueOrDefault(p.SupplierOrgId) ?? string.Empty,
        p.PayerOrgId,
        p.PayerOrgId is { } payer ? names.Orgs.GetValueOrDefault(payer) : null,
        p.Status,
        p.PaidVia,
        p.AmountCents,
        p.Currency,
        p.CommissionPercent,
        p.ApplicationFeeCents,
        p.NetCents,
        p.RefundedCents,

        // A direct charge gives its commission back in proportion; the money CasaZen holds keeps it unless everything went back.
        p.Guaranteed
            ? ServiceGuarantee.FeeRefundedCents(p.ApplicationFeeCents, p.NetCents, p.RefundedCents)
            : p.FundsModel == ServiceFundsModel.PlatformHeld
            ? (p.RefundedCents >= p.AmountCents ? p.ApplicationFeeCents : 0)
            : SupplierCommission.FeeRefundedCents(p.ApplicationFeeCents, p.AmountCents, p.RefundedCents),
        p.RequestedAt,
        p.LateAt,
        p.PaidAt,
        p.FailureCode,
        p.StripePaymentIntentId,
        p.ConnectedAccountId,
        p.CreatedAt,
        p.FundsModel,
        p.CapturedAt,
        p.ReleaseAt,
        p.ReleasedAt,
        p.StripeTransferId,
        p.TransferAttempts,
        p.TransferFailureCode,
        p.TransferNextAttemptAt,
        p.CardDisputeId,
        p.CardDisputeStatus,
        p.CardDisputeAt)
    {
        AuthorizedAt = p.AuthorizedAt,
        StripeChargeId = p.StripeChargeId,
        TransferGroup = p.TransferGroup,
        CardDisputeDueBy = p.CardDisputeDueBy,
    };

    public async Task<SupplierCommissionSetting> GetCommissionAsync(Guid supplierOrgId, CancellationToken cancellationToken = default)
    {
        var profile = await ReadProfileAsync(supplierOrgId, cancellationToken);
        return ToSetting(profile, Now());
    }

    public async Task<SupplierCommissionSetting> SetCommissionAsync(
        Guid supplierOrgId,
        decimal? percent,
        DateTime? until,
        string reason,
        string actorUserId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(actorUserId);
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        var note = reason.Trim();
        ArgumentOutOfRangeException.ThrowIfGreaterThan(note.Length, ServicePaymentLimits.OfflineNoteMaxLength, nameof(reason));

        if (percent is { } value
            && (value < 0m || value > SupplierPaymentsOptions.MaxCommissionPercent || decimal.Round(value, 2) != value))
        {
            throw new DomainRuleException(
                ServicePaymentErrors.CommissionInvalid, ServicePaymentErrors.CommissionInvalidMessageKey, SupplierPaymentsOptions.MaxCommissionPercent);
        }

        var now = Now();
        DateTime? end = until is { } at ? DateTime.SpecifyKind(at.Kind == DateTimeKind.Local ? at.ToUniversalTime() : at, DateTimeKind.Utc) : null;

        if (end is { } endsAt && (percent is null || endsAt <= now))
            throw new DomainRuleException(ServicePaymentErrors.CommissionUntilInvalid, ServicePaymentErrors.CommissionUntilInvalidMessageKey);

        var profile = await db.SupplierProfiles.Where(sp => sp.OrgId == supplierOrgId).FirstOrDefaultAsync(cancellationToken)
            ?? throw SupplierNotFound(supplierOrgId);

        var before = (profile.CommissionPercentOverride, profile.CommissionOverrideUntil);
        profile.CommissionPercentOverride = percent;
        profile.CommissionOverrideUntil = percent is null ? null : end;
        profile.UpdatedAt = now;

        db.SupplierAdminAuditEntries.Add(new SupplierAdminAuditEntry
        {
            Action = SupplierAdminAuditAction.CommissionChanged,
            SupplierOrgId = supplierOrgId,
            ActorUserId = actorUserId,
            OccurredAt = now,
            Reason = Truncate($"commission {Describe(before.CommissionPercentOverride, before.CommissionOverrideUntil)} -> {Describe(percent, end)}: {note}", 500),
        });
        await db.SaveChangesAsync(cancellationToken);

        logger.LogWarning(
            "Commission of supplier {SupplierOrgId} changed by admin {ActorUserId}: {Before} -> {After}",
            supplierOrgId, actorUserId, Describe(before.CommissionPercentOverride, before.CommissionOverrideUntil), Describe(percent, end));
        return ToSetting(profile, now);
    }

    private async Task<SupplierProfile> ReadProfileAsync(Guid supplierOrgId, CancellationToken cancellationToken) =>
        await db.SupplierProfiles.AsNoTracking().Where(sp => sp.OrgId == supplierOrgId).FirstOrDefaultAsync(cancellationToken)
        ?? throw SupplierNotFound(supplierOrgId);

    private SupplierCommissionSetting ToSetting(SupplierProfile profile, DateTime now)
    {
        var platform = options.Value.RequireCommissionPercent();
        var active = profile.CommissionPercentOverride is not null
                     && (profile.CommissionOverrideUntil is null || profile.CommissionOverrideUntil > now);
        return new SupplierCommissionSetting(
            profile.OrgId,
            platform,
            profile.CommissionPercentOverride,
            profile.CommissionOverrideUntil,
            active,
            SupplierCommission.EffectivePercent(platform, profile.CommissionPercentOverride, profile.CommissionOverrideUntil, now));
    }

    // Invariant: the audit text and the log read the same whatever the culture of the server.
    private static string Describe(decimal? percent, DateTime? until) =>
        percent is null
            ? "platform default"
            : FormattableString.Invariant($"{percent.Value:0.##}%")
              + (until is { } end ? FormattableString.Invariant($" until {end:yyyy-MM-dd'T'HH:mm:ss'Z'}") : string.Empty);

    private static string Truncate(string value, int maxLength) => value.Length <= maxLength ? value : value[..maxLength];

    private static NotFoundException SupplierNotFound(Guid orgId) => new($"Supplier {orgId} not found")
    {
        Code = SupplierAdminErrorCodes.SupplierNotFound,
        MessageKey = SupplierAdminErrorCodes.SupplierNotFoundMessageKey,
    };

    public async Task<CommissionExport> ExportCommissionsAsync(int year, int month, CancellationToken cancellationToken = default)
    {
        var today = RomeCalendar.DateInRome(Now());
        if (year is < 2000 or > 9999 || month is < 1 or > 12 || new DateOnly(year, month, 1) > today)
            throw new DomainRuleException(ServicePaymentErrors.ExportMonthInvalid, ServicePaymentErrors.ExportMonthInvalidMessageKey);

        var first = new DateOnly(year, month, 1);
        var fromUtc = RomeCalendar.StartOfDayUtc(first);
        var toUtc = RomeCalendar.StartOfDayUtc(first.AddMonths(1));

        var paid = await db.ServiceRequestPayments
            .AsNoTracking()
            .Where(p => p.FundsModel == ServiceFundsModel.DirectCharge
                        && p.PaidVia == ServicePaymentChannel.Stripe && p.PaidAt >= fromUtc && p.PaidAt < toUtc && PaidStatuses.Contains(p.Status))
            .ToListAsync(cancellationToken);

        var refunds = await db.ServiceRequestPaymentRefunds
            .AsNoTracking()
            .Where(r => r.Status == ServicePaymentRefundStatus.Succeeded && r.CompletedAt >= fromUtc && r.CompletedAt < toUtc
                        && r.ServiceRequestPayment.FundsModel == ServiceFundsModel.DirectCharge
                        && r.ServiceRequestPayment.PaidVia == ServicePaymentChannel.Stripe)
            .Select(r => new { Refund = r, Payment = r.ServiceRequestPayment })
            .ToListAsync(cancellationToken);

        // SP-15c-b: the commission CasaZen retained from the money it held. It becomes CasaZen's when the supplier is paid (the transfer: the
        // day of the release), or, when the supplier gets nothing because it was at fault and the payer was given back the rest, the day of
        // the last refund that succeeded. A payment refunded in full has no commission: CasaZen kept nothing.
        var released = await db.ServiceRequestPayments
            .AsNoTracking()
            .Where(p => p.FundsModel == ServiceFundsModel.PlatformHeld
                        && p.Status == ServicePaymentStatus.Released && p.ReleasedAt >= fromUtc && p.ReleasedAt < toUtc)
            .ToListAsync(cancellationToken);

        var keptOnly = await db.ServiceRequestPayments
            .AsNoTracking()
            .Where(p => p.FundsModel == ServiceFundsModel.PlatformHeld && p.Status == ServicePaymentStatus.PartiallyRefunded)
            .ToListAsync(cancellationToken);
        var keptRefunds = keptOnly.Count == 0
            ? []
            : await db.ServiceRequestPaymentRefunds
                .AsNoTracking()
                .Where(r => r.Status == ServicePaymentRefundStatus.Succeeded && r.CompletedAt != null
                            && r.ServiceRequestPayment.FundsModel == ServiceFundsModel.PlatformHeld
                            && r.ServiceRequestPayment.Status == ServicePaymentStatus.PartiallyRefunded)
                .Select(r => new { r.ServiceRequestPaymentId, CompletedAt = r.CompletedAt!.Value })
                .ToListAsync(cancellationToken);
        var lastRefundOf = keptRefunds
            .GroupBy(r => r.ServiceRequestPaymentId)
            .ToDictionary(g => g.Key, g => g.Max(r => r.CompletedAt));
        var retainedAtRefund = keptOnly
            .Where(p => lastRefundOf.TryGetValue(p.Id, out var at) && at >= fromUtc && at < toUtc)
            .ToList();

        var payments = paid
            .Concat(refunds.Select(r => r.Payment))
            .Concat(released)
            .Concat(retainedAtRefund)
            .DistinctBy(p => p.Id)
            .ToList();
        var names = await ReadNamesAsync(payments, cancellationToken);

        var rows = new List<CommissionExportRow>(paid.Count + refunds.Count + released.Count + retainedAtRefund.Count);
        foreach (var p in released)
            rows.Add(RetainedRow(p, p.ReleasedAt!.Value, names));

        foreach (var p in retainedAtRefund)
            rows.Add(RetainedRow(p, lastRefundOf[p.Id], names));

        foreach (var p in paid)
        {
            rows.Add(new CommissionExportRow(
                CommissionExportRowType.Payment,
                RomeCalendar.DateInRome(p.PaidAt!.Value),
                p.Id,
                p.ServiceRequestId,
                p.SupplierOrgId,
                names.Orgs.GetValueOrDefault(p.SupplierOrgId) ?? string.Empty,
                names.VatNumbers.GetValueOrDefault(p.SupplierOrgId),
                p.PayerOrgId,
                p.PayerOrgId is { } payer ? names.Orgs.GetValueOrDefault(payer) : null,
                p.Currency,
                p.AmountCents,
                p.CommissionPercent,
                p.ApplicationFeeCents,
                p.NetCents,
                p.Guaranteed));
        }

        foreach (var entry in refunds)
        {
            var p = entry.Payment;
            long gross = -entry.Refund.AmountCents;
            long commission = -(entry.Refund.ApplicationFeeRefundedCents ?? 0);
            rows.Add(new CommissionExportRow(
                CommissionExportRowType.Refund,
                RomeCalendar.DateInRome(entry.Refund.CompletedAt!.Value),
                p.Id,
                p.ServiceRequestId,
                p.SupplierOrgId,
                names.Orgs.GetValueOrDefault(p.SupplierOrgId) ?? string.Empty,
                names.VatNumbers.GetValueOrDefault(p.SupplierOrgId),
                p.PayerOrgId,
                p.PayerOrgId is { } payer ? names.Orgs.GetValueOrDefault(payer) : null,
                p.Currency,
                gross,
                p.CommissionPercent,
                commission,
                gross - commission,
                p.Guaranteed));
        }

        var ordered = rows.OrderBy(r => r.Date).ThenBy(r => r.Type, StringComparer.Ordinal).ThenBy(r => r.PaymentId).ToList();
        return new CommissionExport(year, month, options.Value.CommissionVatPercent, ordered);
    }

    private static CommissionExportRow RetainedRow(ServiceRequestPayment p, DateTime at, Names names)
    {
        long gross = p.AmountCents - p.RefundedCents;
        long commission = Math.Min(p.ApplicationFeeCents, gross);
        return new CommissionExportRow(
            CommissionExportRowType.Retained,
            RomeCalendar.DateInRome(at),
            p.Id,
            p.ServiceRequestId,
            p.SupplierOrgId,
            names.Orgs.GetValueOrDefault(p.SupplierOrgId) ?? string.Empty,
            names.VatNumbers.GetValueOrDefault(p.SupplierOrgId),
            p.PayerOrgId,
            p.PayerOrgId is { } payer ? names.Orgs.GetValueOrDefault(payer) : null,
            p.Currency,
            gross,
            p.CommissionPercent,
            commission,
            gross - commission,
            p.Guaranteed);
    }
}
