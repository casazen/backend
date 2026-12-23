namespace Casazen.Core.Suppliers;

/// <summary>
/// The guarantee of the services of CasaZen's marketplace suppliers (decision of the product owner, 2026-12-04):
/// the client pays the supplier's price plus the guarantee, CasaZen keeps the money for a day after the service, and a dispute in that time can give back
/// part or all of the supplier's price. CasaZen keeps the guarantee even then: this also applies to no-show disputes on prepaid services.
/// </summary>
public static class ServiceGuarantee
{
    public static int SupplierRefundShare(int netCents, int refundedCents) => Math.Clamp(refundedCents, 0, Math.Max(netCents, 0));

    public static int FeeRefundedCents(int feeCents, int netCents, int refundedCents) =>
        Math.Clamp(refundedCents - netCents, 0, Math.Max(feeCents, 0));

    public static int SupplierPriceCents(int amountCents, int feeCents, bool commissionAddedToPrice) =>
        commissionAddedToPrice ? amountCents - feeCents : amountCents;

    public static int DisputeRefundBase(int amountCents, int netCents, bool commissionAddedToPrice, bool guaranteed) =>
        commissionAddedToPrice && !guaranteed ? amountCents : netCents;

    public static int CommissionRefundedCents(
        bool guaranteed, int feeCents, int amountCents, int netCents, int refundedCents) =>
        guaranteed
            ? FeeRefundedCents(feeCents, netCents, refundedCents)
            : SupplierCommission.FeeRefundedCents(feeCents, amountCents, refundedCents);
}
