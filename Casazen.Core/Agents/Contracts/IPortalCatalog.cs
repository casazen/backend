using Casazen.Core.Agents.Portals;

namespace Casazen.Core.Agents.Contracts;

public interface IPortalCatalog
{
    IReadOnlyList<PortalCard> Cards { get; }

    IReadOnlyList<SpidProviderCard> SpidProviders { get; }

    PortalCard? Find(string? key);

    /// <summary>False for a card nobody tried yet, unless this environment is there to try them.</summary>
    bool IsUsable(PortalCard card);

    bool IsUsable(SpidProviderCard provider);
}

/// <summary>More cards than the ones shipped with the application: the made-up site of the tests adds itself here.</summary>
public interface IPortalCardSource
{
    IEnumerable<PortalCard> Cards { get; }

    IEnumerable<SpidProviderCard> SpidProviders { get; }
}
