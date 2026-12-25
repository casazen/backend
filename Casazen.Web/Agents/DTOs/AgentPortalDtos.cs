namespace Casazen.Web.Agents.DTOs;

/// <summary>A site that can be connected.</summary>
public sealed record AgentPortalSiteDto(
    string Key,
    string Name,
    string Office,
    string Country,
    IReadOnlyList<string> Regions,
    IReadOnlyList<string> Access,
    IReadOnlyList<AgentPortalOperationDto> Operations,
    bool Verified,
    bool Usable,
    bool CanAskOffice);

public sealed record AgentPortalOperationDto(string Key, string Name, string Kind, string Period, int? DueDay, IReadOnlyList<string> Inputs, bool Allowed);

public sealed record AgentPortalSitesDto(IReadOnlyList<AgentPortalSiteDto> Sites, IReadOnlyList<AgentSpidProviderDto> SpidProviders, AgentPortalConsentsDto Consents, bool Ready, bool SpidReady);

/// <param name="Automatic">CasaZen can sign in with this provider: it accepts a code in a message.</param>
public sealed record AgentSpidProviderDto(string Key, string Name, bool Automatic);

/// <summary>The words a person agrees to, with the version to send back.</summary>
public sealed record AgentPortalConsentsDto(AgentPortalConsentDto Codes, AgentPortalConsentDto Spid);

public sealed record AgentPortalConsentDto(string Version, string Text);

public sealed record AgentPortalDto(
    Guid Id,
    string PortalKey,
    string PortalName,
    string Label,
    IReadOnlyList<Guid>? PropertyIds,
    string AccessKind,
    string Status,
    DateTime? SessionExpiresAt,
    string? ConsentTextVersion,
    DateTime? ConsentAt,
    DateTime? LastCheckAt,
    string? LastErrorCode,
    string? LastErrorText,
    DateTime? NextNeededAt)
{
    public required bool HasCredentials { get; init; }

    public required bool HasOtpSecret { get; init; }

    public required AgentPersonDto? Holder { get; init; }

    public required AgentPersonDto? Delegate { get; init; }

    public required string? SpidProvider { get; init; }

    public required string? CodeEmail { get; init; }

    public required string? CodePhone { get; init; }

    /// <summary>Until when the page of the site waits for a code. Null when none is waited for.</summary>
    public required DateTime? CodeExpiresAt { get; init; }

    public required DateTime? AssistedExpiresAt { get; init; }

    public required IReadOnlyList<AgentPortalOperationDto> Operations { get; init; }

    public required AgentPortalReportDto? Report { get; init; }
}

/// <param name="Unknown">How many houses the site shows and CasaZen does not have.</param>
public sealed record AgentPortalReportDto(DateTime At, IReadOnlyList<AgentPortalHouseDto> Found, IReadOnlyList<AgentPortalHouseDto> Missing, int Unknown, IReadOnlyList<AgentPortalCheckDto> Checks);

public sealed record AgentPortalHouseDto(Guid Id, string Name);

public sealed record AgentPortalCheckDto(string Operation, string Name, string? Period, bool Ok, string? Reason);

public sealed record AgentPortalAccessDto(Guid Id, string Kind, string Outcome, string? ReasonCode, string Text, DateTime At, Guid? RunId, AgentPersonDto? By);

/// <summary>What is sent to connect a site or to change a connection: what is missing stays as it is. No answer ever carries back user names, passwords or keys.</summary>
public sealed record AgentPortalInputDto
{
    public string? PortalKey { get; init; }

    public string? Label { get; init; }

    public IReadOnlyList<Guid>? PropertyIds { get; init; }

    public string? AccessKind { get; init; }

    public string? Username { get; init; }

    public string? Password { get; init; }

    public string? OtpSecret { get; init; }

    public IReadOnlyList<string>? AllowedOperations { get; init; }

    /// <summary>Empty to have none.</summary>
    public string? DelegateUserId { get; init; }

    public string? ConsentTextVersion { get; init; }

    public override string ToString() => nameof(AgentPortalInputDto);
}

public sealed record AgentPortalCodeDto(string? Code)
{
    public override string ToString() => nameof(AgentPortalCodeDto);
}

public sealed record AgentSpidConsentDto(string? ConsentTextVersion, bool IsMine, string? Provider, string? Username, string? Password)
{
    public override string ToString() => nameof(AgentSpidConsentDto);
}

public sealed record AgentPortalRequestInputDto(string? PortalKey, IReadOnlyList<Guid>? PropertyIds, bool Send);

public sealed record AgentPortalRequestDto(string Office, string? To, string From, int Houses, string Subject, string Body, bool Sent);

public sealed record AgentAssistedSizeDto(int? Width, int? Height);

/// <param name="Url">Where the picture of the page is read, again and again, while the person signs in.</param>
public sealed record AgentAssistedSessionDto(string State, DateTime? ExpiresAt, string? Host, string? Url);

/// <summary>One gesture of the person on the picture of the page.</summary>
public sealed record AgentAssistedInputDto
{
    public string? Kind { get; init; }

    public double X { get; init; }

    public double Y { get; init; }

    public string? Value { get; init; }

    public override string ToString() => nameof(AgentAssistedInputDto);
}
