using System.Globalization;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Exceptions;
using Casazen.Core.Services;
using Casazen.Core.TouristTax;
using Casazen.Core.TouristTax.Enums;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.External;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Stripe;

namespace Casazen.Infrastructure.Services;

public sealed partial class TouristTaxCollectionService
{
    public async Task<TouristTaxCollectionView> RecordRefundAsync(
        Guid bookingId,
        decimal amount,
        TouristTaxRefundMethod method,
        string userId,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userId);
        var booking = await LoadBookingAsync(bookingId, ct) ?? throw BookingNotFound();
        var asked = decimal.Round(amount, 2, MidpointRounding.AwayFromZero);

        TouristTaxCollectionDue due;
        TaxFigures figures;
        StayTouristTax? record;
        await using (var transaction = await PostgresAdvisoryLocks.BeginLockedTransactionAsync(
                         db, ct, (PostgresAdvisoryLocks.Scope.BookingPayment, booking.Id.ToString("N"))))
        {
            record = await RecordAsync(booking, tracked: true, ct);
            if (record is not null)
                await db.Entry(record).ReloadAsync(ct);

            (due, figures) = await EvaluateAsync(booking, record, null, ct);
            await EnsureRefundableAsync(booking, record, due, figures, asked, ct);

            if (asked > 0m)
            {
                var now = UtcNow();
                if (record is null)
                {
                    record = NewRecord(booking, figures, now);
                    record.CollectionStatus = due.Status;
                    db.StayTouristTaxes.Add(record);
                }

                if (method == TouristTaxRefundMethod.Card)
                {
                    await RefundOnCardAsync(record, asked, ct);
                    record.RefundedAmount += asked;
                }
                else
                {
                    record.ReturnedAmount += asked;
                }

                record.ReturnedMethod = method;
                record.ReturnedAt = now;
                record.ReturnedByUserId = userId.Length > StayTouristTax.UserIdMaxLength ? userId[..StayTouristTax.UserIdMaxLength] : userId;
                record.UpdatedAt = now;
                await db.SaveChangesAsync(ct);
            }

            if (transaction is not null)
                await transaction.CommitAsync(ct);
        }

        await CloseRefundTodoAsync(booking.OrgId, booking.Id, userId, ct);
        logger.LogInformation("Tourist tax of booking {BookingId}: {Amount} given back by {Method}, recorded by {UserId}", booking.Id, asked, method, userId);

        (due, figures) = await EvaluateAsync(booking, record, null, ct);
        return ViewOf(booking, record, due, figures);
    }

    private async Task EnsureRefundableAsync(
        Booking booking,
        StayTouristTax? record,
        TouristTaxCollectionDue due,
        TaxFigures figures,
        decimal asked,
        CancellationToken ct)
    {
        if (due.RefundDue > 0m)
        {
            if (asked != due.RefundDue)
                throw new DomainConflictException(TouristTaxCharges.RefundAmountChangedCode, "TouristTaxRefundAmountChanged");
            return;
        }

        // With nothing due by rule the host decides on a stay that ended early: the open item is what a repeated request no longer finds.
        if (!await OpenRefundTodos(booking.OrgId, booking.Id).AnyAsync(ct))
            throw new DomainConflictException(TouristTaxCharges.NothingToRefundCode, "TouristTaxNothingToRefund");
        if (asked < 0m || asked > HeldBy(record, figures))
            throw new DomainConflictException(TouristTaxCharges.RefundAmountChangedCode, "TouristTaxRefundAmountChanged");
    }

    private async Task RefundOnCardAsync(StayTouristTax record, decimal amount, CancellationToken ct)
    {
        if (record.StripePaymentIntentId is not { } paymentIntentId || amount > CardRefundable(record))
            throw new DomainConflictException(TouristTaxCharges.RefundNotOnCardCode, "TouristTaxRefundNotOnCard");

        var alreadyRefunded = TouristTaxCollectionRules.ToMinorUnits(record.RefundedAmount).ToString(CultureInfo.InvariantCulture);
        var minorUnits = TouristTaxCollectionRules.ToMinorUnits(amount);
        Refund refund;
        try
        {
            refund = await stripe.CreateRefundAsync(
                new StripeRefundCreateRequest(
                    paymentIntentId,
                    record.StripeAccountId,
                    minorUnits,
                    $"tourist-tax-host-refund:{record.Id:N}:{paymentIntentId}:{alreadyRefunded}:{minorUnits.ToString(CultureInfo.InvariantCulture)}",
                    new Dictionary<string, string>
                    {
                        [TouristTaxCharges.KindMetadataKey] = TouristTaxCharges.Kind,
                        [TouristTaxCharges.BookingMetadataKey] = record.BookingId.ToString(),
                        [TouristTaxCharges.RecordMetadataKey] = record.Id.ToString(),
                    }),
                ct);
        }
        catch (StripeException ex) when (!IsTransient(ex))
        {
            logger.LogError(
                "Tourist tax of booking {BookingId}: the refund of {PaymentIntentId} asked by the host was refused ({Code}, HTTP {HttpStatus})",
                record.BookingId,
                paymentIntentId,
                ex.StripeError?.Code ?? "unknown",
                (int)ex.HttpStatusCode);
            throw new DomainConflictException(TouristTaxCharges.RefundRefusedCode, "TouristTaxRefundRefused");
        }

        if (string.Equals(refund.Status, "succeeded", StringComparison.Ordinal))
            return;
        if (IsRefundMade(refund.Status))
            throw new DomainConflictException(TouristTaxCharges.RefundPendingCode, "TouristTaxRefundPending");
        throw new DomainConflictException(TouristTaxCharges.RefundRefusedCode, "TouristTaxRefundRefused");
    }

    private async Task CloseSettledRefundTodoAsync(StayTouristTax record, CancellationToken ct)
    {
        if (!await OpenRefundTodos(record.OrgId, record.BookingId).AnyAsync(ct)
            || await LoadBookingAsync(record.BookingId, ct) is not { } booking)
        {
            return;
        }

        var (due, _) = await EvaluateAsync(booking, record, null, ct);
        if (due.RefundDue <= 0m)
            await CloseRefundTodoAsync(record.OrgId, record.BookingId, InternalActivity.ClosedBySystem, ct);
    }

    private async Task CloseRefundTodoAsync(Guid orgId, Guid bookingId, string closedBy, CancellationToken ct)
    {
        foreach (var id in await OpenRefundTodos(orgId, bookingId).Select(a => a.Id).ToListAsync(ct))
            await activities.CloseAsync(id, closedBy, ct);
    }

    private IQueryable<InternalActivity> OpenRefundTodos(Guid orgId, Guid bookingId) => db.InternalActivities
        .IgnoreQueryFilters([AppDbContext.TenantQueryFilter])
        .AsNoTracking()
        .Where(a => a.OrgId == orgId
                    && a.EntityId == bookingId
                    && a.EntityType == InternalActivity.BookingEntityType
                    && a.ActivityType == nameof(ActivityType.TouristTaxRefundDue)
                    && a.CompletedAt == null);

    private static decimal CardRefundable(StayTouristTax? record) =>
        record?.StripePaymentIntentId is null ? 0m : Math.Max(0m, record.CollectedAmount - record.RefundedAmount);

    private static decimal HeldBy(StayTouristTax? record, TaxFigures figures) =>
        Math.Max(0m, figures.IncludedInBooking + (record?.CollectedAmount ?? 0m) - (record?.RefundedAmount ?? 0m) - (record?.ReturnedAmount ?? 0m));
}
