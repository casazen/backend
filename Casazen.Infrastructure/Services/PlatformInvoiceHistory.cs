using System.Text.Json;
using Casazen.Core.Entities;
using Microsoft.Extensions.Logging;
using Stripe;

namespace Casazen.Infrastructure.Services;

public sealed record PlatformInvoiceEvent(string Action, DateTime At, string? Actor);

public static class PlatformInvoiceHistory
{
    public static List<PlatformInvoiceEvent> Read(PlatformInvoice invoice) =>
        invoice.EventHistory is null ? [] : JsonSerializer.Deserialize<List<PlatformInvoiceEvent>>(invoice.EventHistory) ?? [];

    public static void Append(PlatformInvoice invoice, string action, string? actor, DateTime at)
    {
        var events = Read(invoice);
        events.Add(new(action, at, actor));
        invoice.EventHistory = JsonSerializer.Serialize(events);
    }
}

public sealed class PlatformStripeHistory(ILogger<PlatformStripeHistory> logger, IStripeClient? client = null) : IPlatformStripeHistory
{
    public async Task<PlatformBuyer?> GetAsync(PlatformInvoice invoice, CancellationToken ct)
    {
        if (invoice.StripeInvoiceId is not { Length: > 0 } invoiceId
            || invoice.Org?.StripeCustomerId is not { Length: > 0 } customerId
            || (client is null && string.IsNullOrWhiteSpace(StripeConfiguration.ApiKey))) return null;

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(6));
        try
        {
            var paid = await new InvoiceService(client ?? StripeConfiguration.StripeClient)
                .GetAsync(invoiceId, cancellationToken: limit.Token);
            // Never take a buyer from a disconnected account or a different charge.
            if (paid.Id != invoiceId || paid.CustomerId != customerId || paid.Status != "paid"
                || !string.Equals(paid.Currency, invoice.Currency, StringComparison.OrdinalIgnoreCase)
                || paid.Total != invoice.TotalAmount * 100m) return null;
            var address = paid.CustomerAddress;
            return new PlatformBuyer(paid.CustomerName, paid.CustomerTaxIds?.FirstOrDefault(t => t.Type == "eu_vat")?.Value,
                null, address?.Line1, null, address?.PostalCode, address?.City, address?.State, address?.Country, null, null);
        }
        catch (Exception ex) when (ex is StripeException or HttpRequestException || (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            logger.LogWarning("Stripe history unavailable for platform invoice {Id} ({Kind})", invoice.Id, ex.GetType().Name);
            return null;
        }
    }
}
