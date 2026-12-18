using Casazen.Core.Entities;
using Casazen.Core.Features;
using Casazen.Core.GuestPortal;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.GuestPortal;

public sealed class ServicesPortalSection(IFeatureFlags flags, AppDbContext db, GuestSupplierOrders supplierOrders) : IGuestPortalSection
{
    private static readonly GuestSupplierOrderState[] GuestActionStates =
        [GuestSupplierOrderState.Quoted, GuestSupplierOrderState.PaymentActionRequired, GuestSupplierOrderState.PaymentFailed];

    public string Key => GuestPortalSectionKeys.Services;

    public int Order => 40;

    public async Task<GuestPortalSectionStatus?> GetStateAsync(PortalContext context, CancellationToken cancellationToken = default)
    {
        if (!flags.IsEnabled(FeatureFlags.GuestPortalRedesign))
            return null;
        // With the cart an instant extra waits there to be paid, so it asks for attention like an approved one.
        var cart = flags.IsEnabled(FeatureFlags.GuestExtrasCart);
        var toPay = await db.GuestHostExtraOrders
            .CountAsync(x => x.OrgId == context.OrgId && x.BookingId == context.BookingId &&
                x.Status == GuestHostExtraStatus.ReadyToPay && (x.ApprovedAt != null || cart), cancellationToken);
        var supplierActions = await supplierOrders.ForStay(context)
            .CountAsync(x => GuestActionStates.Contains(x.State), cancellationToken);
        var waiting = toPay + supplierActions;
        return waiting > 0
            ? new GuestPortalSectionStatus(GuestPortalSectionState.Attention, waiting)
            : new GuestPortalSectionStatus(GuestPortalSectionState.Available);
    }
}

public sealed class ExtraPaymentNextStep(IFeatureFlags flags, AppDbContext db) : IGuestPortalNextStep
{
    public const string PayKey = "services.payExtra";

    public int Priority => 100;

    public async Task<GuestPortalStep?> GetAsync(PortalContext context, CancellationToken cancellationToken = default)
    {
        if (!flags.IsEnabled(FeatureFlags.GuestPortalRedesign))
            return null;
        var order = await db.GuestHostExtraOrders
            .Where(x => x.OrgId == context.OrgId && x.BookingId == context.BookingId &&
                x.Status == GuestHostExtraStatus.ReadyToPay && x.PaymentDueAt != null)
            .OrderBy(x => x.PaymentDueAt)
            .Select(x => (Guid?)x.Id)
            .FirstOrDefaultAsync(cancellationToken);
        return order is { } id
            ? new GuestPortalStep(PayKey, GuestPortalSectionKeys.Services, "extras", new Dictionary<string, string> { ["orderId"] = id.ToString("D") })
            : null;
    }
}
