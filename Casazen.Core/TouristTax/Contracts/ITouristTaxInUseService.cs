using Casazen.Core.Authorization;
using Casazen.Core.Entities;

namespace Casazen.Core.TouristTax.Contracts;

// Collector is null when no rule or agreement of the organization decides: the host is asked on each booking, and nothing is assumed here.
public sealed record TouristTaxChannelCollector(string Channel, string? Collector);

public sealed record TouristTaxComuneInUse(
    string? IstatCode,
    string City,
    string Country,
    int PropertyCount,
    IReadOnlyList<TouristTaxRate> Rates,
    IReadOnlyList<TouristTaxChannelCollector> Collectors);

public sealed record TouristTaxInUse(IReadOnlyList<TouristTaxComuneInUse> Comuni);

public interface ITouristTaxInUseService
{
    Task<TouristTaxInUse> GetAsync(HostScope scope, CancellationToken ct = default);
}
