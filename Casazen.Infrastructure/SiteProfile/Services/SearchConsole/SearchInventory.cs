using System.Xml;
using System.Xml.Linq;
using Casazen.Core.Services;
using Casazen.Core.SiteProfile.Contracts;

namespace Casazen.Infrastructure.SiteProfile.Services.SearchConsole;

public static class SearchInventory
{
    private static readonly string[] Products = ["/", "/affitti-brevi", "/pms-ai", "/funzionalita", "/affitti-lunghi", "/chi-siamo", "/per-i-fornitori", "/channel-manager-case-vacanze", "/search"];

    public static bool IsPropertyOf(string property, Uri origin)
    {
        if (origin.Scheme != Uri.UriSchemeHttps || origin.AbsolutePath != "/" || !origin.IsDefaultPort
            || origin.UserInfo.Length + origin.Query.Length + origin.Fragment.Length != 0)
            return false;
        if (!property.StartsWith("sc-domain:", StringComparison.Ordinal))
            return property == origin.AbsoluteUri;
        var domain = property["sc-domain:".Length..];
        return Uri.CheckHostName(domain) == UriHostNameType.Dns &&
            (origin.Host == domain || origin.Host.EndsWith("." + domain, StringComparison.Ordinal));
    }

    public static HashSet<string> Parse(string xml, Uri origin, bool editorial)
    {
        using var reader = XmlReader.Create(new StringReader(xml), new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersInDocument = 4_000_000,
        });
        XNamespace ns = "http://www.sitemaps.org/schemas/sitemap/0.9";
        var root = XElement.Load(reader);
        if (root.Name != ns + "urlset") throw new InvalidDataException("Expected a sitemap URL set");
        var paths = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in root.Elements(ns + "url"))
        {
            if (!Uri.TryCreate(item.Element(ns + "loc")?.Value, UriKind.Absolute, out var url)
                || url.GetLeftPart(UriPartial.Authority) != origin.GetLeftPart(UriPartial.Authority)
                || url.Query.Length + url.Fragment.Length + url.UserInfo.Length != 0) continue;
            var path = url.AbsolutePath;
            if (editorial ? path == "/p/affitti-brevi" || path.StartsWith("/p/affitti-brevi/", StringComparison.Ordinal)
                || path.StartsWith("/p/tassa-soggiorno/", StringComparison.Ordinal)
                : Products.Contains(path)
                || (path.StartsWith("/guida/", StringComparison.Ordinal) && path.EndsWith(".html", StringComparison.Ordinal)))
                paths.Add(path);
        }
        return paths;
    }

    public static SearchPage[] Reconcile(SeoPublishedPagesDto published, HashSet<string>? site, HashSet<string>? local,
        IReadOnlyList<SearchPage> previous)
    {
        var old = previous.ToDictionary(p => p.Path);
        var names = published.Pages.GroupBy(p => p.Path).ToDictionary(g => g.Key, g => g.First().ComuneName);
        var paths = Products.Append("/p/affitti-brevi").Concat(names.Keys).Concat(site ?? []).Concat(local ?? []);
        // A failed read must not silently erase the last known guide inventory.
        if (site == null) paths = paths.Concat(old.Keys.Where(p => !p.StartsWith("/p/", StringComparison.Ordinal)));
        if (local == null) paths = paths.Concat(old.Keys.Where(p => p.StartsWith("/p/", StringComparison.Ordinal)));
        return paths.Distinct(StringComparer.Ordinal).Select(path =>
        {
            bool editorial = path.StartsWith("/p/", StringComparison.Ordinal);
            var group = path.StartsWith("/p/tassa-soggiorno/", StringComparison.Ordinal) ? "tax"
                : editorial ? "local" : path.StartsWith("/guida/", StringComparison.Ordinal) ? "manual"
                : path == "/search" ? "stays" : "product";
            old.TryGetValue(path, out var prior);
            return new SearchPage(path, group, names.GetValueOrDefault(path),
                editorial ? path == "/p/affitti-brevi" ? names.Count > 0 : names.ContainsKey(path) : null,
                (editorial ? local : site)?.Contains(path), prior?.Inspection, prior?.Error, prior?.LostIndex ?? false);
        }).ToArray();
    }
}
