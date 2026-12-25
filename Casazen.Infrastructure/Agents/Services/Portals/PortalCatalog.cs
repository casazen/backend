using System.Reflection;
using System.Text.Json;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Models;
using Casazen.Core.Agents.Options;
using Casazen.Core.Agents.Portals;
using Microsoft.Extensions.Options;

namespace Casazen.Infrastructure.Agents.Services.Portals;

public sealed class PortalCatalog : IPortalCatalog
{
    private readonly IOptionsMonitor<PortalOptions> _options;

    private readonly Dictionary<string, PortalCard> _byKey;

    public PortalCatalog(IEnumerable<IPortalCardSource> sources, IOptionsMonitor<PortalOptions> options)
    {
        ArgumentNullException.ThrowIfNull(sources);
        _options = options;
        var all = sources.ToList();
        Cards = [.. all.SelectMany(source => source.Cards).OrderBy(card => card.Name.It, StringComparer.Ordinal)];
        SpidProviders = [.. all.SelectMany(source => source.SpidProviders).OrderBy(provider => provider.Name, StringComparer.OrdinalIgnoreCase)];
        var problems = Cards.SelectMany(PortalCardValidator.Check).Concat(SpidProviders.SelectMany(PortalCardValidator.Check)).ToList();
        if (problems.Count > 0)
            throw new InvalidOperationException($"The cards of the portals are not valid: {string.Join("; ", problems)}");
        _byKey = Cards.ToDictionary(card => card.Key, StringComparer.Ordinal);
    }

    public IReadOnlyList<PortalCard> Cards { get; }

    public IReadOnlyList<SpidProviderCard> SpidProviders { get; }

    public PortalCard? Find(string? key) => key is not null && _byKey.TryGetValue(key, out var card) ? card : null;

    public bool IsUsable(PortalCard card) => card is { Status: PortalCardStatus.Verified } || _options.CurrentValue.AllowUnverified;

    public bool IsUsable(SpidProviderCard provider) => provider is { Status: PortalCardStatus.Verified } || _options.CurrentValue.AllowUnverified;
}

/// <summary>The cards shipped with the application, one file each: a new site is a new file.</summary>
public sealed class EmbeddedPortalCards : IPortalCardSource
{
    private const string Folder = "Casazen.Infrastructure.Agents.Portals.";

    private const string ProvidersFile = Folder + "spid-providers.json";

    public IEnumerable<PortalCard> Cards =>
        Source.GetManifestResourceNames().Where(name => name.StartsWith(Folder, StringComparison.Ordinal) && name != ProvidersFile).Select(Read<PortalCard>);

    public IEnumerable<SpidProviderCard> SpidProviders => Read<List<SpidProviderCard>>(ProvidersFile);

    private static Assembly Source => typeof(EmbeddedPortalCards).Assembly;

    // Strict: a member nobody knows is a mistake in the card, not something to skip.
    private static T Read<T>(string name)
    {
        using var stream = Source.GetManifestResourceStream(name)!;
        return JsonSerializer.Deserialize<T>(stream, AgentJson.Strict) ?? throw new InvalidOperationException($"{name} is empty");
    }
}
