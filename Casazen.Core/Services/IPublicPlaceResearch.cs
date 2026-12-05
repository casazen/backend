namespace Casazen.Core.Services;

public sealed record PlaceSource(string Title, string Url, string Extract);

public interface IPublicPlaceResearch
{
    Task<IReadOnlyList<PlaceSource>> FindAsync(string place, string? country, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<PlaceSource>> FindEventsAsync(string place, CancellationToken cancellationToken = default);
}
