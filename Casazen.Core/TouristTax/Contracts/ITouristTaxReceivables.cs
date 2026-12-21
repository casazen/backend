using Casazen.Core.Authorization;

namespace Casazen.Core.Services;

public interface ITouristTaxReceivables
{
    Task<TouristTaxReceivablePage> ListAsync(HostScope scope, int offset, CancellationToken ct);
}

public sealed record TouristTaxReceivablePage(IReadOnlyList<TouristTaxReceivable> Items, int? NextOffset);

public sealed record TouristTaxReceivable(
    Guid BookingId, string Code, string Property, string Guest, DateTime CheckIn, DateTime CheckOut,
    decimal Balance, string Currency, bool VerifyChannel, bool CanRecord);
