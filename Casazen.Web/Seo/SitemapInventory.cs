namespace Casazen.Web.Seo;

public sealed record SitemapCounts(int Candidates, int Ineligible, int OwnDomain, int Duplicate, int OverLimit, int Emitted);

public sealed record SitemapInventory(SitemapCounts Counts, (string Url, DateTime LastModified)[] Entries)
{
    public static SitemapInventory Build(int candidates, int ownDomain, IEnumerable<(string Url, DateTime LastModified)> source)
    {
        var entries = source.ToArray();
        var distinct = entries.GroupBy(x => x.Url, StringComparer.Ordinal).Select(g => g.MaxBy(x => x.LastModified)).ToArray();
        var emitted = distinct.Take(SeoSitemaps.MaxEntries).ToArray();
        return new(new(candidates, candidates - entries.Length - ownDomain, ownDomain, entries.Length - distinct.Length,
            distinct.Length - emitted.Length, emitted.Length), emitted);
    }
}
