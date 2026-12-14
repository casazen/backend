using Casazen.Core.Options;
using Casazen.Core.Services;
using Microsoft.Extensions.Options;

namespace Casazen.Infrastructure.Services;

// A connection keeps the provider it was made with as long as that provider is configured; Social:Provider picks the one for new connections.
public sealed class SocialPublishers(IEnumerable<ISocialPublisher> all, IOptions<SocialOptions> options)
{
    private readonly IReadOnlyList<ISocialPublisher> _all = all.ToList();

    public ISocialPublisher? Default => For(options.Value.Provider?.Trim().ToLowerInvariant());

    public ISocialPublisher? For(string? name) => _all.FirstOrDefault(p => p.Name == name && p.IsConfigured);
}
