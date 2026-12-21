namespace Casazen.Core.SiteProfile.Contracts;

public interface ISearchConsoleReport
{
    Task<SearchReport> ReadAsync(CancellationToken cancellationToken);
    Task SynchronizeAsync(CancellationToken cancellationToken);
}

public sealed record SearchReport(
    string State, DateTimeOffset? AttemptedAt, DateTimeOffset? UpdatedAt, string? Origin,
    IReadOnlyList<SearchPage> Pages, IReadOnlyList<SearchWindow> Windows);

public sealed record SearchPage(
    string Path, string Group, string? Comune, bool? Published, bool? InSitemap,
    SearchInspection? Inspection, string? Error, bool LostIndex);

public sealed record SearchInspection(
    string Status, string? Reason, DateTimeOffset CheckedAt, DateTimeOffset? LastCrawl,
    string? Canonical, string? DeclaredCanonical, string? InspectionUrl);

public sealed record SearchCounts(long Clicks, long Impressions);

public sealed record SearchWindow(
    string Market, DateOnly Start, DateOnly End, SearchCounts? Total,
    Dictionary<string, SearchCounts> ByPath, Dictionary<string, SearchCounts> ByIntent,
    bool PagesTruncated, bool QueriesTruncated);
