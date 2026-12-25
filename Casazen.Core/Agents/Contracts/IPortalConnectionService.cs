using Casazen.Core.Agents.Entities;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Core.Agents.Portals;

namespace Casazen.Core.Agents.Contracts;

/// <summary>The sites an organization connected. Nothing it returns holds a user name, a password, a code or a session.</summary>
public interface IPortalConnectionService
{
    Task<IReadOnlyList<PortalConnectionView>> ListAsync(Guid orgId, string userId, CancellationToken ct);

    Task<PortalConnectionView> GetAsync(Guid orgId, string userId, Guid id, CancellationToken ct);

    Task<IReadOnlyList<PortalAccessEntry>> HistoryAsync(Guid orgId, string userId, Guid id, CancellationToken ct);

    Task<PortalConnectionView> CreateAsync(Guid orgId, string userId, PortalConnectionDraft draft, CancellationToken ct);

    Task<PortalConnectionView> UpdateAsync(Guid orgId, string userId, Guid id, PortalConnectionDraft draft, CancellationToken ct);

    Task DeleteAsync(Guid orgId, string userId, Guid id, CancellationToken ct);

    /// <summary>Tries the connection again, in the background.</summary>
    Task<PortalConnectionView> TestAsync(Guid orgId, string userId, Guid id, CancellationToken ct);

    /// <summary>Types the code the person received; without a code it asks the site for a new one.</summary>
    Task<PortalConnectionView> EnterCodeAsync(Guid orgId, string userId, Guid id, string? code, CancellationToken ct);

    Task<PortalConnectionView> ConsentToSpidAsync(Guid orgId, string userId, Guid id, SpidConsentDraft draft, CancellationToken ct);

    /// <summary>Back to «I sign in myself»: what was entrusted is deleted at once.</summary>
    Task<PortalConnectionView> StopSpidAsync(Guid orgId, string userId, Guid id, CancellationToken ct);

    /// <summary>Closes the connection and deletes at once credentials and sessions. The history stays.</summary>
    Task<PortalConnectionView> RevokeAsync(Guid orgId, string userId, Guid id, CancellationToken ct);

    Task<PortalReceiptFile?> OpenReceiptAsync(Guid orgId, string userId, Guid id, string fileName, CancellationToken ct);

    /// <summary>The request for a user name to the office that runs the site, written from the data of the organization; sent when <paramref name="send"/> says so.</summary>
    Task<PortalCredentialRequest> RequestCredentialsAsync(Guid orgId, string userId, string portalKey, IReadOnlyList<Guid>? propertyIds, bool send, CancellationToken ct);
}

/// <summary>The person signs in by themselves on the site, seen through the isolated browser. What they type goes to the page and is written nowhere.</summary>
public interface IPortalAssistedAccess
{
    Task<PortalAssistedView> StartAsync(Guid orgId, string userId, Guid id, int? width, int? height, CancellationToken ct);

    /// <summary>Where it stands. The first time the site shows the person is in, the access is kept and whoever waits for it goes on.</summary>
    Task<PortalAssistedView> StateAsync(Guid orgId, string userId, Guid id, CancellationToken ct);

    Task<PortalBrowserReply?> FrameAsync(Guid orgId, string userId, Guid id, CancellationToken ct);

    Task InputAsync(Guid orgId, string userId, Guid id, PortalBrowserAction input, CancellationToken ct);

    Task StopAsync(Guid orgId, string userId, Guid id, CancellationToken ct);
}

public sealed record PortalConnectionDraft
{
    public string? PortalKey { get; init; }

    public string? Label { get; init; }

    public IReadOnlyList<Guid>? PropertyIds { get; init; }

    public PortalAccessKind? AccessKind { get; init; }

    public string? UserName { get; init; }

    public string? Password { get; init; }

    public string? TotpKey { get; init; }

    public IReadOnlyList<string>? AllowedOperations { get; init; }

    /// <summary>Empty to have none.</summary>
    public string? DelegateUserId { get; init; }

    /// <summary>The version of the text the person agreed to, where the way of signing in needs one.</summary>
    public string? ConsentTextVersion { get; init; }

    public override string ToString() => nameof(PortalConnectionDraft);
}

public sealed record SpidConsentDraft(string? TextVersion, bool IsMine, string? Provider, string? UserName, string? Password)
{
    public override string ToString() => nameof(SpidConsentDraft);
}

public sealed record PortalConnectionView(PortalConnection Connection, PortalCard? Card)
{
    public bool HasCredentials { get; init; }

    public bool HasTotp { get; init; }

    public string? SpidProvider { get; init; }

    public string? DelegateUserId { get; init; }

    /// <summary>The names of the holder and of the delegate, by their identifier: <c>null</c> for who has none to show, nothing for who is not in CasaZen any more.</summary>
    public IReadOnlyDictionary<string, string?> People { get; init; } = new Dictionary<string, string?>();

    /// <summary>Where the site has to send its codes for them to be read without the person.</summary>
    public string? CodeEmail { get; init; }

    public string? CodePhone { get; init; }

    public DateTime? CodeExpiresAt { get; init; }

    public DateTime? AssistedExpiresAt { get; init; }

    public PortalCheckReport? Report { get; init; }

    public IReadOnlyDictionary<Guid, string> PropertyNames { get; init; } = new Dictionary<Guid, string>();
}

public sealed record PortalAccessEntry(PortalAccessLog Log, IReadOnlyDictionary<string, string?> People);

public enum PortalAssistedState
{
    Open,
    SignedIn,
    Ended,
}

public sealed record PortalAssistedView(PortalAssistedState State, DateTime? ExpiresAt, string? Host, string? ReasonCode = null);

public sealed record PortalReceiptFile(Stream Content, string ContentType, string FileName);

public sealed record PortalCredentialRequest(string Office, string? To, string From, int Houses, string Subject, string Body, bool Sent);
