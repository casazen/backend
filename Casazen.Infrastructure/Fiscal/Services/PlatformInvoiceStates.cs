using System.Linq.Expressions;
using Casazen.Core.Entities;
using Casazen.Core.Fiscal;
using Casazen.Core.Services;

namespace Casazen.Infrastructure.Fiscal.Services;

/// <summary>
/// The state staff reads on a CasaZen invoice: the SDI status, refined by the transmission in progress, by the trial channel and by a saved draft.
/// The console shows exactly this value, so the filters and their counts use the same rule.
/// </summary>
public static class PlatformInvoiceStates
{
    public const string Draft = "draft";
    public const string Uncertain = "uncertain";
    public const string NonDelivery = "non_delivery";
    public const string Sending = "sending";
    public const string Simulated = "simulated";

    public static readonly IReadOnlySet<string> All = new HashSet<string>(
        [.. PlatformInvoiceSdiStatuses.All, Draft, Uncertain, NonDelivery, Sending, Simulated], StringComparer.Ordinal);

    public static readonly Expression<Func<PlatformInvoice, string>> Of = i =>
        i.DispatchState == Uncertain || i.DispatchState == NonDelivery || i.DispatchState == Sending ? i.DispatchState!
        : i.ApprovedSandbox == true && i.SdiStatus == PlatformInvoiceSdiStatuses.Delivered ? Simulated
        : i.DraftJson != null && i.SdiStatus == PlatformInvoiceSdiStatuses.Review ? Draft
        : i.SdiStatus;

    // Rows recorded before the origin column carry only their automation kind, which a null kind leaves a subscription.
    public static IQueryable<PlatformInvoice> FromOrigin(this IQueryable<PlatformInvoice> invoices, string origin) =>
        invoices.Where(i => i.Origin == origin
            || (i.Origin == null && (i.AutomationKind ?? PlatformInvoiceOrigins.Subscription) == origin));

    public static IQueryable<PlatformInvoice> In(this IQueryable<PlatformInvoice> invoices, string? state) =>
        string.IsNullOrWhiteSpace(state)
            ? invoices
            : invoices.Where(Expression.Lambda<Func<PlatformInvoice, bool>>(
                Expression.Equal(Of.Body, Expression.Constant(state)), Of.Parameters));
}
