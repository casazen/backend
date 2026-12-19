using Stripe;

namespace Casazen.Infrastructure.Fiscal.External;

public interface IStripePaidInvoiceReader
{
    IAsyncEnumerable<Invoice> ListPaidSinceAsync(DateTime createdSince, CancellationToken ct);
}
