using Casazen.Core.Agents.Models;

namespace Casazen.Core.Agents.Portals;

/// <summary>What a client entrusted to CasaZen for one site. It is read only to type it in that site, and never leaves the server in an answer, a log or a prompt.</summary>
public sealed record PortalSecrets
{
    public string? UserName { get; init; }

    public string? Password { get; init; }

    /// <summary>The key of the authenticator app.</summary>
    public string? Totp { get; init; }

    /// <summary>The identity provider the user name and the password belong to.</summary>
    public string? SpidProvider { get; init; }

    /// <summary>Who is asked when the holder does not answer.</summary>
    public string? DelegateUserId { get; init; }

    public bool HasPassword => !string.IsNullOrEmpty(UserName) && !string.IsNullOrEmpty(Password);

    public PortalSecrets WithoutCredentials() => new() { DelegateUserId = DelegateUserId };

    public override string ToString() => nameof(PortalSecrets);
}

/// <summary>What lets the next work go on without signing in again, and what is happening now. Everything here opens the site: it is stored as a secret.</summary>
public sealed record PortalWork
{
    /// <summary>Cookies and storage of the browser, as its service returned them.</summary>
    public string? State { get; init; }

    /// <summary>The browser at work now, so that who closes the connection closes it too.</summary>
    public string? Active { get; init; }

    public PortalPendingLogin? Pending { get; init; }

    public PortalAssistedSession? Assisted { get; init; }

    public PortalCheckReport? Report { get; init; }

    /// <summary>The last code that arrived by itself was refused. The next one that is refused closes the connection.</summary>
    public bool CodeRefusedAlone { get; init; }

    public override string ToString() => nameof(PortalWork);
}

/// <summary>An access stopped at the page of the code, with the browser still open on it.</summary>
public sealed record PortalPendingLogin(string BrowserSession, bool InSpid, DateTime AskedAt, DateTime ExpiresAt)
{
    /// <summary>The code that arrived in a message, until it is typed.</summary>
    public string? Code { get; init; }

    public override string ToString() => nameof(PortalPendingLogin);
}

public sealed record PortalAssistedSession(string BrowserSession, string UserId, DateTime ExpiresAt)
{
    public override string ToString() => nameof(PortalAssistedSession);
}

/// <summary>What the last try found: what the person sees before turning the connection on.</summary>
public sealed record PortalCheckReport(DateTime At, IReadOnlyList<Guid> Found, IReadOnlyList<Guid> Missing, int Unknown, IReadOnlyList<PortalOperationCheck> Operations);

public sealed record PortalOperationCheck(string Operation, string? Period, bool Ok, string? ReasonCode);
