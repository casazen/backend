namespace Casazen.Core.Suppliers;

/// <summary>
/// The commission CasaZen keeps on a service paid inside CasaZen (SP-15a, decisions D2 and D3). Pure functions, no
/// configuration and <b>no percentage</b>: the percentage always comes in from the caller (<c>SupplierPayments:CommissionPercent</c>,
/// or none for a supplier the host invited), and the payment keeps the figures it was created with.
/// </summary>
/// <remarks>
/// <para>The commission is a percentage of the price the payer pays, rounded to the cent away from zero
/// (<see cref="MidpointRounding.AwayFromZero"/>: half a cent goes up). It is sent to Stripe as <c>application_fee_amount</c>,
/// which Stripe accepts only when it is strictly between zero and the amount. A commission that rounds to nothing, or that is
/// not strictly below the amount, is therefore <b>not charged and not sent</b> (<see cref="FeeCents"/> returns 0), and the
/// parameter is left out of the request instead of being sent as an explicit zero (A3-40).</para>
/// </remarks>
public static class SupplierCommission
{
    public static int FeeCents(int amountCents, decimal percent)
    {
        if (amountCents <= 0 || percent <= 0m)
            return 0;

        var fee = decimal.Round(amountCents * percent / 100m, 0, MidpointRounding.AwayFromZero);
        return fee > 0m && fee < amountCents ? (int)fee : 0;
    }

    public static int SurchargeCents(int priceCents, decimal percent) =>
        checked((int)decimal.Round(priceCents * percent / 100m, 0, MidpointRounding.AwayFromZero));

    public static int NetCents(int amountCents, int feeCents) => amountCents - feeCents;

    public static bool IsSendable(long feeCents, long amountCents) => feeCents > 0 && feeCents < amountCents;

    /// <summary>
    /// The part of the commission that goes back when <paramref name="refundedCents"/> of a payment of <paramref name="amountCents"/>
    /// have been refunded (SP-15b): <b>all of it</b> when the payment is refunded in full, otherwise the commission in proportion
    /// to the amount refunded, rounded to the cent away from zero and never above the commission. This is what a refund sent with
    /// <c>refund_application_fee=true</c> gives back (a refund of a direct charge reduces the commission pro rata): CasaZen reports
    /// it in the admin views and in the monthly commission export; the Stripe Dashboard is the authority on the exact cents.
    /// </summary>
    public static int FeeRefundedCents(int feeCents, int amountCents, int refundedCents)
    {
        if (feeCents <= 0 || amountCents <= 0 || refundedCents <= 0)
            return 0;

        if (refundedCents >= amountCents)
            return feeCents;

        var part = decimal.Round((decimal)feeCents * refundedCents / amountCents, 0, MidpointRounding.AwayFromZero);
        return (int)Math.Min(part, feeCents);
    }

    /// <summary>
    /// The percentage a payment created at <paramref name="now"/> is charged: the supplier's own while its override is in force
    /// (no end, or an end after <paramref name="now"/>), otherwise the platform's. The percentage is always passed in: it comes
    /// from the configuration and from the supplier's profile, never from this code. Only the admin's view of a supplier reads it:
    /// since the guarantee (2026-12-04) a new payment carries the platform's percentage whatever the override says.
    /// </summary>
    public static decimal EffectivePercent(decimal platformPercent, decimal? overridePercent, DateTime? overrideUntil, DateTime now) =>
        overridePercent is { } own && (overrideUntil is null || overrideUntil.Value > now) ? own : platformPercent;
}
