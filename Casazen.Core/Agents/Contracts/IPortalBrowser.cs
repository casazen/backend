using Casazen.Core.Agents.Models;

namespace Casazen.Core.Agents.Contracts;

/// <summary>The isolated browser, seen from here: a service of its own that this process only talks to.</summary>
public interface IPortalBrowser
{
    bool IsConfigured { get; }

    /// <summary>The name of the new session, or the reason there is none (a <see cref="PortalBrowserErrors"/>).</summary>
    Task<PortalBrowserOpening> OpenAsync(PortalBrowserSession session, CancellationToken ct);

    /// <summary>Never throws for what the site or the service does: the answer says it.</summary>
    Task<PortalBrowserReply> ActAsync(string session, PortalBrowserAction action, CancellationToken ct);

    Task CloseAsync(string session);
}

public sealed record PortalBrowserOpening(string? Session, string? Error)
{
    public override string ToString() => $"{nameof(PortalBrowserOpening)} {Error ?? "ok"}";
}
