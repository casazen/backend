namespace Casazen.Core.Regulatory.Contracts;

/// <summary>The site where a region takes the ISTAT report, used with the access the client connected.</summary>
public interface IIstatSite
{
    /// <summary>Whether the month could be sent there, without opening the site.</summary>
    Task<IstatSiteCheck> CheckAsync(IstatSiteWork work, string? regionIstatCode, CancellationToken ct);

    /// <summary>Looks first whether the month is already there and afterwards that the site shows it. It never tries a second time.</summary>
    Task<IstatSiteAnswer> SendAsync(IstatSiteWork work, string portalKey, CancellationToken ct);

    Task<IstatSiteAnswer> FindReceiptAsync(IstatSiteWork work, string portalKey, CancellationToken ct);
}

public sealed record IstatSiteWork(Guid OrgId, Guid? RunId, Guid PropertyId, DateOnly Month, IstatMonthTotals Totals);

/// <param name="Block">One of <see cref="IstatBlockCodes"/>; null when the month can be sent there.</param>
public sealed record IstatSiteCheck(string? Block, string? PortalKey, string? Name, string? NameEn, bool CanReadReceipt);

public enum IstatSiteResult
{
    /// <summary>Nothing left for the site: it stopped before.</summary>
    NotDone = 0,

    Sent = 1,

    /// <summary>The site already showed the month: nothing was sent.</summary>
    AlreadyThere = 2,

    Refused = 3,

    /// <summary>It may have arrived: only a look at the site can tell.</summary>
    Uncertain = 4,
}

/// <param name="ReasonCode">The code of the work on the site.</param>
public sealed record IstatSiteAnswer(IstatSiteResult Result, string ReasonCode)
{
    public Guid? ConnectionId { get; init; }

    public IReadOnlyDictionary<string, string> Facts { get; init; } = new Dictionary<string, string>();

    /// <summary>The file the site gave as proof.</summary>
    public byte[]? Receipt { get; init; }

    /// <summary>Where the same file is kept with the connection.</summary>
    public string? ReceiptAddress { get; init; }
}
