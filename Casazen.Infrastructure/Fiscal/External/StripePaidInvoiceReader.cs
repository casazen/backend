using System.Runtime.CompilerServices;
using Stripe;

namespace Casazen.Infrastructure.Fiscal.External;

public sealed class StripePaidInvoiceReader(IStripeClient? client = null) : IStripePaidInvoiceReader
{
    public async IAsyncEnumerable<Invoice> ListPaidSinceAsync(DateTime createdSince, [EnumeratorCancellation] CancellationToken ct)
    {
        if (client is null && string.IsNullOrWhiteSpace(StripeConfiguration.ApiKey))
            yield break;
        var options = new InvoiceListOptions
        {
            Status = "paid",
            Created = new DateRangeOptions { GreaterThanOrEqual = createdSince },
            Limit = 100,
        };
        await foreach (var invoice in new InvoiceService(client ?? StripeConfiguration.StripeClient).ListAutoPagingAsync(options, cancellationToken: ct))
            yield return invoice;
    }
}
